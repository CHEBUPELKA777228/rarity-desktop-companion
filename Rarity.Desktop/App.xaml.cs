using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Imaging;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Rarity.Desktop.Animation;
using Rarity.Desktop.Windows;
using Forms = System.Windows.Forms;

namespace Rarity.Desktop;

public partial class App : Application
{
    private Forms.NotifyIcon? _tray;
    private System.Drawing.Icon? _trayIcon;
    private System.Drawing.Icon? _largeIcon;
    private BitmapFrame? _windowIcon;
    private bool _changingCharacter;
    private static string ActiveCharacterPath => Path.Combine(StudioCharacterDefinition.Library, "active-character.txt");

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        UiText.ApplyLanguage();
        LoadIcons();
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(ApplyWindowChrome));
        var root = RestoreActiveCharacter();
        var window = root is null ? new CharacterWindow() : new CharacterWindow(root);
        MainWindow = window;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        CreateTray(window.CompanionName);
        DisplayPreferences.Changed += UpdateTrayName;
        // Keep the frame loop responsive when inference competes for CPU time.
        using (var process = Process.GetCurrentProcess())
        {
            try { process.PriorityClass = ProcessPriorityClass.AboveNormal; }
            catch (Win32Exception) { }
        }
        window.Show();
        if (e.Args.Contains("--chat", StringComparer.OrdinalIgnoreCase))
            window.Dispatcher.BeginInvoke(window.OpenDialogue, DispatcherPriority.Loaded);
    }

    private void LoadIcons()
    {
        var assembly = Uri.EscapeDataString(typeof(App).Assembly.GetName().Name!);
        using var resource = GetResourceStream(new Uri($"/{assembly};component/Assets/Rarity.ico", UriKind.Relative)).Stream;
        _trayIcon = new System.Drawing.Icon(resource, new System.Drawing.Size(
            (int)SystemParameters.SmallIconWidth, (int)SystemParameters.SmallIconHeight));
        resource.Position = 0;
        _largeIcon = new System.Drawing.Icon(resource, new System.Drawing.Size(
            (int)SystemParameters.IconWidth, (int)SystemParameters.IconHeight));
        resource.Position = 0;
        _windowIcon = BitmapFrame.Create(resource, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        _windowIcon.Freeze();
    }

    private void CreateTray(string name)
    {
        var menu = new ContextMenu { Placement = PlacementMode.MousePoint };
        MenuItem Command(string label, Action action)
        {
            var item = new MenuItem();
            item.SetBinding(HeaderedItemsControl.HeaderProperty, UiText.Label(label));
            item.Click += (_, _) => action();
            return item;
        }
        menu.Items.Add(Command("OpenChat", () => (MainWindow as CharacterWindow)?.OpenDialogue()));
        menu.Items.Add(Command("AiAndVoiceSettings", () => (MainWindow as CharacterWindow)?.OpenAiSettings()));
        menu.Items.Add(new Separator());
        menu.Items.Add(Command("Exit", Shutdown));
        _tray = new Forms.NotifyIcon { Icon = _trayIcon, Text = name, Visible = true };
        _tray.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left) (MainWindow as CharacterWindow)?.OpenDialogue();
            else if (args.Button == Forms.MouseButtons.Right) menu.IsOpen = true;
        };
    }

    internal async Task<bool> LaunchCharacterAsync(string root)
    {
        if (_changingCharacter) return false;
        var previous = MainWindow as CharacterWindow;
        if (previous is not null && string.Equals(previous.CharacterRoot, root, StringComparison.OrdinalIgnoreCase))
        {
            await previous.LaunchCompanion();
            return true;
        }
        _changingCharacter = true;
        try
        {
            var next = new CharacterWindow(root);
            await next.LaunchCompanion();
            MainWindow = next;
            previous?.Close();
            next.EnableConfiguredVoice();
            if (_tray is not null) _tray.Text = next.CompanionName;
            try
            {
                Directory.CreateDirectory(StudioCharacterDefinition.Library);
                File.WriteAllText(ActiveCharacterPath, Path.GetFileName(root));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return true;
        }
        finally { _changingCharacter = false; }
    }

    private static string? RestoreActiveCharacter()
    {
        try
        {
            if (!File.Exists(ActiveCharacterPath)) return null;
            var name = File.ReadAllText(ActiveCharacterPath).Trim();
            if (name.Equals("rarity", StringComparison.OrdinalIgnoreCase)) return null;
            var dir = Path.Combine(StudioCharacterDefinition.Library, StudioCharacterDefinition.ValidateName(name));
            return File.Exists(Path.Combine(dir, StudioCharacterDefinition.FileName)) ? dir : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DisplayPreferences.Changed -= UpdateTrayName;
        _tray?.Dispose();
        _trayIcon?.Dispose();
        _largeIcon?.Dispose();
        base.OnExit(e);
    }

    private void UpdateTrayName()
    {
        if (_tray is not null && MainWindow is CharacterWindow character)
            _tray.Text = character.CompanionName;
    }

    private void ApplyWindowChrome(object? sender, RoutedEventArgs e)
    {
        if (sender is not Window window) return;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        window.Icon ??= _windowIcon;
        // The shell asks the native window for its icon, including borderless windows.
        const uint setIcon = 0x0080;
        SendMessage(handle, setIcon, IntPtr.Zero, _trayIcon?.Handle ?? IntPtr.Zero);
        SendMessage(handle, setIcon, new IntPtr(1), _largeIcon?.Handle ?? IntPtr.Zero);
        if (window.WindowStyle == WindowStyle.None) return;
        try
        {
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
