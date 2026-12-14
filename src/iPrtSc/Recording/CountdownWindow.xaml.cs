using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Anim = System.Windows.Media.Animation;
using Drawing = System.Drawing;

namespace iPrtSc.Recording;

/// <summary>
/// 3-2-1 before recording: a big number over the dimmed region. Esc cancels, Space/Enter
/// starts at once. Gone before the first recorded frame, so it never shows in the video.
/// </summary>
public partial class CountdownWindow : Window
{
    private readonly Drawing.Rectangle _region, _monitor;
    private readonly TaskCompletionSource<bool> _result = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _left;

    public CountdownWindow(Drawing.Rectangle region, Drawing.Rectangle monitor, int seconds)
    {
        InitializeComponent();
        _region = region;
        _monitor = monitor;
        _left = Math.Clamp(seconds, 1, 10);
        _timer.Tick += (_, _) => Step();
        Loaded += (_, _) => { Layout(); ShowNumber(); _timer.Start(); Activate(); Focus(); };
        Closed += (_, _) => { _timer.Stop(); _result.TrySetResult(false); };
    }

    /// <summary>Shows the countdown; true when it ran out (or was skipped), false if cancelled.</summary>
    public Task<bool> RunAsync()
    {
        Show();
        return _result.Task;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST,
            _monitor.Left, _monitor.Top, _monitor.Width, _monitor.Height, NativeMethods.SWP_SHOWWINDOW);
    }

    private void Layout()
    {
        double s = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double x = (_region.Left - _monitor.Left) / s, y = (_region.Top - _monitor.Top) / s;
        double w = _region.Width / s, h = _region.Height / s;

        Place(Veil, x, y, w, h);
        double m = 3 / s;   // outline just outside the region, like the recording frame
        Place(Edge, x - m, y - m, w + 2 * m, h + 2 * m);
        Edge.StrokeThickness = 2 / s;

        // A tiny region gets a smaller number.
        Number.FontSize = Math.Clamp(Math.Min(w, h) * 0.55, 28, 140);

        HintPill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var hs = HintPill.DesiredSize;
        double hy = y + h + 12;
        if (hy + hs.Height > ActualHeight - 8) hy = y + h - hs.Height - 12;   // no room below: inside
        Canvas.SetLeft(HintPill, Math.Clamp(x + w / 2 - hs.Width / 2, 8, Math.Max(8, ActualWidth - hs.Width - 8)));
        Canvas.SetTop(HintPill, hy);
    }

    private static void Place(FrameworkElement e, double x, double y, double w, double h)
    {
        Canvas.SetLeft(e, x);
        Canvas.SetTop(e, y);
        e.Width = Math.Max(0, w);
        e.Height = Math.Max(0, h);
    }

    private void ShowNumber()
    {
        Number.Text = _left.ToString();
        Number.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double cx = Canvas.GetLeft(Veil) + Veil.Width / 2, cy = Canvas.GetTop(Veil) + Veil.Height / 2;
        Canvas.SetLeft(Number, cx - Number.DesiredSize.Width / 2);
        Canvas.SetTop(Number, cy - Number.DesiredSize.Height / 2);

        // Each digit lands with a short pop.
        var pop = new Anim.DoubleAnimation(1.25, 1, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = new Anim.CubicEase { EasingMode = Anim.EasingMode.EaseOut }
        };
        NumberScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
        NumberScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        Number.BeginAnimation(OpacityProperty, new Anim.DoubleAnimation(0.3, 1, TimeSpan.FromMilliseconds(200)));
    }

    private void Step()
    {
        _left--;
        if (_left <= 0) Finish(true);
        else ShowNumber();
    }

    private void Finish(bool go)
    {
        _timer.Stop();
        _result.TrySetResult(go);
        Close();
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Finish(false); e.Handled = true; }
        else if (e.Key is Key.Space or Key.Enter) { Finish(true); e.Handled = true; }
    }
}
