using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Rarity.Core.AI;
using Rarity.Desktop.Services;

namespace Rarity.Desktop.Windows;

public partial class AiSettingsWindow
{
    private readonly Dictionary<TtsProviderKind, TtsProfile> _cloudDrafts = [];
    private CancellationTokenSource? _speechRequest;
    private bool _speechClosed;
    private TtsProviderKind _cloudMethod;
    private bool _switchingCloudMethod;

    private TtsMode SelectedSpeechMode => TtsModeBox.SelectedIndex == 0 ? TtsMode.Local : TtsMode.Cloud;
    private TtsProviderKind SelectedCloudMethod => TtsProviderBox.SelectedIndex == 1
        ? TtsProviderKind.OpenAiCompatible : TtsProviderKind.ElevenLabs;

    private void InitializeSpeechSettings()
    {
        var local = SpeechProfiles.Profile(_settings, TtsMode.Local);
        var cloud = SpeechProfiles.Profile(_settings, TtsMode.Cloud);
        TtsEnabledBox.IsChecked = _settings.TtsEnabled;
        TtsModeBox.SelectedIndex = SpeechProfiles.Mode(_settings) == TtsMode.Local ? 0 : 1;
        LocalTtsMethodBox.SelectedIndex = local.Provider == TtsProviderKind.OpenAiCompatible ? 1 : 0;
        LocalTtsUrlBox.Text = local.BaseUrl;
        LocalTtsModelBox.Text = local.Model;
        LocalTtsVoiceBox.Text = local.Voice;
        LocalTtsSpeedBox.Text = NumberText(local.Speed);
        LocalTtsVolumeBox.Text = NumberText(local.Volume);
        CosyVoiceRootBox.Text = _settings.CosyVoiceRoot;
        RvcEnabledBox.IsChecked = _settings.RvcEnabled;
        RvcModelPathBox.Text = _settings.RvcModelPath;
        RvcIndexPathBox.Text = _settings.RvcIndexPath;
        RvcPythonPathBox.Text = string.IsNullOrWhiteSpace(_settings.RvcPythonPath)
            ? RvcWorker.DefaultPythonPath(_settings.CosyVoiceRoot) : _settings.RvcPythonPath;
        RvcIndexRateBox.Text = NumberText(_settings.RvcIndexRate);
        UpdateRvcPanel();
        TtsApiKeyBox.Password = _store.LoadTtsApiKey();
        CompatibleTtsApiKeyBox.Password = _store.LoadCompatibleTtsApiKey();
        if (CompatibleTtsApiKeyBox.Password.Length == 0 && _settings.TtsMode is null &&
            cloud.Provider == TtsProviderKind.OpenAiCompatible && AiSettingsStore.CanReuseAiKey(_settings))
            CompatibleTtsApiKeyBox.Password = ApiKeyBox.Password;
        TtsProviderBox.SelectedIndex = cloud.Provider == TtsProviderKind.OpenAiCompatible ? 1 : 0;
        _cloudMethod = SelectedCloudMethod;
        ShowCloudProfile(cloud);
    }

    private static string NumberText(double value) => value.ToString(CultureInfo.CurrentCulture);

