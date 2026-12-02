using System.Runtime.InteropServices;
using Rarity.Core.Desktop;

namespace Rarity.Desktop.Services;

internal static class DesktopScreens
{
    private const uint MonitorDefaultToNearest = 2;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc callback, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);

    public static IReadOnlyList<DisplayWorkArea> GetWorkAreas()
    {
        var displays = new List<DisplayWorkArea>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>(), Device = string.Empty };
            if (GetMonitorInfo(monitor, ref info))
                displays.Add(new(info.Device, (info.Flags & 1) != 0, ToScreenRect(info.Work)));
            return true;
        }, IntPtr.Zero);
        return displays;
    }

    public static IReadOnlyList<DisplayWorkArea> GetMonitorAreas()
    {
        var displays = new List<DisplayWorkArea>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>(), Device = string.Empty };
            if (GetMonitorInfo(monitor, ref info))
                displays.Add(new(info.Device, (info.Flags & 1) != 0, ToScreenRect(info.Monitor)));
            return true;
        }, IntPtr.Zero);
        return displays;
    }

    public static ScreenRect GetWindowBounds(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var rect)) throw new InvalidOperationException("Unable to read the character window bounds.");
        return ToScreenRect(rect);
    }

    public static string GetWindowMonitorName(IntPtr hwnd)
    {
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>(), Device = string.Empty };
        return monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info) ? info.Device : string.Empty;
    }

    public static void MoveTo(IntPtr hwnd, int left, int top)
    {
        if (!SetWindowPos(hwnd, IntPtr.Zero, left, top, 0, 0,
                SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder))
            throw new InvalidOperationException("Unable to position the character window.");
    }

    public static ScreenRect GetCurrentWorkArea(IntPtr hwnd)
    {
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>(), Device = string.Empty };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
            throw new InvalidOperationException("Unable to find the display containing the character.");
        return ToScreenRect(info.Work);
    }

    public static ScreenRect GetCurrentMonitorBounds(IntPtr hwnd)
    {
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>(), Device = string.Empty };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
            throw new InvalidOperationException("Unable to find the display containing the character.");
        return ToScreenRect(info.Monitor);
    }

    public static double GetDpiScale(IntPtr hwnd) => Math.Max(96, GetDpiForWindow(hwnd)) / 96d;

    private static ScreenRect ToScreenRect(NativeRect rect) => new(rect.Left, rect.Top, rect.Right, rect.Bottom);
}
