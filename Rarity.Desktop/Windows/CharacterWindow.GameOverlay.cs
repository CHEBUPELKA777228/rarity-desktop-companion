using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Rarity.Desktop.Windows;

public partial class CharacterWindow
{
    private const int ExtendedStyles = -20;
    private const int GameStyles = 0x08000000 | 0x20; // WS_EX_NOACTIVATE | WS_EX_TRANSPARENT
    private int? originalGameStyles;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int ReadStyle(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int WriteStyle(nint window, int index, int style);
    [DllImport("user32.dll", EntryPoint = "SetWindowPos")]
    private static extern bool SetOverlayPosition(nint window, nint after, int x, int y, int width, int height, uint flags);

    private void ApplyGameOverlay()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0) return;
        var enabled = DisplayPreferences.Current.OverGames;
        if (!enabled && originalGameStyles is null) return;
        var style = ReadStyle(handle, ExtendedStyles);
        originalGameStyles ??= style & GameStyles;
        var next = (style & ~GameStyles) | (enabled ? GameStyles : originalGameStyles.Value);
        if (enabled)
        {
            _quickPrompt?.Close();
            _keyboardControlEnabled = false;
            if (IsMouseCaptured) ReleaseMouseCapture();
        }
        else originalGameStyles = null;
        IsHitTestVisible = !enabled;
        ShowActivated = !enabled;
        WriteStyle(handle, ExtendedStyles, next);
        // Keep the normal topmost pet placement, without activating the window.
        SetOverlayPosition(handle, new IntPtr(-1), 0, 0, 0, 0, 0x33);
    }
}
