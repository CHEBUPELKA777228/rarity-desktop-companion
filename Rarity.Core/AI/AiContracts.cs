namespace Rarity.Core.AI;

/// <summary>Source used for OpenAI-compatible inference.</summary>
public enum AiProviderKind
{
    Local,
    Api,
}

public enum TtsProviderKind
{
    OpenAiCompatible,
    ElevenLabs,
    CosyVoice,
}

public enum TtsMode { Local, Cloud }

public sealed record TtsProfile(TtsProviderKind Provider, string BaseUrl, string Model, string Voice,
    double Speed = 1, double Volume = 1);

/// <summary>Persistable AI Core configuration. Secrets are deliberately excluded.</summary>
public sealed record AiSettings
{
    public AiProviderKind Provider { get; init; } = AiProviderKind.Local;
    public string LocalBaseUrl { get; init; } = "http://127.0.0.1:1234/v1";
    public string ApiBaseUrl { get; init; } = "https://api.openai.com/v1";
    public string Model { get; init; } = "";
    public double Temperature { get; init; } = 0.7;
    public double TopP { get; init; } = 1.0;
    public int MaxTokens { get; init; } = 512;
    public int ContextLength { get; init; } = 8192;
    public bool Streaming { get; init; } = true;
    public int TimeoutSeconds { get; init; } = 120;
    public bool TtsEnabled { get; init; }
    public TtsMode? TtsMode { get; init; }
    public TtsProfile? LocalTtsProfile { get; init; }
    public TtsProfile? CloudTtsProfile { get; init; }
    public TtsProviderKind TtsProvider { get; init; } = TtsProviderKind.ElevenLabs;
    public string TtsBaseUrl { get; init; } = "https://api.elevenlabs.io/v1";
    public string TtsModel { get; init; } = "eleven_multilingual_v2";
    public string TtsVoice { get; init; } = "alloy";
    public string CosyVoiceRoot { get; init; } = "";
    public bool RvcEnabled { get; init; } = true;
    public string RvcModelPath { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Rarity.pth");
    public string RvcIndexPath { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "rarity-voice.index");
    public string RvcPythonPath { get; init; } = "";
    public double RvcIndexRate { get; init; } = 0.75;
    public double TtsSpeed { get; init; } = 1.0;
    public double TtsVolume { get; init; } = 1.0;
    public string SttPythonPath { get; init; } = "python";
    public string SttModelPath { get; init; } = "";
    public bool IncludeActiveWindow { get; init; }
    public bool AllowCharacterTools { get; init; }
    public bool AllowAnimationTools { get; init; }
    public bool AllowMovementTools { get; init; }
    public bool AllowComputerTools { get; init; } = true;
    public bool AllowScreenTools { get; init; } = true;
    public string? CloudScreenCaptureUrl { get; init; }
    public string? CloudComputerToolsUrl { get; init; }
    public bool ConfirmFileWrites { get; init; }
    public bool QuickPromptEnabled { get; init; } = true;
    public bool ShowSpeechBubble { get; init; } = true;
    public string[] AllowedFolders { get; init; } = [
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")];
    public string InitiativeLevel { get; init; } = "Off";
    public int InitiativeCooldownMinutes { get; init; } = 240;
    public int QuietHoursStart { get; init; } = 23;
    public int QuietHoursEnd { get; init; } = 8;
    public bool InitiativeDuringFullscreen { get; init; }
    public bool BlockInitiativeDuringGames { get; init; } = true;

    public string ActiveBaseUrl => Provider == AiProviderKind.Local ? LocalBaseUrl : ApiBaseUrl;

    public bool CanSendScreenToApi() => AllowsApiEndpoint(CloudScreenCaptureUrl);
    public bool CanUseDesktopToolsWithApi() => AllowsApiEndpoint(CloudComputerToolsUrl);

    private bool AllowsApiEndpoint(string? approvedUrl) => Provider == AiProviderKind.Api &&
        Uri.TryCreate(ApiBaseUrl, UriKind.Absolute, out var endpoint) && endpoint.Scheme == Uri.UriSchemeHttps &&
        string.IsNullOrEmpty(endpoint.UserInfo) &&
        string.Equals(ApiBaseUrl.TrimEnd('/'), approvedUrl?.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}

/// <summary>A message passed to a compatible chat-completions provider.</summary>
public sealed record AiMessage(string Role, string Content, string? ToolCallId = null, IReadOnlyList<AiToolCall>? ToolCalls = null, string? ImageUrl = null);
public sealed record AiToolDefinition(string Name, string Description, string ParametersJson);
public sealed record AiToolCall(string Id, string Name, string ArgumentsJson);
public sealed record AiCompletionResult(string Content, IReadOnlyList<AiToolCall> ToolCalls);

/// <summary>Provider details required for one inference call.</summary>
public sealed record AiProviderEndpoint(string BaseUrl, string? ApiKey, int TimeoutSeconds);

/// <summary>One compatible chat-completions request.</summary>
public sealed record AiCompletionRequest(
    AiProviderEndpoint Endpoint,
    string Model,
    IReadOnlyList<AiMessage> Messages,
    double Temperature,
    double TopP,
    int MaxTokens,
    bool Streaming,
    IReadOnlyList<AiToolDefinition>? Tools = null);

/// <summary>Provider-independent contract used by future dialogue features.</summary>
public interface IAiProvider
{
    Task<IReadOnlyList<string>> GetModelsAsync(AiProviderEndpoint endpoint, CancellationToken cancellationToken);

    IAsyncEnumerable<string> CompleteAsync(AiCompletionRequest request, CancellationToken cancellationToken);

    Task<AiCompletionResult> CompleteWithToolsAsync(AiCompletionRequest request, CancellationToken cancellationToken);
}
