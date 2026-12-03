using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace Rarity.Desktop.Services;

internal static class ScreenTools
{
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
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
        if (!AiToolRegistry.TryReadArgs(arguments, out var args) || !Coordinate(args, "x", out var x) || !Coordinate(args, "y", out var y))
            return false;
        target.X = (int)Math.Round((GetSystemMetrics(0) - 1) * x / 1000d);
        target.Y = (int)Math.Round((GetSystemMetrics(1) - 1) * y / 1000d);
        return true;
    }

    internal static bool TryGetPosition(out NativePoint point) => GetCursorPos(out point);
    internal static bool SetPosition(NativePoint point) => SetCursorPos(point.X, point.Y);
    internal static bool MouseButtonHeld => GetAsyncKeyState(1) < 0 || GetAsyncKeyState(2) < 0 ||
        GetAsyncKeyState(4) < 0 || GetAsyncKeyState(5) < 0 || GetAsyncKeyState(6) < 0;

    internal static NativePoint? FindTaskbarApp(string app, CancellationToken token)
    {
        var taskbar = new OrCondition(
            new PropertyCondition(AutomationElement.ClassNameProperty, "Shell_TrayWnd"),
            new PropertyCondition(AutomationElement.ClassNameProperty, "Shell_SecondaryTrayWnd"));
        var buttons = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
        TryGetPosition(out var pointer);
        NativePoint? closest = null;
        var bestDistance = double.PositiveInfinity;
        foreach (AutomationElement bar in AutomationElement.RootElement.FindAll(TreeScope.Children, taskbar))
        {
            token.ThrowIfCancellationRequested();
            foreach (AutomationElement element in bar.FindAll(TreeScope.Descendants, buttons))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var item = element.Current;
                    if (item.IsOffscreen || item.BoundingRectangle.IsEmpty || !MatchesTaskbarLabel(item.Name, app))
                        continue;
                    var bounds = item.BoundingRectangle;
                    var x = bounds.Left + bounds.Width / 2;
                    var y = bounds.Top + bounds.Height / 2;
                    var distance = (x - pointer.X) * (x - pointer.X) + (y - pointer.Y) * (y - pointer.Y);
                    if (distance >= bestDistance) continue;
                    bestDistance = distance;
                    closest = new NativePoint { X = (int)Math.Round(x), Y = (int)Math.Round(y) };
                }
                catch (ElementNotAvailableException) { }
            }
        }
        return closest;
    }

    private static bool MatchesTaskbarLabel(string label, string app)
    {
        foreach (var prefix in new[] { "Приложение ", "Application ", "App " })
        {
            if (!label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            label = label[prefix.Length..];
            break;
        }
        var end = label.IndexOfAny(['\u00a0', '—', '–']);
        if (end >= 0) label = label[..end];
        foreach (var suffix in new[] { " закреплено", " pinned" })
            if (label.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) label = label[..^suffix.Length];
        return string.Equals(label.Trim(), app, StringComparison.OrdinalIgnoreCase);
    }

    private static bool Coordinate(JsonElement args, string name, out int value)
    {
        value = 0;
        return args.TryGetProperty(name, out var raw) && raw.ValueKind == JsonValueKind.Number &&
            raw.TryGetInt32(out value) && value is >= 0 and <= 1000;
    }

    internal static string Capture(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int sw = GetSystemMetrics(0), sh = GetSystemMetrics(1);
        if (sw <= 0 || sh <= 0) return "Denied: screen is unavailable.";
        var scale = Math.Min(1, 1024d / Math.Max(sw, sh));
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
            if (!StretchBlt(dc, 0, 0, w, h, screen, 0, 0, sw, sh, 0x40CC0020)) throw new Win32Exception();
            SelectObject(dc, previous);
            previous = IntPtr.Zero;
            var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            var encoder = new JpegBitmapEncoder { QualityLevel = 72 };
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
