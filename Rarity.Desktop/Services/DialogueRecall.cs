using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rarity.Desktop.Services;

/// <summary>Searches older user messages without sending whole conversations to the model.</summary>
internal sealed class DialogueRecall(string folder)
{
    private sealed record Quote(string Text, HashSet<string> Terms, int Position);
    private sealed record CachedChat(long Length, DateTime WriteTime, Quote[] Quotes);
    private readonly Dictionary<Guid, CachedChat> cache = [];
    private readonly object gate = new();

    internal IReadOnlyList<string> Find(string question, Guid? current, CancellationToken token)
    {
        if (!Directory.Exists(folder) || !MemoryText.CanUse(question)) return [];
        var terms = MemoryText.Terms(question);
        var broad = MemoryText.IsRecallRequest(question);
        if (!broad && !terms.Any(term => term.Length >= 4)) return [];

        lock (gate)
        {
            var active = new HashSet<Guid>();
            var candidates = new List<(Guid Chat, Quote Quote, int Score, DateTime WriteTime)>();
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.json")
                .OrderByDescending(file => file.LastWriteTimeUtc).Take(80))
            {
                token.ThrowIfCancellationRequested();
                if (!Guid.TryParse(Path.GetFileNameWithoutExtension(file.Name), out var id)) continue;
                active.Add(id);
                if (id == current) continue;
                try
                {
                    if (!cache.TryGetValue(id, out var chat) || chat.Length != file.Length || chat.WriteTime != file.LastWriteTimeUtc)
                    {
                        using var data = file.OpenRead();
                        var conversation = JsonSerializer.Deserialize<Conversation>(data);
                        if (conversation?.Id != id || conversation.Messages is null) continue;
                        var quotes = conversation.Messages.Where(line => line is { Role: "user", Text.Length: >= 12 and <= 2000 } &&
                                MemoryText.CanUse(line.Text))
                            .TakeLast(80).Select((line, position) =>
                            {
                                var text = Regex.Replace(line.Text, @"\s+", " ").Trim();
                                if (text.Length > 320) text = text[..319] + "…";
                                return new Quote(text, MemoryText.Terms(text).ToHashSet(StringComparer.Ordinal), position);
                            })
                            .Where(quote => quote.Terms.Count > 0).ToArray();
                        cache[id] = chat = new CachedChat(file.Length, file.LastWriteTimeUtc, quotes);
                    }

                    foreach (var quote in chat.Quotes)
                    {
                        if (quote.Text.Equals(question, StringComparison.OrdinalIgnoreCase)) continue;
                        var score = terms.Where(quote.Terms.Contains).Sum(term => term.Length >= 4 ? 2 : 1);
                        if (score >= 2 || broad && quote.Terms.Count >= 3)
                            candidates.Add((id, quote, score, chat.WriteTime));
                    }
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
            }
            foreach (var id in cache.Keys.Where(id => !active.Contains(id)).ToArray()) cache.Remove(id);
            return candidates.OrderByDescending(item => item.Score).ThenByDescending(item => item.WriteTime)
                .ThenByDescending(item => item.Quote.Position)
                .GroupBy(item => item.Chat).SelectMany(group => group.Take(2))
                .OrderByDescending(item => item.Score).ThenByDescending(item => item.WriteTime)
                .Select(item => item.Quote.Text).Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToArray();
        }
    }
}
