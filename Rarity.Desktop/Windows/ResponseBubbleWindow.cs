using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Rarity.Desktop.Windows;

internal sealed class ResponseBubbleWindow : Window
{
    private readonly CharacterWindow _character;
    private readonly DispatcherTimer _timer;

    internal ResponseBubbleWindow(CharacterWindow character, string text)
    {
        _character = character;
        var content = text.Trim();
        if (content.Length > 420) content = content[..417] + "…";
        SetBinding(TitleProperty, UiText.Label("RarityReply"));
        Width = 340;
        SizeToContent = SizeToContent.Height;
        MinHeight = 58;
        MaxHeight = 210;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = character.Topmost;
        Owner = character;
        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(248, 39, 34, 48)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(145, 105, 205)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(16, 12, 16, 14),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 20, ShadowDepth = 5, Opacity = 0.42, Color = Colors.Black },
            Child = new TextBlock { Text = content, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(244, 239, 250)), FontSize = 14, MaxWidth = 310 }
        };
        Loaded += (_, _) => PositionAbove();
        character.LocationChanged += OwnerLocationChanged;
        character.SizeChanged += OwnerSizeChanged;
        var seconds = Math.Clamp(3.2 + content.Length / 48.0, 4.5, 11);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        _timer.Tick += (_, _) => Close();
        _timer.Start();
        Closed += (_, _) => { character.LocationChanged -= OwnerLocationChanged; character.SizeChanged -= OwnerSizeChanged; _timer.Stop(); };
    }

    private void OwnerLocationChanged(object? sender, EventArgs e) { if (IsVisible) PositionAbove(); }
    private void OwnerSizeChanged(object sender, SizeChangedEventArgs e) { if (IsVisible) PositionAbove(); }

    private void PositionAbove()
    {
        var figure = _character.GetCharacterVisualBoundsOnScreen();
        var left = figure.Left + (figure.Width - ActualWidth) / 2;
        var top = figure.Top - ActualHeight - 2;
        var minLeft = SystemParameters.VirtualScreenLeft + 8;
        var maxLeft = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - ActualWidth - 8;
        var minTop = SystemParameters.VirtualScreenTop + 8;
        var maxTop = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - ActualHeight - 8;
        if (top < minTop) top = figure.Top;
        Left = Math.Clamp(left, minLeft, Math.Max(minLeft, maxLeft));
        Top = Math.Clamp(top, minTop, Math.Max(minTop, maxTop));
    }
}
