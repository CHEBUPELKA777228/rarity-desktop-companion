using System.Globalization;
using System.Text.RegularExpressions;

namespace Rarity.Desktop.Services;

internal static class SpeechNumbers
{
    internal static readonly Regex Digits = new(@"[0-9]+", RegexOptions.CultureInvariant);

    private static readonly string[] RussianSmall =
        ["ноль", "один", "два", "три", "четыре", "пять", "шесть", "семь", "восемь", "девять",
         "десять", "одиннадцать", "двенадцать", "тринадцать", "четырнадцать", "пятнадцать",
         "шестнадцать", "семнадцать", "восемнадцать", "девятнадцать"];

    private static readonly string[] EnglishSmall =
        ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten",
         "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen"];

    private static readonly string[] RussianTens =
        ["", "", "двадцать", "тридцать", "сорок", "пятьдесят", "шестьдесят", "семьдесят", "восемьдесят", "девяносто"];

    private static readonly string[] EnglishTens =
        ["", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety"];

    private static readonly string[] RussianHundreds =
        ["", "сто", "двести", "триста", "четыреста", "пятьсот", "шестьсот", "семьсот", "восемьсот", "девятьсот"];

    private static readonly string[][] RussianScales =
        [[], ["тысяча", "тысячи", "тысяч"], ["миллион", "миллиона", "миллионов"], ["миллиард", "миллиарда", "миллиардов"]];

    private static readonly string[] EnglishScales = ["", "thousand", "million", "billion"];

    internal static bool IsRussian(string text)
    {
        var cyrillic = text.Count(c => c is >= '\u0400' and <= '\u04ff');
        return cyrillic >= text.Count(char.IsAsciiLetter);
    }

    internal static string Expand(string digits, bool russian, bool readSeparately = false)
    {
        var small = russian ? RussianSmall : EnglishSmall;
        if (digits.Length == 1) return small[digits[0] - '0'];
        if (readSeparately || digits[0] == '0' || digits.Length > 12 ||
            !long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            return string.Join(" ", digits.Select(c => small[c - '0']));

        var groups = new Stack<string>();
        for (var scale = 0; value > 0; scale++, value /= 1000)
        {
            var group = (int)(value % 1000);
            if (group == 0) continue;
            var words = new List<string>(4);
            var hundreds = group / 100;
            var rest = group % 100;
            if (hundreds > 0) words.Add(russian ? RussianHundreds[hundreds] : small[hundreds] + " hundred");
            if (rest >= 20)
            {
                words.Add((russian ? RussianTens : EnglishTens)[rest / 10]);
                rest %= 10;
            }
            if (rest > 0)
                words.Add(russian && scale == 1 && rest is 1 or 2 ? (rest == 1 ? "одна" : "две") : small[rest]);
            if (scale > 0)
                words.Add(russian ? RussianScales[scale][PluralIndex(group)] : EnglishScales[scale]);
            groups.Push(string.Join(" ", words));
        }
        return string.Join(" ", groups);
    }

    internal static bool IsFraction(string text, int digitStart) =>
        digitStart >= 2 && (text[digitStart - 1] is ',' or '.') && char.IsAsciiDigit(text[digitStart - 2]);

    private static int PluralIndex(int value)
    {
        if (value % 100 is >= 11 and <= 14) return 2;
        return (value % 10) switch { 1 => 0, >= 2 and <= 4 => 1, _ => 2 };
    }
}
