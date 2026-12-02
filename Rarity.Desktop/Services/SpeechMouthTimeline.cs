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

            var cues = new List<MouthCue>();
            var insideTag = false;
            var count = Math.Min(characters.GetArrayLength(), Math.Min(starts.GetArrayLength(), ends.GetArrayLength()));
            for (var index = 0; index < count; index++)
            {
                if (characters[index].ValueKind != JsonValueKind.String ||
                    starts[index].ValueKind != JsonValueKind.Number || ends[index].ValueKind != JsonValueKind.Number ||
                    !starts[index].TryGetDouble(out var start) || !ends[index].TryGetDouble(out var end) ||
                    !double.IsFinite(start) || !double.IsFinite(end) || start < 0 || end <= start) continue;

                var text = characters[index].GetString() ?? "";
                string? pose = null;
                foreach (var character in text)
                {
                    if (character == '[') insideTag = true;
                    if (!insideTag) pose ??= ToPose(character);
                    if (character == ']') insideTag = false;
                }
                cues.Add(new(start, end, pose));
            }
            if (cues.Any(cue => cue.Pose is not null)) return cues.OrderBy(cue => cue.Start).ToArray();
        }
        return [];
    }

    public static MouthCue[] Estimate(string text, double duration)
    {
        text = Regex.Replace(text, @"\[[^\]\r\n]*\]", "").Trim();
        if (text.Length == 0 || !double.IsFinite(duration) || duration <= 0) return [];
        var step = duration / text.Length;
        return text.Select((character, index) => new MouthCue(index * step, (index + 1) * step, ToPose(character))).ToArray();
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
