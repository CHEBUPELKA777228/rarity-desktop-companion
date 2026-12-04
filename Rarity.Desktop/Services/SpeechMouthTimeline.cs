using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rarity.Desktop.Services;

internal readonly record struct MouthCue(double Start, double End, string? Pose);

internal static class SpeechMouthTimeline
{
    public static MouthCue[] Read(JsonElement response)
    {
        foreach (var name in new[] { "normalized_alignment", "alignment" })
        {
            if (!response.TryGetProperty(name, out var alignment) || alignment.ValueKind != JsonValueKind.Object ||
                !TryArray(alignment, "characters", out var characters) ||
                !TryArray(alignment, "character_start_times_seconds", out var starts) ||
                !TryArray(alignment, "character_end_times_seconds", out var ends)) continue;

            var timedCharacters = new List<(char Character, double Start, double End)>();
            var insideTag = false;
            var count = Math.Min(characters.GetArrayLength(), Math.Min(starts.GetArrayLength(), ends.GetArrayLength()));
            for (var index = 0; index < count; index++)
            {
                if (characters[index].ValueKind != JsonValueKind.String ||
                    starts[index].ValueKind != JsonValueKind.Number || ends[index].ValueKind != JsonValueKind.Number ||
                    !starts[index].TryGetDouble(out var start) || !ends[index].TryGetDouble(out var end) ||
                    !double.IsFinite(start) || !double.IsFinite(end) || start < 0 || end < start) continue;

                var text = characters[index].GetString() ?? "";
                if (text.Length == 0) continue;
                var step = (end - start) / text.Length;
                for (var i = 0; i < text.Length; i++)
                {
                    if (text[i] == '[') insideTag = true;
                    timedCharacters.Add((insideTag ? ' ' : text[i], start + i * step, start + (i + 1) * step));
                    if (text[i] == ']') insideTag = false;
                }
            }

            var spoken = new string(timedCharacters.Select(item => item.Character).ToArray());
            var russian = SpeechNumbers.IsRussian(spoken);
            var cues = new List<MouthCue>();
            for (var index = 0; index < timedCharacters.Count;)
            {
                var item = timedCharacters[index];
                if (!char.IsAsciiDigit(item.Character))
                {
                    if (item.End > item.Start) cues.Add(new(item.Start, item.End, ToPose(item.Character)));
                    index++;
                    continue;
                }

                // Some alignments keep the original digits even though the audio speaks a number.
                // Keep the provider's timing for that whole number and spread its mouth shapes within it.
                var next = index + 1;
                var end = item.End;
                while (next < timedCharacters.Count && char.IsAsciiDigit(timedCharacters[next].Character) &&
                       timedCharacters[next].Start <= end + .12)
                {
                    end = Math.Max(end, timedCharacters[next].End);
                    next++;
                }
                var words = SpeechNumbers.Expand(spoken[index..next], russian, SpeechNumbers.IsFraction(spoken, index));
                AddCues(cues, words, item.Start, end);
                index = next;
            }
            if (cues.Any(cue => cue.Pose is not null)) return cues.OrderBy(cue => cue.Start).ToArray();
        }
        return [];
    }

    public static MouthCue[] Estimate(string text, double duration)
    {
        text = Regex.Replace(text, @"\[[^\]\r\n]*\]", "").Trim();
        if (text.Length == 0 || !double.IsFinite(duration) || duration <= 0) return [];
        var original = text;
        var russian = SpeechNumbers.IsRussian(original);
        text = SpeechNumbers.Digits.Replace(original,
            match => SpeechNumbers.Expand(match.Value, russian, SpeechNumbers.IsFraction(original, match.Index)));
        var cues = new List<MouthCue>(text.Length);
        AddCues(cues, text, 0, duration);
        return cues.ToArray();
    }

    private static void AddCues(List<MouthCue> cues, string text, double start, double end)
    {
        if (text.Length == 0 || end <= start) return;
        var step = (end - start) / text.Length;
        for (var i = 0; i < text.Length; i++)
            cues.Add(new(start + i * step, start + (i + 1) * step, ToPose(text[i])));
    }

    public static string? At(IReadOnlyList<MouthCue> cues, double seconds)
    {
        var lower = 0;
        var upper = cues.Count;
        while (lower < upper)
        {
            var midpoint = lower + (upper - lower) / 2;
            if (cues[midpoint].Start <= seconds) lower = midpoint + 1;
            else upper = midpoint;
        }
        return lower > 0 && seconds < cues[lower - 1].End ? cues[lower - 1].Pose : null;
    }

    private static bool TryArray(JsonElement parent, string name, out JsonElement value) =>
        parent.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Array;

    private static string? ToPose(char character) => char.ToLowerInvariant(character) switch
    {
        'м' or 'б' or 'п' or 'm' or 'b' or 'p' => "closed",
        'о' or 'у' or 'ю' or 'ё' or 'o' or 'u' or 'w' => "round",
        'а' or 'я' or 'э' or 'е' or 'и' or 'ы' or 'a' or 'e' or 'i' or 'y' => "wide",
        'ф' or 'в' or 'f' or 'v' => "lip",
        'л' or 'н' or 'д' or 'т' or 'l' or 'n' or 'd' or 't' => "tongue",
        _ when char.IsLetter(character) => "teeth",
        _ => null
    };
}
