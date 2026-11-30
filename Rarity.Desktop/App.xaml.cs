using System.Windows;
using System.Windows.Threading;

namespace Rarity.Desktop;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var window = new Windows.CharacterWindow();
        MainWindow = window;
        window.Show();
        if (e.Args.Contains("--studio", StringComparer.OrdinalIgnoreCase))
            window.Dispatcher.BeginInvoke(global::Rarity.Desktop.Windows.AnimationStudioWindow.OpenOrActivate, DispatcherPriority.Loaded);
    }
}
