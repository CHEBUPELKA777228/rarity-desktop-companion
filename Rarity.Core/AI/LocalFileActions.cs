using System.Text;
using System.Text.Json;

namespace Rarity.Core.AI;

public static partial class LocalFileActions
{
    private const int MaxTextBytes = 1_000_000;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static bool Handles(string name) =>
        name is "copy_file" or "move_file" or "rename_file" or "list_files" or "read_text_file" or "write_text_file" or "delete_file" or "read" or "glob" or "grep" or "edit" or "write";

    public static async Task<string> ExecuteAsync(string name, JsonElement args, IReadOnlyList<string> allowedFolders,
        bool confirmWrites, Func<string, string, CancellationToken, Task<bool>> confirm, CancellationToken token,
        bool englishConfirmation = false)
    {
        if (!Handles(name) || args.ValueKind != JsonValueKind.Object)
            return "Denied: неизвестная операция с файлом.";
        var search = name is "glob" or "grep";
        var pathValue = args.TryGetProperty("path", out var suppliedPath) ? suppliedPath : default;
        if (pathValue.ValueKind != JsonValueKind.String && !(search && pathValue.ValueKind == JsonValueKind.Undefined))
            return "Denied: не указан путь к файлу.";
        var requested = pathValue.ValueKind == JsonValueKind.String ? pathValue.GetString()?.Trim() ?? "" : "";
        if ((!search && name != "list_files" && requested.Length == 0) || requested.Length > 500)
            return "Denied: укажи точный путь к файлу длиной до 500 символов.";

        bool Flag(string key) => args.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
        token.ThrowIfCancellationRequested();
        var (path, error) = Resolve(allowedFolders, requested, preferExisting: !Flag("create_new"));
        if (error is not null) return FileAction($"Операция с файлом отклонена — {path}", "Denied: " + error);

        try
        {
            switch (name)
            {
                case "copy_file":
                case "move_file":
                case "rename_file":
                    return await TransferAsync(name, path, args, allowedFolders, confirm, token).ConfigureAwait(false);
                case "list_files":
                    if (!Directory.Exists(path)) return Missing(path, "папка");
                    var entries = Directory.EnumerateFileSystemEntries(path).Where(entry => !SensitivePath(entry) && !File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint)).Take(100).Select(Path.GetFileName).ToArray();
                    return FileAction($"Просмотрена папка — {path} (показано {entries.Length} элементов)", string.Join("\n", entries));
                case "read_text_file":
                    if (!File.Exists(path)) return Missing(path, "файл");
                    var (text, _) = await ReadUtf8Async(path, token).ConfigureAwait(false);
                    return FileAction($"Прочитан файл — {path}", text);
                case "read":
                    return await ReadPageAsync(path, args, token).ConfigureAwait(false);
                case "glob":
                case "grep":
                    return await SearchAsync(name, path, args, token).ConfigureAwait(false);
                case "edit":
                    if (StringArgument(args, "oldString") is not { Length: > 0 } oldText ||
                        StringArgument(args, "newString") is not { } newText)
                        return FileAction($"Изменение отклонено — {path}", "Denied: укажи oldString и newString.");
                    return await WriteAsync(path, newText, false, true, false, confirmWrites, confirm, token,
                        englishConfirmation, new TextReplacement(oldText, Flag("replaceAll"))).ConfigureAwait(false);
                case "write_text_file":
                case "write":
                    if (!args.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String)
                        return FileAction($"Запись отклонена — {path}", "Denied: не указан текст для записи.");
                    if (Flag("auto_name") && Flag("create_new")) path = FindUnusedName(path);
                    return await WriteAsync(path, content.GetString() ?? "", Flag("create_new"), Flag("existing_only"),
                        Flag("append"), confirmWrites, confirm, token, englishConfirmation).ConfigureAwait(false);
                case "delete_file":
                    if (!File.Exists(path)) return Missing(path, "файл");
                    var identity = ReadStamp(path);
                    var originalId = FileIdentity.Of(path);
                    if (!await confirm(englishConfirmation ? "Move to Recycle Bin" : "Переместить в корзину",
                            englishConfirmation ? $"Move this file to the Recycle Bin?\n{path}" : $"Переместить файл в корзину?\n{path}", token).ConfigureAwait(false))
                        return FileAction($"Удаление отклонено — {path}", "Denied: удаление отменено.");
                    token.ThrowIfCancellationRequested();
                    EnsureUnchanged(path, identity);
                    using (var parents = FileIdentity.LockParents(path))
                    {
                        await WindowsRecycleBin.MoveAsync(path, () =>
                        {
                            token.ThrowIfCancellationRequested();
                            EnsureUnchanged(path, identity);
                            originalId.Check(path);
                        }).ConfigureAwait(false);
                    }
                    if (File.Exists(path) || Directory.Exists(path))
                        return FileAction($"Не удалось выполнить операцию — {path}", "Denied: путь всё ещё существует после удаления.");
                    return FileAction($"Перемещён в корзину — {path}", "Файл перемещён в корзину.");
                default:
                    return "Denied: неизвестная операция с файлом.";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return FileAction($"Ошибка операции с файлом — {path}", "Denied: " + ex.Message);
        }
    }

