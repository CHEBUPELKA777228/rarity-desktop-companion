using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Rarity.Desktop.Windows;

internal sealed class QuickPromptWindow : Window
{
    private readonly TextBox _input;
    private readonly Button _send;
    private readonly Func<string, Task> _submit;
    private readonly Func<bool> _canSubmit;

    internal QuickPromptWindow(CharacterWindow owner, Func<string, Task> submit, Func<bool> canSubmit)
    {
        _submit = submit;
        _canSubmit = canSubmit;
        SetBinding(TitleProperty, UiText.Label("AskRarity"));
        Width = 280;
        Height = 54;
        MinWidth = 250;
        MaxWidth = 350;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = true;
        Topmost = owner.Topmost;
        Owner = owner;

        _input = new TextBox
        {
            MinHeight = 34,
            MaxHeight = 34,
            MaxLength = 10000,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(14, 8, 8, 8),
            FontSize = 14,
            Foreground = Brush("TextBrush", Color.FromRgb(242, 238, 249)),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CaretBrush = Brush("AccentBrush", Color.FromRgb(197, 149, 255)),
        };
        _input.SetBinding(ToolTipProperty, UiText.Label("QuickPromptHint"));
        _input.PreviewKeyDown += InputKey;
        var placeholder = new TextBlock
        {
            Foreground = Brush("TextMutedBrush", Color.FromRgb(157, 151, 169)),
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(14, 0, 0, 0)
        };
        placeholder.SetBinding(TextBlock.TextProperty, UiText.Label("MessageRarity"));
        placeholder.Visibility = Visibility.Visible;
        _input.TextChanged += (_, _) => placeholder.Visibility = string.IsNullOrEmpty(_input.Text) ? Visibility.Visible : Visibility.Collapsed;

        _send = new Button
        {
            Width = 32,
            Height = 32,
            MinWidth = 32,
            Padding = new Thickness(0),
            Content = new TextBlock { Text = "↑", FontSize = 22, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, -3, 0, 0) },
            Foreground = Brushes.White,
            Background = Brush("AccentBrush", Color.FromRgb(160, 105, 235)),
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _send.SetBinding(ToolTipProperty, UiText.Label("Send"));
        var buttonBorder = new FrameworkElementFactory(typeof(Border));
        buttonBorder.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        buttonBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(16));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        buttonBorder.AppendChild(presenter);
        _send.Template = new ControlTemplate(typeof(Button)) { VisualTree = buttonBorder };
        _send.Click += async (_, _) => await SendAsync();

        var inputGrid = new Grid();
        inputGrid.Children.Add(_input);
        inputGrid.Children.Add(placeholder);
        var row = new Grid { Margin = new Thickness(9, 8, 8, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(inputGrid);
        Grid.SetColumn(_send, 1);
        row.Children.Add(_send);
        Content = new Border
        {
            Background = Brush("SurfaceBrush", Color.FromRgb(39, 34, 48)),
            BorderBrush = Brush("AccentBrush", Color.FromRgb(145, 105, 205)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(22),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 20, ShadowDepth = 4, Opacity = 0.4, Color = Colors.Black },
            Child = row
        };

        Loaded += (_, _) => PositionUnder(owner);
        Deactivated += (_, _) => { if (IsVisible) Close(); };
        owner.LocationChanged += OwnerLocationChanged;
        owner.SizeChanged += OwnerSizeChanged;
        Closed += (_, _) => { owner.LocationChanged -= OwnerLocationChanged; owner.SizeChanged -= OwnerSizeChanged; };
    }

    internal void FocusInput() => Dispatcher.BeginInvoke(() =>
    {
        if (!IsVisible) return;
        Activate();
        _input.Focus();
    });

    private void OwnerLocationChanged(object? sender, EventArgs e) { if (IsVisible) PositionUnder((CharacterWindow)Owner); }
    private void OwnerSizeChanged(object sender, SizeChangedEventArgs e) { if (IsVisible) PositionUnder((CharacterWindow)Owner); }

    private void PositionUnder(CharacterWindow owner)
    {
        var figure = owner.GetCharacterVisualBoundsOnScreen();
        var left = figure.Left + (figure.Width - ActualWidth) / 2;
        var top = figure.Bottom + 2;
        var minLeft = SystemParameters.VirtualScreenLeft + 8;
        var maxLeft = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - ActualWidth - 8;
        var minTop = SystemParameters.VirtualScreenTop + 8;
        var maxTop = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - ActualHeight - 8;
        if (top > maxTop) top = figure.Top - ActualHeight - 2;
        Left = Math.Clamp(left, minLeft, Math.Max(minLeft, maxLeft));
        Top = Math.Clamp(top, minTop, Math.Max(minTop, maxTop));
    }

    private void InputKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
        e.Handled = true;
        _ = SendAsync();
    }

    private async Task SendAsync()
    {
        var text = _input.Text.Trim();
        if (text.Length == 0 || !_send.IsEnabled) return;
        if (!_canSubmit())
        {
            _send.ToolTip = UiText.L("Wait for the current reply, then send your message again.", "Дождитесь завершения текущего ответа и отправьте сообщение снова.");
            System.Media.SystemSounds.Beep.Play();
            return;
        }
        _send.IsEnabled = false;
        Close();
        try { await _submit(text); }
        catch { /* DialogueWindow displays request errors in its status line. */ }
    }

    private Brush Brush(string key, Color fallback)
    {
        try { return (Brush)Owner.FindResource(key); }
        catch (ResourceReferenceKeyNotFoundException) { return new SolidColorBrush(fallback); }
    }
}
