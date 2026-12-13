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
    private AiSettings _savedApi;
    private CancellationTokenSource? _activeRequest;
    private bool _initializing = true;
    private string _lastApiUrl = "";

    public AiSettingsWindow()
    {
        InitializeComponent();
        _settings = _store.Load();
        _savedApi = _settings with { Provider = AiProviderKind.Api };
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
        CloudScreenCaptureBox.IsChecked = (_settings with { Provider = AiProviderKind.Api }).CanSendScreenToApi();
        CloudComputerToolsBox.IsChecked = (_settings with { Provider = AiProviderKind.Api }).CanUseDesktopToolsWithApi();
        QuickPromptEnabledBox.IsChecked = _settings.QuickPromptEnabled;
        LanguageBox.SelectedIndex = DisplayPreferences.Current.Language == "ru" ? 1 : 0;
        ShowSpeechBubbleBox.IsChecked = DisplayPreferences.Current.ShowReplyBubble;
        OverGamesBox.IsChecked = DisplayPreferences.Current.OverGames;
        ConfirmFileWritesBox.IsChecked = _settings.ConfirmFileWrites;
        var allowedFolders = _settings.AllowedFolders ?? [];
        AllowedFoldersBox.Text = string.Join(Environment.NewLine, allowedFolders.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!));
        InitiativeLevelBox.SelectedItem = InitiativeLevelBox.Items.Cast<ComboBoxItem>().FirstOrDefault(x => (string)x.Tag == _settings.InitiativeLevel) ?? InitiativeLevelBox.Items[0];
        InitiativeCooldownBox.Text = _settings.InitiativeCooldownMinutes.ToString(CultureInfo.InvariantCulture);
        QuietStartBox.Text = _settings.QuietHoursStart.ToString(CultureInfo.InvariantCulture);
        QuietEndBox.Text = _settings.QuietHoursEnd.ToString(CultureInfo.InvariantCulture);
        InitiativeFullscreenBox.IsChecked = _settings.InitiativeDuringFullscreen;
        InitiativeGamesBox.IsChecked = _settings.BlockInitiativeDuringGames;
        InitializeSpeechSettings();
        SttPythonBox.Text = _settings.SttPythonPath;
        SttModelPathBox.Text = _settings.SttModelPath;
        _lastApiUrl = _settings.ApiBaseUrl.TrimEnd('/');
        BaseUrlBox.TextChanged += OnEndpointEdited;
        _initializing = false;
        UpdateSpeechPanels();
    }

    protected override void OnClosed(EventArgs e)
    {
        _activeRequest?.Cancel();
        _activeRequest?.Dispose();
        _activeRequest = null;
        _speechClosed = true;
        _speechRequest?.Cancel();
        base.OnClosed(e);
    }

    private void OnEndpointEdited(object sender, TextChangedEventArgs e)
    {
        if (_settings.Provider != AiProviderKind.Api) return;
        var url = BaseUrlBox.Text.Trim().TrimEnd('/');
        if (url == _lastApiUrl) return;
        _lastApiUrl = url;
        var original = url == _savedApi.ApiBaseUrl.TrimEnd('/');
        CloudScreenCaptureBox.IsChecked = original && _savedApi.CanSendScreenToApi();
        CloudComputerToolsBox.IsChecked = original && _savedApi.CanUseDesktopToolsWithApi();
        ApiKeyBox.Password = original ? _store.LoadApiKey() : "";
        SaveStatus.Text = UiText.L("Check the key and permissions for the new API.", "Проверь ключ и разрешения для нового API.");
    }

    private void OnDisplayChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing || !IsLoaded || LanguageBox.SelectedItem is not ComboBoxItem language) return;
        try
        {
            DisplayPreferences.Save(new((string)language.Tag, ShowSpeechBubbleBox.IsChecked == true, OverGamesBox.IsChecked == true));
            SaveStatus.Text = UiText.Current["DisplaySettingsSaved"];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _initializing = true;
            LanguageBox.SelectedIndex = DisplayPreferences.Current.Language == "ru" ? 1 : 0;
            ShowSpeechBubbleBox.IsChecked = DisplayPreferences.Current.ShowReplyBubble;
            OverGamesBox.IsChecked = DisplayPreferences.Current.OverGames;
            _initializing = false;
            SaveStatus.Text = UiText.L("Could not save display settings. ", "Не удалось сохранить настройки отображения. ") + ex.Message;
        }
    }

    private void OnProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        _settings = UpdateActiveEndpoint(_settings, BaseUrlBox.Text);
        var provider = SelectedProvider();
        _settings = _settings with { Provider = provider };
        BaseUrlBox.Text = provider == AiProviderKind.Local ? _settings.LocalBaseUrl : _settings.ApiBaseUrl;
        SaveStatus.Text = UiText.L("Unsaved changes", "Есть несохранённые изменения");
    }

    private async void OnLoadModels(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = ReadSettings();
            var requestCancellation = ReplaceActiveRequest(settings.TimeoutSeconds);
            SetBusy(true, UiText.L("Loading models…", "Запрашиваю список моделей…"));
            var models = await _provider.GetModelsAsync(CreateEndpoint(settings, ApiKeyBox.Password), requestCancellation.Token);
            var selected = ModelBox.Text;
            ModelBox.ItemsSource = models;
            ModelBox.Text = selected;
            StatusText.Text = models.Count == 0
                ? UiText.L("The server returned no models. Enter a model manually.", "Сервер ответил, но не вернул список моделей. Введи модель вручную.")
                : UiText.F($"Подключение работает. Найдено моделей: {models.Count}.", "Connected. Found {0} models.");
            SaveStatus.Text = UiText.L("Connection verified", "Подключение проверено");
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = UiText.L("Model lookup was canceled or timed out.", "Проверка моделей отменена или истекло время ожидания.");
            SaveStatus.Text = UiText.L("Request canceled", "Запрос остановлен");
        }
        catch (Exception ex)
        {
            StatusText.Text = DescribeError(ex);
            SaveStatus.Text = UiText.L("Could not load models", "Не удалось получить модели");
        }
        finally { FinishActiveRequest(); }
    }

    private async void OnTestConnection(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = ReadSettings();
            if (string.IsNullOrWhiteSpace(settings.Model)) throw new InvalidOperationException(UiText.L("Enter a model or load the model list.", "Укажи модель или загрузи список моделей."));
            var requestCancellation = ReplaceActiveRequest(settings.TimeoutSeconds);
            TestOutputBox.Clear();
            SetBusy(true, UiText.L("Sending a short test request…", "Отправляю короткий тестовый запрос…"));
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
            StatusText.Text = UiText.L("Request completed successfully.", "Запрос успешно выполнен.");
            SaveStatus.Text = UiText.L("Connection verified", "Подключение проверено");
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = UiText.L("The test was canceled or timed out.", "Тест отменён или превышено время ожидания.");
            SaveStatus.Text = UiText.L("Test canceled", "Тест остановлен");
        }
        catch (Exception ex)
        {
            StatusText.Text = DescribeError(ex);
            SaveStatus.Text = UiText.L("Connection test failed", "Проверка не пройдена");
        }
        finally { FinishActiveRequest(); }
    }

    private void OnCancelGeneration(object sender, RoutedEventArgs e) => _activeRequest?.Cancel();

    private void OnPersona(object sender, RoutedEventArgs e) => new PersonaEditorWindow { Owner = this }.ShowDialog();
    private void OnMemory(object sender, RoutedEventArgs e) => new MemoryManagerWindow { Owner = this }.ShowDialog();

    private void OnSave(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = ReadSpeechSettings(ReadSettings(), TtsEnabledBox.IsChecked == true);
            _store.Save(settings, ApiKeyBox.Password, TtsApiKeyBox.Password, CompatibleTtsApiKeyBox.Password);
            _settings = settings;
            _savedApi = settings with { Provider = AiProviderKind.Api };
            SaveStatus.Text = UiText.L("Settings saved", "Настройки сохранены");
            StatusText.Text = UiText.L("AI Core is ready. Use a test request to check the connection.", "AI Core готов. Подключение можно проверить тестовым запросом.");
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
            MaxTokens = ParseInt(MaxTokensBox.Text, UiText.L("Maximum tokens", "Максимум токенов")),
            ContextLength = ParseInt(ContextLengthBox.Text, UiText.L("Model context", "Контекст модели")),
            TimeoutSeconds = ParseInt(TimeoutBox.Text, UiText.L("Timeout", "Таймаут")),
            Streaming = StreamingBox.IsChecked == true,
            IncludeActiveWindow = ActiveWindowBox.IsChecked == true,
            AllowCharacterTools = CharacterToolsBox.IsChecked == true,
            AllowAnimationTools = AnimationToolsBox.IsChecked == true,
            AllowMovementTools = MovementToolsBox.IsChecked == true,
            AllowComputerTools = ComputerToolsBox.IsChecked == true,
            AllowScreenTools = ScreenToolsBox.IsChecked == true,
            QuickPromptEnabled = QuickPromptEnabledBox.IsChecked == true,
            ConfirmFileWrites = ConfirmFileWritesBox.IsChecked == true,
            AllowedFolders = AllowedFoldersBox.Text.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            InitiativeLevel = (InitiativeLevelBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Off",
            InitiativeCooldownMinutes = ParseInt(InitiativeCooldownBox.Text, UiText.L("Proactive message interval", "Интервал инициативы")),
            QuietHoursStart = ParseInt(QuietStartBox.Text, UiText.L("Quiet hours start", "Начало часов тишины")),
            QuietHoursEnd = ParseInt(QuietEndBox.Text, UiText.L("Quiet hours end", "Конец часов тишины")),
            InitiativeDuringFullscreen = InitiativeFullscreenBox.IsChecked == true,
            BlockInitiativeDuringGames = InitiativeGamesBox.IsChecked == true,
            SttPythonPath = SttPythonBox.Text.Trim(),
            SttModelPath = SttModelPathBox.Text.Trim(),
        };
        settings = settings with
        {
            CloudScreenCaptureUrl = CloudScreenCaptureBox.IsChecked == true ? settings.ApiBaseUrl : null,
            CloudComputerToolsUrl = CloudComputerToolsBox.IsChecked == true ? settings.ApiBaseUrl : null,
        };
        ValidateSettings(settings, ApiKeyBox.Password);
        return settings;
    }

    private static void ValidateSettings(AiSettings settings, string apiKey)
    {
        if (!Uri.TryCreate(settings.ActiveBaseUrl.TrimEnd('/'), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidOperationException(UiText.L("The URL must start with http:// or https:// and must not include credentials.", "URL должен начинаться с http:// или https:// и не содержать логин или пароль."));
        if (settings.Provider == AiProviderKind.Api && uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback)
            throw new InvalidOperationException(UiText.L("External APIs require HTTPS. HTTP is allowed for localhost.", "Для внешнего API нужен HTTPS. HTTP разрешён только для localhost."));
        if (settings.Temperature is < 0 or > 2) throw new InvalidOperationException(UiText.L("Temperature must be between 0 and 2.", "Temperature должен быть от 0 до 2."));
        if (settings.TopP is <= 0 or > 1) throw new InvalidOperationException(UiText.L("Top P must be greater than 0 and at most 1.", "Top P должен быть больше 0 и не больше 1."));
        if (settings.MaxTokens is < 1 or > 8192) throw new InvalidOperationException(UiText.L("Maximum tokens must be between 1 and 8,192.", "Максимум токенов должен быть от 1 до 8 192."));
        if (settings.ContextLength is < 512 or > 131_072) throw new InvalidOperationException(UiText.L("Context must be between 512 and 131,072 tokens.", "Контекст должен быть от 512 до 131 072 токенов."));
        if (settings.MaxTokens + 256 > settings.ContextLength) throw new InvalidOperationException(UiText.L("Leave at least 256 context tokens for system instructions and history beyond the maximum reply length.", "Оставь в контексте минимум 256 токенов для системной инструкции и истории сверх максимального ответа."));
        if (settings.TimeoutSeconds is < 5 or > 600) throw new InvalidOperationException(UiText.L("Timeout must be between 5 and 600 seconds.", "Таймаут должен быть от 5 до 600 секунд."));
        if (settings.InitiativeCooldownMinutes is < 15 or > 10080) throw new InvalidOperationException(UiText.L("The proactive message interval must be between 15 and 10,080 minutes.", "Интервал инициативы должен быть от 15 до 10 080 минут."));
        if (settings.QuietHoursStart is < 0 or > 23 || settings.QuietHoursEnd is < 0 or > 23) throw new InvalidOperationException(UiText.L("Quiet hours must use hours from 0 to 23.", "Часы тишины должны быть от 0 до 23."));
        if (settings.Provider == AiProviderKind.Api && string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException(UiText.L("Enter the API provider’s API key.", "Для API-провайдера укажи API-ключ."));
    }

    private static string DescribeError(Exception error) => error switch
    {
        HttpRequestException http when http.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
            UiText.L("The server rejected the request. Check the API key and permissions.", "Сервер отклонил запрос. Проверь API-ключ и права доступа."),
        HttpRequestException http when http.StatusCode == HttpStatusCode.NotFound =>
            UiText.L("Endpoint not found. Enter the API base URL, such as https://server/v1.", "Эндпоинт не найден. Укажи базовый URL API, например https://server/v1."),
        HttpRequestException http when http.StatusCode.HasValue => http.Message,
        HttpRequestException => UiText.L("Could not reach the AI server. Check the URL, LM Studio, and your network.", "Не удалось связаться с AI-сервером. Проверь URL, запуск LM Studio и сеть."),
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

    private void SelectProvider(AiProviderKind provider) => ProviderBox.SelectedIndex = provider == AiProviderKind.Local ? 0 : 1;

    private static double ParseDouble(string value, string label) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)
            ? parsed
            : throw new InvalidOperationException(UiText.F($"Некорректное значение {label}.", "Invalid value for {0}."));

    private static int ParseInt(string value, string label) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new InvalidOperationException(UiText.F($"Некорректное значение «{label}».", "Invalid value for “{0}.”"));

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
