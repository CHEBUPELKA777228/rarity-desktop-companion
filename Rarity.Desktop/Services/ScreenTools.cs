using Rarity.Core.Desktop;
using System.Windows.Media;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace Rarity.Desktop.Services;

internal static class ScreenTools
{
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, uint op);

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativePoint { public int X, Y; }

    internal static bool TryMoveTarget(string arguments, out NativePoint target)
    {
        target = default;
        return AiToolRegistry.TryReadArgs(arguments, out var args) && TryPointerPoint(args, out target);
    }

    internal static bool TryPointerPoint(JsonElement args, out NativePoint target)
    {
        target = default;
        if (args.TryGetProperty("pixel_x", out _) || args.TryGetProperty("pixel_y", out _))
        {
            if (!ReadInt(args, "pixel_x", out var px) || !ReadInt(args, "pixel_y", out var py) ||
                !DesktopScreens.GetMonitorAreas().Any(d => DesktopGrounding.Contains(d.Bounds, px, py))) return false;
            target = new NativePoint { X = px, Y = py };
            if (args.TryGetProperty("expected_window", out var handle) &&
                (!handle.TryGetInt64(out var hwnd) || hwnd == 0 || DesktopGrounding.RootAt(px, py).ToInt64() != hwnd)) return false;
            return true;
        }
        var monitor = 1;
        if (args.TryGetProperty("screen", out _) &&
            (!ReadInt(args, "screen", out monitor) || monitor is < 1 or > 16)) return false;
        if (GetMonitor(monitor) is not { } bounds) return false;
        var x = 500;
        var y = 500;
        if ((!args.TryGetProperty("screen", out _) || args.TryGetProperty("x", out _) || args.TryGetProperty("y", out _)) &&
            (!Coordinate(args, "x", out x) || !Coordinate(args, "y", out y))) return false;
        target = new NativePoint { X = bounds.Left + (int)Math.Round((bounds.Width - 1) * x / 1000d),
            Y = bounds.Top + (int)Math.Round((bounds.Height - 1) * y / 1000d) };
        return true;
    }

    internal static bool TryGetPosition(out NativePoint point) => GetCursorPos(out point);
    internal static bool SetPosition(NativePoint point) => SetCursorPos(point.X, point.Y);
    internal static bool MouseButtonHeld => GetAsyncKeyState(1) < 0 || GetAsyncKeyState(2) < 0 ||
        GetAsyncKeyState(4) < 0 || GetAsyncKeyState(5) < 0 || GetAsyncKeyState(6) < 0;

    private static bool Coordinate(JsonElement args, string name, out int value) =>
        ReadInt(args, name, out value) && value is >= 0 and <= 1000;

    private static bool ReadInt(JsonElement args, string name, out int value)
    {
        value = 0;
        return args.TryGetProperty(name, out var raw) && raw.ValueKind == JsonValueKind.Number &&
            raw.TryGetInt32(out value);
    }

    internal static ScreenRect? GetMonitor(int index)
    {
        if (index is < 1 or > 16) return null;
        var display = OrderedMonitors().Skip(index - 1).FirstOrDefault();
        return display is null || display.Bounds.IsEmpty ? null : display.Bounds;
    }

    private static IOrderedEnumerable<DisplayWorkArea> OrderedMonitors() =>
        DesktopScreens.GetMonitorAreas().OrderByDescending(d => d.IsPrimary)
            .ThenBy(d => d.Bounds.Left).ThenBy(d => d.Bounds.Top);

    internal static int GetPointerMonitor()
    {
        if (!TryGetPosition(out var pointer)) return 1;
        var index = 1;
        foreach (var display in OrderedMonitors())
        {
            if (DesktopGrounding.Contains(display.Bounds, pointer.X, pointer.Y)) return index;
            index++;
        }
        return 1;
    }

    internal static bool IsSameTarget(string original, int monitor, int x, int y, CancellationToken token)
    {
        var fresh = Capture(token, monitor);
        if (!fresh.StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal)) return false;
        static BitmapSource Decode(string image)
        {
            using var stream = new MemoryStream(Convert.FromBase64String(image[(image.IndexOf(',') + 1)..]));
            var frame = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            return new FormatConvertedBitmap(frame, PixelFormats.Gray8, null, 0);
        }

        var before = Decode(original);
        var after = Decode(fresh);
        if (before.PixelWidth != after.PixelWidth || before.PixelHeight != after.PixelHeight) return false;
        var px = (int)Math.Round((before.PixelWidth - 1) * x / 1000d);
        var py = (int)Math.Round((before.PixelHeight - 1) * y / 1000d);
        var left = Math.Max(0, px - 14);
        var top = Math.Max(0, py - 14);
        var rect = new Int32Rect(left, top, Math.Min(before.PixelWidth, px + 15) - left,
            Math.Min(before.PixelHeight, py + 15) - top);
        var a = new byte[rect.Width * rect.Height];
        var b = new byte[a.Length];
        before.CopyPixels(rect, a, rect.Width, 0);
        after.CopyPixels(rect, b, rect.Width, 0);
        var difference = 0;
        for (var i = 0; i < a.Length; i++) difference += Math.Abs(a[i] - b[i]);
        return difference <= a.Length * 12;
    }

    [DllImport("user32.dll")] private static extern bool PrintWindow(nint hwnd, nint dc, uint flags);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out System.Drawing.Rectangle bounds);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(nint hwnd);
    private static readonly SemaphoreSlim WindowCaptureGate = new(1, 1);

    internal static string CaptureClient(nint hwnd, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!WindowCaptureGate.Wait(0, token)) return UiText.L("Denied: Another capture is still in progress.", "Denied: предыдущий снимок ещё не завершён.");
        try
        {
            if (hwnd == 0 || IsIconic(hwnd) || IsHungAppWindow(hwnd) || !GetClientRect(hwnd, out var rect) ||
                rect.Width < 1 || rect.Height < 1 || (long)rect.Width * rect.Height > 16_000_000)
                return UiText.L("Denied: Cannot capture that window.", "Denied: окно недоступно для снимка.");
            using var bitmap = new System.Drawing.Bitmap(rect.Width, rect.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
            {
                var dc = graphics.GetHdc();
                try
                {
                    if (!PrintWindow(hwnd, dc, 3)) return UiText.L("Denied: The window did not return an image.", "Denied: окно не предоставило изображение.");
                }
                finally { graphics.ReleaseHdc(dc); }
            }
            token.ThrowIfCancellationRequested();
            if (!GetClientRect(hwnd, out var current) || rect != current || IsIconic(hwnd))
                return UiText.L("Denied: The window changed.", "Denied: окно изменилось.");
            using var stream = new MemoryStream();
            bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Jpeg);
            return "data:image/jpeg;base64," + Convert.ToBase64String(stream.GetBuffer(), 0, (int)stream.Length);
        }
        finally { WindowCaptureGate.Release(); }
    }

    internal static string Capture(CancellationToken token, int monitor = 1, bool detailed = false)
    {
        token.ThrowIfCancellationRequested();
        if (GetMonitor(monitor) is not { } bounds) return "Denied: screen is unavailable.";
        int sw = bounds.Width, sh = bounds.Height;
        var scale = Math.Min(1, (detailed ? 1600d : 1024d) / Math.Max(sw, sh));
        int w = Math.Max(1, (int)Math.Round(sw * scale)), h = Math.Max(1, (int)Math.Round(sh * scale));
        var screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return "Denied: screen is unavailable.";
        IntPtr dc = IntPtr.Zero, bitmap = IntPtr.Zero, previous = IntPtr.Zero;
        try
        {
            dc = CreateCompatibleDC(screen);
            bitmap = CreateCompatibleBitmap(screen, w, h);
            if (dc == IntPtr.Zero || bitmap == IntPtr.Zero) return "Denied: capture buffer unavailable.";
            previous = SelectObject(dc, bitmap);
            if (previous == IntPtr.Zero || previous == new IntPtr(-1)) return "Denied: invalid capture buffer.";
            SetStretchBltMode(dc, 4); // HALFTONE
            if (!StretchBlt(dc, 0, 0, w, h, screen, bounds.Left, bounds.Top, sw, sh, 0x40CC0020)) throw new Win32Exception();
            SelectObject(dc, previous);
            previous = IntPtr.Zero;
            var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            var encoder = new JpegBitmapEncoder { QualityLevel = detailed ? 84 : 72 };
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            token.ThrowIfCancellationRequested();
            return "data:image/jpeg;base64," + Convert.ToBase64String(stream.GetBuffer(), 0, (int)stream.Length);
        }
        finally
        {
            if (previous != IntPtr.Zero && previous != new IntPtr(-1)) SelectObject(dc, previous);
            if (dc != IntPtr.Zero) DeleteDC(dc);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }
}
