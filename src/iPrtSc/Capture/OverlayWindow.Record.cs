using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Drawing = System.Drawing;

namespace iPrtSc;

/// <summary>
/// Record mode (Record hotkey / tray): after the frame is drawn it stays editable, with a small
/// bar of aspect presets, "whole screen" and Record, instead of starting at once.
/// </summary>
public partial class OverlayWindow
{
    /// <summary>The monitor under the selection's centre, in overlay coordinates (DIPs).</summary>
    private Rect SelectionMonitor()
    {
        var px = SelectionRectPx();
        var region = new Drawing.Rectangle(_bounds.Left + px.X, _bounds.Top + px.Y, Math.Max(1, px.Width), Math.Max(1, px.Height));
        var (_, mon, _) = Recording.ScreenRecorder.ResolveRegion(region);
        return new Rect((mon.Left - _bounds.Left) / _scale, (mon.Top - _bounds.Top) / _scale,
                        mon.Width / _scale, mon.Height / _scale);
    }

    /// <summary>16:9 or 1:1: keeps the width and centre where it can, and stays on the monitor.</summary>
    private void OnRecPreset(object sender, RoutedEventArgs e)
    {
        if (_sel.IsEmpty || sender is not FrameworkElement { Tag: string tag }) return;
        double ratio = double.Parse(tag, CultureInfo.InvariantCulture);
        var mon = SelectionMonitor();

        double w = Math.Min(_sel.Width, mon.Width), h = w / ratio;
        if (h > mon.Height) { h = mon.Height; w = h * ratio; }
        var c = new Point(_sel.X + _sel.Width / 2, _sel.Y + _sel.Height / 2);
        double x = Math.Clamp(c.X - w / 2, mon.Left, mon.Right - w);
        double y = Math.Clamp(c.Y - h / 2, mon.Top, mon.Bottom - h);
        SetRecSelection(new Rect(x, y, w, h));
    }

    private void OnRecScreen(object sender, RoutedEventArgs e)
    {
        if (_sel.IsEmpty) return;
        SetRecSelection(SelectionMonitor());
    }

    private void OnRecCancel(object sender, RoutedEventArgs e) => Close();

    /// <summary>Opens the frame-rate list over the chip; the pick is kept for later recordings.</summary>
    private void OnRecFps(object sender, RoutedEventArgs e)
    {
        int current = Recording.ScreenRecorder.NormalizeFps(_settings.RecordFps);
        var menu = new ContextMenu { Style = (Style)FindResource("CtxMenu"), MinWidth = 96 };
        // Highest first, so the list reads down from the most fluid.
        for (int i = Recording.ScreenRecorder.FpsChoices.Length - 1; i >= 0; i--)
        {
            int fps = Recording.ScreenRecorder.FpsChoices[i];
            var mi = new MenuItem
            {
                Header = FpsLabel(fps),
                InputGestureText = fps == current ? "✓" : "",
                Style = (Style)FindResource("CtxItem")
            };
            mi.Click += (_, _) =>
            {
                _settings.RecordFps = fps;
                SettingsStore.Save(_settings);
                UpdateFpsChip();
                PositionPanels();   // the chip's width may change
            };
            menu.Items.Add(mi);
        }
        menu.PlacementTarget = RecFps;
        menu.Placement = _toolsAbove ? PlacementMode.Bottom : PlacementMode.Top;
        menu.IsOpen = true;
    }

    private static string FpsLabel(int fps) => string.Format(Strings.Overlay_Rec_Fps, fps);

    private void UpdateFpsChip() =>
        RecFpsText.Text = FpsLabel(Recording.ScreenRecorder.NormalizeFps(_settings.RecordFps));

    private void SetRecSelection(Rect r)
    {
        _sel = r;
        UpdateSelection();
        ShowHandles();
        PositionPanels();
    }

    /// <summary>Lights the preset that matches the current frame.</summary>
    private void UpdateRecPresets()
    {
        if (!_recordOnly || _sel.Width < 1 || _sel.Height < 1) return;
        var active = (Brush)FindResource("Accent");
        bool Near(double a, double b) => Math.Abs(a - b) / b < 0.01;
        double ratio = _sel.Width / _sel.Height;
        var mon = SelectionMonitor();
        bool screen = Near(_sel.Width, mon.Width) && Near(_sel.Height, mon.Height);
        Rec169.Background = !screen && Near(ratio, 16.0 / 9) ? active : Brushes.Transparent;
        Rec11.Background = !screen && Near(ratio, 1) ? active : Brushes.Transparent;
        RecScreen.Background = screen ? active : Brushes.Transparent;
    }
}
