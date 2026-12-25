using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Media = System.Windows.Media;
using Screen = System.Windows.Forms.Screen;

namespace WorkStation;

internal static class Native
{
    private const uint ModNoRepeat = 0x4000;
    private const int ExStyle = -20, Layered = 0x80000, Transparent = 0x20,
        NoActivate = 0x08000000, ToolWindow = 0x80, AppWindow = 0x40000;
    private const uint KeepZAndFocus = 0x0004 | 0x0010; // SWP_NOZORDER | SWP_NOACTIVATE
    private const uint RefreshFrame = KeepZAndFocus | 0x0001 | 0x0002 | 0x0020;

    internal static bool Register(IntPtr hwnd, int id, uint modifiers, uint key) =>
        RegisterHotKey(hwnd, id, modifiers | ModNoRepeat, key);

    internal static void Unregister(IntPtr hwnd, int id) => UnregisterHotKey(hwnd, id);

    internal static IntPtr Foreground() => GetForegroundWindow();

    internal static void RecallDialog(Window owner) =>
        Restore(GetLastActivePopup(new WindowInteropHelper(owner).Handle));

    internal static void Restore(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero && IsWindowVisible(hwnd))
            SetForegroundWindow(hwnd); // Windows can decline a foreground change.
    }

    internal static void SetHudStyle(Window window, bool clickThrough)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        int style = GetWindowLongW(hwnd, ExStyle);
        if (style == 0 && Marshal.GetLastPInvokeError() != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        // The HUD stays click-through even over text. The temporary grip layer
        // only receives input on its non-transparent pixels.
        style = (style | Layered | NoActivate | ToolWindow) & ~AppWindow;
        style = clickThrough ? style | Transparent : style & ~Transparent;
        if (SetWindowLongW(hwnd, ExStyle, style) == 0 && Marshal.GetLastPInvokeError() != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (!SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, RefreshFrame))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    internal static bool ApplyAcrylic(Window window)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621) ||
            window.AllowsTransparency || SystemParameters.HighContrast)
            return false;

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || HwndSource.FromHwnd(hwnd)?.CompositionTarget is not { } target)
            return false;

        const int immersiveDarkMode = 20, systemBackdropType = 38;
        int dark = 1, transientWindow = 3;
        DwmSetWindowAttribute(hwnd, immersiveDarkMode, ref dark, sizeof(int));
        var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        if (DwmSetWindowAttribute(hwnd, systemBackdropType, ref transientWindow, sizeof(int)) < 0 ||
            DwmExtendFrameIntoClientArea(hwnd, ref margins) < 0)
            return false;

        // Leave the opaque WPF fallback intact unless both DWM calls succeeded.
        target.BackgroundColor = Media.Colors.Transparent;
        window.SetCurrentValue(Window.BackgroundProperty, Media.Brushes.Transparent);
        return true;
    }

    internal static (string Id, string Label)[] Monitors() => Screen.AllScreens.Select(screen =>
    {
        string number = screen.DeviceName.Replace(@"\\.\DISPLAY", "", StringComparison.OrdinalIgnoreCase);
        var bounds = screen.Bounds;
        string label = $"屏幕 {number} · {bounds.Width} × {bounds.Height}";
        return (screen.DeviceName, screen.Primary ? label + " · 主屏" : label);
    }).ToArray();

    private static IntPtr Monitor(string monitorId, bool atCursor)
    {
        // (0, 0) is on the primary display, also used when the saved display disappears.
        PointPx point = default;
        if (atCursor)
        {
            if (!GetCursorPos(out point)) point = default;
        }
        else if (!string.IsNullOrEmpty(monitorId) && Screen.AllScreens.FirstOrDefault(s =>
            string.Equals(s.DeviceName, monitorId, StringComparison.OrdinalIgnoreCase)) is { } screen)
        {
            point.X = screen.Bounds.Left;
            point.Y = screen.Bounds.Top;
        }
        return MonitorFromPoint(point, atCursor ? 2u : 1u); // DEFAULTTONEAREST / DEFAULTTOPRIMARY
    }

    internal static Size WorkSize(string monitorId)
    {
        var monitor = Monitor(monitorId, false);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        // The overlay may still be on another display or have no HWND yet.
        if (!GetMonitorInfoW(monitor, ref info) ||
            GetDpiForMonitor(monitor, 0, out uint x, out uint y) != 0 || x == 0 || y == 0)
            return SystemParameters.WorkArea.Size;
        var area = info.Work;
        return new Size((area.Right - area.Left) * 96d / x, (area.Bottom - area.Top) * 96d / y);
    }

    // Capture both endpoints once in device pixels. One move per frame keeps the
    // position and size in sync without four separate WPF layout changes.
    internal readonly record struct ResizePath(IntPtr Handle, Int32Rect Start, Int32Rect End)
    {
        internal bool Move(double fraction)
        {
            int Between(int a, int b) => a + (int)Math.Round((b - a) * fraction);
            // Round opposing edges, so symmetric insets stay symmetric at every DPI.
            int left = Between(Start.X, End.X), top = Between(Start.Y, End.Y);
            int right = Between(Start.X + Start.Width, End.X + End.Width);
            int bottom = Between(Start.Y + Start.Height, End.Y + End.Height);
            return SetWindowPos(Handle, IntPtr.Zero, left, top, right - left, bottom - top, KeepZAndFocus);
        }
    }

    internal static ResizePath? PlanPopup(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (!GetWindowRect(hwnd, out var r)) return null;
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        if (w <= 0 || h <= 0) return null;
        int x = (int)Math.Round(w * .03), y = (int)Math.Round(h * .03);
        return new ResizePath(hwnd, new Int32Rect(r.Left + x, r.Top + y, w - 2 * x, h - 2 * y),
            new Int32Rect(r.Left, r.Top, w, h));
    }

    internal static WorkbenchAnchor? CaptureWorkbench(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (!GetWindowRect(hwnd, out var r)) return null;
        var screen = Screen.FromHandle(hwnd);
        var work = screen.WorkingArea;
        if (work.Width <= 0 || work.Height <= 0) return null;
        return new WorkbenchAnchor(screen.DeviceName,
            Math.Clamp((double)(r.Left - work.Left) / work.Width, 0, 1),
            Math.Clamp((double)(r.Top - work.Top) / work.Height, 0, 1));
    }

    internal static ResizePath? PlanResize(Window window, double width, double height, WorkbenchAnchor? anchor)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var monitor = anchor is { } saved ? Monitor(saved.MonitorId, false) : MonitorFromWindow(hwnd, 2);
        if (!GetWindowRect(hwnd, out var r) || !GetMonitorInfoW(monitor, ref info)) return null;
        // At startup the hidden HWND may still have the primary monitor's DPI.
        if (GetDpiForMonitor(monitor, 0, out uint dpi, out _) != 0 || dpi == 0) dpi = GetDpiForWindow(hwnd);
        if (dpi == 0) return null;
        var area = info.Work;
        int w = area.Right - area.Left, h = area.Bottom - area.Top;
        if (w <= 0 || h <= 0 || r.Right <= r.Left || r.Bottom <= r.Top) return null;
        var start = new Int32Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        int cx = Math.Clamp((int)Math.Round(width * dpi / 96), 1, w);
        int cy = Math.Clamp((int)Math.Round(height * dpi / 96), 1, h);
        int x = (w - cx) / 2, y = (h - cy) / 2;
        if (anchor is { } p)
        {
            // Only constrain this frame's destination. The smaller view can return to the original point.
            x = Math.Clamp((int)Math.Round(p.X * w), 0, w - cx);
            y = Math.Clamp((int)Math.Round(p.Y * h), 0, h - cy);
        }
        var end = new Int32Rect(area.Left + x, area.Top + y, cx, cy);
        return start == end ? null : new ResizePath(hwnd, start, end);
    }

    internal static void Position(Window window, string corner, int margin, bool atCursor, string monitorId = "",
        bool avoidCaption = false, bool keepOrigin = false, HudPlacement? free = null)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        // While filtering, grow below the search field even if the mouse has moved to another monitor.
        RectPx current = default;
        keepOrigin = keepOrigin && GetWindowRect(hwnd, out current);
        var monitor = keepOrigin ? MonitorFromWindow(hwnd, 2) : Monitor(monitorId, atCursor);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(monitor, ref info)) return;

        var area = info.Work;
        int width = area.Right - area.Left, height = area.Bottom - area.Top;
        double dipWidth = double.IsFinite(window.Width) ? window.Width : window.ActualWidth;
        double dipHeight = double.IsFinite(window.Height) ? window.Height : window.ActualHeight;
        if (width <= 0 || height <= 0 || dipWidth <= 0 || dipHeight <= 0) return;

        // Moving across monitors can change the HWND's effective DPI synchronously.
        // Recompute from the original DIPs once, avoiding cumulative rounding.
        uint dpi = GetDpiForWindow(hwnd);
        for (int pass = 0; pass < 2 && dpi != 0; pass++)
        {
            int Pixels(double dip) => (int)Math.Round(dip * dpi / 96d);
            int w = Math.Clamp(Pixels(dipWidth), 1, width);
            int h = Math.Clamp(Pixels(dipHeight), 1, height);
            int dx = width - w, dy = height - h;
            int gap = Math.Max(0, Pixels(margin));
            int x = corner switch
            {
                "Center" => dx / 2,
                "TopLeft" or "BottomLeft" => Math.Min(gap, dx),
                _ => Math.Max(0, dx - gap)
            };
            int y = corner switch
            {
                "Center" => dy / 2,
                "BottomLeft" or "BottomRight" => Math.Max(0, dy - gap),
                  _ => Math.Min(avoidCaption ? Math.Max(gap, Pixels(40)) : gap, dy)
            };
            if (free is { } p)
            {
                x = (int)Math.Round(dx * p.X);
                y = (int)Math.Round(dy * p.Y);
            }
            else if (keepOrigin)
            {
                x = Math.Clamp(current.Left - area.Left, 0, dx);
                y = Math.Clamp(current.Top - area.Top, 0, dy);
            }
            if (!SetWindowPos(hwnd, IntPtr.Zero, area.Left + x, area.Top + y, w, h, KeepZAndFocus))
                return;
            uint newDpi = GetDpiForWindow(hwnd);
            if (newDpi == dpi) return;
            dpi = newDpi;
        }
    }

    internal static void AlignHandles(IntPtr hud, IntPtr handles)
    {
        if (!GetWindowRect(hud, out var r) ||
            !SetWindowPos(handles, IntPtr.Zero, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, KeepZAndFocus))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    // A non-activating window cannot rely on capturing the mouse outside its
    // bounds. Check the primary button only between a grip press and release.
    internal static bool PrimaryDown =>
        GetAsyncKeyState(System.Windows.Forms.SystemInformation.MouseButtonsSwapped ? 2 : 1) < 0;

    internal static HudPlacement? MoveHud(IntPtr hud, IntPtr handles, Size size, Point grab,
        System.Drawing.Point cursor, System.Drawing.Rectangle work)
    {
        var monitor = MonitorFromPoint(new PointPx { X = cursor.X, Y = cursor.Y }, 2);
        if (work.Width < 1 || work.Height < 1 || GetDpiForMonitor(monitor, 0, out uint dpi, out _) != 0 || dpi == 0)
            return null;
        int Pixels(double dip) => (int)Math.Round(dip * dpi / 96d);
        int w = Math.Clamp(Pixels(size.Width), 1, work.Width), h = Math.Clamp(Pixels(size.Height), 1, work.Height);
        int dx = work.Width - w, dy = work.Height - h;
        int x = Math.Clamp(cursor.X - Pixels(grab.X) - work.Left, 0, dx);
        int y = Math.Clamp(cursor.Y - Pixels(grab.Y) - work.Top, 0, dy);
        if (!SetWindowPos(hud, IntPtr.Zero, work.Left + x, work.Top + y, w, h, KeepZAndFocus) ||
            !SetWindowPos(handles, IntPtr.Zero, work.Left + x, work.Top + y, w, h, KeepZAndFocus))
            return null;
        return new HudPlacement(dx == 0 ? 0 : (double)x / dx, dy == 0 ? 0 : (double)y / dy);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointPx { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct RectPx { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Margins { public int Left, Right, Top, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public RectPx Monitor, Work; public uint Flags; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern IntPtr GetLastActivePopup(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int GetWindowLongW(IntPtr hwnd, int index);
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int SetWindowLongW(IntPtr hwnd, int index, int value);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PointPx point);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(PointPx point, uint flags);
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RectPx rect);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);
}
