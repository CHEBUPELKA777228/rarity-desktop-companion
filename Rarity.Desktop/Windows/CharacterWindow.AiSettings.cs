using System.Windows;
using Rarity.Desktop.Services;

namespace Rarity.Desktop.Windows;

public partial class CharacterWindow
{
    private AiSettingsWindow? _aiSettingsWindow;
    private readonly TtsService _ttsService = new();

    private Task SpeakAiTextAsync(string text, CancellationToken cancellation)
    {
        var store = new Rarity.Desktop.Services.AiSettingsStore();
        var settings = store.Load();
        var key = store.GetSpeechKey(settings);
        if (settings.TtsProvider == Rarity.Core.AI.TtsProviderKind.CosyVoice)
            text = DialogueWindow.StripAudioTags(text, plainVoice: true);
        return _ttsService.SpeakAsync(text, settings, key, cancellation);
    }

    private void OnOpenAiSettings(object sender, RoutedEventArgs e) => OpenAiSettings();

    internal void OpenAiSettings()
    {
        if (_aiSettingsWindow is { IsVisible: true })
        {
            _aiSettingsWindow.Activate();
            return;
        }

        _aiSettingsWindow = new AiSettingsWindow
        {
            Topmost = false,
            Owner = _dialogue is { IsVisible: true } dialogue ? dialogue : null,
            WindowStartupLocation = _dialogue is { IsVisible: true } ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
        };
        _aiSettingsWindow.Closed += (_, _) => _aiSettingsWindow = null;
        _aiSettingsWindow.Show();
    }
}
