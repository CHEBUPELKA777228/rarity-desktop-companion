using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rarity.Desktop.Services;

internal sealed record MemoryItem(Guid Id, string Category, string Text, int Priority, DateTime CreatedUtc, DateTime? UpdatedUtc = null);
internal sealed record MemorySettings
{
    public bool Enabled { get; init; } = true;
    public bool AutoSave { get; init; } = true;
}

/// <summary>Shared local JSONL memory with append-only writes, cached reads and an in-memory relevance index.</summary>
internal sealed class MemoryStore
{
    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rarity", "Memory");
    private static string ItemsPath => Path.Combine(Folder, "memories.jsonl");
    private static string LegacyItemsPath => Path.Combine(Folder, "memories.json");
    private static string SettingsPath => Path.Combine(Folder, "settings.json");
    private static readonly object gate = new();
    private static List<MemoryItem>? cachedItems;
    private static Dictionary<Guid, MemoryItem>? cachedById;
    private static readonly Dictionary<string, HashSet<Guid>> tokenIndex = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<Guid> priorityIndex = [];
    private static readonly HashSet<string> textIndex = new(StringComparer.OrdinalIgnoreCase);
    private static long cachedLength = -1;
    private static DateTime cachedWriteUtc;
    public MemorySettings Settings
    {
        get { lock (gate) return Read<MemorySettings>(SettingsPath) ?? new(); }
    }
    public void SaveSettings(MemorySettings settings) { lock (gate) Write(SettingsPath, settings); }
    public List<MemoryItem> List(string? search = null, string? category = null)
    {
        lock (gate)
        {
            var items = ReadItems();
            if (!string.IsNullOrWhiteSpace(category)) items = items.Where(x => x.Category.Equals(category, StringComparison.OrdinalIgnoreCase)).ToList();
            if (!string.IsNullOrWhiteSpace(search)) items = items.Where(x => x.Text.Contains(search, StringComparison.OrdinalIgnoreCase) || x.Category.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();
            return items.OrderByDescending(x => x.Priority).ThenByDescending(x => x.UpdatedUtc ?? x.CreatedUtc).ToList();
        }
    }
    public MemoryItem Add(string text, string category = "Общее", int priority = 1)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException(UiText.L("Memory text cannot be empty.", "Текст воспоминания не может быть пустым."), nameof(text));
        var existingOrNew = AddMany([(text, category, priority)]);
        return existingOrNew.FirstOrDefault() ?? List().First(x => Normalize(x.Text) == Normalize(text));
    }

