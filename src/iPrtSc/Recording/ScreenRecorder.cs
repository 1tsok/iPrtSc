using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Windows.Foundation.Metadata;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;
using Windows.Storage.Streams;
using Drawing = System.Drawing;

namespace iPrtSc.Recording;

/// <summary>
/// Records one screen region to an H.264 MP4, entirely on built-in Windows APIs:
/// Windows.Graphics.Capture hands over each new desktop frame as a GPU texture, the region
/// is cropped on the GPU, and MediaTranscoder encodes it (hardware encoder when the GPU has
/// one). Nothing is copied through system memory.
///
/// Frames arrive only when the screen changes, so the file is variable-frame-rate: a still
/// screen costs nothing yet keeps its full length (the last frame simply stays up), and the
/// last frame is repeated at Stop so the video runs right to the end.
/// </summary>
public sealed class ScreenRecorder : IDisposable
{
    private readonly string _path;
    private readonly int _fps;

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private MediaStreamSource? _source;
    private IRandomAccessStream? _stream;
    private Task? _transcode;

    // Region to keep, in the captured monitor's own pixel coordinates.
    private Drawing.Rectangle _crop;

    // Hand-over between the capture thread and the encoder's sample requests: the newest
    // frame waits in a single slot (an older unclaimed one is simply replaced).
    private readonly object _gate = new();
    private readonly SemaphoreSlim _signal = new(0);
    private ID3D11Texture2D? _pending;
    private TimeSpan _pendingTime;
    private ID3D11Texture2D? _last;          // newest frame handed to the encoder, for the tail
    private TimeSpan _lastTime;
    private bool _haveFirst;
    private TimeSpan _firstTime;
    private bool _stopping, _tailSent;
    private TimeSpan _tailTime;

    private readonly Stopwatch _clock = new();

    public ScreenRecorder(string outputPath, int fps = 30)
    {
        _path = outputPath;
        _fps = Math.Clamp(fps, 5, 60);
    }

    /// <summary>Length of the video so far.</summary>
    public TimeSpan Elapsed => _clock.Elapsed;

    /// <summary>Recording needs Windows 10 2004+ and a capture-capable GPU.</summary>
    public static bool IsSupported()
    {
        try { return GraphicsCaptureSession.IsSupported(); }
        catch { return false; }
    }

