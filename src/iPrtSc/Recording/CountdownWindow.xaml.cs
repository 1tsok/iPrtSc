using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Anim = System.Windows.Media.Animation;
using Drawing = System.Drawing;

namespace iPrtSc.Recording;

/// <summary>
/// 3-2-1 before recording: a ring dial in the middle of the region, on a small dimmed square. Esc cancels, Space/Enter
/// starts at once. Gone before the first recorded frame, so it never shows in the video.
/// </summary>
public partial class CountdownWindow : Window
{
    private readonly Drawing.Rectangle _region, _monitor;
    private readonly TaskCompletionSource<bool> _result = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _left;

    /// <param name="ready">
    /// Finishes when recording can start. "3" appears only after it (and after this window's first
    /// frame): the one-off set-up work then never stutters the digits, and "0" is the real start.
    /// </param>
    public CountdownWindow(Drawing.Rectangle region, Drawing.Rectangle monitor, int seconds, Task? ready = null)
    {
        InitializeComponent();
        _region = region;
        _monitor = monitor;
        _left = Math.Clamp(seconds, 1, 10);
        _timer.Tick += (_, _) => Step();
        Loaded += (_, _) => { Layout(); Activate(); Focus(); };
        ContentRendered += async (_, _) =>
        {
            // Still setting up: spin the ring on the plate meanwhile, so the wait reads as "loading".
            bool spun = ready is { IsCompleted: false };
            if (spun) StartSpinner();
            try { if (ready != null) await ready; } catch { /* the session reports it */ }
            if (spun) StopSpinner();
            await Task.Delay(30);   // let the first frame reach the screen
            if (_result.Task.IsCompleted) return;   // cancelled or skipped meanwhile
            ShowNumber();
            _timer.Start();
        };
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

        // The dial scales with the region, within limits, and sits in its middle.
        double d = Math.Clamp(Math.Min(w, h) * 0.28, 52, 104);
        double t = Math.Max(3, d / 22);
        double pad = Math.Round(d * 0.2);
        Dial.Width = Dial.Height = d + 2 * pad;
        DialPlate.CornerRadius = new CornerRadius(pad * 0.9);
        DialBack.Margin = DialArc.Margin = new Thickness(pad);
        DialBack.StrokeThickness = DialArc.StrokeThickness = t;
        Number.FontSize = d * 0.42;
        Canvas.SetLeft(Dial, x + w / 2 - Dial.Width / 2);
        Canvas.SetTop(Dial, y + h / 2 - Dial.Height / 2);
        // Dash lengths count in stroke thicknesses: one dash the length of the whole ring.
        _ringLength = Math.PI * (d - t) / t;
        DialArc.StrokeDashArray = new DoubleCollection { _ringLength, _ringLength + 10 };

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

    private double _ringLength;

    /// <summary>A quarter of the ring turning round, with no digit, while recording gets ready.</summary>
    private void StartSpinner()
    {
        Number.Text = "";
        DialArc.StrokeDashArray = new DoubleCollection { _ringLength * 0.25, _ringLength };
        Dial.BeginAnimation(OpacityProperty, new Anim.DoubleAnimation(1, TimeSpan.FromMilliseconds(150)));
        ArcTurn.BeginAnimation(RotateTransform.AngleProperty,
            new Anim.DoubleAnimation(-90, 270, TimeSpan.FromSeconds(0.9)) { RepeatBehavior = Anim.RepeatBehavior.Forever });
    }

    private void StopSpinner()
    {
        ArcTurn.BeginAnimation(RotateTransform.AngleProperty, null);
        ArcTurn.Angle = -90;
        DialArc.StrokeDashArray = new DoubleCollection { _ringLength, _ringLength + 10 };
    }

    private void ShowNumber()
    {
        Number.Text = _left.ToString();
        if (Dial.Opacity < 1)
            Dial.BeginAnimation(OpacityProperty, new Anim.DoubleAnimation(1, TimeSpan.FromMilliseconds(150)));

        // The ring runs out over the second; the digit lands with a small pop.
        DialArc.BeginAnimation(Shape.StrokeDashOffsetProperty,
            new Anim.DoubleAnimation(0, _ringLength, TimeSpan.FromSeconds(1)));
        var pop = new Anim.DoubleAnimation(1.18, 1, TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = new Anim.CubicEase { EasingMode = Anim.EasingMode.EaseOut }
        };
        NumberScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
        NumberScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        Number.BeginAnimation(OpacityProperty, new Anim.DoubleAnimation(0.3, 1, TimeSpan.FromMilliseconds(180)));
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