    private static async Task<string> WriteAsync(string path, string content, bool create, bool existingOnly, bool append,
        bool confirmWrites, Func<string, string, CancellationToken, Task<bool>> confirm, CancellationToken token,
        bool englishConfirmation, TextReplacement? replacement = null)
    {
        RejectSecrets(content);
        if (Utf8.GetByteCount(content) > MaxTextBytes) throw new IOException("Текст превышает 1 МБ.");
        var exists = File.Exists(path);
        if (create && exists) return FileAction($"Запись отклонена — {path}", "Denied: файл уже существует.");
        if ((existingOnly || append) && !exists) return Missing(path, "файл");
        var identity = exists ? ReadStamp(path) : ((long Length, DateTime Write, DateTime Created)?)null;
        if (!exists && confirmWrites &&
            !await confirm(englishConfirmation ? "File access" : "Доступ к файлам",
                englishConfirmation ? $"Allow Rarity to {(exists ? "edit" : "create")} this file?\n{path}"
                    : $"Рарити хочет {(exists ? "изменить" : "создать")} файл:\n{path}\n\nРазрешить?", token).ConfigureAwait(false))
            return FileAction($"Создание/изменение отклонено — {path}", "Denied: запись отменена.");
        token.ThrowIfCancellationRequested();

        var sourceId = exists ? FileIdentity.Of(path) : default;
        var hasBom = false;
        string? snapshot = null;
        if (exists)
        {
            var (original, bom) = await ReadUtf8Async(path, token).ConfigureAwait(false);
            snapshot = original;
            hasBom = bom;
            if (replacement is { } edit)
            {
                var match = original.IndexOf(edit.OldText, StringComparison.Ordinal);
                if (match < 0 || !edit.ReplaceAll &&
                    original.IndexOf(edit.OldText, match + edit.OldText.Length, StringComparison.Ordinal) >= 0)
                    return FileAction($"Изменение отклонено — {path}", "Denied: oldString не найден или совпадает больше одного раза.");
                if (edit.ReplaceAll && content.Length > edit.OldText.Length)
                {
                    var occurrences = 0;
                    for (var index = match; index >= 0;
                        index = original.IndexOf(edit.OldText, index + edit.OldText.Length, StringComparison.Ordinal))
                        occurrences++;
                    if ((long)original.Length + (long)occurrences * (content.Length - edit.OldText.Length) > MaxTextBytes)
                        throw new IOException("Результат замены превышает 1 МБ.");
                }
                content = edit.ReplaceAll ? original.Replace(edit.OldText, content, StringComparison.Ordinal)
                    : string.Concat(original.AsSpan(0, match), content, original.AsSpan(match + edit.OldText.Length));
            }
            else if (append)
            {
                var separator = original.Length > 0 && !original.EndsWith('\n') && content.Length > 0
                    ? original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n"
                    : "";
                content = original + separator + content;
            }
        }
        RejectSecrets(content);
        if (Utf8.GetByteCount(content) + (hasBom ? 3 : 0) > MaxTextBytes) throw new IOException("Текст превышает 1 МБ.");
        if (content.Contains('\0')) throw new IOException("Файл должен содержать обычный текст.");

        if (snapshot is not null && confirmWrites)
        {
            var offset=0;
            while(offset<snapshot.Length && offset<content.Length && snapshot[offset]==content[offset])offset++;
            string Preview(string value) => value.Substring(offset,Math.Min(350,value.Length-offset));
            var diff=$"{path}\n@ {offset} (preview)\n- {Preview(snapshot)}\n+ {Preview(content)}";
            if(!await confirm(englishConfirmation?"Review changes":"Проверить изменения",diff,token).ConfigureAwait(false))
                return FileAction($"Отмена — {path}", "Denied: отменено.");
        }
        var parent = Path.GetDirectoryName(path) ?? throw new IOException("Не найдена папка для записи.");
        VerifyNoReparsePoints(path);
        Directory.CreateDirectory(parent);
        VerifyNoReparsePoints(path);
        using var lockedParents = FileIdentity.LockParents(path);
        var temp = Path.Combine(parent, ".rarity-write-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (hasBom) await output.WriteAsync(Encoding.UTF8.GetPreamble(), token).ConfigureAwait(false);
                await output.WriteAsync(Utf8.GetBytes(content), token).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            if (identity is { } before) {
                EnsureUnchanged(path,before);
                var current=await ReadUtf8Async(path,token).ConfigureAwait(false);
                if(current.Item1!=snapshot || current.Item2!=hasBom)throw new IOException("Файл изменился.");
                EnsureUnchanged(path,before);
                sourceId.Check(path);
            }
            else VerifyNoReparsePoints(path);
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: exists && !create);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        // A completed rename must never be retried if cancellation arrives during verification.
        try
        {
            VerifyNoReparsePoints(path);
            var (saved, savedBom) = await ReadUtf8Async(path, CancellationToken.None).ConfigureAwait(false);
            if (saved != content || savedBom != hasBom)
                throw new IOException("Содержимое изменилось после записи.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return FileAction($"Запись выполнена, проверка не пройдена — {path}",
                "Denied: не удалось подтвердить содержимое после записи. " + ex.Message);
        }

        return FileAction($"{(exists ? "Изменён" : "Создан")} файл — {path}", exists ? "Файл изменён." : "Файл создан.");
    }

