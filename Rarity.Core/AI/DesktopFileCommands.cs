using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rarity.Core.AI;

public sealed record FileTransfer(
    [property: System.Text.Json.Serialization.JsonPropertyName("path")] string Source,
    [property: System.Text.Json.Serialization.JsonPropertyName("destination")] string Destination);

public static partial class DesktopFileCommands
{
    private const RegexOptions MatchOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly (Environment.SpecialFolder Folder, string Pattern)[] Locations =
    [
        (Environment.SpecialFolder.DesktopDirectory, @"(?:на|с)\s+ра(?:бочем|очем|бчем)\s+стол[еа]|(?:on|from)\s+(?:the\s+)?desktop"),
        (Environment.SpecialFolder.MyDocuments, @"(?:в|из)\s+(?:папк[еи]\s+)?(?:документах|документов|документы)|(?:in|from)\s+(?:the\s+)?documents(?:\s+folder)?"),
        (Environment.SpecialFolder.UserProfile, @"(?:в|из)\s+(?:папк[еи]\s+)?(?:загрузках|загрузок|загрузки)|(?:in|from)\s+(?:the\s+)?downloads(?:\s+folder)?")
    ];

    public static bool TryParse(string request, out AiToolCall? call, out string? message)
    {
        call = null;
        message = null;
        var instruction = Regex.Replace(request.Trim(), @"^(?:(?:рарити|джарвис|jarvis|rarity|please|пожалуйста)[, ]+)+", "", MatchOptions);
        var transfer = Regex.Match(instruction, @"^(?<verb>скопируй|копируй|перенеси|перемести|переименуй|copy|move|rename)\s+(?:файл|(?:the )?file)\s+(?<args>.+)$", MatchOptions);
        if (transfer.Success)
        {
            var operands = transfer.Groups["args"].Value;
            var separators = Regex.Matches(operands, @"\s+(?:в|как|на|to|as)\s+", MatchOptions)
                .Where(m => !InQuotes(operands, m.Index)).ToArray();
            if (separators.Length != 1)
            {
                message = "Укажи исходный и конечный файл. Например, скопируй файл «a.txt» в «b.txt».";
                return true;
            }
            var split = separators[0];
            var source = Unquote(operands[..split.Index].Trim());
            var destination = Unquote(operands[(split.Index + split.Length)..].Trim());
            var tool = transfer.Groups["verb"].Value.ToLowerInvariant() switch
            {
                "скопируй" or "копируй" or "copy" => "copy_file",
                "переименуй" or "rename" => "rename_file",
                _ => "move_file"
            };
            call = new(Guid.NewGuid().ToString("N"), tool, JsonSerializer.Serialize(new FileTransfer(source, destination)));
            return true;
        }
        var replace = Regex.Match(instruction, @"^(?:замени в файле|replace in file)\s+[«""](?<path>[^»""]+)[»""]\s+[«""](?<old>[^»""]+)[»""]\s+(?:на|with)\s+[«""](?<new>[^»""]*)[»""]$", MatchOptions);
        if (replace.Success)
        {
            call = new(Guid.NewGuid().ToString("N"), "edit", JsonSerializer.Serialize(new
            {
                path = replace.Groups["path"].Value, oldString = replace.Groups["old"].Value, newString = replace.Groups["new"].Value
            }));
            return true;
        }
        var find = Regex.Match(instruction, @"^(?:найди|find)\s+(?<kind>файлы|files|текст|text)\s+[«""](?<pattern>[^»""]+)[»""]\s+(?:в папке|in folder)\s+(?<root>.+)$", MatchOptions);
        if (find.Success)
        {
            var tool = find.Groups["kind"].Value.ToLowerInvariant() is "файлы" or "files" ? "glob" : "grep";
            call = new(Guid.NewGuid().ToString("N"), tool, JsonSerializer.Serialize(new
            {
                path = Unquote(find.Groups["root"].Value), pattern = find.Groups["pattern"].Value, literal = true
            }));
            return true;
        }
        var match = Command().Match(instruction);
        if (!match.Success) return false;

        var operation = match.Groups["verb"].Value.ToLowerInvariant();
        var target = Regex.Replace(match.Groups["target"].Value.Trim(),
            @"^(?:под\s+названием|с\s+названием|named|called)\s+", "", MatchOptions);
        var content = "";
        var hasContent = false;
        if (operation is not ("удали" or "удалить" or "сотри" or "delete" or "remove" or "прочитай" or "open" or "открой" or "read" or "покажи" or "перечисли" or "list"))
        {
            var tail = FindSeparator(target);
            if (tail.Success)
            {
                content = Unquote(target[(tail.Index + tail.Length)..].Trim());
                target = target[..tail.Index].TrimEnd();
                hasContent = true;
            }
        }

        // Do not reinterpret a location or delimiter inside a quoted filename.
        string? folder = null;
        foreach (var (specialFolder, pattern) in Locations)
        {
            var location = Regex.Match(target, @"(?:^|\s)(?:" + pattern + @")\s*[.!?]?$", MatchOptions);
            if (!location.Success || InQuotes(target, location.Index)) continue;
            folder = Environment.GetFolderPath(specialFolder);
            if (specialFolder == Environment.SpecialFolder.UserProfile && folder.Length > 0) folder = Path.Combine(folder, "Downloads");
            if (string.IsNullOrEmpty(folder))
            {
                message = "Windows не вернула путь к выбранной папке.";
                return true;
            }
            target = target[..location.Index].TrimEnd();
            break;
        }

        target = Unquote(target.Trim());
        var listing = operation is "перечисли" or "list" ||
            operation == "покажи" && match.Groups["kind"].Value.Equals("файлы", StringComparison.OrdinalIgnoreCase);
        var reading = operation is "прочитай" or "открой" or "open" or "read" || operation == "покажи" && !listing;
        var deleting = operation is "удали" or "удалить" or "сотри" or "delete" or "remove";
        var creating = operation is "создай" or "создать" or "сделай" or "сделать" or "create" or "make";
        var appending = operation is "добавь" or "допиши" or "append";

        if (target.Length > 500)
        {
            message = "Укажи путь не длиннее 500 символов.";
            return true;
        }

        if (target.Length == 0 && !listing && !creating)
        {
            message = "Укажи точное имя или путь файла.";
            return true;
        }

        if (!creating && !reading && !listing && !deleting && !hasContent)
        {
            message = "Укажи, что записать. Например: «измени файл заметка.txt: новый текст».";
            return true;
        }

        var autoName = creating && target.Length == 0;
        var path = autoName ? (operation is "create" or "make" ? "New text file.txt" : "Новый текстовый файл.txt") : target;
        if (folder is not null && !Path.IsPathRooted(path)) path = Path.Combine(folder, path);
        var name = listing ? "list_files" : reading ? "read_text_file" : deleting ? "delete_file" : "write_text_file";
        var args = name == "write_text_file"
            ? JsonSerializer.Serialize(new { path, content, create_new = creating, auto_name = autoName, existing_only = !creating, append = appending })
            : JsonSerializer.Serialize(new { path });
        call = new AiToolCall(Guid.NewGuid().ToString("N"), name, args);
        return true;
    }

