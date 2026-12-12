using System.IO;
using System.Text.RegularExpressions;

namespace Rarity.Desktop.Services;

internal static class FileDeletionReference
{
    private const string Prefix = @"^\s*(?:(?:рарити|джарвис|rarity|jarvis|пожалуйста|please)[,!\s]+)*(?:(?:можешь|можно|давай|(?:can|could|would)\s+you)\s+)?";
    private const string DeleteVerb = @"(?:удали|удалить|сотри|сотри-ка|delete|remove)\b";
    private static readonly Regex Deletion = new(Prefix + DeleteVerb, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FileTarget = new(@"\b(?:файл\w*|папк\w*|каталог\w*|files?|folders?|directory)\b|[/\\:]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Reference = new(Prefix + DeleteVerb +
        @"\s+(?:(?<created>созданный(?:\s+тобой)?(?:\s+(?:текстовый\s+)?файл)?|последний\s+созданный\s+файл|(?:этот\s+)?(?:текстовый\s+)?файл(?:,?\s+ко+то*рый\s+(?:ты\s+)?(?:только\s+что\s+)?созда(?:л[аи]?|вал[аи]?)|\s+созданный(?:\s+тобой)?)|(?:the\s+)?(?:last\s+)?(?:file\s+(?:that\s+)?you\s+(?:just\s+)?created|created\s+file))|(?:этот\s+файл|последний\s+файл|его|е[её]|это|it|(?:(?:this|that|the last)\s+file)))(?:,?\s+(?:пожалуйста|please))?\s*[.!?]*\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsDeleteRequest(string text)
    {
        var match = Deletion.Match(text);
        if (!match.Success) return false;
        var target = text[match.Length..].Trim();
        return !target.Any(char.IsWhiteSpace) || FileTarget.IsMatch(target);
    }
    internal static bool IsReference(string text) => Reference.IsMatch(text);

    internal static (string? Path, bool AlreadyDeleted) Resolve(string request, IEnumerable<ChatLine> history)
    {
        var match = Reference.Match(request);
        if (!match.Success) return (null, false);

        var createdOnly = match.Groups["created"].Success;
        var deleted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in history.Where(line => line.Role == "activity").Reverse())
        {
            var separator = line.Text.IndexOf(" — ", StringComparison.Ordinal);
            if (separator <= 0) continue;
            var path = line.Text[(separator + 3)..];
            if (!Path.IsPathFullyQualified(path)) continue;
            var action = line.Text[..separator];
            if (action is "Удалён файл" or "Перемещён в корзину")
            {
                if (!createdOnly) return (path, true);
                deleted.Add(path);
            }
            else if (action == "Создан файл" || !createdOnly && (action is "Изменён файл" or "Прочитан файл"))
                return (path, deleted.Contains(path));
        }
        return (null, false);
    }
}