    private static double ReadSpeechNumber(string text, string label, double fallback, bool validate)
    {
        if ((double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) ||
             double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value)) &&
            double.IsFinite(value)) return value;
        if (!validate) return fallback;
        throw new InvalidOperationException(UiText.F($"Проверь значение поля «{label}».", "Check the value for “{0}.”"));
    }

    private TtsProfile ReadLocalProfile(bool validate)
    {
        var previous = SpeechProfiles.Profile(_settings, TtsMode.Local);
        return new(LocalTtsMethodBox.SelectedIndex == 1 ? TtsProviderKind.OpenAiCompatible : TtsProviderKind.CosyVoice,
            LocalTtsUrlBox.Text.Trim(), LocalTtsModelBox.Text.Trim(), LocalTtsVoiceBox.Text.Trim(),
            ReadSpeechNumber(LocalTtsSpeedBox.Text, UiText.L("Speed", "Скорость"), previous.Speed, validate),
            ReadSpeechNumber(LocalTtsVolumeBox.Text, UiText.L("Volume", "Громкость"), previous.Volume, validate));
    }

    private TtsProfile ReadCloudProfile(TtsProviderKind method, bool validate)
    {
        var previous = SpeechProfiles.Profile(_settings, TtsMode.Cloud);
        var speedSupported = SpeechProfiles.SpeedSupported(new AiSettings { TtsProvider = method, TtsModel = TtsModelBox.Text.Trim() });
        return new(method, TtsUrlBox.Text.Trim(), TtsModelBox.Text.Trim(),
            (TtsVoiceBox.SelectedItem as TtsService.Voice)?.VoiceId ?? TtsVoiceBox.Text.Trim(),
            speedSupported ? ReadSpeechNumber(TtsSpeedBox.Text, UiText.L("Speed", "Скорость"), previous.Speed, validate) : 1,
            ReadSpeechNumber(TtsVolumeBox.Text, UiText.L("Volume", "Громкость"), previous.Volume, validate));
    }

    private void ShowCloudProfile(TtsProfile profile)
    {
        TtsUrlBox.Text = profile.BaseUrl;
        TtsModelBox.Text = profile.Model;
        TtsVoiceBox.ItemsSource = null;
        TtsVoiceBox.Text = profile.Voice;
        TtsSpeedBox.Text = NumberText(profile.Speed);
        TtsVolumeBox.Text = NumberText(profile.Volume);
    }

    private void OnTtsSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing || _switchingCloudMethod) return;
        if (ReferenceEquals(sender, TtsProviderBox) && _cloudMethod != SelectedCloudMethod)
        {
            _cloudDrafts[_cloudMethod] = ReadCloudProfile(_cloudMethod, false);
            _cloudMethod = SelectedCloudMethod;
            _switchingCloudMethod = true;
            ShowCloudProfile(_cloudDrafts.GetValueOrDefault(_cloudMethod) ??
                (_cloudMethod == TtsProviderKind.ElevenLabs ? SpeechProfiles.DefaultCloud :
                    new(TtsProviderKind.OpenAiCompatible, "", "", "")));
            _switchingCloudMethod = false;
        }
        if (ReferenceEquals(sender, TtsModeBox) || ReferenceEquals(sender, TtsProviderBox) || ReferenceEquals(sender, LocalTtsMethodBox))
            SpeechStatus.Text = "";
        UpdateSpeechPanels();
    }

    private void UpdateSpeechPanels()
    {
        var local = SelectedSpeechMode == TtsMode.Local;
        var eleven = SelectedCloudMethod == TtsProviderKind.ElevenLabs;
        var cosy = LocalTtsMethodBox.SelectedIndex == 0;
        LocalTtsPanel.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
        CloudTtsPanel.Visibility = local ? Visibility.Collapsed : Visibility.Visible;
        CosyVoicePanel.Visibility = cosy ? Visibility.Visible : Visibility.Collapsed;
        LocalTtsServerPanel.Visibility = cosy ? Visibility.Collapsed : Visibility.Visible;
        ElevenTtsKeyPanel.Visibility = LoadTtsVoicesButton.Visibility = eleven ? Visibility.Visible : Visibility.Collapsed;
        CompatibleTtsKeyPanel.Visibility = eleven ? Visibility.Collapsed : Visibility.Visible;
        CloudSpeedPanel.Visibility = eleven && TtsModelBox.Text.Trim().Equals("eleven_v4", StringComparison.OrdinalIgnoreCase)
            ? Visibility.Collapsed : Visibility.Visible;
        CloudSpeedLabel.Text = eleven ? UiText.L("Speed (0.7–1.2)", "Скорость (0,7–1,2)") : UiText.Current["Speed0254"];
    }

    private void OnChooseCosyVoice(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = UiText.L("Choose the CosyVoice folder", "Выбери папку CosyVoice") };
        if (Directory.Exists(CosyVoiceRootBox.Text.Trim())) dialog.InitialDirectory = CosyVoiceRootBox.Text.Trim();
        if (dialog.ShowDialog(this) == true) CosyVoiceRootBox.Text = dialog.FolderName;
    }

    private void OnRvcEnabledChanged(object sender, RoutedEventArgs e) => UpdateRvcPanel();

    private void UpdateRvcPanel() => RvcFieldsPanel.IsEnabled = RvcEnabledBox.IsChecked == true;

    private void OnChooseRvcPython(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = UiText.L("Choose Python for RVC", "Выбери Python для RVC"),
            Filter = "python.exe|python.exe|Executables (*.exe)|*.exe" };
        if (File.Exists(RvcPythonPathBox.Text.Trim())) dialog.InitialDirectory = Path.GetDirectoryName(RvcPythonPathBox.Text.Trim());
        if (dialog.ShowDialog(this) == true) RvcPythonPathBox.Text = dialog.FileName;
    }

    private void OnChooseRvcModel(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = UiText.L("Choose an RVC model", "Выбери модель RVC"),
            Filter = "RVC model (*.pth)|*.pth|All files (*.*)|*.*", CheckFileExists = true };
        if (File.Exists(RvcModelPathBox.Text.Trim())) dialog.InitialDirectory = Path.GetDirectoryName(RvcModelPathBox.Text.Trim());
        if (dialog.ShowDialog(this) == true) RvcModelPathBox.Text = dialog.FileName;
    }

    private void OnChooseRvcIndex(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = UiText.L("Choose an RVC feature index", "Выбери индекс RVC"),
            Filter = "RVC index (*.index)|*.index|All files (*.*)|*.*", CheckFileExists = true };
        if (File.Exists(RvcIndexPathBox.Text.Trim())) dialog.InitialDirectory = Path.GetDirectoryName(RvcIndexPathBox.Text.Trim());
        if (dialog.ShowDialog(this) == true) RvcIndexPathBox.Text = dialog.FileName;
    }

    private AiSettings ReadSpeechSettings(AiSettings basis, bool enabled)
    {
        var mode = SelectedSpeechMode;
        var settings = SpeechProfiles.Apply(basis with
        {
            TtsEnabled = enabled,
            CosyVoiceRoot = CosyVoiceRootBox.Text.Trim(),
            RvcEnabled = RvcEnabledBox.IsChecked == true,
            RvcModelPath = RvcModelPathBox.Text.Trim(),
            RvcIndexPath = RvcIndexPathBox.Text.Trim(),
            RvcPythonPath = RvcPythonPathBox.Text.Trim(),
            RvcIndexRate = ReadSpeechNumber(RvcIndexRateBox.Text, UiText.L("RVC index strength", "Сила индекса RVC"), basis.RvcIndexRate, mode == TtsMode.Local && enabled)
        },
            mode, ReadLocalProfile(mode == TtsMode.Local), ReadCloudProfile(SelectedCloudMethod, mode == TtsMode.Cloud));
        SpeechProfiles.Validate(settings, EditedSpeechKey(settings), checkConfiguration: enabled);
        return settings;
    }

    private string? EditedSpeechKey(AiSettings settings) => settings.TtsProvider switch
    {
        TtsProviderKind.ElevenLabs => TtsApiKeyBox.Password,
        TtsProviderKind.OpenAiCompatible when settings.TtsMode == TtsMode.Cloud => CompatibleTtsApiKeyBox.Password,
        _ => null
    };

    private async void OnTestSpeech(object sender, RoutedEventArgs e)
    {
        if (_speechRequest is not null) return;
        try
        {
            var settings = ReadSpeechSettings(_settings, enabled: true);
            await RunSpeechCheckAsync(UiText.L("Generating and playing the test phrase…", "Синтезирую и воспроизвожу пробную фразу…"),
                async token =>
                {
                    using var voice = new TtsService();
                    var phrase = UiText.L("Hello! This is a speech synthesis test. One, two, three.", "Привет! Проверяем синтез речи. Один, два, три.");
                    if (settings.TtsVolume == 0)
                        throw new InvalidOperationException(UiText.L("Set the volume above zero to hear the test.", "Подними громкость выше нуля, чтобы услышать тест."));
                    await voice.SpeakAsync(phrase, settings, EditedSpeechKey(settings), token);
                    return UiText.L("Test phrase generated and played.", "Пробная фраза синтезирована и воспроизведена.");
                });
        }
        catch (Exception ex) { SpeechStatus.Text = DescribeSpeechError(ex); }
    }

    private async void OnLoadTtsVoices(object sender, RoutedEventArgs e)
    {
        if (_speechRequest is not null) return;
        try
        {
            SpeechProfiles.ValidateEndpoint(TtsMode.Cloud, TtsUrlBox.Text.Trim());
            if (string.IsNullOrWhiteSpace(TtsApiKeyBox.Password))
                throw new InvalidOperationException(UiText.L("Enter the ElevenLabs API key.", "Введи API-ключ ElevenLabs."));
            var previous = ReadCloudProfile(TtsProviderKind.ElevenLabs, false).Voice;
            await RunSpeechCheckAsync(UiText.L("Loading ElevenLabs voices…", "Загружаю голоса ElevenLabs…"), async token =>
            {
                var voices = await TtsService.GetElevenLabsVoicesAsync(TtsUrlBox.Text, TtsApiKeyBox.Password, token);
                token.ThrowIfCancellationRequested();
                TtsVoiceBox.ItemsSource = voices;
                TtsVoiceBox.DisplayMemberPath = nameof(TtsService.Voice.Name);
                TtsVoiceBox.SelectedValuePath = nameof(TtsService.Voice.VoiceId);
                TtsVoiceBox.SelectedValue = previous;
                if (TtsVoiceBox.SelectedItem is null) TtsVoiceBox.Text = previous;
                return voices.Count == 0 ? UiText.L("The account returned no voices.", "В аккаунте не найдено голосов.") :
                    UiText.F($"Загружено голосов: {voices.Count}.", "Loaded {0} voices.");
            });
        }
        catch (Exception ex) { SpeechStatus.Text = DescribeSpeechError(ex); }
    }

    private async Task RunSpeechCheckAsync(string pending, Func<CancellationToken, Task<string>> check)
    {
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Clamp(_settings.TimeoutSeconds, 5, 600)));
        _speechRequest = request;
        SetSpeechBusy(true);
        SpeechStatus.Text = pending;
        try
        {
            var message = await check(request.Token);
            if (!_speechClosed) SpeechStatus.Text = message;
        }
        catch (OperationCanceledException)
        {
            if (!_speechClosed) SpeechStatus.Text = UiText.L("The test was stopped or timed out.", "Тест остановлен или истекло время ожидания.");
        }
        catch (Exception ex)
        {
            if (!_speechClosed) SpeechStatus.Text = DescribeSpeechError(ex);
        }
        finally
        {
            _speechRequest = null;
            if (!_speechClosed) SetSpeechBusy(false);
        }
    }

    private void OnStopSpeech(object sender, RoutedEventArgs e) => _speechRequest?.Cancel();

    private void OnSaveSpeech(object sender, RoutedEventArgs e)
    {
        try
        {
            var live = ReadSpeechSettings(_store.Load(), TtsEnabledBox.IsChecked == true);
            _store.SaveSpeech(live, TtsApiKeyBox.Password, CompatibleTtsApiKeyBox.Password);
            _settings = SpeechProfiles.Apply(_settings with
            {
                TtsEnabled = live.TtsEnabled,
                CosyVoiceRoot = live.CosyVoiceRoot,
                RvcEnabled = live.RvcEnabled,
                RvcModelPath = live.RvcModelPath,
                RvcIndexPath = live.RvcIndexPath,
                RvcPythonPath = live.RvcPythonPath,
                RvcIndexRate = live.RvcIndexRate
            }, SpeechProfiles.Mode(live), live.LocalTtsProfile!, live.CloudTtsProfile!);
            SpeechStatus.Text = UiText.L("Speech settings saved.", "Настройки синтеза сохранены.");
        }
        catch (Exception ex) { SpeechStatus.Text = DescribeSpeechError(ex); }
    }

    private void SetSpeechBusy(bool busy)
    {
        TtsModeBox.IsEnabled = LocalTtsPanel.IsEnabled = CloudTtsPanel.IsEnabled = TestTtsButton.IsEnabled = SaveTtsButton.IsEnabled = !busy;
        StopTtsButton.IsEnabled = busy;
    }

    private static string DescribeSpeechError(Exception error) => error is HttpRequestException { StatusCode: null }
        ? UiText.L("Could not reach the voice server. Check its URL and that it is running.", "Не удалось связаться с сервером синтеза. Проверь адрес и запуск сервера.")
        : DescribeError(error);
}
