using System.Text.Json;
using System.Text.RegularExpressions;
using Rarity.Core.AI;

namespace Rarity.Desktop.Services;

internal static class VoiceActions
{
    internal static string? Intent(string text)
    {
        var s = Regex.Replace(text.Trim(), @"(?i)^(?:(?:рарити|джарвис|jarvis|rarity|please|пожалуйста|можешь|hey|can you|could you|would you)[, ]+)+", "");
        if (Regex.IsMatch(s, @"(?i)^поставь (?:видео )?(?:на (?:ютубе|youtube) )?на паузу(?: видео)?(?: на (?:ютубе|youtube))?[.! ]*$")) return "media_control";
        if (Regex.IsMatch(s, @"(?i)^(?:включи|воспроизведи|поставь|play|watch)\s+.*(?:youtube\.com/|youtu\.be/|\byoutube\b|\bют[ьюу]+б[еа]?\b)")) return "youtube_play";
        if (YouTubePlayer.HasSession && Regex.IsMatch(s, @"(?i)^(следующий трек|следующее видео|next track|next video)[.! ]*$")) return "youtube_next";
        if (Regex.IsMatch(s, @"(?i)^(найди|поищи|открой|search|find|включи|play|покажи)\b.*\b(youtube|ютуб[еа]?|ютьюб[еа]?)\b")) return "youtube_search";
        if (Regex.IsMatch(s, @"(?i)^(открой|open|launch)\b.*\b(вкладк\w*|tab)\b")) return "open_tab";
        if (Regex.IsMatch(s, @"(?i)^(прокрути|пролистай|scroll)\s+(?:окно|в окне|window)\s+")) return "window_scroll";
        if (Regex.IsMatch(s, @"(?i)^(введи в окне|type in (?:the )?window)\b")) return "window_text";
        if (Regex.IsMatch(s, @"(?i)^(перетащи|drag|наведи|перемести|move)\b.*\b(окне|окна|window)\b"))
            return Regex.IsMatch(s, @"(?i)^(перетащи|drag)\b") ? "window_drag" : "window_pointer";
        if (Regex.IsMatch(s, @"(?i)^(smile|look (?:happy|sad|worried|curious|neutral)|be (?:happy|sad|worried|curious|neutral)|смени выражение|покажи эмоцию|вырази|set expression|улыбнись|нахмурься|загрусти)\b")) return "change_expression";
        if (Regex.IsMatch(s, @"(?i)^(проиграй анимацию|покажи анимацию|play (?:the )?animation|do a head tilt)\b")) return "play_animation";
        if (Regex.IsMatch(s, @"(?i)^(поставь видео на паузу|продолжи видео|следующее видео|предыдущее видео|pause (?:the )?video|resume (?:the )?video|next video|previous video)[.! ]*$")) return "media_control";
        return null;
    }

    internal static AiToolDefinition Definition(string name)
    {
        var fields = name switch
        {
            "open_tab" => new[] { "url" },
            "youtube_search" or "youtube_play" => ["query"],
            "youtube_next" => [],
            "media_control" => ["action"],
            "window_scroll" => ["title", "delta"],
            "window_text" => ["title", "text"],
            "window_pointer" => ["title", "x", "y"],
            "window_drag" => ["title", "x", "y", "to_x", "to_y"],
            "change_expression" or "play_animation" => ["name"],
            _ => throw new ArgumentException(nameof(name))
        };
        object Schema(string field) => field switch
        {
            "name" when name == "change_expression" => new { type = "string", @enum = new[] { "happy", "sad", "neutral", "worried", "curious" } },
            "delta" => new { type = "integer", @enum = new[] { -360, 360 } },
            "action" => new { type = "string", @enum = new[] { "pause", "resume", "next", "previous" } },
            "x" or "y" or "to_x" or "to_y" => new { type = "integer", minimum = 0, maximum = 1000 },
            _ => new { type = "string", minLength = 1, maxLength = 500 }
        };
        return new(name, name == "change_expression" ? "Set the pet facial expression. Map synonyms to an available emotion." : name == "play_animation" ? "Play a named available body clip." : "Only explicit user targets. Exact window title, client coordinates 0..1000. HTTPS URL only. youtube_search opens results; youtube_play selects a video and checks playback; youtube_next selects the next video in the current player.",
            JsonSerializer.Serialize(new { type = "object", properties = fields.ToDictionary(k => k, Schema), required = fields, additionalProperties = false }));
    }

