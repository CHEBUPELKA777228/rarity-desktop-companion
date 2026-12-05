using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Rarity.Desktop.Services;

internal static class ThemedDialog
{
    public static MessageBoxResult Show(string message) => Show(null, message, UiText.Current["Rarity"]);
    public static MessageBoxResult Show(string message, string caption) => Show(null, message, caption);
    public static MessageBoxResult Show(Window? owner, string message) => Show(owner, message, UiText.Current["Rarity"]);
    public static MessageBoxResult Show(Window? owner, string message, string caption) => Show(owner, message, caption, MessageBoxButton.OK);
    public static MessageBoxResult Show(Window? owner, string message, string caption, MessageBoxButton buttons) => Show(owner, message, caption, buttons, MessageBoxImage.None);

    public static MessageBoxResult Show(Window? owner, string message, string caption, MessageBoxButton buttons, MessageBoxImage image)
    {
        var dialog = new Window
        {
            Owner = owner,
            Title = caption,
            Width = 480,
            SizeToContent = SizeToContent.Height,
            MinHeight = 150,
            MaxHeight = 520,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = Res("CanvasBrush"),
            Foreground = Res("TextBrush"),
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            FontSize = 13.5,
            ShowInTaskbar = false
        };

        // Нижняя панель действий
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var bar = new Border
        {
            Background = Res("SidebarBrush"), BorderBrush = Res("BorderBrushSoft"), BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(20, 12, 20, 12), Child = actions
        };
        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Bottom);
        root.Children.Add(bar);

        // Содержимое: значок (по типу сообщения) + текст
        var body = new Grid { Margin = new Thickness(22, 22, 22, 20) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var (glyph, tone) = Badge(image);
        if (glyph is not null)
        {
            var badge = new Border
            {
                Width = 32, Height = 32, CornerRadius = new CornerRadius(16), Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(Color.FromArgb(0x2E, tone.R, tone.G, tone.B)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x70, tone.R, tone.G, tone.B)), BorderThickness = new Thickness(1),
                Child = new TextBlock { Text = glyph, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(tone), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
            body.Children.Add(badge);
        }
        var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, LineHeight = 20, Margin = new Thickness(0, 4, 0, 0) };
        var scroll = new ScrollViewer { Content = text, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 360 };
        Grid.SetColumn(scroll, 1);
        body.Children.Add(scroll);
        root.Children.Add(body);

        MessageBoxResult result = MessageBoxResult.None;
        var choices = Choices(buttons);
        foreach (var (label, choice) in choices)
        {
            bool isDefault = choice == choices[^1].Result;
            var button = new Button
            {
                Content = label, MinWidth = 88, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 6, 14, 6),
                IsDefault = isDefault, IsCancel = choice == MessageBoxResult.Cancel,
                Style = (Style)Application.Current.FindResource(isDefault ? "PrimaryButton" : "RarityDarkButton")
            };
            button.Click += (_, _) => { result = choice; dialog.DialogResult = true; };
            actions.Children.Add(button);
        }
        dialog.Content = root;
        dialog.Closed += (_, _) => { if (result == MessageBoxResult.None) result = CancelResult(buttons); };
        dialog.ShowDialog();
        return result;
    }

    private static Brush Res(string key) => (Brush)Application.Current.FindResource(key);

    private static (string? Glyph, Color Tone) Badge(MessageBoxImage image)
    {
        if (image == MessageBoxImage.Error) return ("✕", Color.FromRgb(0xE5, 0x60, 0x6B));
        if (image == MessageBoxImage.Warning) return ("!", Color.FromRgb(0xE0, 0xB3, 0x5A));
        if (image == MessageBoxImage.Question) return ("?", Color.FromRgb(0xB9, 0xA4, 0xF0));
        if (image == MessageBoxImage.Information) return ("i", Color.FromRgb(0xB9, 0xA4, 0xF0));
        return (null, default);
    }

    private static (string Label, MessageBoxResult Result)[] Choices(MessageBoxButton buttons) => buttons switch
    {
        MessageBoxButton.YesNo => [(UiText.L("Yes", "Да"), MessageBoxResult.Yes), (UiText.L("No", "Нет"), MessageBoxResult.No)],
        MessageBoxButton.YesNoCancel => [(UiText.L("Yes", "Да"), MessageBoxResult.Yes), (UiText.L("No", "Нет"), MessageBoxResult.No), (UiText.L("Cancel", "Отмена"), MessageBoxResult.Cancel)],
        MessageBoxButton.OKCancel => [(UiText.L("OK", "ОК"), MessageBoxResult.OK), (UiText.L("Cancel", "Отмена"), MessageBoxResult.Cancel)],
        MessageBoxButton.RetryCancel => [(UiText.L("Retry", "Повторить"), MessageBoxResult.Retry), (UiText.L("Cancel", "Отмена"), MessageBoxResult.Cancel)],
        MessageBoxButton.AbortRetryIgnore => [(UiText.L("Abort", "Прервать"), MessageBoxResult.Abort), (UiText.L("Retry", "Повторить"), MessageBoxResult.Retry), (UiText.L("Ignore", "Пропустить"), MessageBoxResult.Ignore)],
        _ => [(UiText.L("OK", "ОК"), MessageBoxResult.OK)]
    };

    private static MessageBoxResult CancelResult(MessageBoxButton buttons) => buttons switch
    {
        MessageBoxButton.YesNo or MessageBoxButton.YesNoCancel => MessageBoxResult.No,
        MessageBoxButton.RetryCancel or MessageBoxButton.OKCancel => MessageBoxResult.Cancel,
        _ => MessageBoxResult.OK
    };
}
