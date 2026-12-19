using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Threading;
using Drawing = System.Drawing;

namespace iPrtSc.Recording;

/// <summary>
/// One recording from start to saved file, on the UI thread:
/// prepare the encoder (while a 3-2-1 countdown runs) → record with the outline and timer
/// panel on screen → open the trim view → save/copy/discard.
/// The take is written to a temp file first and only lands in the videos folder once kept.
/// </summary>
public sealed class RecordingSession
{
    private readonly AppSettings _settings;
    private ScreenRecorder? _recorder;
    private RecordingBar? _bar;
    private AudioCapture? _audio;           // owned by the recorder once it exists
    private RecordingFrame? _frame;
    private DispatcherTimer? _tick;
    private Drawing.Rectangle _region, _monitor;
    private Drawing.Rectangle _requested;   // area as picked, for a retake
    private string _temp = "";
    private bool _ending;

    /// <summary>Raised with the kept video's path; the flag says it is also on the clipboard.</summary>
    public event Action<string, bool>? Saved;
    /// <summary>Raised when recording could not start or the file could not be finished.</summary>
    public event Action<Exception>? Failed;
    /// <summary>Raised once the session is over, whatever the outcome.</summary>
    public event Action? Ended;
    /// <summary>
    /// Raised after <see cref="Ended"/> when the take was dropped to record again: with the
    /// same screen area, or null to pick a new one.
    /// </summary>
    public event Action<Drawing.Rectangle?>? RetakeRequested;

    public RecordingSession(AppSettings settings) => _settings = settings;

    private static string TempFolder => Path.Combine(Path.GetTempPath(), "iPrtSc");

    public async Task StartAsync(Drawing.Rectangle screenRegion)
    {
        try
        {
            CleanOldTemps();
            _requested = screenRegion;
            var (_, monitor, region) = ScreenRecorder.ResolveRegion(screenRegion);
            _region = region;
            _monitor = monitor;
            _temp = Path.Combine(TempFolder, $"rec_{DateTime.Now:yyyyMMdd_HHmmss_fff}.mp4");
            bool sys = _settings.RecordSystemAudio, mic = _settings.RecordMicrophone;
            int fps = ScreenRecorder.NormalizeFps(_settings.RecordFps);
            string temp = _temp;
            Logger.Log($"Recording prepare: picked {screenRegion}, recording {region} on monitor {monitor}, " +
                       $"{fps} fps, system audio={sys}, mic={mic}, countdown={_settings.RecordCountdownSeconds}s, " +
                       $"capture supported={ScreenRecorder.IsSupported()}");

            // Set up the GPU, encoder and sound devices off the UI thread: done on the UI thread,
            // that work (~1-2 s the first time) froze the countdown's digits. The countdown
            // runs meanwhile, and recording starts on "0" once both are done.
            bool hasMic = false;
            var prepare = Task.Run(async () =>
            {
                _audio = new AudioCapture(sys, mic);
                _recorder = new ScreenRecorder(temp, _audio, fps);
                await _recorder.PrepareAsync(screenRegion);
                hasMic = AudioCapture.MicrophoneAvailable();
            });
            if (_settings.RecordCountdownSeconds > 0)
            {
                bool go = await new CountdownWindow(region, monitor, _settings.RecordCountdownSeconds, prepare).RunAsync();
                await prepare;
                if (!go) { Cancel(); return; }
                // Let the compositor drop the countdown before the first frame.
                await Task.Delay(60);
            }
            else await prepare;

            var recorder = _recorder!;
            await Task.Run(recorder.Start);   // opening the sound devices can take a moment too

            _frame = new RecordingFrame(region);
            _frame.Show();
            _bar = new RecordingBar(region, monitor);
            _bar.StopClicked += () => _ = StopAsync();
            _bar.DiscardClicked += () => _ = DiscardAsync();
            _bar.SetAudio(_settings.RecordSystemAudio, _settings.RecordMicrophone, hasMic);
            // Switch sources live, and remember the choice for the next recording.
            _bar.SystemAudioToggled += on =>
            {
                if (_audio != null) _audio.SystemOn = on;
                _settings.RecordSystemAudio = on;
                SettingsStore.Save(_settings);
            };
            _bar.MicToggled += on =>
            {
                if (_audio != null) _audio.MicOn = on;
                _settings.RecordMicrophone = on;
                SettingsStore.Save(_settings);
            };
            _bar.Show();

            _tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _tick.Tick += (_, _) => _bar?.SetElapsed(recorder.Elapsed);
            _tick.Start();
        }
        catch (Exception ex)
        {
            Logger.Log("Recording start", ex);
            if (ex is COMException && _region.Width > 0 && _region.Height > 0)
            {
                var (w, h) = (_region.Width, _region.Height);
                _ = Task.Run(() => ScreenRecorder.ProbeEncodersAsync(w, h));
            }
            CloseUi();
            _recorder?.Dispose();
            _recorder = null;
            TryDelete(_temp);
            Failed?.Invoke(ex);
            Ended?.Invoke();
        }
    }

