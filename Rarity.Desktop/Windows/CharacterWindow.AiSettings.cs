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
        var key = settings.TtsProvider == Rarity.Core.AI.TtsProviderKind.ElevenLabs
            ? store.LoadTtsApiKey()
            : settings.Provider == Rarity.Core.AI.AiProviderKind.Api ? store.LoadApiKey() : null;
        return _ttsService.SpeakAsync(text, settings, key, cancellation);
    }

    private void OnOpenAiSettings(object sender, RoutedEventArgs e)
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
