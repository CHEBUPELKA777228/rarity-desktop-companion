using System.Globalization;
using System.Text.RegularExpressions;

namespace Rarity.Core.Desktop;

public readonly record struct ScreenDestination(int? X, int? Y, int? PixelX, int? PixelY, int? Monitor)
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    public static bool TryParse(string target, out ScreenDestination destination)
    {
        destination = default;
        var text = target.Trim().TrimEnd('.', '!', '?').Trim();
        var monitorMatch = Regex.Match(text,
            @"(?:(?:в|на|of|on)\s+(?:the\s+)?)?(?<number>перв\w*|втор\w*|трет\w*|основн\w*|first|second|third|primary|[1-9][0-9]?)\s+(?:монитор\w*|экран\w*|кран|screen|monitor)$", Options);
        int? monitor = null;
        if (monitorMatch.Success &&
            (monitorMatch.Index == 0 || char.IsWhiteSpace(text[monitorMatch.Index - 1])))
        {
            var number = monitorMatch.Groups["number"].Value.ToLowerInvariant();
            monitor = int.TryParse(number, out var index) ? index :
                number.StartsWith("втор", StringComparison.Ordinal) || number == "second" ? 2 :
                number.StartsWith("трет", StringComparison.Ordinal) || number == "third" ? 3 : 1;
            text = text[..monitorMatch.Index].TrimEnd(' ', ',');
        }

        var coords = Regex.Match(text,
            @"^(?:(?:координат\w*|точк\w*|pixel(?:s)?|coordinates?)\s*[:=]?\s*)?\(?\s*(?<x>-?[0-9]{1,6})\s*[,; ]\s*(?<y>-?[0-9]{1,6})\s*\)?$", Options);
        if (coords.Success)
        {
            destination = new(null, null, int.Parse(coords.Groups["x"].Value, CultureInfo.InvariantCulture),
                int.Parse(coords.Groups["y"].Value, CultureInfo.InvariantCulture), null);
            return true;
        }

        var position = Regex.Replace(text, @"\s+(?:(?:of\s+)?(?:the\s+)?(?:screen|monitor)|экрана|крана|монитора)$", "", Options);
        position = Regex.Replace(position, @"^the\s+", "", Options);
        if (position.Length == 0 && monitor.HasValue ||
            Regex.IsMatch(position, @"^(?:центр[ау]?|середин[уе]|center|centre|middle)$", Options))
        {
            destination = new(500, 500, null, null, monitor);
            return true;
        }

        position = Regex.Replace(position, @"\s+(?:угол|углу|угла|край|краю|corner|edge)$", "", Options);
        var horizontal = Regex.IsMatch(position, @"(?:^|[-\s])(?:лев\w*|left)(?:$|[-\s])", Options) ? 0 :
            Regex.IsMatch(position, @"(?:^|[-\s])(?:прав\w*|right)(?:$|[-\s])", Options) ? 1000 : 500;
        var vertical = Regex.IsMatch(position, @"(?:^|[-\s])(?:верх\w*|top|upper)(?:$|[-\s])", Options) ? 0 :
            Regex.IsMatch(position, @"(?:^|[-\s])(?:ниж\w*|bottom|lower)(?:$|[-\s])", Options) ? 1000 : 500;
        if ((horizontal != 500 || vertical != 500) && Regex.IsMatch(position,
            @"^(?:(?:лев\w*|прав\w*|верх\w*|ниж\w*|left|right|top|upper|bottom|lower)(?:[-\s]+|$))+$", Options))
        {
            destination = new(horizontal, vertical, null, null, monitor);
            return true;
        }
        return false;
    }
}
