using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rarity.Core.AI;

namespace Rarity.Desktop.Services;

internal sealed class EmptyVisionOutputLimitException : InvalidOperationException
{
    public EmptyVisionOutputLimitException() : base("The provider reached the token limit without returning visible text.") { }
}

/// <summary>LM Studio and external providers that implement the OpenAI-compatible API.</summary>
public sealed class OpenAiCompatibleProvider : IAiProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static readonly SemaphoreSlim LocalInferenceSlot = new(1, 1);
    private static readonly HttpClient Client = CreateSharedClient();
    private static readonly HttpClient VisionClient = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<IReadOnlyList<string>> GetModelsAsync(AiProviderEndpoint endpoint, CancellationToken cancellationToken)
    {
        using var timeout = CreateTimeout(endpoint, cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildEndpoint(endpoint.BaseUrl, "models"));
        AddApiKey(request, endpoint.ApiKey);
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        await EnsureSuccessAsync(response, timeout.Token).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return [];

        return data.EnumerateArray()
            .Select(item => item.TryGetProperty("id", out var id) ? id.GetString() : null)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .ToArray();
    }

    public async IAsyncEnumerable<string> CompleteAsync(
        AiCompletionRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var timeout = CreateTimeout(request.Endpoint, cancellationToken);
        var uri = BuildEndpoint(request.Endpoint.BaseUrl, "chat/completions");
        using var lease = await AcquireLocalSlotAsync(uri, timeout.Token).ConfigureAwait(false);
        var hasImage = request.Messages.Any(m => m.ImageUrl is not null);
        var localQwen = uri.IsLoopback && request.Model.Contains("qwen3", StringComparison.OrdinalIgnoreCase);
        var localVisionOrQwen = uri.IsLoopback && (hasImage || localQwen);
        var payload = new
        {
            model = request.Model,
            messages = BuildMessages(request.Messages, localQwen),
            temperature = request.Temperature,
            top_p = request.TopP,
            max_tokens = request.MaxTokens,
            stream = request.Streaming,
            reasoning_effort = localVisionOrQwen ? "none" : null,
            chat_template_kwargs = localVisionOrQwen ? new { enable_thinking = false } : null,
        };
        using var message = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json"),
        };
        AddApiKey(message, request.Endpoint.ApiKey);
        var client = hasImage ? VisionClient : Client;
        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        await EnsureSuccessAsync(response, timeout.Token).ConfigureAwait(false);

        if (!request.Streaming)
        {
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: timeout.Token).ConfigureAwait(false);
            var content = ReadContent(json.RootElement, delta: false);
            if (hasImage && string.IsNullOrWhiteSpace(content) &&
                json.RootElement.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0 && choices[0].TryGetProperty("finish_reason", out var reason) &&
                reason.ValueKind == JsonValueKind.String && reason.GetString() == "length")
                throw new EmptyVisionOutputLimitException();
            if (!string.IsNullOrEmpty(content)) yield return content;
            yield break;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]") yield break;
            string? chunk;
            try
            {
                using var json = JsonDocument.Parse(data);
                chunk = ReadContent(json.RootElement, delta: true);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException(UiText.L("The provider sent an invalid SSE frame.", "Провайдер прислал некорректный SSE-кадр."), ex);
            }
            if (!string.IsNullOrEmpty(chunk)) yield return chunk;
        }
    }

    public async Task<AiCompletionResult> CompleteWithToolsAsync(AiCompletionRequest request, CancellationToken cancellationToken)
    {
        using var timeout = CreateTimeout(request.Endpoint, cancellationToken);
        var uri = BuildEndpoint(request.Endpoint.BaseUrl, "chat/completions");
        using var lease = await AcquireLocalSlotAsync(uri, timeout.Token).ConfigureAwait(false);
        var localQwen = uri.IsLoopback && request.Model.Contains("qwen3", StringComparison.OrdinalIgnoreCase);
        var payload = new
        {
            model = request.Model,
            messages = BuildMessages(request.Messages, localQwen),
            temperature = request.Temperature,
            top_p = request.TopP,
            max_tokens = request.MaxTokens,
            stream = false,
            reasoning_effort = localQwen ? "none" : null,
            chat_template_kwargs = localQwen ? new { enable_thinking = false } : null,
            tools = request.Tools?.Select(t => new { type = "function", function = new { name = t.Name, description = t.Description, parameters = ParseSchema(t.ParametersJson) } }).ToArray(),
            tool_choice = request.Tools is { Count: > 0 } ? "auto" : null,
        };
        using var message = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json"),
        };
        AddApiKey(message, request.Endpoint.ApiKey);
        using var response = await Client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        await EnsureSuccessAsync(response, timeout.Token).ConfigureAwait(false);
        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(body, cancellationToken: timeout.Token).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            return new("", []);
        var msg = choices[0].GetProperty("message");
        var content = msg.TryGetProperty("content", out var contentEl) ? (contentEl.ValueKind == JsonValueKind.String ? contentEl.GetString() ?? "" : ReadContentFromParts(contentEl)) : "";
        var calls = new List<AiToolCall>();
        if (msg.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
            foreach (var call in toolCalls.EnumerateArray())
            {
                var function = call.GetProperty("function");
                var rawArguments = function.TryGetProperty("arguments", out var args)
                    ? args.ValueKind == JsonValueKind.String ? args.GetString() ?? "{}" : args.GetRawText()
                    : "{}";
                calls.Add(new AiToolCall(call.TryGetProperty("id", out var id) ? id.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N"),
                    function.GetProperty("name").GetString() ?? "", rawArguments));
            }
        return new(content, calls);
    }

    private static object[] BuildMessages(IReadOnlyList<AiMessage> messages, bool localQwen) => messages.Select((m, index) =>
    {
        if (m.ToolCalls is { Count: > 0 })
            return (object)new { role = m.Role, content = (string?)null, tool_calls = m.ToolCalls.Select(c => new { id = c.Id, type = "function", function = new { name = c.Name, arguments = c.ArgumentsJson } }).ToArray() };
        if (m.ToolCallId is not null) return new { role = "tool", tool_call_id = m.ToolCallId, content = m.Content };
        var text = localQwen && index == messages.Count - 1 && m.Role == "user" &&
            !m.Content.EndsWith("/no_think", StringComparison.Ordinal)
            ? m.Content + "\n/no_think" : m.Content;
        if (m.ImageUrl is not null) return new { role = m.Role, content = new object[]
        {
            new { type = "text", text },
            new { type = "image_url", image_url = new { url = m.ImageUrl } }
        }};
        return new { role = m.Role, content = text };
    }).ToArray();

    private static string ReadContentFromParts(JsonElement content) => content.ValueKind == JsonValueKind.Array
        ? string.Concat(content.EnumerateArray().Where(part => part.TryGetProperty("type", out var type) && type.GetString() == "text").Select(part => part.TryGetProperty("text", out var text) ? text.GetString() : ""))
        : "";

    private static JsonElement ParseSchema(string schema)
    {
        using var document = JsonDocument.Parse(schema);
        return document.RootElement.Clone();
    }

    private static string? ReadContent(JsonElement root, bool delta)
    {
        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            return null;
        var choice = choices[0];
        var propertyName = delta ? "delta" : "message";
        if (!choice.TryGetProperty(propertyName, out var item) || !item.TryGetProperty("content", out var content)) return null;
        if (content.ValueKind == JsonValueKind.String) return content.GetString();
        if (content.ValueKind != JsonValueKind.Array) return null;
        var parts = content.EnumerateArray()
            .Where(part => part.TryGetProperty("type", out var type) && type.GetString() == "text")
            .Select(part => part.TryGetProperty("text", out var text) ? text.GetString() : null)
            .Where(text => !string.IsNullOrEmpty(text));
        return string.Concat(parts);
    }

    private static async Task<IDisposable?> AcquireLocalSlotAsync(Uri endpoint, CancellationToken token)
    {
        if (!endpoint.IsLoopback) return null;
        await LocalInferenceSlot.WaitAsync(token).ConfigureAwait(false);
        return new LocalInferenceLease();
    }

    private sealed class LocalInferenceLease : IDisposable
    {
        public void Dispose() => LocalInferenceSlot.Release();
    }

    private static HttpClient CreateSharedClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Rarity-AI-Core/1.0");
        return client;
    }

    private static void AddApiKey(HttpRequestMessage request, string? apiKey)
    {
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    }

    private static CancellationTokenSource CreateTimeout(AiProviderEndpoint endpoint, CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(endpoint.TimeoutSeconds, 5, 600)));
        return timeout;
    }

    private static Uri BuildEndpoint(string baseUrl, string suffix)
    {
        var normalized = baseUrl.Trim().TrimEnd('/');
        foreach (var known in new[] { "/chat/completions", "/models" })
            if (normalized.EndsWith(known, StringComparison.OrdinalIgnoreCase))
                normalized = normalized[..^known.Length];
        return new Uri($"{normalized}/{suffix}", UriKind.Absolute);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (body.Length > 1200) body = body[..1200] + "…";
        throw new HttpRequestException(
            UiText.F($"AI-сервер вернул {(int)response.StatusCode} ({response.ReasonPhrase}). {body}", "The AI server returned {0} ({1}). {2}"),
            null,
            response.StatusCode);
    }
}