    private void Cancel()
    {
        Logger.Log("Recording cancelled during countdown.");
        _recorder?.Dispose();
        _recorder = null;
        TryDelete(_temp);
        Ended?.Invoke();
    }

    /// <summary>Stops recording and opens the trim view. Safe to call more than once.</summary>
    public async Task StopAsync()
    {
        if (_recorder == null || _ending) return;
        _ending = true;
        CloseUi();
        TimeSpan length;
        try
        {
            await _recorder.StopAsync();
            length = _recorder.Elapsed;
        }
        catch (Exception ex)
        {
            Logger.Log("Recording stop", ex);
            _recorder.Dispose();
            Failed?.Invoke(ex);
            Ended?.Invoke();
            return;
        }
        int fps = _recorder.Fps;
        _recorder.Dispose();

        var trim = new TrimWindow(_temp, _region, _monitor, _settings, length, fps);
        trim.Finished += (path, copied) =>
        {
            Saved?.Invoke(path, copied);
            _ = ArchiveAsync(path);
        };
        trim.Failed += ex => Failed?.Invoke(ex);
        bool? retakeSame = null;
        trim.RetakeRequested += same => retakeSame = same;
        trim.Closed += (_, _) =>
        {
            Ended?.Invoke();
            if (retakeSame is bool same) RetakeRequested?.Invoke(same ? _requested : null);
        };
        trim.Show();
    }

    /// <summary>Puts the saved video (or GIF) into the history, with a still as its tile.</summary>
    private async Task ArchiveAsync(string path)
    {
        if (_settings.HistoryRetentionDays <= 0) return;
        try
        {
            System.Windows.Media.Imaging.BitmapSource still;
            TimeSpan duration;
            if (Path.GetExtension(path).Equals(".gif", StringComparison.OrdinalIgnoreCase))
            {
                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(path);
                bmp.EndInit();
                bmp.Freeze();
                (still, duration) = (bmp, GifLength(path));
            }
            else (still, duration) = await VideoExport.StillAsync(path);
            HistoryService.ArchiveVideo(path, still, duration, _settings);
        }
        catch (Exception ex) { Logger.Log("RecordingSession.Archive", ex); }
    }

    /// <summary>A GIF's running time: the sum of its frame delays (1/100 s each).</summary>
    private static TimeSpan GifLength(string path)
    {
        try
        {
            var dec = new System.Windows.Media.Imaging.GifBitmapDecoder(new Uri(path),
                System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation,
                System.Windows.Media.Imaging.BitmapCacheOption.None);
            long cs = 0;
            foreach (var frame in dec.Frames)
                if (frame.Metadata is System.Windows.Media.Imaging.BitmapMetadata m &&
                    m.GetQuery("/grctlext/Delay") is ushort d)
                    cs += d;
            return TimeSpan.FromMilliseconds(cs * 10);
        }
        catch { return TimeSpan.Zero; }
    }

    private async Task DiscardAsync()
    {
        if (_recorder == null || _ending) return;
        _ending = true;
        CloseUi();
        try { await _recorder.DiscardAsync(); }
        finally
        {
            _recorder.Dispose();
            Ended?.Invoke();
        }
    }

    private void CloseUi()
    {
        _tick?.Stop();
        _bar?.Close();
        _frame?.Close();
        _bar = null;
        _frame = null;
    }

    /// <summary>Takes left behind by a crash: anything older than a day goes.</summary>
    private static void CleanOldTemps()
    {
        try
        {
            if (!Directory.Exists(TempFolder)) return;
            foreach (var f in Directory.EnumerateFiles(TempFolder, "rec_*.mp4"))
                if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-1)) TryDelete(f);
        }
        catch (Exception ex) { Logger.Log("Clean temp recordings", ex); }
    }

    private static void TryDelete(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch (Exception ex) { Logger.Log("Delete temp recording", ex); }
    }
}
