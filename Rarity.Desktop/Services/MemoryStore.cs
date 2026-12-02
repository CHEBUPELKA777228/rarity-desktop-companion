using System.IO;
using System.Text.Json;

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
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("Текст воспоминания не может быть пустым.", nameof(text));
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
    public IReadOnlyList<MemoryItem> SearchRelevant(string query, int limit = 8)
    {
        if (!Settings.Enabled) return [];
        var terms = Terms(query);
        if (terms.Length == 0) return [];
        lock (gate)
        {
            _ = ReadItems();
            if (cachedById is null) return [];
            var candidateIds = new HashSet<Guid>(priorityIndex);
            foreach (var term in terms)
                if (tokenIndex.TryGetValue(term, out var ids)) candidateIds.UnionWith(ids);
            return candidateIds.Select(id => cachedById.TryGetValue(id, out var item) ? item : null)
                .Where(item => item is not null).Select(item => item!)
                .Select(item =>
            {
                var matches = terms.Count(term => tokenIndex.TryGetValue(term, out var ids) && ids.Contains(item.Id));
                return new { Item = item, Matches = matches, Score = matches * 4 + item.Priority };
            })
            .Where(x => x.Matches > 0 || x.Item.Priority >= 3)
            .OrderByDescending(x => x.Score).ThenByDescending(x => x.Item.UpdatedUtc ?? x.Item.CreatedUtc).Take(limit).Select(x => x.Item).ToArray();
        }
    }
    private static string Normalize(string value) => string.Join(" ", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
    private static string[] Terms(string text) => System.Text.RegularExpressions.Regex.Split(text.ToLowerInvariant(), @"[^\p{L}\p{N}]+")
        .Where(x => x.Length >= 3).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    private static void IndexItem(MemoryItem item)
    {
        foreach (var term in Terms(item.Category + " " + item.Text))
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
