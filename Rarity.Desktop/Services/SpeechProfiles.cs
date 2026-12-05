using System.Net;
using Rarity.Core.AI;

namespace Rarity.Desktop.Services;

internal static class SpeechProfiles
{
    internal static readonly TtsProfile DefaultLocal = new(TtsProviderKind.CosyVoice, "http://127.0.0.1:8000/v1", "", "alloy");
    internal static readonly TtsProfile DefaultCloud = new(TtsProviderKind.ElevenLabs, "https://api.elevenlabs.io/v1", "eleven_multilingual_v2", "");

    internal static TtsMode Mode(AiSettings settings) => settings.TtsMode ?? (settings.TtsProvider switch
    {
        TtsProviderKind.CosyVoice => TtsMode.Local,
        TtsProviderKind.OpenAiCompatible when
            Uri.TryCreate(SpeechUrl(settings), UriKind.Absolute, out var endpoint) && IsLocal(endpoint) => TtsMode.Local,
        _ => TtsMode.Cloud
    });

    internal static TtsProfile Profile(AiSettings settings, TtsMode mode)
    {
        var stored = mode == TtsMode.Local ? settings.LocalTtsProfile : settings.CloudTtsProfile;
        if (stored is not null) return stored;
        if (mode != Mode(settings)) return mode == TtsMode.Local ? DefaultLocal : DefaultCloud;
        return new(settings.TtsProvider,
            settings.TtsProvider == TtsProviderKind.CosyVoice ? DefaultLocal.BaseUrl : SpeechUrl(settings),
            settings.TtsModel, settings.TtsVoice, settings.TtsSpeed, settings.TtsVolume);
    }

    internal static AiSettings Apply(AiSettings settings, TtsMode mode, TtsProfile local, TtsProfile cloud)
    {
        var active = mode == TtsMode.Local ? local : cloud;
        return settings with
        {
            TtsMode = mode, LocalTtsProfile = local, CloudTtsProfile = cloud,
            TtsProvider = active.Provider, TtsBaseUrl = active.BaseUrl, TtsModel = active.Model,
            TtsVoice = active.Voice, TtsSpeed = active.Speed, TtsVolume = active.Volume
        };
    }

    internal static string SpeechUrl(AiSettings settings) => settings.TtsMode is null && string.IsNullOrWhiteSpace(settings.TtsBaseUrl) &&
        settings.TtsProvider == TtsProviderKind.OpenAiCompatible ? settings.ActiveBaseUrl : settings.TtsBaseUrl;

    internal static bool IsLocal(Uri uri)
    {
        if (uri.IsLoopback) return true;
        if (!IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var address)) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 ? bytes[0] == 10 || bytes[0] == 192 && bytes[1] == 168 ||
            bytes[0] == 172 && bytes[1] is >= 16 and <= 31 || bytes[0] == 169 && bytes[1] == 254 :
            address.IsIPv6LinkLocal || (bytes[0] & 0xFE) == 0xFC;
    }

    internal static bool SpeedSupported(AiSettings settings) => settings.TtsProvider != TtsProviderKind.ElevenLabs ||
        !settings.TtsModel.Equals("eleven_v4", StringComparison.OrdinalIgnoreCase);

    internal static void Validate(AiSettings settings, string? key, bool checkConfiguration)
    {
        if (!double.IsFinite(settings.TtsVolume) || settings.TtsVolume is < 0 or > 1)
            throw new InvalidOperationException(UiText.L("Volume must be between 0 and 1.", "Громкость должна быть от 0 до 1."));
        if (!double.IsFinite(settings.TtsSpeed) || settings.TtsSpeed is < .25 or > 4)
            throw new InvalidOperationException(UiText.L("Speed must be between 0.25 and 4.", "Скорость должна быть от 0,25 до 4."));
        if (settings.TtsProvider == TtsProviderKind.ElevenLabs && SpeedSupported(settings) && settings.TtsSpeed is < .7 or > 1.2)
            throw new InvalidOperationException(UiText.L("ElevenLabs speed must be between 0.7 and 1.2.", "Для ElevenLabs скорость должна быть от 0,7 до 1,2."));
        if (!checkConfiguration) return;
        if (settings.TtsProvider == TtsProviderKind.CosyVoice)
        {
            CosyVoiceWorker.ValidateRoot(settings.CosyVoiceRoot);
            if (Mode(settings) == TtsMode.Local && settings.RvcEnabled) RvcWorker.ValidateSettings(settings);
            return;
        }
        ValidateEndpoint(Mode(settings), SpeechUrl(settings));
        if (string.IsNullOrWhiteSpace(settings.TtsModel) || string.IsNullOrWhiteSpace(settings.TtsVoice))
            throw new InvalidOperationException(UiText.L("Choose a model and voice for synthesis.", "Укажи модель и голос для синтеза."));
        if (settings.TtsProvider == TtsProviderKind.ElevenLabs && string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException(UiText.L("Enter the ElevenLabs API key.", "Введи API-ключ ElevenLabs."));
        if (Mode(settings) == TtsMode.Local && settings.RvcEnabled) RvcWorker.ValidateSettings(settings);
    }

    internal static void ValidateEndpoint(TtsMode mode, string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(url.UserInfo) || !string.IsNullOrEmpty(url.Query) || !string.IsNullOrEmpty(url.Fragment))
            throw new InvalidOperationException(UiText.L("Enter the base URL of the voice API.", "Укажи базовый адрес API синтеза."));
        if (mode == TtsMode.Local && !IsLocal(url))
            throw new InvalidOperationException(UiText.L("Use localhost or a private IP address for a local voice server.", "Для локального сервера укажи localhost или IP в локальной сети."));
        if (mode == TtsMode.Cloud && url.Scheme != "https")
            throw new InvalidOperationException(UiText.L("Cloud speech requires an HTTPS URL.", "Для облачного синтеза нужен адрес HTTPS."));
    }
}