    private static string Unquote(string value) =>
        value.Length >= 2 && (value[0], value[^1]) is ('«', '»') or ('"', '"') or ('“', '”')
            ? value[1..^1]
            : value;

    private static bool InQuotes(string input, int end)
    {
        var quote = '\0';
        for (var index = 0; index < end; index++)
        {
            if (quote != '\0')
            {
                if (input[index] == quote) quote = '\0';
            }
            else quote = input[index] switch { '"' => '"', '«' => '»', '“' => '”', _ => '\0' };
        }
        return quote != '\0';
    }

    [GeneratedRegex(@"^\s*(?:(?:рарити|джарвис|пожалуйста|rarity|jarvis|please)[,!\s]+)*(?:(?:можешь|можно(?:\s+ли)?|не могла бы|давай|(?:can|could|would)\s+(?:you|u))\s+)?(?<verb>создай|создать|сделай|сделать|удали|удалить|сотри|измени|перезапиши|запиши|допиши|добавь|прочитай|покажи|перечисли|открой|open|create|make|delete|remove|edit|replace|write|append|read|list)\s+(?:(?:в|to|into)\s+)?(?:(?:a|the|новый|новое|пустой|текстовый|text|new|empty|существующий)\s+)*(?<kind>файл(?:ы)?|files?)\b\s*(?<target>.*)$",
        MatchOptions | RegexOptions.Singleline)]
    private static partial Regex Command();

    private static Match FindSeparator(string target)
    {
        foreach (Match separator in ContentSeparator().Matches(target))
            if (!InQuotes(target, separator.Index)) return separator;
        return Match.Empty;
    }

    [GeneratedRegex(@"(?::(?![\\/])\s*|\s+(?:с\s+(?:текстом|содержимым)|with\s+(?:the\s+)?(?:text|content))\s*:?\s*)", MatchOptions)]
    private static partial Regex ContentSeparator();
}