    public IReadOnlyList<MemoryItem> AddMany(IEnumerable<(string Text, string Category, int Priority)> facts)
    {
        var normalized = facts.Select(f => (Text: f.Text?.Trim() ?? "", Category: f.Category?.Trim() ?? "Общее", Priority: Math.Clamp(f.Priority, 0, 3)))
            .Where(f => !string.IsNullOrWhiteSpace(f.Text)).ToArray();
        if (normalized.Length == 0) return [];
        lock (gate)
        {
            var items = ReadItems();
            var added = new List<MemoryItem>();
            var pendingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var fact in normalized)
            {
                var key = Normalize(fact.Text);
                if (textIndex.Contains(key) || !pendingKeys.Add(key)) continue;
                var item = new MemoryItem(Guid.NewGuid(), string.IsNullOrWhiteSpace(fact.Category) ? "Общее" : fact.Category, fact.Text, fact.Priority, DateTime.UtcNow);
                added.Add(item);
            }
            if (added.Count > 0) AppendItems(added, items);
            return added;
        }
    }
    public void Update(MemoryItem item)
    {
        lock (gate)
        {
            var items = new List<MemoryItem>(ReadItems());
            var i = items.FindIndex(x => x.Id == item.Id);
            if (i < 0) return;
            items[i] = item with { UpdatedUtc = DateTime.UtcNow, Priority = Math.Clamp(item.Priority, 0, 3) };
            WriteItems(items);
        }
    }
    public void Delete(Guid id) { lock (gate) { var items = new List<MemoryItem>(ReadItems()); items.RemoveAll(x => x.Id == id); WriteItems(items); } }
    public void Clear()
    {
        lock (gate)
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(ItemsPath, "");
            CacheItems([]);
        }
    }
    public IReadOnlyList<MemoryItem> SearchRelevant(string query, string? previousUserText = null, int limit = 8)
    {
        if (!Settings.Enabled) return [];
        var terms = MemoryText.Terms(query);
        var browseMemory = MemoryText.IsRecallRequest(query);
        var priorTerms = MemoryText.Terms(previousUserText ?? "");
        lock (gate)
        {
            _ = ReadItems();
            if (cachedById is null) return [];
            var matchesById = new Dictionary<Guid, int>();
            void Score(IEnumerable<string> keys, int weight)
            {
                foreach (var term in keys)
                    if (tokenIndex.TryGetValue(term, out var ids))
                        foreach (var id in ids) matchesById[id] = matchesById.GetValueOrDefault(id) + weight;
            }
            Score(terms, 5);
            Score(priorTerms.Except(terms, StringComparer.Ordinal), 1);
            if (browseMemory)
                foreach (var item in cachedItems!.TakeLast(limit * 3))
                    matchesById.TryAdd(item.Id, 0);
            foreach (var id in priorityIndex) matchesById.TryAdd(id, 0);
            return matchesById
                .Select(match => (Item: cachedById[match.Key], Matches: match.Value))
                .Where(x => MemoryText.CanUse(x.Item.Text))
                .OrderByDescending(x => x.Matches + x.Item.Priority)
                .ThenByDescending(x => x.Item.UpdatedUtc ?? x.Item.CreatedUtc)
                .Take(limit).Select(x => x.Item).ToArray();
        }
    }
    private static string Normalize(string value) => string.Join(" ", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
    private static void IndexItem(MemoryItem item)
    {
        foreach (var term in MemoryText.Terms(item.Category + " " + item.Text))
        {
            if (!tokenIndex.TryGetValue(term, out var ids)) tokenIndex[term] = ids = [];
            ids.Add(item.Id);
        }
        if (item.Priority >= 3) priorityIndex.Add(item.Id);
    }
    private static void RebuildIndex(List<MemoryItem> items)
    {
        tokenIndex.Clear(); priorityIndex.Clear(); textIndex.Clear();
        foreach (var item in items) { IndexItem(item); textIndex.Add(Normalize(item.Text)); }
    }
    private static List<MemoryItem> ReadItems()
    {
        try
        {
            if (!File.Exists(ItemsPath))
            {
                if (File.Exists(LegacyItemsPath))
                {
                    var legacy = JsonSerializer.Deserialize<List<MemoryItem>>(File.ReadAllText(LegacyItemsPath)) ?? [];
                    WriteItems(legacy);
                    return legacy;
                }
                CacheItems([]); return cachedItems!;
            }
            var info = new FileInfo(ItemsPath);
            if (cachedItems is not null && cachedLength == info.Length && cachedWriteUtc == info.LastWriteTimeUtc) return cachedItems;
            var items = new List<MemoryItem>();
            foreach (var line in File.ReadLines(ItemsPath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try { if (JsonSerializer.Deserialize<MemoryItem>(line) is { } item) items.Add(item); }
                catch (JsonException) { /* Ignore a damaged line and preserve the remaining memory. */ }
            }
            CacheItems(items, info);
            return cachedItems!;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }
    private static void AppendItems(List<MemoryItem> added, List<MemoryItem> allItems)
    {
        Directory.CreateDirectory(Folder);
        File.AppendAllText(ItemsPath, string.Join(Environment.NewLine, added.Select(item => JsonSerializer.Serialize(item))) + Environment.NewLine);
        allItems.AddRange(added);
        cachedItems = allItems;
        cachedById ??= [];
        foreach (var item in added) { cachedById[item.Id] = item; IndexItem(item); textIndex.Add(Normalize(item.Text)); }
        var info = new FileInfo(ItemsPath);
        cachedLength = info.Length;
        cachedWriteUtc = info.LastWriteTimeUtc;
    }
    private static void WriteItems(List<MemoryItem> items)
    {
        Directory.CreateDirectory(Folder);
        var tmp = ItemsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, string.Join(Environment.NewLine, items.Select(item => JsonSerializer.Serialize(item))) + (items.Count > 0 ? Environment.NewLine : ""));
            File.Move(tmp, ItemsPath, true);
            CacheItems(items);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }
    private static void CacheItems(List<MemoryItem> items, FileInfo? info = null)
    {
        info ??= new FileInfo(ItemsPath);
        cachedItems = [.. items];
        cachedById = items.ToDictionary(item => item.Id);
        RebuildIndex(items);
        cachedLength = info.Exists ? info.Length : 0;
        cachedWriteUtc = info.Exists ? info.LastWriteTimeUtc : default;
    }
    private static T? Read<T>(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : default; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return default; }
    }
    private static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Folder);
        var tmp = path + ".tmp"; File.WriteAllText(tmp, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true })); File.Move(tmp, path, true);
    }
}

