using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Anim = System.Windows.Media.Animation;
using Drawing = System.Drawing;
using Media = System.Windows.Media;

namespace iPrtSc.Recording;

/// <summary>
/// The floating timer + stop/discard panel shown while recording. It sits just under
/// the recorded region (above it, or inside it, when there is no room) and is excluded from
/// capture, so it never shows up in the video even when it overlaps the region.
/// </summary>
public partial class RecordingBar : Window
{
    private readonly Drawing.Rectangle _region;
    private readonly Drawing.Rectangle _monitor;
    private Anim.DoubleAnimation? _blink;

    public event Action? StopClicked;
    public event Action? DiscardClicked;
    public event Action<bool>? SystemAudioToggled;
    public event Action<bool>? MicToggled;

    // Lucide volume-2 / volume-x and mic / mic-off.
    private const string SpeakerOn = "M11 5 6 9H2v6h4l5 4V5z M15.5 8.5a5 5 0 0 1 0 7 M19 5a10 10 0 0 1 0 14";
    private const string SpeakerOff = "M11 5 6 9H2v6h4l5 4V5z M22 9l-6 6 M16 9l6 6";
    private const string MicOnIcon = "M12 2a3 3 0 0 0-3 3v7a3 3 0 0 0 6 0V5a3 3 0 0 0-3-3z M19 10v2a7 7 0 0 1-14 0v-2 M12 19v3";
    private const string MicOffIcon = "M12 2a3 3 0 0 0-3 3v7a3 3 0 0 0 6 0V5a3 3 0 0 0-3-3z M19 10v2a7 7 0 0 1-14 0v-2 M12 19v3 M3 3l18 18";
    private static readonly Media.Brush OnBrush = new Media.SolidColorBrush(Media.Color.FromRgb(0xF1, 0xF1, 0xF1));
    private static readonly Media.Brush OffBrush = new Media.SolidColorBrush(Media.Color.FromRgb(0x7A, 0x7F, 0x86));
    private bool _system, _mic;

    public RecordingBar(Drawing.Rectangle region, Drawing.Rectangle monitor)
    {
        InitializeComponent();
        _region = region;
        _monitor = monitor;
        if (UseOpaqueWindow) MakeOpaque();
        Loaded += (_, _) => { Place(); StartBlink(); };
    }

    // ---- Opaque window (Windows 10) ----

    /// <summary>
    /// Windows 10 can't keep a see-through (layered) window out of screen captures
    /// (SetWindowDisplayAffinity fails with error 8), so the panel would be in the video.
    /// There it is a plain window cut to the panel's rounded shape instead: no drop shadow,
    /// but hidden from the recording. IPRTSC_OPAQUE_PANEL=1 forces this (for testing).
    /// </summary>
    private static bool UseOpaqueWindow =>
        Environment.OSVersion.Version.Build < 22000 ||
        Environment.GetEnvironmentVariable("IPRTSC_OPAQUE_PANEL") == "1";

    private const double PanelRadius = 10;

    private void MakeOpaque()
    {
        AllowsTransparency = false;
        var panelColor = Media.Color.FromRgb(0x20, 0x21, 0x24);
        Background = new Media.SolidColorBrush(panelColor);
        Root.Margin = new Thickness(0);
        Panel.Effect = null;
        Panel.Background = new Media.SolidColorBrush(panelColor);
        // Re-cut the window whenever its size changes (the delete question is wider).
        // SizeChanged comes before WPF resizes the HWND, so the new size is taken from the
        // event, not from GetWindowRect (which still has the old, narrower one).
        SizeChanged += (_, e) => { ApplyRoundedRegion(e.NewSize); KeepOnMonitor(); };
    }