    private static async Task<(string Text, bool Bom)> ReadUtf8Async(string path, CancellationToken token)
    {
        VerifyNoReparsePoints(path);
        using var parents = FileIdentity.LockParents(path);
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        FileIdentity.ValidateHandle(input.SafeFileHandle, path);
        if (input.Length > MaxTextBytes) throw new IOException("Файл превышает 1 МБ.");
        var bytes = new byte[(int)input.Length];
        await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        var hasBom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        string text;
        try { text = Utf8.GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0)); }
        catch (DecoderFallbackException) { throw new IOException("Файл не является текстом UTF-8."); }
        if (text.Contains('\0')) throw new IOException("Файл содержит двоичные данные.");
        RejectSecrets(text);
        return (text, hasBom);
    }

    private static void RejectSecrets(string text)
    {
        if (System.Text.RegularExpressions.Regex.IsMatch(text,
            @"(?im)(?:-----BEGIN [\w ]*PRIVATE KEY-----|\b(?:sk[-_]|kl_live_|gh[pousr]_|github_pat_)[\w-]{16,}|(?:api[_-]?key|password|access_token|client_secret)[""']?\s*[:=]\s*[""']?[^\s""']{6,})",
            System.Text.RegularExpressions.RegexOptions.NonBacktracking))
            throw new IOException("Файл содержит возможный секрет.");
    }

    private static string FindUnusedName(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        var folder = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        for (var index = 2; index < 10_000; index++)
        {
            var candidate = Path.Combine(folder, $"{stem} ({index}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
        throw new IOException("Укажи уникальное имя файла.");
    }

    private static (long Length, DateTime Write, DateTime Created) ReadStamp(string path)
    {
        var info = new FileInfo(path);
        return (info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc);
    }

    private static void EnsureUnchanged(string path, (long Length, DateTime Write, DateTime Created) before)
    {
        VerifyNoReparsePoints(path);
        if (!File.Exists(path) || ReadStamp(path) != before)
            throw new IOException("Файл изменился после запроса. Повтори команду.");
    }

    private static (string Path, string? Error) Resolve(IReadOnlyList<string> folders, string requested, bool preferExisting)
    {
        var roots = folders.Where(folder => !string.IsNullOrWhiteSpace(folder) && Path.IsPathFullyQualified(folder))
            .Select(TryFullPath).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (roots.Length == 0) return (requested, "в настройках не выбраны разрешённые папки.");

        var original = requested;
        if (requested.StartsWith(@"\\") || requested.StartsWith("//") || requested.Any(char.IsControl) ||
            requested.Split(['/', '\\']).Any(part => part == ".."))
            return (original, "путь находится вне разрешённых папок или содержит недопустимые символы.");
        if (requested.StartsWith(@"\\?\", StringComparison.Ordinal) || requested.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            (Path.IsPathRooted(requested) && !Path.IsPathFullyQualified(requested)))
            return (original, "неподдерживаемый путь Windows.");
        var rooted = Path.IsPathFullyQualified(requested);
        if (rooted)
        {
            if (TryFullPath(requested) is not { } targetPath) return (original, "недопустимый путь.");
            requested = targetPath;
        }
        else requested = requested.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        if (!rooted && requested.Length > 0)
        {
            var parts = requested.Split(Path.DirectorySeparatorChar, 2);
            var matchingRoots = roots.Where(root => Path.GetFileName(root).Equals(parts[0], StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matchingRoots.Length > 0)
            {
                roots = matchingRoots;
                requested = parts.Length == 2 ? parts[1] : "";
            }
        }

        var candidates = new List<string>();
        foreach (var root in roots)
        {
            var path = rooted ? requested : TryFullPath(requested.Length == 0 ? root : Path.Combine(root, requested));
            if (path is null) continue;
            var relative = Path.GetRelativePath(root, path);
            if (Path.IsPathRooted(relative) || relative == ".." ||
                relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;
            if (relative != "." && relative.Split(Path.DirectorySeparatorChar).Any(IsInvalidSegment))
                return (original, "недопустимое имя файла или папки.");
            candidates.Add(path);
        }

        if (candidates.Count == 0) return (original, "путь находится вне разрешённых папок.");
        var existing = preferExisting ? candidates.Where(path => File.Exists(path) || Directory.Exists(path))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : [];
        if (existing.Length > 1) return (original, "найдено несколько совпадений, укажи полный путь.");
        var chosen = existing.Length == 1 ? existing[0] : candidates[0];
        try
        {
            VerifyNoReparsePoints(chosen);
            return (chosen, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (chosen, ex.Message);
        }
    }

    private static bool IsInvalidSegment(string name)
    {
        if (name.EndsWith('.') || name.EndsWith(' ') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return true;
        if (!OperatingSystem.IsWindows()) return false;
        var stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                (stem[3] is >= '0' and <= '9' or '¹' or '²' or '³'));
    }

    private static bool SensitivePath(string path) => path.Split(['/', '\\']).Any(part =>
        part.ToLowerInvariant() is ".ssh" or ".aws" or ".azure" or ".gnupg" or ".git" or ".npmrc" or ".netrc" or "secrets.json" or "credentials" or "login data" or "cookies" or "local state" or "key4.db" or "logins.json" ||
        part.StartsWith(".env",StringComparison.OrdinalIgnoreCase) ||
        Path.GetExtension(part).ToLowerInvariant() is ".pem" or ".key" or ".pfx" or ".kdbx" or ".p12");

    private static void VerifyNoReparsePoints(string path)
    {
        if (SensitivePath(path)) throw new IOException("Закрытый путь.");
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("символические ссылки и точки перенаправления не поддерживаются.");
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        }
    }

    private static string? TryFullPath(string path)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }

    private static string Missing(string path, string kind) =>
        FileAction($"Не удалось выполнить операцию — {path}", $"Denied: {kind} не найден.");

    private static string FileAction(string title, string result) => $"FILE_ACTION:{title}\n{result}";
}
