using System.IO;
using System.Text.Json;
using Rarity.Desktop.Services;

namespace Rarity.Desktop.Localization;

internal sealed record DisplayPreferences(string Language, bool ShowReplyBubble, bool OverGames = false)
{
    private static readonly string SettingsFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rarity", "display.json");
    internal static DisplayPreferences Current { get; private set; } = Load();
    internal static event Action? Changed;

    internal static void Save(DisplayPreferences settings)
    {
        settings = Normalize(settings);
        if (settings == Current) return;
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
        var temporary = SettingsFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(settings));
            File.Move(temporary, SettingsFile, overwrite: true);
        }
        finally { File.Delete(temporary); }
        var languageChanged = Current.Language != settings.Language;
        Current = settings;
        if (languageChanged) UiText.ApplyLanguage();
        Changed?.Invoke();
    }

    private static DisplayPreferences Load()
    {
        try
        {
            if (File.Exists(SettingsFile) &&
                JsonSerializer.Deserialize<DisplayPreferences>(File.ReadAllBytes(SettingsFile)) is { } stored)
                return Normalize(stored);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return new("en", new AiSettingsStore().Load().ShowSpeechBubble);
    }

    private static DisplayPreferences Normalize(DisplayPreferences settings) =>
        settings with { Language = settings.Language == "ru" ? "ru" : "en" };
}
