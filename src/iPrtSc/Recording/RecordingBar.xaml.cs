using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Anim = System.Windows.Media.Animation;
using Drawing = System.Drawing;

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

    public RecordingBar(Drawing.Rectangle region, Drawing.Rectangle monitor)
    {
        InitializeComponent();
        _region = region;
        _monitor = monitor;
        Loaded += (_, _) => { Place(); StartBlink(); };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        RecordingWindows.MakeOverlay(this, clickThrough: false);
    }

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
        // The window carries a transparent shadow margin; let it hang over the region edge.
        int inset = (int)Math.Round(12 * System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleY);

        int x = _region.Left + _region.Width / 2 - w / 2;
        int y = _region.Bottom + 6 - inset;                       // below
        if (y + h > _monitor.Bottom) y = _region.Top - h - 6 + inset;   // above
        if (y < _monitor.Top) y = _region.Bottom - h - 8;          // inside, bottom edge
        x = Math.Clamp(x, _monitor.Left, Math.Max(_monitor.Left, _monitor.Right - w));
        y = Math.Clamp(y, _monitor.Top, Math.Max(_monitor.Top, _monitor.Bottom - h));

        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, x, y, 0, 0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    private void OnDragPanel(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) DragMove();
    }

    private void OnStop(object sender, RoutedEventArgs e) => StopClicked?.Invoke();
    private void OnDiscard(object sender, RoutedEventArgs e) => DiscardClicked?.Invoke();
}
