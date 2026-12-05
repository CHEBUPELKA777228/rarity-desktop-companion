using System.Text.RegularExpressions;

namespace Rarity.Core.AI;

public enum AudioCommandKind
{
    Play, Pause, Stop, TogglePlayback, Next, Previous, PlaybackStatus,
    SetVolume, IncreaseVolume, DecreaseVolume, Mute, Unmute, VolumeStatus,
}

public readonly record struct AudioCommand(AudioCommandKind Kind, int Amount = 0, string Source = "", bool English = false)
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Prefix = @"^(?:(?:рарити|джарвис|rarity|jarvis)[,\s]+)?(?:(?:пожалуйста|please|можешь)[,\s]+)?";
    private const string End = @"(?:[,\s]+(?:пожалуйста|please))?[.!?]*$";
    private const string MediaObject = @"(?:[мп]узык[ау]|трек|песню|воспроизведение)";
    private const string SourceSuffix = @"(?:\s+(?:в|на|in|on)\s+(?<source>[\p{L}\p{Nd}][\p{L}\p{Nd} ._-]{0,62}?))?";
    private static readonly (AudioCommandKind Kind, Regex Pattern)[] Patterns =
    [
        (AudioCommandKind.SetVolume, Pattern(@"(?:(?:установи|выставь|поставь|сделай|измени)\s+громкость|громкость|set\s+(?:the\s+)?volume)\s+(?:(?:на|до|to)\s+)?(?<amount>[0-9]{1,3})(?:\s*(?:%|процент(?:а|ов)?|percent))?")),
        (AudioCommandKind.IncreaseVolume, Pattern(@"(?:громче|погромче|сделай\s+громче|прибавь(?:\s+(?:громкость|звук))?|(?:увеличь|подними)\s+громкость|(?:turn\s+(?:the\s+)?volume\s+up|volume\s+up|increase\s+(?:the\s+)?volume|louder))" + Delta)),
        (AudioCommandKind.DecreaseVolume, Pattern(@"(?:тише|потише|сделай\s+тише|убавь(?:\s+(?:громкость|звук))?|(?:уменьши|понизь|снизь)\s+громкость|(?:turn\s+(?:the\s+)?volume\s+down|volume\s+down|decrease\s+(?:the\s+)?volume|quieter))" + Delta)),
        (AudioCommandKind.Mute, Pattern(@"(?:выключи\s+звук|отключи\s+звук|приглуши\s+звук|без\s+звука|mute(?:\s+(?:the\s+)?(?:sound|audio))?|turn\s+off\s+(?:the\s+)?sound)")),
        (AudioCommandKind.Unmute, Pattern(@"(?:включи\s+звук|верни\s+звук|сними\s+приглушение|unmute(?:\s+(?:the\s+)?(?:sound|audio))?|turn\s+on\s+(?:the\s+)?sound)")),
        (AudioCommandKind.VolumeStatus, Pattern(@"(?:(?:какая|покажи|скажи)\s+(?:сейчас\s+)?громкость|(?:what(?:'s| is)\s+(?:the\s+)?|show\s+(?:the\s+)?)volume)")),
        (AudioCommandKind.Play, Pattern(@"(?:(?:включи|возобнови|запусти|продолжи)\s+" + MediaObject +
            @"|сними\s+с\s+паузы|(?:play|resume|start|turn\s+on)\s+(?:the\s+)?(?:music|playback)|turn\s+(?:the\s+)?music\s+on|resume\s+playing)" + SourceSuffix)),
        (AudioCommandKind.Pause, Pattern(@"(?:(?:выключи|отключи|приостанови|поставь\s+на\s+паузу)\s+" + MediaObject +
            @"|поставь\s+(?:" + MediaObject + @"\s+)?на\s+паузу|(?:нажми\s+)?пауз[ау]|приостанови|(?:pause|turn\s+off)\s+(?:the\s+)?(?:music|playback)|turn\s+(?:the\s+)?music\s+off|pause)" + SourceSuffix)),
        (AudioCommandKind.Stop, Pattern(@"(?:останови\s+" + MediaObject + @"|stop\s+(?:the\s+)?(?:music|playback))" + SourceSuffix)),
        (AudioCommandKind.TogglePlayback, Pattern(@"(?:плей\s*/\s*пауза|переключи\s+воспроизведение|play\s*/\s*pause|toggle\s+playback)" + SourceSuffix)),
        (AudioCommandKind.Next, Pattern(@"(?:(?:(?:включи|переключи\s+на)\s+)?следующ(?:ий|ую)\s+(?:трек|песню)|пропусти\s+трек|(?:skip|next)\s+(?:the\s+)?(?:track|song))" + SourceSuffix)),
        (AudioCommandKind.Previous, Pattern(@"(?:(?:(?:включи|верни|переключи\s+на)\s+)?предыдущ(?:ий|ую)\s+(?:трек|песню)|previous\s+(?:track|song))" + SourceSuffix)),
        (AudioCommandKind.PlaybackStatus, Pattern(@"(?:(?:скажи,?\s+)?(?:что\s+(?:сейчас\s+)?(?:играет|звучит)|(?:какой\s+(?:сейчас\s+)?трек|какая\s+(?:сейчас\s+)?песня|что\s+за\s+(?:трек|песня))(?:\s+(?:сейчас\s+)?(?:играет|звучит))?)|what(?:'s| is)\s+playing|what\s+(?:track|song)\s+is\s+playing)" + SourceSuffix)),
    ];
    private const string Delta = @"(?:\s+(?:на|by)\s+(?<amount>[0-9]{1,3})(?:\s*(?:%|процент(?:а|ов)?|percent))?)?";

    public static bool TryParse(string text, out AudioCommand command)
    {
        command = default;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 200) return false;
        text = text.Trim();
        foreach (var (kind, pattern) in Patterns)
        {
            var match = pattern.Match(text);
            if (!match.Success) continue;

            var amount = kind is AudioCommandKind.IncreaseVolume or AudioCommandKind.DecreaseVolume ? 10 : 0;
            if (match.Groups["amount"].Success &&
                (!int.TryParse(match.Groups["amount"].Value, out amount) || amount > 100)) return false;

            var source = match.Groups["source"].Value.Trim();
            command = new AudioCommand(kind, amount, source, !Regex.IsMatch(text, @"[А-Яа-яЁё]"));
            return true;
        }
        return false;
    }

    private static Regex Pattern(string command) => new(Prefix + command + End, Options);
}
