using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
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
/// last frame is repeated at Stop so the video runs right to the end. Frames never come
/// faster than the chosen rate: one that comes early waits for its turn, and only the newest
/// waiting frame is kept.
///
/// With an <see cref="AudioCapture"/> the file also gets an AAC track, paced by the same
/// QPC clock as the frames so sound and picture stay together.
/// </summary>
public sealed class ScreenRecorder : IDisposable
{
    /// <summary>Frame rates offered for recording; the first frame never waits, later ones keep to the rate.</summary>
    public static readonly int[] FpsChoices = { 12, 24, 30, 60 };
    public const int DefaultFps = 30;

    /// <summary>The offered rate closest to <paramref name="fps"/>.</summary>
    public static int NormalizeFps(int fps)
    {
        int best = DefaultFps;
        foreach (int f in FpsChoices)
            if (Math.Abs(f - fps) < Math.Abs(best - fps)) best = f;
        return best;
    }

    // A frame this much early still counts as on time: capture timestamps jitter around vsync,
    // and a 60 Hz screen must still give 60 fps.
    private static readonly TimeSpan FrameSlack = TimeSpan.FromMilliseconds(2);

    private readonly int _fps;
    private readonly TimeSpan _interval;
    private readonly Timer _dueTimer;
    private TimeSpan _nextDue;               // earliest time for the next frame (a grid, so no drift)

    private static readonly TimeSpan AudioChunk = TimeSpan.FromMilliseconds(20);
    private const int AudioChunkSamples = AudioCapture.SampleRate / 50 * AudioCapture.Channels;

    private readonly string _path;
    private readonly AudioCapture? _audio;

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

    // Hand-over between the capture thread and the encoder: the newest frame waits in a single
    // slot (an older unclaimed one is simply replaced). When the encoder asks before a frame is
    // there, its request is parked with a deferral and answered by the next frame, so a still
    // screen never blocks the audio stream.
    private readonly object _gate = new();
    private readonly ManualResetEventSlim _firstFrame = new(false);
    private ID3D11Texture2D? _pending;
    private TimeSpan _pendingTime;
    private ID3D11Texture2D? _last;          // newest frame handed to the encoder, for the tail
    private TimeSpan _lastTime;
    private bool _haveFirst;
    private TimeSpan _firstTime;
    private bool _stopping, _tailSent;
    private TimeSpan _tailTime;
    private MediaStreamSourceSampleRequest? _videoRequest;
    private MediaStreamSourceSampleRequestDeferral? _videoDeferral;

    private TimeSpan _audioNext;             // timestamp of the next audio chunk
    private readonly float[] _audioSamples = new float[AudioChunkSamples];

    private readonly Stopwatch _clock = new();

