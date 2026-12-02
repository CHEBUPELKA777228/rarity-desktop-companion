using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using Rarity.Core.AI;
using Rarity.Desktop.Services;

namespace Rarity.Desktop.Windows;

public partial class AiSettingsWindow : Window
{
    private readonly AiSettingsStore _store = new();
    private readonly IAiProvider _provider = new OpenAiCompatibleProvider();
    private AiSettings _settings;
    private CancellationTokenSource? _activeRequest;
    private bool _initializing = true;

    public AiSettingsWindow()
    {
        InitializeComponent();
        _settings = _store.Load();
        SelectProvider(_settings.Provider);
        BaseUrlBox.Text = _settings.ActiveBaseUrl;
        ModelBox.Text = _settings.Model;
        ApiKeyBox.Password = _store.LoadApiKey();
        TemperatureBox.Text = _settings.Temperature.ToString(CultureInfo.InvariantCulture);
        TopPBox.Text = _settings.TopP.ToString(CultureInfo.InvariantCulture);
        MaxTokensBox.Text = _settings.MaxTokens.ToString(CultureInfo.InvariantCulture);
        ContextLengthBox.Text = _settings.ContextLength.ToString(CultureInfo.InvariantCulture);
        TimeoutBox.Text = _settings.TimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        StreamingBox.IsChecked = _settings.Streaming;
        ActiveWindowBox.IsChecked = _settings.IncludeActiveWindow;
        CharacterToolsBox.IsChecked = _settings.AllowCharacterTools;
        AnimationToolsBox.IsChecked = _settings.AllowAnimationTools;
        MovementToolsBox.IsChecked = _settings.AllowMovementTools;
        ComputerToolsBox.IsChecked = _settings.AllowComputerTools;
        ScreenToolsBox.IsChecked = _settings.AllowScreenTools;
        QuickPromptEnabledBox.IsChecked = _settings.QuickPromptEnabled;
        ShowSpeechBubbleBox.IsChecked = _settings.ShowSpeechBubble;
        ConfirmFileWritesBox.IsChecked = _settings.ConfirmFileWrites;
        var allowedFolders = _settings.AllowedFolders ?? [];
        if (allowedFolders.Length == 0)
            allowedFolders = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } profile ? Path.Combine(profile, "Downloads") : ""
            }.Where(Directory.Exists).ToArray();
        AllowedFoldersBox.Text = string.Join(Environment.NewLine, allowedFolders.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!));
        InitiativeLevelBox.SelectedItem = InitiativeLevelBox.Items.Cast<ComboBoxItem>().FirstOrDefault(x => (string)x.Tag == _settings.InitiativeLevel) ?? InitiativeLevelBox.Items[0];
        InitiativeCooldownBox.Text = _settings.InitiativeCooldownMinutes.ToString(CultureInfo.InvariantCulture);
        QuietStartBox.Text = _settings.QuietHoursStart.ToString(CultureInfo.InvariantCulture);
        QuietEndBox.Text = _settings.QuietHoursEnd.ToString(CultureInfo.InvariantCulture);
        InitiativeFullscreenBox.IsChecked = _settings.InitiativeDuringFullscreen;
        InitiativeGamesBox.IsChecked = _settings.BlockInitiativeDuringGames;
        TtsEnabledBox.IsChecked = _settings.TtsEnabled;
        TtsProviderBox.SelectedItem = TtsProviderBox.Items.Cast<ComboBoxItem>().FirstOrDefault(x => (string)x.Tag == _settings.TtsProvider.ToString()) ?? TtsProviderBox.Items[0];
        TtsApiKeyBox.Password = _store.LoadTtsApiKey();
        TtsUrlBox.Text = _settings.TtsBaseUrl;
        TtsModelBox.Text = _settings.TtsModel;
        TtsVoiceBox.Text = _settings.TtsVoice;
        TtsSpeedBox.Text = _settings.TtsSpeed.ToString(CultureInfo.InvariantCulture);
        TtsVolumeBox.Text = _settings.TtsVolume.ToString(CultureInfo.InvariantCulture);
        SttPythonBox.Text = _settings.SttPythonPath;
        SttModelPathBox.Text = _settings.SttModelPath;
        _initializing = false;
    }

    protected override void OnClosed(EventArgs e)
    {
        _activeRequest?.Cancel();
        _activeRequest?.Dispose();
        _activeRequest = null;
        base.OnClosed(e);
    }

    private void OnProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || !IsLoaded) return;
        _settings = UpdateActiveEndpoint(_settings, BaseUrlBox.Text);
        var provider = SelectedProvider();
        SelectProvider(provider);
        BaseUrlBox.Text = provider == AiProviderKind.Local ? _settings.LocalBaseUrl : _settings.ApiBaseUrl;
        SaveStatus.Text = "Есть несохранённые изменения";
    }

    private async void OnLoadModels(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = ReadSettings();
            var requestCancellation = ReplaceActiveRequest(settings.TimeoutSeconds);
            SetBusy(true, "Запрашиваю список моделей…");
            var models = await _provider.GetModelsAsync(CreateEndpoint(settings, ApiKeyBox.Password), requestCancellation.Token);
            var selected = ModelBox.Text;
            ModelBox.ItemsSource = models;
            ModelBox.Text = selected;
            StatusText.Text = models.Count == 0
                ? "Сервер ответил, но не вернул список моделей. Введи модель вручную."
                : $"Подключение работает. Найдено моделей: {models.Count}.";
            SaveStatus.Text = "Подключение проверено";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Проверка моделей отменена или истекло время ожидания.";
            SaveStatus.Text = "Запрос остановлен";
        }
        catch (Exception ex)
        {
            StatusText.Text = DescribeError(ex);
            SaveStatus.Text = "Не удалось получить модели";
        }
        finally { FinishActiveRequest(); }
    }

    private async void OnTestConnection(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = ReadSettings();
            if (string.IsNullOrWhiteSpace(settings.Model)) throw new InvalidOperationException("Укажи модель или загрузи список моделей.");
            var requestCancellation = ReplaceActiveRequest(settings.TimeoutSeconds);
            TestOutputBox.Clear();
            SetBusy(true, "Отправляю короткий тестовый запрос…");
            var request = new AiCompletionRequest(
                CreateEndpoint(settings, ApiKeyBox.Password),
                settings.Model,
                [new AiMessage("user", "Reply with exactly: Connection is working.")],
                settings.Temperature,
                settings.TopP,
                Math.Min(settings.MaxTokens, 32),
                settings.Streaming);
            await foreach (var chunk in _provider.CompleteAsync(request, requestCancellation.Token))
                TestOutputBox.AppendText(chunk);
            StatusText.Text = "Запрос успешно выполнен.";
            SaveStatus.Text = "Подключение проверено";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Тест отменён или превышено время ожидания.";
            SaveStatus.Text = "Тест остановлен";
        }
        catch (Exception ex)
        {
            StatusText.Text = DescribeError(ex);
            SaveStatus.Text = "Проверка не пройдена";
        }
        finally { FinishActiveRequest(); }
    }

    private void OnCancelGeneration(object sender, RoutedEventArgs e) => _activeRequest?.Cancel();

    private void OnPersona(object sender, RoutedEventArgs e) => new PersonaEditorWindow { Owner = this }.ShowDialog();
    private void OnMemory(object sender, RoutedEventArgs e) => new MemoryManagerWindow { Owner = this }.ShowDialog();

    private async void OnLoadTtsVoices(object sender, RoutedEventArgs e)
    {
        if (SelectedTtsProvider() != TtsProviderKind.ElevenLabs) { StatusText.Text="Список голосов доступен для ElevenLabs."; return; }
        if (string.IsNullOrWhiteSpace(TtsApiKeyBox.Password)) { StatusText.Text="Введи ElevenLabs API-ключ в поле выше."; return; }
        try
        {
            var previous=TtsVoiceBox.Text;
            var voices=await TtsService.GetElevenLabsVoicesAsync(TtsUrlBox.Text,TtsApiKeyBox.Password,CancellationToken.None);
            TtsVoiceBox.ItemsSource=voices; TtsVoiceBox.DisplayMemberPath=nameof(TtsService.Voice.Name); TtsVoiceBox.SelectedValuePath=nameof(TtsService.Voice.VoiceId);
            TtsVoiceBox.SelectedValue=previous;
            if(TtsVoiceBox.SelectedItem is null)TtsVoiceBox.Text=previous;
            StatusText.Text=voices.Count==0?"ElevenLabs ответил, но список голосов пуст.":$"Получено голосов ElevenLabs: {voices.Count}. Выбери нужный голос.";
        }
        catch(Exception ex){StatusText.Text="Не удалось получить голоса ElevenLabs: "+DescribeError(ex);}
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = ReadSettings();
            _store.Save(settings, ApiKeyBox.Password, TtsApiKeyBox.Password);
            _settings = settings;
            SaveStatus.Text = "Настройки сохранены";
            StatusText.Text = "AI Core готов. Подключение можно проверить тестовым запросом.";
        }
        catch (Exception ex)
        {
            SaveStatus.Text = DescribeError(ex);
        }
    }

    private AiSettings ReadSettings()
    {
        var settings = UpdateActiveEndpoint(_settings, BaseUrlBox.Text) with
        {
            Provider = SelectedProvider(),
            Model = ModelBox.Text.Trim(),
            Temperature = ParseDouble(TemperatureBox.Text, "Temperature"),
            TopP = ParseDouble(TopPBox.Text, "Top P"),
            MaxTokens = ParseInt(MaxTokensBox.Text, "Максимум токенов"),
            ContextLength = ParseInt(ContextLengthBox.Text, "Контекст модели"),
            TimeoutSeconds = ParseInt(TimeoutBox.Text, "Таймаут"),
            Streaming = StreamingBox.IsChecked == true,
            IncludeActiveWindow = ActiveWindowBox.IsChecked == true,
            AllowCharacterTools = CharacterToolsBox.IsChecked == true,
            AllowAnimationTools = AnimationToolsBox.IsChecked == true,
            AllowMovementTools = MovementToolsBox.IsChecked == true,
            AllowComputerTools = ComputerToolsBox.IsChecked == true,
            AllowScreenTools = ScreenToolsBox.IsChecked == true,
            QuickPromptEnabled = QuickPromptEnabledBox.IsChecked == true,
            ShowSpeechBubble = ShowSpeechBubbleBox.IsChecked == true,
            ConfirmFileWrites = ConfirmFileWritesBox.IsChecked == true,
            AllowedFolders = AllowedFoldersBox.Text.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            InitiativeLevel = (InitiativeLevelBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Off",
            InitiativeCooldownMinutes = ParseInt(InitiativeCooldownBox.Text, "Интервал инициативы"),
            QuietHoursStart = ParseInt(QuietStartBox.Text, "Начало часов тишины"),
            QuietHoursEnd = ParseInt(QuietEndBox.Text, "Конец часов тишины"),
            InitiativeDuringFullscreen = InitiativeFullscreenBox.IsChecked == true,
            BlockInitiativeDuringGames = InitiativeGamesBox.IsChecked == true,
            TtsEnabled = TtsEnabledBox.IsChecked == true,
            TtsProvider = SelectedTtsProvider(),
            TtsBaseUrl = TtsUrlBox.Text.Trim(),
            TtsModel = TtsModelBox.Text.Trim(),
            TtsVoice = (TtsVoiceBox.SelectedItem as TtsService.Voice)?.VoiceId ?? TtsVoiceBox.Text.Trim(),
            TtsSpeed = ParseDouble(TtsSpeedBox.Text, "Скорость TTS"),
            TtsVolume = ParseDouble(TtsVolumeBox.Text, "Громкость TTS"),
            SttPythonPath = SttPythonBox.Text.Trim(),
            SttModelPath = SttModelPathBox.Text.Trim(),
        };
        ValidateSettings(settings, ApiKeyBox.Password, TtsApiKeyBox.Password);
        return settings;
    }

    private static void ValidateSettings(AiSettings settings, string apiKey, string ttsApiKey)
    {
        if (!Uri.TryCreate(settings.ActiveBaseUrl.TrimEnd('/'), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidOperationException("URL должен начинаться с http:// или https:// и не содержать логин или пароль.");
        if (settings.Provider == AiProviderKind.Api && uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback)
            throw new InvalidOperationException("Для внешнего API нужен HTTPS. HTTP разрешён только для localhost.");
        if (settings.Temperature is < 0 or > 2) throw new InvalidOperationException("Temperature должен быть от 0 до 2.");
        if (settings.TopP is <= 0 or > 1) throw new InvalidOperationException("Top P должен быть больше 0 и не больше 1.");
        if (settings.MaxTokens is < 1 or > 8192) throw new InvalidOperationException("Максимум токенов должен быть от 1 до 8 192.");
        if (settings.ContextLength is < 512 or > 131_072) throw new InvalidOperationException("Контекст должен быть от 512 до 131 072 токенов.");
        if (settings.MaxTokens + 256 > settings.ContextLength) throw new InvalidOperationException("Оставь в контексте минимум 256 токенов для системной инструкции и истории сверх максимального ответа.");
        if (settings.TimeoutSeconds is < 5 or > 600) throw new InvalidOperationException("Таймаут должен быть от 5 до 600 секунд.");
        if (settings.InitiativeCooldownMinutes is < 15 or > 10080) throw new InvalidOperationException("Интервал инициативы должен быть от 15 до 10 080 минут.");
        if (settings.QuietHoursStart is < 0 or > 23 || settings.QuietHoursEnd is < 0 or > 23) throw new InvalidOperationException("Часы тишины должны быть от 0 до 23.");
        if (settings.TtsProvider == TtsProviderKind.OpenAiCompatible && (settings.TtsSpeed is < .25 or > 4)) throw new InvalidOperationException("Скорость TTS должна быть от 0.25 до 4.");
        if (settings.TtsVolume is < 0 or > 1) throw new InvalidOperationException("Громкость TTS должна быть от 0 до 1.");
        if (settings.TtsEnabled)
        {
            if (settings.TtsProvider == TtsProviderKind.ElevenLabs && (!Uri.TryCreate(settings.TtsBaseUrl.TrimEnd('/'), UriKind.Absolute, out var elevenTtsUri) || elevenTtsUri.Scheme != Uri.UriSchemeHttps))
                throw new InvalidOperationException("Для ElevenLabs укажи URL с HTTPS.");
            if (settings.TtsProvider == TtsProviderKind.OpenAiCompatible && (!Uri.TryCreate(settings.TtsBaseUrl.TrimEnd('/'), UriKind.Absolute, out var openAiTtsUri) || openAiTtsUri.Scheme is not ("http" or "https")))
                throw new InvalidOperationException("Для TTS укажи URL с http:// или https://.");
            if (string.IsNullOrWhiteSpace(settings.TtsModel) || string.IsNullOrWhiteSpace(settings.TtsVoice))
                throw new InvalidOperationException("Укажи модель и голос для TTS.");
            if(settings.TtsProvider==TtsProviderKind.ElevenLabs&&string.IsNullOrWhiteSpace(ttsApiKey))throw new InvalidOperationException("Введи ElevenLabs API-ключ.");
            if(settings.TtsProvider==TtsProviderKind.ElevenLabs&&!settings.TtsModel.Equals("eleven_v4",StringComparison.OrdinalIgnoreCase)&&(settings.TtsSpeed is <.7 or >1.2))throw new InvalidOperationException("Для ElevenLabs скорость должна быть от 0.7 до 1.2.");
        }
        if (settings.Provider == AiProviderKind.Api && string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("Для API-провайдера укажи API-ключ.");
    }

    private static string DescribeError(Exception error) => error switch
    {
        HttpRequestException http when http.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
            "Сервер отклонил запрос. Проверь API-ключ и права доступа.",
        HttpRequestException http when http.StatusCode == HttpStatusCode.NotFound =>
            "Эндпоинт не найден. Укажи базовый URL API, например https://server/v1.",
        HttpRequestException http when http.StatusCode.HasValue => http.Message,
        HttpRequestException => "Не удалось связаться с AI-сервером. Проверь URL, запуск LM Studio и сеть.",
        _ => error.Message,
    };

    private static AiProviderEndpoint CreateEndpoint(AiSettings settings, string apiKey) =>
        new(settings.ActiveBaseUrl, settings.Provider == AiProviderKind.Api ? apiKey : null, settings.TimeoutSeconds);

    private AiSettings UpdateActiveEndpoint(AiSettings settings, string endpoint) => settings.Provider == AiProviderKind.Local
        ? settings with { LocalBaseUrl = endpoint.Trim() }
        : settings with { ApiBaseUrl = endpoint.Trim() };

    private AiProviderKind SelectedProvider() => (ProviderBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "Api"
        ? AiProviderKind.Api
        : AiProviderKind.Local;

    private TtsProviderKind SelectedTtsProvider() => (TtsProviderBox.SelectedItem as ComboBoxItem)?.Tag?.ToString()=="ElevenLabs" ? TtsProviderKind.ElevenLabs : TtsProviderKind.OpenAiCompatible;

    private void SelectProvider(AiProviderKind provider) => ProviderBox.SelectedIndex = provider == AiProviderKind.Local ? 0 : 1;

    private static double ParseDouble(string value, string label) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)
            ? parsed
            : throw new InvalidOperationException($"Некорректное значение {label}.");

    private static int ParseInt(string value, string label) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new InvalidOperationException($"Некорректное значение «{label}».");

    private void SetBusy(bool busy, string? status = null)
    {
        LoadModelsButton.IsEnabled = !busy;
        TestButton.IsEnabled = !busy;
        CancelGenerationButton.IsEnabled = busy && _activeRequest is not null;
        if (status is not null) StatusText.Text = status;
    }

    private CancellationTokenSource ReplaceActiveRequest(int timeoutSeconds)
    {
        _activeRequest?.Cancel();
        _activeRequest?.Dispose();
        _activeRequest = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        return _activeRequest;
    }

    private void FinishActiveRequest()
    {
        _activeRequest?.Dispose();
        _activeRequest = null;
        SetBusy(false);
    }
}
