using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Drawing = System.Drawing;

namespace iPrtSc.Recording;

/// <summary>
/// After a recording stops: the video plays back where the region was, with a timeline in
/// the tool bar's place. Drag the yellow handles to cut the start/end, then Copy (Enter:
/// saves and puts the file on the clipboard), Save (Ctrl+S), Discard (Esc) or record anew (N).
/// Closing it any other way keeps the whole recording, so a video is never lost by accident.
/// </summary>
public partial class TrimWindow : Window
{
    private static readonly TimeSpan MinKeep = TimeSpan.FromMilliseconds(300);
    private const double Pad = 5;   // half a handle: the timeline starts/ends under the handle centres

    private readonly string _source;
    private readonly Drawing.Rectangle _region, _monitor;
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(30) };

    private TimeSpan _duration, _start, _end;
    private bool _playing, _busy, _done;

    private enum DragMode { None, Start, End, Seek }
    private DragMode _drag;

    /// <summary>The kept video was written to this path; the flag says it is also on the clipboard.</summary>
    public event Action<string, bool>? Finished;
    public event Action? Discarded;
    /// <summary>Take discarded to record again: true = same area, false = pick another.</summary>
    public event Action<bool>? RetakeRequested;
    public event Action<Exception>? Failed;

    public TrimWindow(string source, Drawing.Rectangle region, Drawing.Rectangle monitor, AppSettings settings, TimeSpan knownDuration, int fps)
    {
        InitializeComponent();
        _source = source;
        _region = region;
        _monitor = monitor;
        _settings = settings;
        // What the saved file will be: the recorded size (cuts keep it) and frame rate.
        InfoText.Text = $"{region.Width}×{region.Height} · {string.Format(Strings.Overlay_Rec_Fps, fps)}";
        _duration = _end = knownDuration;
        Title = string.Format(Strings.Trim_WindowTitle, knownDuration.ToString(knownDuration.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss"));
        try
        {
            if (new BrushConverter().ConvertFromString(settings.AccentColor) is Brush b) Resources["Accent"] = b;
        }
        catch { /* keep default accent */ }

        _tick.Tick += (_, _) => OnTick();
        Loaded += (_, _) =>
        {
            Layout();
            Player.Source = new Uri(_source);
            Player.Pause();   // opens the file and shows the first frame
            UpdateRange();
            Activate();
            Focus();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Dark title bar to match the rest of the window.
        var hwnd = new WindowInteropHelper(this).Handle;
        int on = 1;
        NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, sizeof(int));
    }

    // ===== Layout =====

    /// <summary>
    /// First size: the video at 1:1, or smaller to fit 80% of the recorded monitor's work area;
    /// the window is centred on that monitor. After that the video simply fills the window.
    /// </summary>
    private void Layout()
    {
        double s = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var work = WorkAreaOf(_monitor);
        double ww = work.Width / s, wh = work.Height / s;
        double vw = _region.Width / s, vh = _region.Height / s;
        double k = Math.Min(1, Math.Min(ww * 0.8 / vw, (wh * 0.8 - 150) / vh));
        VideoHost.Width = Math.Max(540, vw * k);
        VideoHost.Height = Math.Max(160, vh * k);

        // Once the window has taken that size, let the video follow the window instead.
        ContentRendered += (_, _) =>
        {
            SizeToContent = SizeToContent.Manual;
            VideoHost.Width = VideoHost.Height = double.NaN;
            Left = work.Left / s + (ww - ActualWidth) / 2;
            Top = work.Top / s + (wh - ActualHeight) / 2;
            Opacity = 1;   // hidden until placed, so it doesn't jump
        };
    }

    private static Drawing.Rectangle WorkAreaOf(Drawing.Rectangle monitor)
    {
        var screen = System.Windows.Forms.Screen.FromRectangle(monitor);
        return screen.WorkingArea;
    }

    /// <summary>The timeline stretches with the window.</summary>
    private void OnPanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Panel width minus padding, border, play button and the track's own margins.
        Track.Width = Math.Max(100, Panel.ActualWidth - 12 - 2 - 30 - 12);
        LayoutTrack();
    }

    private double XOf(TimeSpan t) =>
        _duration <= TimeSpan.Zero ? Pad : Pad + (Track.Width - 2 * Pad) * (t.TotalMilliseconds / _duration.TotalMilliseconds);

    private TimeSpan TimeAt(double x)
    {
        if (_duration <= TimeSpan.Zero) return TimeSpan.Zero;
        double f = Math.Clamp((x - Pad) / (Track.Width - 2 * Pad), 0, 1);
        return TimeSpan.FromMilliseconds(f * _duration.TotalMilliseconds);
    }

    private void LayoutTrack()
    {
        double w = Track.Width;
        if (double.IsNaN(w)) return;
        double xs = XOf(_start), xe = XOf(_end);

        Canvas.SetLeft(TrackBg, Pad); TrackBg.Width = Math.Max(0, w - 2 * Pad);
        Canvas.SetLeft(CutLeft, Pad); CutLeft.Width = Math.Max(0, xs - Pad);
        Canvas.SetLeft(CutRight, xe); CutRight.Width = Math.Max(0, w - Pad - xe);
        Canvas.SetLeft(KeepBox, xs); KeepBox.Width = Math.Max(0, xe - xs);
        Canvas.SetLeft(HandleL, xs - HandleL.Width / 2);
        Canvas.SetLeft(HandleR, xe - HandleR.Width / 2);
        UpdatePlayhead(Player.Position);
    }

    private void UpdatePlayhead(TimeSpan t) => Canvas.SetLeft(Playhead, XOf(t) - Playhead.Width / 2);

    private void UpdateRange() =>
        RangeText.Text = $"{Fmt(_start)} – {Fmt(_end)}   ({Fmt(_end - _start)})";

    private static string Fmt(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss\.f") : t.ToString(@"m\:ss\.f");

    // ===== Playback =====

    private void OnMediaOpened(object sender, RoutedEventArgs e)
    {
        if (Player.NaturalDuration.HasTimeSpan && Player.NaturalDuration.TimeSpan > TimeSpan.Zero)
        {
            // The file's own length is the truth; keep a trim the user may already have made.
            bool wholeEnd = _end >= _duration;
            _duration = Player.NaturalDuration.TimeSpan;
            _end = wholeEnd ? _duration : TimeSpan.FromTicks(Math.Min(_end.Ticks, _duration.Ticks));
            _start = TimeSpan.FromTicks(Math.Min(_start.Ticks, _end.Ticks));
        }
        LayoutTrack();
        UpdateRange();
    }

    private void OnMediaEnded(object sender, RoutedEventArgs e) => SetPlaying(false);

    private void OnPlayPause(object sender, RoutedEventArgs e) => TogglePlay();

    private void TogglePlay()
    {
        if (_busy) return;
        if (_playing) { SetPlaying(false); return; }
        var pos = Player.Position;
        if (pos < _start || pos >= _end - TimeSpan.FromMilliseconds(60)) Player.Position = _start;
        SetPlaying(true);
    }

    private void SetPlaying(bool on)
    {
        _playing = on;
        if (on) { Player.Play(); _tick.Start(); }
        else { Player.Pause(); _tick.Stop(); }
        PlayIcon.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        PauseIcon.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        PlayBtn.ToolTip = on ? Strings.Trim_Pause : Strings.Trim_Play;
    }

    private void OnTick()
    {
        var pos = Player.Position;
        if (pos >= _end)
        {
            SetPlaying(false);
            Player.Position = _end;
            pos = _end;
        }
        UpdatePlayhead(pos);
    }

    private void Seek(TimeSpan t)
    {
        Player.Position = t;
        UpdatePlayhead(t);
    }

    // ===== Timeline dragging =====

    private void OnTrackDown(object sender, MouseButtonEventArgs e)
    {
        if (_busy || _duration <= TimeSpan.Zero) return;
        if (_playing) SetPlaying(false);
        var x = e.GetPosition(Track).X;
        _drag = ReferenceEquals(e.OriginalSource, HandleL) ? DragMode.Start
              : ReferenceEquals(e.OriginalSource, HandleR) ? DragMode.End
              : DragMode.Seek;
        Track.CaptureMouse();
        ApplyDrag(x);
        e.Handled = true;
    }

    private void OnTrackMove(object sender, MouseEventArgs e)
    {
        if (_drag != DragMode.None) ApplyDrag(e.GetPosition(Track).X);
    }

    private void OnTrackUp(object sender, MouseButtonEventArgs e)
    {
        _drag = DragMode.None;
        Track.ReleaseMouseCapture();
    }

    private void ApplyDrag(double x)
    {
        var t = TimeAt(x);
        switch (_drag)
        {
            case DragMode.Start:
                _start = TimeSpan.FromTicks(Math.Clamp(t.Ticks, 0, Math.Max(0, (_end - MinKeep).Ticks)));
                Seek(_start);   // show the first kept frame while dragging
                break;
            case DragMode.End:
                _end = TimeSpan.FromTicks(Math.Clamp(t.Ticks, Math.Min(_duration.Ticks, (_start + MinKeep).Ticks), _duration.Ticks));
                Seek(_end);     // and the last one
                break;
            case DragMode.Seek:
                Seek(t);
                break;
        }
        LayoutTrack();
        UpdateRange();
    }

    // ===== Finishing =====

    private void OnCopy(object sender, RoutedEventArgs e) => Finish(copy: true);
    private void OnSave(object sender, RoutedEventArgs e) => Finish(copy: false);

    // ===== GIF panel =====

    private bool _gifReady;   // ignore Checked events while the panel is being filled in

    private void OnGif(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_playing) SetPlaying(false);
        _gifReady = false;
        int q = Math.Clamp(_settings.GifQuality, 0, GifExport.QualitySides.Length - 1);
        (q == 0 ? GifQ0 : q == 1 ? GifQ1 : GifQ2).IsChecked = true;
        (_settings.GifFps >= 24 ? GifF24 : GifF12).IsChecked = true;
        _gifReady = true;
        UpdateGifSize();
        // Right edge over the button's right edge, so the panel grows toward the timeline.
        GifPopup.HorizontalOffset = GifBtn.ActualWidth - 256;
        GifPopup.IsOpen = true;
    }

    private void OnGifOption(object sender, RoutedEventArgs e)
    {
        if (!_gifReady) return;
        _settings.GifQuality = GifQ0.IsChecked == true ? 0 : GifQ1.IsChecked == true ? 1 : 2;
        _settings.GifFps = GifF24.IsChecked == true ? 24 : 12;
        SettingsStore.Save(_settings);
        UpdateGifSize();
    }

    /// <summary>Shows the picture size the chosen quality gives for this recording.</summary>
    private void UpdateGifSize()
    {
        var (w, h) = GifExport.OutputSize(_region.Width, _region.Height, GifExport.QualitySides[Math.Clamp(_settings.GifQuality, 0, 2)]);
        GifSizeText.Text = string.Format(Strings.Trim_Gif_Size, w, h);
    }

    private void OnGifSave(object sender, RoutedEventArgs e)
    {
        GifPopup.IsOpen = false;
        Finish(copy: false, gif: true);
    }
    private void OnDiscard(object sender, RoutedEventArgs e) => Discard();

    private void OnNew(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        MenuItem Item(string header, string gesture, bool sameArea)
        {
            var mi = new MenuItem { Header = header, InputGestureText = gesture, Style = (Style)FindResource("CtxItem") };
            mi.Click += (_, _) => Retake(sameArea);
            return mi;
        }
        var menu = new ContextMenu { Style = (Style)FindResource("CtxMenu") };
        menu.Items.Add(Item(Strings.Trim_RetakeSame, "N", true));
        menu.Items.Add(Item(Strings.Trim_RetakeOther, "", false));
        menu.PlacementTarget = NewBtn;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        menu.IsOpen = true;
    }

    /// <summary>Drops this take (after a confirm) and asks for a new recording.</summary>
    private void Retake(bool sameArea)
    {
        if (_busy) return;
        if (_playing) SetPlaying(false);
        Confirm(NewBtn, alignRight: false, Strings.Trim_RetakeTitle, Strings.Trim_RetakeText, Strings.Trim_Confirm_Retake, () => DoRetake(sameArea));
    }

    private void DoRetake(bool sameArea)
    {
        Player.Close();
        TryDelete(_source);
        _done = true;
        RetakeRequested?.Invoke(sameArea);
        Close();
    }

    private async void Finish(bool copy, bool gif = false)
    {
        if (_busy) return;
        if (_playing) SetPlaying(false);

        string target;
        if (!copy && _settings.AskWhereToSave)
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = Strings.Overlay_SaveDialog_Title,
                Filter = gif ? $"{Strings.Trim_SaveDialog_Gif} (*.gif)|*.gif" : $"{Strings.Trim_SaveDialog_Video} (*.mp4)|*.mp4",
                FileName = SaveService.DefaultVideoFileName(gif ? ".gif" : ".mp4"),
                InitialDirectory = SaveService.DefaultVideoFolder(_settings),
                AddExtension = true,
                DefaultExt = gif ? ".gif" : ".mp4",
                OverwritePrompt = true
            };
            Topmost = false;
            bool? ok = dlg.ShowDialog(this);
            Topmost = true;
            if (ok != true) { Activate(); return; }
            target = dlg.FileName;
        }
        else target = Path.Combine(SaveService.DefaultVideoFolder(_settings), SaveService.DefaultVideoFileName(gif ? ".gif" : ".mp4"));

        SetBusy(true);
        Player.Close();   // release the file before it is moved or re-encoded
        try
        {
            var progress = new Progress<int>(p => BusyText.Text = string.Format(Strings.Trim_Saving, p));
            if (gif) await GifExport.SaveAsync(_source, target, _start, _end,
                GifExport.QualitySides[Math.Clamp(_settings.GifQuality, 0, 2)], _settings.GifFps >= 24 ? 24 : 12, progress);
            else await VideoExport.SaveAsync(_source, target, _start, _end, _duration, progress);
            if (copy || _settings.CopyToClipboardAlways) ClipboardService.CopyFile(target);
            TryDelete(_source);
            _done = true;
            Finished?.Invoke(target, copy);
        }
        catch (Exception ex)
        {
            Logger.Log("Save recording", ex);
            // Never lose the take: fall back to the whole, uncut video.
            try
            {
                if (gif) target = Path.ChangeExtension(target, ".mp4");
                File.Copy(_source, target, overwrite: true);
                TryDelete(_source);
                _done = true;
                Finished?.Invoke(target, false);
            }
            catch (Exception ex2)
            {
                Logger.Log($"Save recording fallback (video kept at {_source})", ex2);
                _done = true;
                Failed?.Invoke(ex2);
            }
        }
        Close();
    }

    private void Discard()
    {
        if (_busy) return;
        if (_playing) SetPlaying(false);
        Confirm(DiscardBtn, alignRight: true, Strings.Trim_DiscardTitle, Strings.Trim_DiscardText, Strings.Trim_Confirm_Delete, DoDiscard);
    }

    private void DoDiscard()
    {
        Player.Close();
        TryDelete(_source);
        _done = true;
        Discarded?.Invoke();
        Close();
    }

    // ===== Confirm panel (our own, instead of the system message box) =====

    private Action? _onConfirm;

    /// <summary>Asks "are you sure?" in a small panel above <paramref name="anchor"/>.</summary>
    private void Confirm(FrameworkElement anchor, bool alignRight, string title, string text, string ok, Action onYes)
    {
        GifPopup.IsOpen = false;
        _onConfirm = onYes;
        ConfirmTitle.Text = title;
        ConfirmText.Text = text;
        ConfirmOkText.Text = ok;
        ConfirmPopup.PlacementTarget = anchor;
        // 260 wide plus a 10 px margin each side (room for the shadow).
        ConfirmPopup.HorizontalOffset = alignRight ? anchor.ActualWidth - 270 : -10;
        ConfirmPopup.IsOpen = true;
    }

    private void OnConfirmOk(object sender, RoutedEventArgs e)
    {
        var action = _onConfirm;
        _onConfirm = null;
        ConfirmPopup.IsOpen = false;
        action?.Invoke();
    }

    private void OnConfirmCancel(object sender, RoutedEventArgs e)
    {
        _onConfirm = null;
        ConfirmPopup.IsOpen = false;
    }

    protected override void OnClosed(EventArgs e)
    {
        _tick.Stop();
        Player.Close();
        base.OnClosed(e);
        if (_done) return;

        // Closed some other way (Alt+F4, shutdown): keep the whole recording.
        _done = true;
        try
        {
            var target = Path.Combine(SaveService.DefaultVideoFolder(_settings), SaveService.DefaultVideoFileName());
            File.Copy(_source, target, overwrite: true);
            TryDelete(_source);
            Finished?.Invoke(target, false);
        }
        catch (Exception ex)
        {
            Logger.Log($"Keep recording on close (video kept at {_source})", ex);
            Failed?.Invoke(ex);
        }
    }

    private void SetBusy(bool on)
    {
        _busy = on;
        CopyBtn.IsEnabled = SaveBtn.IsEnabled = GifBtn.IsEnabled = DiscardBtn.IsEnabled = PlayBtn.IsEnabled = NewBtn.IsEnabled = !on;
        BusyText.Text = string.Format(Strings.Trim_Saving, 0);
        BusyText.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        InfoChip.Visibility = on ? Visibility.Collapsed : Visibility.Visible;   // the progress takes its place
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception ex) { Logger.Log("Delete temp recording", ex); }
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        if (ConfirmPopup.IsOpen)
        {
            // Enter confirms, Esc backs out; other keys do nothing while the question is up.
            if (e.Key == Key.Enter) OnConfirmOk(this, e);
            else if (e.Key == Key.Escape) OnConfirmCancel(this, e);
            e.Handled = true;
            return;
        }
        if (GifPopup.IsOpen)
        {
            // Keys belong to the GIF panel while it is open: Esc closes it, Enter saves.
            if (e.Key == Key.Escape) { GifPopup.IsOpen = false; e.Handled = true; }
            else if (e.Key == Key.Enter) { OnGifSave(this, e); e.Handled = true; }
            if (e.Handled) return;
        }
        if (e.Key == Key.Space) { TogglePlay(); e.Handled = true; }
        else if (e.Key == Key.Enter) { Finish(copy: true); e.Handled = true; }
        else if (ctrl && e.Key == Key.S) { Finish(copy: false); e.Handled = true; }
        else if (ctrl && e.Key == Key.G) { OnGif(this, e); e.Handled = true; }
        else if (e.Key == Key.Escape) { Discard(); e.Handled = true; }
        else if (e.Key == Key.N && Keyboard.Modifiers == ModifierKeys.None) { Retake(sameArea: true); e.Handled = true; }
    }
}
