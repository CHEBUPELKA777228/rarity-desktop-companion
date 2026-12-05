using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Rarity.Desktop.Rendering;
using Rarity.Desktop.Services;
using SkiaSharp;
using SkiaSharp.Views.WPF;

namespace Rarity.Desktop.Windows;

internal sealed class CursorMagicWindow : Window
{
    private const int ExtendedStyle = -20;
    private const int NoActivate = 0x08000000;
    private const int TransparentInput = 0x20;
    private const int ToolWindow = 0x80;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr handle, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr handle, int index, int style);

    private readonly SKElement _surface = new();
    private double _time;
    private float _strength;
    private IntPtr _handle;

    public CursorMagicWindow(MagicArtwork art) : this((canvas, time, strength) => art.DrawCursor(canvas, 54, 54, time, strength)) { }

    internal CursorMagicWindow(Action<SKCanvas, double, float> draw)
    {
        Width = Height = 108;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Topmost = true;
        Content = _surface;
        SourceInitialized += (_, _) =>
        {
            _handle = new WindowInteropHelper(this).Handle;
            SetWindowLong(_handle, ExtendedStyle, GetWindowLong(_handle, ExtendedStyle) | NoActivate | TransparentInput | ToolWindow);
        };
        _surface.PaintSurface += (_, frame) =>
        {
            var canvas = frame.Surface.Canvas;
            canvas.Clear(SKColors.Transparent);
            canvas.Save();
            canvas.Scale(frame.Info.Width / 108f, frame.Info.Height / 108f);
            draw(canvas, _time, _strength);
            canvas.Restore();
        };
    }

    public void Follow(ScreenTools.NativePoint point, double time, float strength)
    {
        var rect = DesktopScreens.GetWindowBounds(_handle);
        var left = point.X - rect.Width / 2;
        var top = point.Y - rect.Height / 2;
        if (rect.Left != left || rect.Top != top) DesktopScreens.MoveTo(_handle, left, top);
        _time = time;
        _strength = strength;
        _surface.InvalidateVisual();
    }
}