    internal static bool Valid(AiToolCall call, string user)
    {
        if (Intent(user) != call.Name || !AiToolRegistry.TryReadArgs(call.ArgumentsJson, out var args)) return false;
        using var schema = JsonDocument.Parse(Definition(call.Name).ParametersJson);
        var props = schema.RootElement.GetProperty("properties");
        if (args.EnumerateObject().Count() != props.EnumerateObject().Count()) return false;
        foreach (var p in props.EnumerateObject())
        {
            if (!args.TryGetProperty(p.Name, out var v)) return false;
            if (p.Value.GetProperty("type").GetString() == "integer")
            {
                if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var n)) return false;
                if (p.Name == "delta" ? n is not (360 or -360) : n is < 0 or > 1000) return false;
                continue;
            }
            if (v.ValueKind != JsonValueKind.String || v.GetString() is not { Length: > 0 and <= 500 } s ||
                s.Trim() != s || s.Any(char.IsControl)) return false;
            if (p.Name == "action" && s != MediaAction(user)) return false;
            if (p.Name == "title" && !user.Contains(s, StringComparison.OrdinalIgnoreCase)) return false;
            if (p.Name == "url" && (!user.Contains(s, StringComparison.OrdinalIgnoreCase) || !Uri.TryCreate(s, UriKind.Absolute, out var uri) ||
                uri.Scheme != "https" || uri.UserInfo != "" || uri.IsLoopback || uri.HostNameType != UriHostNameType.Dns || !uri.Host.Contains('.') || !uri.IsDefaultPort)) return false;
        }
        return true;
    }
    static string MediaAction(string text) => Regex.IsMatch(text, "(?i)предыдущее|previous") ? "previous" :
        Regex.IsMatch(text, "(?i)следующее|next") ? "next" : Regex.IsMatch(text, "(?i)продолжи|resume") ? "resume" : "pause";

    internal static AiToolCall? Parse(string text)
    {
        if (Intent(text) is not { } name) return null;
        AiToolCall Make(object data) => new(Guid.NewGuid().ToString("N"), name, JsonSerializer.Serialize(data));
        var s = Regex.Replace(text.Trim(), @"(?i)^(?:(?:рарити|джарвис|jarvis|rarity|please|пожалуйста|можешь|hey|can you|could you|would you)[, ]+)+", "");
        if (name == "media_control") return Make(new { action = MediaAction(s) });
        if (name == "open_tab")
        {
            var urls = Regex.Matches(s, @"(?i)\bhttps?://\S+");
            if (urls.Count != 1) return null;
            var url = urls[0].Value;
            return url.Length == 0 ? null : Make(new { url });
        }
        if (name == "youtube_next") return Make(new {});
        if (name == "youtube_play")
        {
            var target = Regex.Replace(s, @"(?i)^(?:включи|воспроизведи|поставь|play|watch)\s+", "");
            if (target.Contains("://"))
            {
                var links = Regex.Matches(target, @"(?i)https?://\S+");
                if (links.Count != 1 || YouTubePlayer.IdFromUrl(links[0].Value) is null) return null;
                target = links[0].Value;
            }
            else target = Regex.Replace(target, @"(?i)(?:^|\s+)(?:(?:на|on)\s+)?(?:youtube|ютубе?|ютьюбе?)\b\s*", " ");
            return Make(new {query=target.Trim()});
        }
        if (name == "youtube_search")
        {
            var query = Regex.Replace(s, @"(?i)^(?:рарити|джарвис|jarvis|rarity|please|пожалуйста|можешь|hey|can you|could you|would you)[, ]+|^(?:найди|поищи|открой|search|find|включи|play|покажи)\s+|\b(?:на |on )?(?:youtube|ютуб[еа]?|ютьюб[еа]?)\b", "").Trim(' ', ':', ',');
            return query.Length == 0 ? null : Make(new { query });
        }
        if (name is "change_expression" or "play_animation")
        {
            var key = s.TrimEnd('.', '!', '?').Split(' ')[^1].ToLowerInvariant();
            return Make(new { name = key switch { "улыбнись" or "радость" or "smile" => "happy", "загрусти" or "грусть" => "sad", "нахмурься" => "curious", "тревога" => "worried", _ => key } });
        }
        if (name == "window_scroll")
        {
            var scroll = Regex.Match(s, @"(?i)^(?:прокрути|пролистай|scroll)\s+(?:окно|в окне|window)\s+(.+?)\s+(вверх|вниз|up|down)[.!]?$");
            if (!scroll.Success) return null;
            var direction = scroll.Groups[2].Value.ToLowerInvariant();
            return Make(new { title = scroll.Groups[1].Value.Trim('«', '»', '"'), delta = direction is "up" or "вверх" ? 360 : -360 });
        }
        if (name == "window_text")
        {
            var input = Regex.Match(s, @"(?i)^(?:введи в окне|type in (?:the )?window)\s+([^:\r\n]+): (.+)$");
            return input.Success ? Make(new { title = input.Groups[1].Value.Trim(), text = input.Groups[2].Value }) : null;
        }
        var match = Regex.Match(s, @"(?i)\b(?:окне|окна|(?:the )?window)\s+[«""]?(?<title>.+?)[»""]?\s+(?:из |from |в |to )?(\d{1,4})[, ]+(\d{1,4})(?:\s+(?:в |to )?(\d{1,4})[, ]+(\d{1,4}))?$");
        if (!match.Success || match.Groups[3].Success != (name == "window_drag")) return null;
        int N(int i) => int.TryParse(match.Groups[i].Value, out var n) ? n : -1;
        var title = match.Groups["title"].Value;
        return name == "window_drag" ? Make(new { title, x = N(1), y = N(2), to_x = N(3), to_y = N(4) }) : Make(new { title, x = N(1), y = N(2) });
    }

    internal static async Task<string> Choose(string text, string state, AiProviderEndpoint endpoint, string model,
        IAiProvider provider, Func<AiToolCall, CancellationToken, Task<string>> host, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(endpoint.TimeoutSeconds, 5, 30)));
        var name = Intent(text)!;
        if (name is not ("change_expression" or "play_animation")) return UiText.L("Specify the target and what to do.", "Уточни цель и параметры команды.");
        token.ThrowIfCancellationRequested();
        var observed = await host(new("observe", "get_character_state", "{}"), budget.Token);
        if (observed.StartsWith("Denied:") || observed.StartsWith("User declined") || observed.StartsWith("Action failed:")) return observed;
        budget.Token.ThrowIfCancellationRequested();
        var faces = Regex.Match(observed, @"faces: ([^;\r\n]+)").Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var available = name == "change_expression" ? faces.Intersect(new[] { "happy", "sad", "neutral", "worried", "curious" }).ToArray() :
            Regex.Match(observed, @"animations: ([^;\r\n]+)").Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (available.Length == 0) return UiText.L("No animations are available.", "Нет доступных анимаций.");
        var context = JsonSerializer.Serialize(new { error = "unknown_asset_alias", available, tool = name });
        var request = new AiCompletionRequest(endpoint, model, [new("system", "Select one listed ID for this request. Return only the ID. If uncertain return unknown. Data: " + context), new("user", text)], 0, 1, 512, true);
        var answer = new System.Text.StringBuilder();
        try
        {
            await foreach (var chunk in provider.CompleteAsync(request, budget.Token).ConfigureAwait(false))
            {
                if (answer.Length + chunk.Length > 100) return UiText.L("Could not select an animation.", "Не удалось выбрать анимацию.");
                answer.Append(chunk);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return UiText.L("The API did not respond. No action was taken.", "API не ответил. Команда не выполнена."); }
        budget.Token.ThrowIfCancellationRequested();
        var asset = available.FirstOrDefault(a => a.Equals(answer.ToString().Trim(), StringComparison.OrdinalIgnoreCase));
        if (asset is null) return UiText.L("Specify an expression or animation name.", "Уточни название эмоции или анимации.");
        var call = new AiToolCall(Guid.NewGuid().ToString("N"), name, JsonSerializer.Serialize(new { name = asset }));
        if (!Valid(call, text)) return UiText.L("This action is unavailable.", "Недоступное действие.");
        var result = await host(call, budget.Token);
        if (result is not ("Выражение изменено." or "Expression changed." or "Animation started.")) return result;
        if (budget.IsCancellationRequested) return result;
        string stateAfter;
        try { stateAfter = await host(new("verify", "get_character_state", "{}"), budget.Token); }
        catch (OperationCanceledException) when (budget.IsCancellationRequested) { return result; }
        var key = name == "change_expression" ? "face" : "animation";
        var actual = Regex.Match(stateAfter, $@"(?:^|; ){key}: ([^;\r\n]+)").Groups[1].Value;
        return actual.Equals(asset, StringComparison.OrdinalIgnoreCase)
            ? result : UiText.L("Command sent. I could not verify the character's state.", "Команда отправлена. Состояние персонажа не подтвердило результат.");
    }
}
