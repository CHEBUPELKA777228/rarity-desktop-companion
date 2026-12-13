using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Rarity.Desktop.Services;

internal sealed record CaptureTarget(string? Title = null, int? Screen = null, bool Detailed = false)
{
    internal static CaptureTarget? Parse(string text, out string? action)
    {
        action = null;
        text = Regex.Replace(text.Trim(), @"(?i)^(?:(?:рарити|джарвис|jarvis|rarity|please|пожалуйста)[, ]+)+", "");
        var match = Regex.Match(text, @"(?i)^(?<verb>состояние|проверь состояние|наблюдай|посмотри на|посмотри|опиши|что в|observe|describe|look at|(?:сделай )?(?:скриншот|снимок|скрин)|заскринь|screenshot|capture)\s+(?:окн[оае]|window)\s+(?<title>.+)$");
        if (match.Success)
        {
            var verb = match.Groups["verb"].Value.ToLowerInvariant();
            action = verb switch
            {
                "состояние" or "проверь состояние" or "наблюдай" or "observe" => "observe_window",
                "опиши" or "что в" or "посмотри на" or "посмотри" or "describe" or "look at" => "capture_screen",
                _ => "preview_capture"
            };
            var title = match.Groups["title"].Value.Trim(' ', '«', '»', '"', '?');
            return new(Title: title, Detailed: true);
        }
        var monitor = Regex.Match(text, @"(?i)^(?:сделай\s+)?(?:(?<describe>опиши|посмотри на|describe|look at)|снимок|скриншот|скрин|заскринь|screenshot|capture)\s+(?:монитор[а]?|экран[а]?|screen|monitor)(?:\s+№?(\d+))?[.!]?$");
        if (!monitor.Success) return null;
        action = monitor.Groups["describe"].Success ? "capture_screen" : "preview_capture";
        return new(Screen: !monitor.Groups[1].Success ? ScreenTools.GetPointerMonitor() :
            int.TryParse(monitor.Groups[1].Value, out var index) ? index : 0, Detailed: true);
    }

    internal object Arguments => Title is null ? new { screen = Screen, detailed = Detailed } : new { title = Title, detailed = Detailed };

    internal static CaptureTarget? Read(string json)
    {
        if (!AiToolRegistry.TryReadArgs(json, out var args)) return null;
        var title = args.TryGetProperty("title", out var name);
        var monitor = args.TryGetProperty("screen", out var number);
        var detailed = args.TryGetProperty("detailed", out var detail) && detail.ValueKind == JsonValueKind.True;
        if (title == monitor) return null;
        if (title)
            return name.ValueKind == JsonValueKind.String && name.GetString() is { Length: > 0 and <= 200 } value &&
                !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl) ? new(value, Detailed: detailed) : null;
        return number.ValueKind == JsonValueKind.Number && number.TryGetInt32(out var index) &&
            index is >= 1 and <= 16 ? new(Screen: index, Detailed: detailed) : null;
    }

    internal string Capture(CancellationToken token)
    {
        if (Title is null) return ScreenTools.Capture(token, Screen ?? 0, Detailed);
        var window = DesktopControlTools.Exact(DesktopControlTools.GetWindows(token), Title);
        if (window is null || !DesktopControlTools.Allowed(window)) return UiText.L("Denied: Give the exact title of one allowed window.", "Denied: укажи уникальный заголовок разрешённого окна.");
        var image = ScreenTools.CaptureClient(window.Handle, token);
        return DesktopControlTools.Exact(DesktopControlTools.GetWindows(token), Title) == window
            ? image : UiText.L("Denied: The selected window changed.", "Denied: выбранное окно изменилось.");
    }

    internal static BitmapImage Decode(string image)
    {
        using var stream = new MemoryStream(Convert.FromBase64String(image[(image.IndexOf(',') + 1)..]));
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    internal void ShowPreview(BitmapImage image)
    {
        new Window
        {
            Title = Title ?? UiText.F($"Монитор {Screen}", "Monitor {0}"),
            Width = Math.Min(960, SystemParameters.WorkArea.Width * .85),
            Height = Math.Min(700, SystemParameters.WorkArea.Height * .85),
            Background = new SolidColorBrush(Color.FromRgb(22, 23, 30)),
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new Image { Source = image, Stretch = Stretch.Uniform }
        }.Show();
    }
}