    /// <summary>
    /// The region actually recorded: <paramref name="screenRegion"/> clipped to the monitor
    /// that holds most of it, trimmed to even sizes (H.264 works in 2x2 chroma blocks).
    /// </summary>
    public static (IntPtr hmon, Drawing.Rectangle monitor, Drawing.Rectangle region) ResolveRegion(Drawing.Rectangle screenRegion)
    {
        var center = new NativeMethods.POINT
        {
            X = screenRegion.Left + screenRegion.Width / 2,
            Y = screenRegion.Top + screenRegion.Height / 2
        };
        IntPtr hmon = NativeMethods.MonitorFromPoint(center, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        NativeMethods.GetMonitorInfo(hmon, ref mi);
        var m = mi.rcMonitor;
        var monitor = new Drawing.Rectangle(m.Left, m.Top, m.Right - m.Left, m.Bottom - m.Top);

        var r = Drawing.Rectangle.Intersect(screenRegion, monitor);
        r.Width &= ~1;
        r.Height &= ~1;
        return (hmon, monitor, r);
    }

    /// <summary>QPC time in the units of Direct3D11CaptureFrame.SystemRelativeTime.</summary>
    private static TimeSpan QpcNow() =>
        TimeSpan.FromTicks((long)((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency * TimeSpan.TicksPerSecond));

    private PrepareTranscodeResult? _prepared;
    private Drawing.Rectangle _region;

    /// <summary>
    /// Sets up the device, capture and encoder for <paramref name="screenRegion"/> (physical
    /// pixels) without recording yet, so <see cref="Start"/> is instant (e.g. right after a
    /// countdown).
    /// </summary>
    public async Task PrepareAsync(Drawing.Rectangle screenRegion)
    {
        var (hmon, monitor, region) = ResolveRegion(screenRegion);
        if (region.Width < 16 || region.Height < 16)
            throw new InvalidOperationException($"Region too small to record: {region}.");
        _crop = new Drawing.Rectangle(region.X - monitor.X, region.Y - monitor.Y, region.Width, region.Height);

        _device = D3DInterop.CreateDevice();
        _context = _device.ImmediateContext;
        var winrtDevice = D3DInterop.CreateWinRTDevice(_device);

        _item = D3DInterop.CreateItemForMonitor(hmon);
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _item.Size);
        _pool.FrameArrived += OnFrameArrived;
        _session = _pool.CreateCaptureSession(_item);
        _session.IsCursorCaptureEnabled = true;
        await ConfigureWindows11Extras(_session);

        // Encoder input: raw BGRA frames of the region's size.
        var input = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, (uint)region.Width, (uint)region.Height);
        _source = new MediaStreamSource(new VideoStreamDescriptor(input))
        {
            BufferTime = TimeSpan.Zero,
            CanSeek = false
        };
        _source.Starting += OnStarting;
        _source.SampleRequested += OnSampleRequested;

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        _stream = await FileRandomAccessStream.OpenAsync(_path, FileAccessMode.ReadWrite,
            StorageOpenOptions.None, FileOpenDisposition.CreateAlways);
        var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = true };
        var prep = await transcoder.PrepareMediaStreamSourceTranscodeAsync(_source, _stream, BuildProfile(region.Width, region.Height, _fps));
        if (!prep.CanTranscode)
            throw new InvalidOperationException($"Encoder unavailable: {prep.FailureReason}.");
        _prepared = prep;
        _region = region;
    }

    /// <summary>Starts recording; <see cref="PrepareAsync"/> must have completed.</summary>
    public void Start()
    {
        if (_prepared == null || _session == null) throw new InvalidOperationException("Not prepared.");
        _session.StartCapture();
        _clock.Start();
        _transcode = _prepared.TranscodeAsync().AsTask();
        Logger.Log($"Recording {_region.Width}x{_region.Height} at ({_region.X},{_region.Y}) to {_path}");
    }

    /// <summary>Prepares and starts in one go.</summary>
    public async Task StartAsync(Drawing.Rectangle screenRegion)
    {
        await PrepareAsync(screenRegion);
        Start();
    }

    /// <summary>H.264 MP4 settings for screen content of the given size (also used when trimming).</summary>
    public static MediaEncodingProfile BuildProfile(int w, int h, int fps)
    {
        var video = VideoEncodingProperties.CreateH264();
        video.Width = (uint)w;
        video.Height = (uint)h;
        video.FrameRate.Numerator = (uint)fps;
        video.FrameRate.Denominator = 1;
        video.PixelAspectRatio.Numerator = 1;
        video.PixelAspectRatio.Denominator = 1;
        // Screen content is mostly flat areas and sharp text: ~0.12 bit per pixel per frame
        // keeps text crisp (7.5 Mbit/s for 1080p30), clamped for tiny and huge regions.
        video.Bitrate = (uint)Math.Clamp((long)w * h * fps * 12 / 100, 1_000_000, 40_000_000);

        return new MediaEncodingProfile
        {
            Container = new ContainerEncodingProperties { Subtype = MediaEncodingSubtypes.Mpeg4 },
            Video = video
        };
    }

    /// <summary>
    /// Windows 11 lets an app drop the yellow "being captured" border (our own dashed outline
    /// marks the region instead). Absent on Windows 10, where the border stays.
    /// </summary>
    private static async Task ConfigureWindows11Extras(GraphicsCaptureSession session)
    {
        const string sessionType = "Windows.Graphics.Capture.GraphicsCaptureSession";
        try
        {
            if (ApiInformation.IsPropertyPresent(sessionType, nameof(GraphicsCaptureSession.IsBorderRequired)))
            {
                var access = await GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Borderless);
                if (access == Windows.Security.Authorization.AppCapabilityAccess.AppCapabilityAccessStatus.Allowed)
                    session.IsBorderRequired = false;
            }
        }
        catch (Exception ex) { Logger.Log("Borderless capture unavailable", ex); }
    }

    // ===== Capture thread =====

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        try
        {
            using var frame = sender.TryGetNextFrame();
            if (frame == null) return;
            var time = frame.SystemRelativeTime;

            lock (_gate)
            {
                if (_stopping) return;
            }

            using var src = D3DInterop.GetTexture(frame.Surface);
            var crop = _crop;
            // The monitor may have changed resolution mid-recording: never read past the frame.
            var size = frame.ContentSize;
            int right = Math.Min(crop.Right, size.Width), bottom = Math.Min(crop.Bottom, size.Height);
            if (right <= crop.Left || bottom <= crop.Top) return;

            var tex = CreateFrameTexture();
            _context!.CopySubresourceRegion(tex, 0, 0, 0, 0, src, 0,
                new Box(crop.Left, crop.Top, 0, right, bottom, 1));

            lock (_gate)
            {
                if (_stopping) { tex.Dispose(); return; }
                if (!_haveFirst) { _haveFirst = true; _firstTime = time; }
                _pending?.Dispose();
                _pending = tex;
                _pendingTime = time;
            }
            _signal.Release();
        }
        catch (Exception ex)
        {
            Logger.Log("Recording frame", ex);
        }
    }

    private ID3D11Texture2D CreateFrameTexture() =>
        _device!.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)_crop.Width,
            Height = (uint)_crop.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        });

    // ===== Encoder side =====

    private void OnStarting(MediaStreamSource sender, MediaStreamSourceStartingEventArgs args)
    {
        // The timeline starts at the first captured frame. It arrives right after capture
        // starts, even on a still screen.
        _signal.Wait(TimeSpan.FromSeconds(5));
        lock (_gate)
        {
            if (_haveFirst) args.Request.SetActualStartPosition(_firstTime);
        }
        _signal.Release();   // the frame we peeked at still has to be delivered
    }

    private void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
    {
        try
        {
            while (true)
            {
                ID3D11Texture2D? tex = null;
                TimeSpan time;
                lock (_gate)
                {
                    if (_pending != null)
                    {
                        tex = _pending;
                        time = _pendingTime;
                        _pending = null;
                    }
                    else if (_stopping)
                    {
                        // Repeat the last picture once at the stop time, so a still tail
                        // isn't cut off; then end the stream.
                        if (!_tailSent && _last != null && _tailTime > _lastTime)
                        {
                            _tailSent = true;
                            tex = CreateFrameTexture();
                            _context!.CopyResource(tex, _last);
                            time = _tailTime;
                        }
                        else
                        {
                            args.Request.Sample = null;
                            return;
                        }
                    }
                    else time = default;
                }

                if (tex == null)
                {
                    _signal.Wait();
                    continue;
                }

                var surface = D3DInterop.CreateWinRTSurface(tex);
                var sample = MediaStreamSample.CreateFromDirect3D11Surface(surface, time);
                // Release the GPU copy as soon as the encoder is done with it, instead of
                // whenever the garbage collector gets round to the wrapper.
                sample.Processed += (_, _) => surface.Dispose();
                args.Request.Sample = sample;

                lock (_gate)
                {
                    _last?.Dispose();
                    _last = tex;
                    _lastTime = time;
                }
                return;
            }
        }
        catch (Exception ex)
        {
            Logger.Log("Recording sample", ex);
            args.Request.Sample = null;
        }
    }

    // ===== Control =====

    /// <summary>Stops capturing, finishes the file and returns its path.</summary>
    public async Task<string> StopAsync()
    {
        lock (_gate)
        {
            if (_stopping) return _path;
            _stopping = true;
            _clock.Stop();
            // The tail frame ends the video at the moment Stop was pressed (same QPC clock as
            // the capture timestamps), so a still ending keeps its full length.
            _tailTime = QpcNow();
        }
        _session?.Dispose();
        _session = null;
        _signal.Release();

        if (_transcode != null)
        {
            try { await _transcode.ConfigureAwait(false); }
            finally { _stream?.Dispose(); _stream = null; }
        }
        Logger.Log($"Recording finished: {_path} ({Elapsed:mm\\:ss\\.f})");
        return _path;
    }

    /// <summary>Stops and deletes the file.</summary>
    public async Task DiscardAsync()
    {
        try { await StopAsync().ConfigureAwait(false); }
        catch (Exception ex) { Logger.Log("Discard recording", ex); }
        try { File.Delete(_path); } catch (Exception ex) { Logger.Log("Delete discarded recording", ex); }
    }

    public void Dispose()
    {
        lock (_gate) { _stopping = true; }
        _signal.Release();
        _session?.Dispose();
        if (_pool != null) { _pool.FrameArrived -= OnFrameArrived; _pool.Dispose(); }
        _stream?.Dispose();
        lock (_gate)
        {
            _pending?.Dispose(); _pending = null;
            _last?.Dispose(); _last = null;
        }
        _context?.Dispose();
        _device?.Dispose();
    }
}
