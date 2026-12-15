using System;
using System.Windows;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;
using Drawing = System.Drawing;

namespace iPrtSc.Recording;

/// <summary>
/// Dashed outline around the region being recorded. Click-through, excluded from capture,
/// and drawn entirely outside the region, so it is never part of the video.
/// </summary>
public partial class RecordingFrame : Window
{
    private const int MarginPx = 4;
    private readonly Drawing.Rectangle _region;

    public RecordingFrame(Drawing.Rectangle region)
    {
        InitializeComponent();
        _region = region;
        Loaded += (_, _) => Place();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        RecordingWindows.MakeOverlay(this, clickThrough: true);
        Place();
    }

    private void Place()
    {
        // Physical pixels throughout; the stroke is kept 2 px wide on any scaling.
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST,
            _region.Left - MarginPx, _region.Top - MarginPx,
            _region.Width + 2 * MarginPx, _region.Height + 2 * MarginPx,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        Edge.StrokeThickness = 2 / scale;
    }
}

/// <summary>Window plumbing shared by the recording overlays.</summary>
internal static class RecordingWindows
{
    /// <summary>
    /// Keeps the window out of screen captures (so it never lands in the video), out of
    /// Alt+Tab and from stealing focus; optionally lets clicks pass straight through it.
    /// </summary>
    /// <returns>Whether the window is kept out of captures.</returns>
    public static bool MakeOverlay(Window w, bool clickThrough)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        long ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        ex |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
        if (clickThrough) ex |= NativeMethods.WS_EX_TRANSPARENT;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(ex));
        if (NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE)) return true;
        int err = Marshal.GetLastWin32Error();
        Logger.Log($"SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE) failed for {w.GetType().Name} " +
                   $"(error {err}, layered={(ex & NativeMethods.WS_EX_LAYERED) != 0}); kept clear of the recorded area instead.");
        return false;
    }
}
