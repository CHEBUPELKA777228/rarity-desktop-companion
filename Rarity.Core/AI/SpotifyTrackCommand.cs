using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Rarity.Core.AI;

public readonly record struct SpotifyTrackCommand(string Title, string? Artist, bool English)
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Command = new(
        @"^(?:(?:рарити|джарвис|rarity|jarvis)[,\s]+)*(?:(?:пожалуйста|please|можешь)[,\s]+)*(?:(?<ru>включи|поставь|запусти)\s+(?:трек|песню|композицию)\s+|play\s+(?:(?:the\s+)?(?:track|song)\s+)?)(?<request>.+)$", Options);
    private static readonly Regex BareCommand = new(
        @"^(?:(?:рарити|джарвис)[,\s]+)*(?:пожалуйста\s+)?включи\s+(?<request>.+)$", Options);
    private static readonly HashSet<string> SystemTargets = new(StringComparer.Ordinal)
    {
        "музыку", "пузыку", "звук", "микрофон", "камеру", "видео", "компьютер", "пк",
        "блютуз", "bluetooth", "wifi", "вайфай", "интернет", "свет", "фонарик", "подсветку", "телевизор",
        "запись", "диктофон", "озвучку", "голос", "спотифай", "spotify", "трек", "песню", "композицию"
    };
    private static readonly Regex SpotifySuffix = new(
        @"[\s,]+(?:(?:в|на)\s+(?:spotify|спотифай|спотифае|спотифайе)|(?:in|on)\s+spotify)[.!?]*$", Options);
    private static readonly Regex WithArtist = new(
        @"^(?<title>.+?)(?:\s*[,;]?\s+исполнител[ья]\s*[:=]?\s*|\s*[,;]?\s+групп[аы]\s*[:=]?\s*|\s+(?:by|от)\s+|\s+[—–-]\s+)(?<artist>.+)$", Options);
    private static readonly Regex QuotedTitle = new(
        "^[«\"“](?<title>.+?)[»\"”]\\s*[,;:]?\\s+(?<artist>.+)$", Options);

    public static bool TryParse(string text, out SpotifyTrackCommand command)
    {
        command = default;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 250 || text.Any(char.IsControl)) return false;
        var match = Command.Match(text.Trim());
        var bare = !match.Success;
        if (bare) match = BareCommand.Match(text.Trim());
        if (!match.Success) return false;
        var request = match.Groups["request"].Value.Trim().TrimEnd('.', '!', '?');
        var body = SpotifySuffix.Replace(request, "");
        if (body.Length == 0) return false;
        if (bare && body == request && body.Any(char.IsWhiteSpace) &&
            !WithArtist.IsMatch(body) && body[0] is not ('«' or '"' or '“')) return false;
        if (bare && SystemTargets.Contains(Key(body))) return false;
        var english = !bare && !match.Groups["ru"].Success;
        var withArtist = WithArtist.Match(body);
        if (!withArtist.Success) withArtist = QuotedTitle.Match(body);
        var title = Clean(withArtist.Success ? withArtist.Groups["title"].Value : body);
        var artist = withArtist.Success ? Clean(withArtist.Groups["artist"].Value) : null;

        var normalized = Key(title);
        if (normalized.Length < 2 || artist is not null && Key(artist).Length == 0) return false;
        if (artist is null && normalized is "музыку" or "трек" or "песню" or "воспроизведение" or "music" or "playback" or "themusic" or "theplayback") return false;
        command = new(title, artist, english);
        return true;
    }

    public string SearchText => Artist is null ? Title : Title + " " + Artist;

    public bool Matches(string title, string? artists)
    {
        var titleKey = Key(title);
        var requestTitle = Key(Title);
        var credit = Key(artists ?? "");
        if (Artist is { } artist)
        {
            var artistKey = Key(artist);
            return titleKey == requestTitle && (credit == artistKey ||
                Regex.Split(artists ?? "", @"\s*(?:[,;•]|\s+&\s+|\s+feat\.?\s+)\s*", Options)
                    .Any(part => Key(part) == artistKey));
        }
        return titleKey == requestTitle || credit.Length > 0 &&
            (titleKey + credit == requestTitle || credit + titleKey == requestTitle);
    }

    internal static string Clean(string value) => value.Trim().Trim(' ', '\'', '"', '«', '»', '“', '”').Trim();

    public static string Key(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var rune in value.Normalize(NormalizationForm.FormKC).EnumerateRunes())
            if (Rune.IsLetterOrDigit(rune) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.NonSpacingMark)
                sb.Append(Rune.ToLowerInvariant(rune));
        return sb.ToString();
    }
}
