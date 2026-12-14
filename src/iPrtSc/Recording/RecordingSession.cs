using System;
using System.IO;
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
            _recorder = new ScreenRecorder(_temp, fps: 30);

            // Set up the device and encoder while the countdown runs, so recording starts on "0".
            var prepare = _recorder.PrepareAsync(screenRegion);
            if (_settings.RecordCountdownSeconds > 0)
            {
                bool go = await new CountdownWindow(region, monitor, _settings.RecordCountdownSeconds).RunAsync();
                await prepare;
                if (!go) { Cancel(); return; }
                // Let the compositor drop the countdown before the first frame.
                await Task.Delay(60);
            }
            else await prepare;

            _recorder.Start();

            _frame = new RecordingFrame(region);
            _frame.Show();
            _bar = new RecordingBar(region, monitor);
            _bar.StopClicked += () => _ = StopAsync();
            _bar.DiscardClicked += () => _ = DiscardAsync();
            _bar.Show();

            _tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _tick.Tick += (_, _) => _bar?.SetElapsed(_recorder.Elapsed);
            _tick.Start();
        }
        catch (Exception ex)
        {
            Logger.Log("Recording start", ex);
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
        _recorder.Dispose();

        var trim = new TrimWindow(_temp, _region, _monitor, _settings, length);
        trim.Finished += (path, copied) => Saved?.Invoke(path, copied);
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