    public ScreenRecorder(string outputPath, AudioCapture? audio = null, int fps = DefaultFps)
    {
        _path = outputPath;
        _audio = audio;
        _fps = NormalizeFps(fps);
        _interval = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / _fps);
        _dueTimer = new Timer(_ => ServeVideo());
    }

    /// <summary>Frame rate the video is recorded at.</summary>
    public int Fps => _fps;

    /// <summary>Length of the video so far.</summary>
    public TimeSpan Elapsed => _clock.Elapsed;

    private static int _warmed;

    /// <summary>
    /// Loads the GPU, encoder and sound code once in the background (called when the capture
    /// overlay is on screen, not before: it would compete with the overlay's first frame), so
    /// the first recording's countdown starts without a wait.
    /// </summary>
    public static void WarmUp()
    {
        if (Interlocked.Exchange(ref _warmed, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            if (!IsSupported()) return;
            try
            {
                using (var device = D3DInterop.CreateDevice())
                    D3DInterop.CreateWinRTDevice(device);
                using (var audio = new AudioCapture(systemOn: true, micOn: false)) { }
                AudioCapture.MicrophoneAvailable();

                // Also finds out early whether the GPU's encoder works, so a machine where it
                // doesn't goes straight to the software one at its first recording.
                if (UseHardwareEncoder)
                {
                    try { await PrepareTestAsync(320, 240, withAudio: true, hardware: true); }
                    catch (COMException ex)
                    {
                        await PrepareTestAsync(320, 240, withAudio: true, hardware: false);
                        MarkHardwareEncoderFailed("warm-up", ex);
                    }
                }
                else await PrepareTestAsync(320, 240, withAudio: true, hardware: false);
            }
            catch (Exception ex) { Logger.Log("Recording warm-up", ex); }
        });
    }

    // ---- Hardware or software encoder ----

    /// <summary>
    /// Set once the GPU's H.264 encoder has failed on this machine (some drivers refuse to set
    /// up, MF_E_TRANSFORM_TYPE_NOT_SET); everything afterwards encodes in software, which is
    /// slower and heavier on the CPU but works everywhere the codec is installed.
    /// IPRTSC_SOFTWARE_ENCODER=1 forces software from the start (for testing).
    /// </summary>
    private static volatile bool _hardwareEncoderFailed =
        Environment.GetEnvironmentVariable("IPRTSC_SOFTWARE_ENCODER") == "1";

    internal static bool UseHardwareEncoder => !_hardwareEncoderFailed;

    internal static void MarkHardwareEncoderFailed(string where, Exception ex)
    {
        if (_hardwareEncoderFailed) return;
        _hardwareEncoderFailed = true;
        Logger.Log($"Hardware video encoder failed ({where}, 0x{ex.HResult:X8}); using the software encoder from now on.");
    }

    /// <summary>Sets up (without running) an encode of blank input, to see whether it works.</summary>
    private static async Task PrepareTestAsync(int w, int h, bool withAudio, bool hardware)
    {
        var input = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, (uint)w, (uint)h);
        MediaStreamSource source;
        if (withAudio)
        {
            var pcm = AudioEncodingProperties.CreatePcm(AudioCapture.SampleRate, AudioCapture.Channels, 32);
            pcm.Subtype = MediaEncodingSubtypes.Float;
            source = new MediaStreamSource(new VideoStreamDescriptor(input), new AudioStreamDescriptor(pcm));
        }
        else source = new MediaStreamSource(new VideoStreamDescriptor(input));
        using var stream = new InMemoryRandomAccessStream();
        var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = hardware };
        var prep = await transcoder.PrepareMediaStreamSourceTranscodeAsync(source, stream, BuildProfile(w, h, withAudio));
        if (!prep.CanTranscode)
            throw new InvalidOperationException($"Encoder unavailable: {prep.FailureReason}.");
    }

    /// <summary>
    /// After a failed start: tries the encoder in a few setups (hardware/software, with and
    /// without sound, the failed size and a plain 640x480) and logs which ones work, so the log
    /// tells a missing codec (all fail) from a broken GPU encoder (only hardware fails),
    /// an unsupported frame size or the AAC (sound) encoder.
    /// </summary>
    public static async Task ProbeEncodersAsync(int w, int h)
    {
        var sb = new StringBuilder("Encoder probe:");
        foreach (var (pw, ph) in new[] { (w, h), (640, 480) })
            foreach (bool hw in new[] { true, false })
                foreach (bool audio in new[] { false, true })
                {
                    sb.Append($"\n  {pw}x{ph} {(hw ? "hardware" : "software")} {(audio ? "video+audio" : "video")}: ");
                    try
                    {
                        await PrepareTestAsync(pw, ph, audio, hw);
                        sb.Append("ok");
                    }
                    catch (Exception ex)
                    {
                        sb.Append($"{ex.GetType().Name} 0x{ex.HResult:X8}");
                        if (ex is InvalidOperationException) sb.Append($" ({ex.Message})");
                    }
                }
        Logger.Log(sb.ToString());
    }

    /// <summary>
    /// Recording needs Windows 10 2004+ and a capture-capable GPU. The first call loads the
    /// large WinRT projection, which can take seconds from a cold disk, so it is made in the
    /// background at startup; the answer is kept.
    /// </summary>
    public static bool IsSupported() => Supported.Value;

    private static readonly Lazy<bool> Supported = new(() =>
    {
        try { return GraphicsCaptureSession.IsSupported(); }
        catch { return false; }
    });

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

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        PrepareTranscodeResult prep;
        if (UseHardwareEncoder)
        {
            try { prep = await PrepareEncoderAsync(region, hardware: true); }
            catch (COMException ex)
            {
                // The GPU's encoder refused to set up: start over on the software one.
                MarkHardwareEncoderFailed("recording", ex);
                _stream?.Dispose();
                prep = await PrepareEncoderAsync(region, hardware: false);
            }
        }
        else prep = await PrepareEncoderAsync(region, hardware: false);
        _prepared = prep;
        _region = region;
    }

    /// <summary>A fresh frame/sound source and output file, and the encoder set up on them.</summary>
    private async Task<PrepareTranscodeResult> PrepareEncoderAsync(Drawing.Rectangle region, bool hardware)
    {
        // Encoder input: raw BGRA frames of the region's size, plus float PCM when recording sound.
        var input = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, (uint)region.Width, (uint)region.Height);
        var videoDesc = new VideoStreamDescriptor(input);
        if (_audio != null)
        {
            var pcm = AudioEncodingProperties.CreatePcm(AudioCapture.SampleRate, AudioCapture.Channels, 32);
            pcm.Subtype = MediaEncodingSubtypes.Float;
            _source = new MediaStreamSource(videoDesc, new AudioStreamDescriptor(pcm));
        }
        else _source = new MediaStreamSource(videoDesc);
        _source.BufferTime = TimeSpan.Zero;
        _source.CanSeek = false;
        _source.Starting += OnStarting;
        _source.SampleRequested += OnSampleRequested;

        _stream = await FileRandomAccessStream.OpenAsync(_path, FileAccessMode.ReadWrite,
            StorageOpenOptions.None, FileOpenDisposition.CreateAlways);
        var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = hardware };
        var profile = BuildProfile(region.Width, region.Height, withAudio: _audio != null, _fps);
        var prep = await transcoder.PrepareMediaStreamSourceTranscodeAsync(_source, _stream, profile);
        if (!prep.CanTranscode)
            throw new InvalidOperationException($"Encoder unavailable: {prep.FailureReason}.");
        return prep;
    }

    /// <summary>Starts recording; <see cref="PrepareAsync"/> must have completed.</summary>
    public void Start()
    {
        if (_prepared == null || _session == null) throw new InvalidOperationException("Not prepared.");
        _audio?.Start();
        _session.StartCapture();
        _clock.Start();
        _transcode = _prepared.TranscodeAsync().AsTask();
        Logger.Log($"Recording {_region.Width}x{_region.Height} at ({_region.X},{_region.Y}) {_fps} fps to {_path}, audio={_audio != null}");
    }

    /// <summary>Prepares and starts in one go.</summary>
    public async Task StartAsync(Drawing.Rectangle screenRegion)
    {
        await PrepareAsync(screenRegion);
        Start();
    }

    /// <summary>H.264 (+ AAC) MP4 settings for screen content of the given size (also used when trimming).</summary>
    public static MediaEncodingProfile BuildProfile(int w, int h, bool withAudio, int fps = DefaultFps)
    {
        fps = NormalizeFps(fps);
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
            Video = video,
            Audio = withAudio ? AudioEncodingProperties.CreateAac(AudioCapture.SampleRate, AudioCapture.Channels, 192_000) : null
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
            _firstFrame.Set();
            ServeVideo();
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
        _firstFrame.Wait(TimeSpan.FromSeconds(5));
        lock (_gate)
        {
            if (_haveFirst) args.Request.SetActualStartPosition(_firstTime);
            _audioNext = _haveFirst ? _firstTime : QpcNow();
        }
    }

    private void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
    {
        var request = args.Request;
        if (request.StreamDescriptor is AudioStreamDescriptor)
        {
            var deferral = request.GetDeferral();
            _ = ServeAudioAsync(request, deferral);
            return;
        }

        lock (_gate)
        {
            _videoRequest = request;
            _videoDeferral = request.GetDeferral();
        }
        ServeVideo();
    }

    /// <summary>
    /// Answers the parked video request if there is something to give it: the newest frame,
    /// the tail frame at Stop, or the end of the stream. Otherwise the request keeps waiting.
    /// </summary>
    private void ServeVideo()
    {
        MediaStreamSourceSampleRequest request;
        MediaStreamSourceSampleRequestDeferral? deferral;
        ID3D11Texture2D? tex = null;
        TimeSpan time = default;
        try
        {
            lock (_gate)
            {
                if (_videoRequest == null) return;
                if (_pending != null)
                {
                    time = _pendingTime;
                    if (_last != null && !_stopping)
                    {
                        // Keep to the frame rate: a frame that came early waits (the timer
                        // brings it back) and goes out on its turn; a newer one replaces it.
                        if (time < _nextDue - FrameSlack)
                        {
                            var wait = _nextDue - QpcNow();
                            if (wait > TimeSpan.Zero)
                            {
                                _dueTimer.Change(wait, Timeout.InfiniteTimeSpan);
                                return;
                            }
                            time = _nextDue;
                        }
                    }
                    // Never at or before the previous frame (a timer-sent frame took its turn's time).
                    if (_last != null && time <= _lastTime) time = _lastTime + TimeSpan.FromMilliseconds(1);
                    _nextDue = _last == null ? time + _interval : _nextDue + _interval;
                    if (_nextDue <= time) _nextDue = time + _interval;   // after a still stretch
                    tex = _pending;
                    _pending = null;
                }
                else if (_stopping)
                {
                    // Repeat the last picture once at the stop time, so a still tail isn't
                    // cut off; then end the stream.
                    if (!_tailSent && _last != null && _tailTime > _lastTime)
                    {
                        _tailSent = true;
                        tex = CreateFrameTexture();
                        _context!.CopyResource(tex, _last);
                        time = _tailTime;
                    }
                }
                else return;

                request = _videoRequest;
                deferral = _videoDeferral;
                _videoRequest = null;
                _videoDeferral = null;

                if (tex != null)
                {
                    _last?.Dispose();
                    _last = tex;
                    _lastTime = time;
                }
            }

            if (tex == null)
            {
                request.Sample = null;          // end of stream
            }
            else
            {
                var surface = D3DInterop.CreateWinRTSurface(tex);
                var sample = MediaStreamSample.CreateFromDirect3D11Surface(surface, time);
                // Release the GPU copy as soon as the encoder is done with it, instead of
                // whenever the garbage collector gets round to the wrapper.
                sample.Processed += (_, _) => surface.Dispose();
                request.Sample = sample;
            }
            deferral?.Complete();
        }
        catch (Exception ex)
        {
            Logger.Log("Recording sample", ex);
        }
    }

    /// <summary>
    /// Hands the encoder the next 20 ms of sound once that much real time has passed, so the
    /// track follows the wall clock exactly like the frames do.
    /// </summary>
    private async Task ServeAudioAsync(MediaStreamSourceSampleRequest request, MediaStreamSourceSampleRequestDeferral deferral)
    {
        try
        {
            TimeSpan time;
            lock (_gate) time = _audioNext;
            while (true)
            {
                bool stopping;
                TimeSpan tail;
                lock (_gate) { stopping = _stopping; tail = _tailTime; }
                if (stopping && time >= tail)
                {
                    request.Sample = null;
                    return;
                }
                var wait = time + AudioChunk - QpcNow();
                if (wait <= TimeSpan.Zero || stopping) break;
                await Task.Delay(wait < TimeSpan.FromMilliseconds(30) ? wait : TimeSpan.FromMilliseconds(30)).ConfigureAwait(false);
            }

            _audio!.Read(_audioSamples, AudioChunkSamples);
            var bytes = new byte[AudioChunkSamples * sizeof(float)];
            System.Buffer.BlockCopy(_audioSamples, 0, bytes, 0, bytes.Length);
            var sample = MediaStreamSample.CreateFromBuffer(bytes.AsBuffer(), time);
            sample.Duration = AudioChunk;
            request.Sample = sample;
            lock (_gate) _audioNext = time + AudioChunk;
        }
        catch (Exception ex)
        {
            Logger.Log("Recording audio sample", ex);
            request.Sample = null;
        }
        finally
        {
            deferral.Complete();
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
        var session = _session;
        _session = null;
        if (session != null)
        {
            // Closed on a pool thread, where it was created: on Windows 10 the capture session
            // is not agile, and Stop comes from the UI thread (RPC_E_WRONG_THREAD otherwise).
            try { await Task.Run(session.Dispose).ConfigureAwait(false); }
            catch (Exception ex) { Logger.Log("Close capture session", ex); }
        }
        _firstFrame.Set();
        ServeVideo();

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
        _dueTimer.Dispose();
        _firstFrame.Set();
        ServeVideo();
        // The capture objects and the file stream were made on a pool thread (MTA); on
        // Windows 10 they can't be used from the UI thread (STA), so release them there.
        var session = _session; _session = null;
        var pool = _pool; _pool = null;
        var stream = _stream; _stream = null;
        void Release()
        {
            try { session?.Dispose(); } catch (Exception ex) { Logger.Log("Close capture session", ex); }
            try { if (pool != null) { pool.FrameArrived -= OnFrameArrived; pool.Dispose(); } }
            catch (Exception ex) { Logger.Log("Close frame pool", ex); }
            try { stream?.Dispose(); } catch (Exception ex) { Logger.Log("Close recording file", ex); }
        }
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) Task.Run(Release).Wait();
        else Release();
        lock (_gate)
        {
            _pending?.Dispose(); _pending = null;
            _last?.Dispose(); _last = null;
        }
        _context?.Dispose();
        _device?.Dispose();
        _audio?.Dispose();
    }
}
