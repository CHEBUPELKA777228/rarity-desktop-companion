using System.Text.RegularExpressions;

namespace Rarity.Core.AI;

public static class SearchAnswerLanguage
{
    public static bool UseRussian(string request, IEnumerable<string> previousUserMessages)
    {
        if (Regex.IsMatch(request, @"(?i)\b(?:по[- ]английски|на английском|in English)\b")) return false;
        if (Regex.IsMatch(request, @"(?i)\b(?:по[- ]русски|на русском|in Russian)\b")) return true;
        foreach (var text in previousUserMessages.Reverse().Append(request))
        {
            var cyrillic = text.Count(IsCyrillic);
            var latin = text.Count(char.IsAsciiLetter);
            if (cyrillic + latin >= 3) return cyrillic >= latin;
        }
        return true;
    }

    public static bool Matches(string text, bool russian)
    {
        var cyrillic = text.Count(IsCyrillic);
        var latin = text.Count(char.IsAsciiLetter);
        return russian ? cyrillic > 0 && cyrillic >= latin : latin > 0 && latin >= cyrillic;
    }

    private static bool IsCyrillic(char value) => value is >= '\u0400' and <= '\u04ff' && char.IsLetter(value);
}
