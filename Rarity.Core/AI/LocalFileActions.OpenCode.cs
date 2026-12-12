using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rarity.Core.AI;

public static partial class LocalFileActions
{
    private sealed record TextReplacement(string OldText, bool ReplaceAll);

    private static string? StringArgument(JsonElement args, string name) =>
        args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int IntArgument(JsonElement args, string name, int fallback, int minimum, int maximum) =>
        args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? Math.Clamp(number, minimum, maximum) : fallback;

    private static async Task<string> ReadPageAsync(string path, JsonElement args, CancellationToken token)
    {
        var offset = IntArgument(args, "offset", 1, 1, 1_000_000);
        var limit = IntArgument(args, "limit", 120, 1, 300);
        if (Directory.Exists(path))
            return FileAction($"Просмотрена папка — {path}", string.Join("\n", Directory.EnumerateFileSystemEntries(path)
                .Where(entry => !SensitivePath(entry) && !File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint))
                .Skip(offset - 1).Take(limit).Select(Path.GetFileName)));
        if (!File.Exists(path)) return Missing(path, "файл");
        var (text, _) = await ReadUtf8Async(path, token).ConfigureAwait(false);
        var result = new StringBuilder();
        using var reader = new StringReader(text);
        for (var number = 1; number < offset + limit && reader.ReadLine() is { } line; number++)
        {
            token.ThrowIfCancellationRequested();
            if (number < offset) continue;
            result.Append(number).Append(": ").AppendLine(line.Length <= 800 ? line : line[..799] + "…");
            if (result.Length >= 18_000) break;
        }
        return FileAction($"Прочитан файл — {path}", result.Length > 0 ? result.ToString().TrimEnd() : "На этой странице строк нет.");
    }

    private static async Task<string> SearchAsync(string name, string root, JsonElement args, CancellationToken token)
    {
        var pattern = StringArgument(args, "pattern");
        if (string.IsNullOrEmpty(pattern) || pattern.Length > 256)
            return FileAction($"Поиск отклонён — {root}", "Denied: укажи шаблон длиной до 256 символов.");
        if (!Directory.Exists(root)) return Missing(root, "папка");
        var grep = name == "grep";
        var limit = IntArgument(args, "limit", 50, 1, 100);
        var hidden = args.TryGetProperty("hidden", out var showHidden) && showHidden.ValueKind == JsonValueKind.True;
        var caseSensitive = args.TryGetProperty("caseSensitive", out var caseFlag) && caseFlag.ValueKind == JsonValueKind.True;
        var literal = args.TryGetProperty("literal", out var literalFlag) && literalFlag.ValueKind == JsonValueKind.True;
        var include = grep ? StringArgument(args, "include") ?? "**/*" : pattern;
        if (include.Length > 256) return FileAction($"Поиск отклонён — {root}", "Denied: шаблон имён слишком длинный.");
        var fileFilter = GlobPattern(include);
        Regex? contentFilter = null;
        if (grep && !literal)
        {
            try
            {
                var flags = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
                contentFilter = new Regex(pattern, caseSensitive ? flags : flags | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                return FileAction($"Поиск отклонён — {root}", "Denied: регулярное выражение не поддерживается. Для обычного текста укажи literal: true.");
            }
        }
        var results = new List<string>();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 20,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System | (hidden ? 0 : FileAttributes.Hidden),
        };
        var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        long bytes = 0;
        foreach (var file in Directory.EnumerateFiles(root, "*", options).Take(12_000))
        {
            token.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if ((!hidden && relative.Split('/').Any(piece => piece.StartsWith('.'))) || !fileFilter.IsMatch(relative)) continue;
            if (SensitivePath(file)) continue;
            VerifyNoReparsePoints(file);
            if (!grep) results.Add(file);
            else
            {
                try
                {
                    var size = new FileInfo(file).Length;
                    if (size > MaxTextBytes) continue;
                    if ((bytes += size) > 24L * MaxTextBytes) break;
                    var (text, _) = await ReadUtf8Async(file, token).ConfigureAwait(false);
                    using var reader = new StringReader(text);
                    for (var lineNumber = 1; results.Count < limit && reader.ReadLine() is { } line; lineNumber++)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!(contentFilter?.IsMatch(line) ?? line.Contains(pattern, comparison))) continue;
                        results.Add($"{file}:{lineNumber}: {(line.Length <= 240 ? line : line[..239] + "…")}");
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RegexMatchTimeoutException) { }
            }
            if (results.Count >= limit) break;
        }
        return FileAction($"Поиск {(grep ? "по содержимому" : "файлов")} — {root}", results.Count == 0
            ? "Совпадений нет." : string.Join("\n", results));
    }

    private static Regex GlobPattern(string pattern)
    {
        pattern = pattern.Replace('\\', '/');
        if (!pattern.Contains('/')) pattern = "**/" + pattern;
        var escaped = Regex.Escape(pattern)
            .Replace(@"\*\*/", "\u0001").Replace(@"\*\*", "\u0002")
            .Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]")
            .Replace("\u0001", "(?:.*/)?").Replace("\u0002", ".*");
        return new Regex("^" + escaped + "$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    }
}
