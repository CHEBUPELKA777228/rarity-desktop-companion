using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Rarity.Desktop;

public partial class App : Application
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Только оформление: тёмная системная рамка заголовка у обычных окон.
        // Перемещение и изменение размера остаются стандартными (никаких хуков).
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(ApplyDarkChrome));
        var window = new Windows.CharacterWindow();
        MainWindow = window;
        window.Show();
        if (e.Args.Contains("--chat", StringComparer.OrdinalIgnoreCase))
            window.Dispatcher.BeginInvoke(window.OpenDialogue, DispatcherPriority.Loaded);
        if (e.Args.Contains("--studio", StringComparer.OrdinalIgnoreCase))
            window.Dispatcher.BeginInvoke(global::Rarity.Desktop.Windows.MotionStudio.Open, DispatcherPriority.Loaded);
    }

    private static void ApplyDarkChrome(object? sender, RoutedEventArgs e)
    {
        if (sender is not Window window || window.WindowStyle == WindowStyle.None) return;
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;
            int on = 1;
            // 20 — Windows 10 20H1+/11, 19 — ранние сборки Windows 10 1809–1909.
            if (DwmSetWindowAttribute(handle, 20, ref on, sizeof(int)) != 0)
                DwmSetWindowAttribute(handle, 19, ref on, sizeof(int));
            // Windows 11: цвета заголовка и рамки в тон интерфейсу (на Windows 10 вызовы безвредно игнорируются).
            int caption = 0x00161212, text = 0x00F1ECEC, border = 0x00352C2C;
            DwmSetWindowAttribute(handle, 35, ref caption, sizeof(int));
            DwmSetWindowAttribute(handle, 36, ref text, sizeof(int));
            DwmSetWindowAttribute(handle, 34, ref border, sizeof(int));
        }
        catch { /* оформление не должно влиять на работу окна */ }
    }
}