internal static class MemoryText
{
    private static readonly Regex Words = new(@"[\p{L}\p{N}]+", RegexOptions.Compiled);
    private static readonly Regex Ending = new(@"(?<=[а-я]{4})(?:иями|ами|ями|ыми|ими|ого|ему|ому|ией|иям|иях|ой|ая|ай|ые|ий|ый|ою|ие|у|ю|е|а|я|ы|и|о)$", RegexOptions.Compiled);
    private static readonly Regex Recall = new(@"\b(?:помнишь|помнишь ли|помнила|вспомни|обсуждали|друг(?:ом|их) чат\w*|прошл\w+ (?:чат\w*|раз)|remember|recall|we discussed|previous chat|last time)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Sensitive = new(@"(?i)\b(?:парол\w*|секретн\w*|(?:api|апи)[ -]?(?:key\w*|ключ\w*)|токен\w*|password\w*|secret\w*|passphrase|bearer|private key|cvv|cvc|sk_[a-z0-9_-]+|kl_live_[a-z0-9_-]+|sk-[a-z0-9_-]+)\b|\b(?:\d[ -]?){13,19}\b", RegexOptions.Compiled);
    private static readonly Regex SelfFact = new(@"^(?:(?:теперь\s+)?(?:я\s+)?(?:больше не\s+)?(?:предпочитаю|пользуюсь|использую|работаю с|разрабатываю|делаю проект)|мне\s+(?:нравится|удобнее|лучше подходит)|мой\s+проект|для моего проекта|i\s+(?:prefer|use|work with|am building)|my project)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly HashSet<string> StopWords = new(
        "как что где чем она они это этот эта там тут здесь меня мне мои мой моя его для про при был была были есть будет сейчас просто можешь можно надо нужно очень ещё тоже такой какой какие помнишь вспомни скажи расскажи обсуждали прошлый чат чате чатах remember recall about what where when which could would should can you your this that the and for with from have has was were previous last time chat chats".Split(' '),
        StringComparer.Ordinal);

    internal static bool IsRecallRequest(string text) => Recall.IsMatch(text);
    internal static bool CanUse(string text) => !string.IsNullOrWhiteSpace(text) && !Sensitive.IsMatch(text);
    internal static string? UserFact(string text)
    {
        var statement = text.Trim();
        return statement.Length is >= 12 and <= 400 && !statement.Contains('?') &&
            CanUse(statement) && SelfFact.IsMatch(statement) ? statement : null;
    }

    internal static string[] Terms(string text) => Words.Matches(text.ToLowerInvariant().Replace('ё', 'е'))
        .Select(match => match.Value)
        .Where(word => word.Length >= 3 && !StopWords.Contains(word))
        .Select(word => Ending.Replace(word, ""))
        .Distinct(StringComparer.Ordinal).ToArray();
}