    /// <summary>Clips the window to the panel's rounded rectangle, in physical pixels.</summary>
    private void ApplyRoundedRegion(Size? newSize = null)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var dpi = Media.VisualTreeHelper.GetDpi(this);
        NativeMethods.GetWindowRect(hwnd, out var wr);
        int w = wr.Right - wr.Left, h = wr.Bottom - wr.Top;
        if (newSize is Size s)
        {
            w = (int)Math.Ceiling(s.Width * dpi.DpiScaleX);
            h = (int)Math.Ceiling(s.Height * dpi.DpiScaleY);
        }
        int d = (int)Math.Round(2 * PanelRadius * dpi.DpiScaleX);
        IntPtr rgn = NativeMethods.CreateRoundRectRgn(0, 0, w + 1, h + 1, d, d);
        // On success the window owns the region; otherwise it is ours to free.
        if (NativeMethods.SetWindowRgn(hwnd, rgn, true) == 0) NativeMethods.DeleteObject(rgn);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hiddenFromCapture = RecordingWindows.MakeOverlay(this, clickThrough: false);
    }

    /// <summary>
    /// False where Windows won't keep the panel out of the video (seen on Windows 10 with
    /// see-through windows): then it is kept clear of the region, shadow included.
    /// </summary>
    private bool _hiddenFromCapture = true;

    public void SetElapsed(TimeSpan t) =>
        TimeText.Text = t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");

    private void StartBlink()
    {
        _blink ??= new Anim.DoubleAnimation(1, 0.25, TimeSpan.FromMilliseconds(700))
        {
            AutoReverse = true,
            RepeatBehavior = Anim.RepeatBehavior.Forever
        };
        RecDot.BeginAnimation(OpacityProperty, _blink);
    }

    /// <summary>Centers the panel under the region, in physical pixels.</summary>
    private void Place()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.GetWindowRect(hwnd, out var wr);
        int w = wr.Right - wr.Left, h = wr.Bottom - wr.Top;
        // The see-through window carries a shadow margin; let it hang over the region edge.
        int inset = AllowsTransparency
            ? (int)Math.Round(12 * System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleY)
            : 0;
        if (!AllowsTransparency) ApplyRoundedRegion();

        int x, y;
        if (_hiddenFromCapture || !TryPlaceOutside(w, h, out x, out y))
        {
            if (!_hiddenFromCapture)
                Logger.Log("Recording panel: no room outside the region; it will show in the video.");
            x = _region.Left + _region.Width / 2 - w / 2;
            y = _region.Bottom + 6 - inset;                       // below
            if (y + h > _monitor.Bottom) y = _region.Top - h - 6 + inset;   // above
            if (y < _monitor.Top) y = _region.Bottom - h - 8;          // inside, bottom edge
            x = Math.Clamp(x, _monitor.Left, Math.Max(_monitor.Left, _monitor.Right - w));
            y = Math.Clamp(y, _monitor.Top, Math.Max(_monitor.Top, _monitor.Bottom - h));
        }

        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, x, y, 0, 0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    /// <summary>
    /// After the panel grows (the delete question), shifts it back so it stays on its monitor.
    /// Runs once the HWND has its new size.
    /// </summary>
    private void KeepOnMonitor() => Dispatcher.BeginInvoke(() =>
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        NativeMethods.GetWindowRect(hwnd, out var wr);
        int w = wr.Right - wr.Left, h = wr.Bottom - wr.Top;
        int x = Math.Clamp(wr.Left, _monitor.Left, Math.Max(_monitor.Left, _monitor.Right - w));
        int y = Math.Clamp(wr.Top, _monitor.Top, Math.Max(_monitor.Top, _monitor.Bottom - h));
        if (x != wr.Left || y != wr.Top)
            NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, x, y, 0, 0,
                NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }, System.Windows.Threading.DispatcherPriority.Loaded);

    /// <summary>
    /// A spot on the monitor where the whole window (shadow margin too) stays clear of the
    /// region: below, above, right or left of it, in that order.
    /// </summary>
    private bool TryPlaceOutside(int w, int h, out int x, out int y)
    {
        const int gap = 2;
        int cx = Math.Clamp(_region.Left + _region.Width / 2 - w / 2,
                            _monitor.Left, Math.Max(_monitor.Left, _monitor.Right - w));
        int cy = Math.Clamp(_region.Bottom - h,
                            _monitor.Top, Math.Max(_monitor.Top, _monitor.Bottom - h));
        var spots = new (int x, int y)[]
        {
            (cx, _region.Bottom + gap),          // below
            (cx, _region.Top - h - gap),         // above
            (_region.Right + gap, cy),           // right
            (_region.Left - w - gap, cy)         // left
        };
        foreach (var (sx, sy) in spots)
        {
            var r = new Drawing.Rectangle(sx, sy, w, h);
            if (_monitor.Contains(r) && !r.IntersectsWith(_region)) { x = sx; y = sy; return true; }
        }
        x = y = 0;
        return false;
    }

    private void OnDragPanel(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) DragMove();
    }

    /// <summary>Shows which sound sources are recorded; hides the microphone when there is none.</summary>
    public void SetAudio(bool system, bool mic, bool hasMic)
    {
        _system = system;
        _mic = mic;
        MicBtn.Visibility = hasMic ? Visibility.Visible : Visibility.Collapsed;
        Refresh();
    }

    private void Refresh()
    {
        SystemIcon.Data = Media.Geometry.Parse(_system ? SpeakerOn : SpeakerOff);
        SystemBtn.Foreground = _system ? OnBrush : OffBrush;
        MicIcon.Data = Media.Geometry.Parse(_mic ? MicOnIcon : MicOffIcon);
        MicBtn.Foreground = _mic ? OnBrush : OffBrush;
    }

    private void OnToggleSystem(object sender, RoutedEventArgs e)
    {
        _system = !_system;
        Refresh();
        SystemAudioToggled?.Invoke(_system);
    }

    private void OnToggleMic(object sender, RoutedEventArgs e)
    {
        _mic = !_mic;
        Refresh();
        MicToggled?.Invoke(_mic);
    }

    private void OnStop(object sender, RoutedEventArgs e) => StopClicked?.Invoke();
    /// <summary>'Delete' asks first, right on the bar; recording goes on meanwhile.</summary>
    private void OnDiscard(object sender, RoutedEventArgs e) => SetAsking(true);
    private void OnAskCancel(object sender, RoutedEventArgs e) => SetAsking(false);
    private void OnAskDiscard(object sender, RoutedEventArgs e) => DiscardClicked?.Invoke();

    private void SetAsking(bool on)
    {
        AskPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        Controls.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
    }
}
