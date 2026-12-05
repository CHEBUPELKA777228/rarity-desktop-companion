using System.IO;
using System.Text.RegularExpressions;
using Rarity.Core.AI;

namespace Rarity.Desktop.Services;

internal sealed record OpenCodeSkill(string Id, string Name, string Description, string Body, string Path, bool AutoInvoke);

internal static class OpenCodeSkills
{
    private static readonly Regex IdPattern = new(@"^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant);
    internal static readonly Regex Mention = new(@"^\s*@(?<id>[a-z0-9]+(?:-[a-z0-9]+)*)(?:\s+|$)", RegexOptions.CultureInvariant);

    internal static IReadOnlyDictionary<string, OpenCodeSkill> Discover(AiSettings settings)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var global = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(global)) global = Path.Combine(home, ".config");
        var locations = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "skills"),
            Path.Combine(global, "opencode", "skills"),
        };
        locations.AddRange((settings.AllowedFolders ?? []).Where(Path.IsPathFullyQualified)
            .Select(root => Path.Combine(root, ".opencode", "skills")));
        return ReadLocations(locations);
    }

    internal static IReadOnlyDictionary<string, OpenCodeSkill> ReadLocations(IEnumerable<string> locations)
    {
        var result = new Dictionary<string, OpenCodeSkill>(StringComparer.Ordinal);
        foreach (var root in locations.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var remainingDirectories = 512;
            try
            {
                if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) continue;
                ReadDirectory(root, 0, ref remainingDirectories);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return result;

        void ReadDirectory(string path, int depth, ref int remaining)
        {
            if (remaining-- <= 0) return;
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System,
            };
            foreach (var file in Directory.EnumerateFiles(path, depth == 0 ? "*.md" : "SKILL.md", options).Take(120))
            {
                var filename = Path.GetFileName(file);
                var id = filename.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase)
                    ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(filename);
                if (id.Length > 64 || !IdPattern.IsMatch(id)) continue;
                try
                {
                    if (new FileInfo(file).Length > 48_000) continue;
                    if (Parse(id, file, File.ReadAllText(file)) is { } skill) result[id] = skill;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                if (depth > 0) return;
            }
            if (depth >= 6) return;
            foreach (var dir in Directory.EnumerateDirectories(path, "*", options).Take(120))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith('.') || name == "node_modules") continue;
                if (remaining <= 0) break;
                ReadDirectory(dir, depth + 1, ref remaining);
            }
        }
    }

    private static OpenCodeSkill? Parse(string id, string file, string text)
    {
        text = text.TrimStart('\uFEFF').Replace("\r\n", "\n");
        var frontmatter = "";
        if (text.StartsWith("---\n", StringComparison.Ordinal) && text.IndexOf("\n---\n", 4, StringComparison.Ordinal) is var end && end >= 0)
        {
            frontmatter = text[4..end];
            text = text[(end + 5)..];
        }
        if (string.IsNullOrWhiteSpace(text)) return null;
        string Field(string key)
        {
            var match = Regex.Match(frontmatter, $"(?m)^{Regex.Escape(key)}:[ \\t]*(?<value>[^\\n]*)(?<block>(?:\\n[ \\t]+[^\\n]+)*)");
            var value = match.Groups["value"].Value.Trim().Trim('\'', '"');
            if (value is ">" or "|" or ">-" or "|-") value = Regex.Replace(match.Groups["block"].Value, @"\s+", " ").Trim();
            return value.Length > 240 ? value[..239] + "…" : value;
        }
        var name = Field("name");
        var automatic = Regex.Match(frontmatter, @"(?im)^\s*opencode/autoinvoke:\s*(true|false)\s*$");
        var autoInvoke = automatic.Success ? automatic.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase)
            : !Field("disable-model-invocation").Equals("true", StringComparison.OrdinalIgnoreCase);
        return new OpenCodeSkill(id, name.Length == 0 ? id : name, Field("description"), text.Trim(), file, autoInvoke);
    }

    internal static string Content(OpenCodeSkill skill)
    {
        const int limit = 12_000;
        var body = skill.Body.Length > limit ? skill.Body[..limit] + "\n…" : skill.Body;
        return $"Скилл {skill.Id}. Папка: {Path.GetDirectoryName(skill.Path)}\n\n{body}";
    }
}
