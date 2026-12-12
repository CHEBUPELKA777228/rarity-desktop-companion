using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Rarity.Core.AI;

public static partial class LocalFileActions
{
    private static async Task<string> TransferAsync(string name, string source, JsonElement args,
        IReadOnlyList<string> folders, Func<string, string, CancellationToken, Task<bool>> confirm, CancellationToken token)
    {
        if (!File.Exists(source)) return Missing(source, "файл");
        var target = StringArgument(args, "destination");
        if (string.IsNullOrWhiteSpace(target) || target.Length > 500)
            return "Denied: укажи имя конечного файла.";
        if (name == "rename_file" && Path.GetFileName(target) != target)
            return "Denied: для переименования укажи только новое имя.";
        if (!Path.IsPathRooted(target))
            target = Path.Combine(Path.GetDirectoryName(source)!, target);
        var (destination, error) = Resolve(folders, target, false);
        if (error is not null) return "Denied: " + error;
        var parent = Path.GetDirectoryName(destination);
        if (parent is null || !Directory.Exists(parent)) return "Denied: папка назначения не найдена.";
        if (File.Exists(destination) || Directory.Exists(destination)) return "Denied: имя уже занято.";
        var copy = name == "copy_file";
        if (!copy && !string.Equals(Path.GetPathRoot(source), Path.GetPathRoot(destination), StringComparison.OrdinalIgnoreCase))
            return "Denied: перемещение между дисками недоступно. Можно запросить копирование.";
        var sourceId = FileIdentity.Of(source);
        if (Path.GetExtension(source).ToLowerInvariant() is ".txt" or ".json" or ".ini" or ".yaml" or ".yml" or ".toml" or ".config" or ".csv" or ".md")
            await ReadUtf8Async(source, token).ConfigureAwait(false);
        var folderId = FileIdentity.Of(parent, directory: true);
        var before = ReadStamp(source);
        var verb = copy ? "Копировать" : name == "rename_file" ? "Переименовать" : "Переместить";
        if (!await confirm(verb, $"{source}\n→ {destination}", token).ConfigureAwait(false))
            return "Denied: отменено.";
        token.ThrowIfCancellationRequested();
        using var sourceParents = FileIdentity.LockParents(source);
        using var destinationParents = FileIdentity.LockParents(destination);
        folderId.Check(parent, directory: true);
        EnsureUnchanged(source, before);
        VerifyNoReparsePoints(destination);
        using var input = !copy && OperatingSystem.IsWindows()
            ? FileIdentity.OpenForRename(source, false)
            : new FileStream(source, FileMode.Open, FileAccess.Read,
            copy ? FileShare.Read : FileShare.Read | FileShare.Delete, 65536, FileOptions.Asynchronous);
        if (FileIdentity.ValidateHandle(input.SafeFileHandle, source) != sourceId)
            throw new IOException("Исходный файл изменился.");
        if (copy)
        {
            var temp = Path.Combine(parent, ".rarity-copy-" + Guid.NewGuid().ToString("N") + ".tmp");
            await using var output = OperatingSystem.IsWindows()
                ? FileIdentity.OpenForRename(temp, true)
                : new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                FileShare.Delete, 65536, FileOptions.Asynchronous);
            var tempId = FileIdentity.ValidateHandle(output.SafeFileHandle, temp);
            try
            {
                await input.CopyToAsync(output, token).ConfigureAwait(false);
                await output.FlushAsync(token).ConfigureAwait(false);
                if (input.Length != output.Length) throw new IOException("Копия неполная.");
                token.ThrowIfCancellationRequested();
                FileIdentity.Rename(output, temp, destination);
                if (FileIdentity.ValidateHandle(output.SafeFileHandle, destination) != tempId)
                    throw new IOException("Не удалось подтвердить копию.");
            }
            finally
            {
                if (File.Exists(temp) && FileIdentity.ValidateHandle(output.SafeFileHandle, temp) == tempId)
                {
                    if (OperatingSystem.IsWindows()) FileIdentity.DiscardTemporary(output);
                    else File.Delete(temp);
                }
            }
        }
        else
        {
            sourceId.Check(source);
            token.ThrowIfCancellationRequested();
            FileIdentity.Rename(input, source, destination);
            sourceId.Check(destination);
        }
        var result = copy ? "Скопирован файл" : name == "rename_file" ? "Переименован файл" : "Перемещён файл";
        return FileAction($"{result} — {source} → {destination}", $"{result} — {destination}");
    }

    private readonly record struct FileIdentity(uint Volume, ulong Index)
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Info
        {
            public uint Attributes, CreatedLo, CreatedHi, AccessLo, AccessHi, WriteLo, WriteHi;
            public uint Volume, SizeHi, SizeLo, Links, IndexHi, IndexLo;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
            nint security, FileMode mode, uint flags, nint template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out Info info);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint size, uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, byte[] data, uint length);

        internal static FileStream OpenForRename(string path, bool create)
        {
            // DELETE access on the verified object, no sharing for replacement or writes.
            var handle = CreateFile(path, 0x10000u | (create ? 0x40000000u : 0x80000000u),
                FileShare.Read, 0, create ? FileMode.CreateNew : FileMode.Open, 0x40200000, 0);
            if (handle.IsInvalid) throw new IOException("Не удалось заблокировать файл для переноса.");
            try { return new FileStream(handle, create ? FileAccess.Write : FileAccess.Read, 65536, true); }
            catch { handle.Dispose(); throw; }
        }

        internal static void Rename(FileStream stream, string source, string destination)
        {
            if (!OperatingSystem.IsWindows()) { File.Move(source, destination, false); return; }
            // FILE_RENAME_INFO, ReplaceIfExists=FALSE and RootDirectory=NULL.
            var name = Encoding.Unicode.GetBytes(destination);
            var lengthOffset = 2 * IntPtr.Size;
            var data = new byte[lengthOffset + 4 + name.Length + 2];
            BitConverter.TryWriteBytes(data.AsSpan(lengthOffset), name.Length);
            name.CopyTo(data, lengthOffset + 4);
            if (!SetFileInformationByHandle(stream.SafeFileHandle, 3, data, (uint)data.Length))
                throw new IOException("Нельзя переместить файл без перезаписи.", new System.ComponentModel.Win32Exception());
        }

        internal static void DiscardTemporary(FileStream stream)
        {
            if (!SetFileInformationByHandle(stream.SafeFileHandle, 4, [1], 1))
                throw new IOException("Не удалось убрать временный файл копирования.");
        }

        internal static FileIdentity ValidateHandle(SafeFileHandle handle, string path, bool directory = false)
        {
            if (!OperatingSystem.IsWindows()) return default;
            var actual = new StringBuilder(32768);
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
                (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0 ||
                (!directory && info.Links != 1) ||
                GetFinalPathNameByHandle(handle, actual, (uint)actual.Capacity, 0) is 0 or >= 32768 ||
                !string.Equals(actual.ToString(), @"\\?\" + Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Путь изменился или ведёт к ссылке.");
            return new(info.Volume, ((ulong)info.IndexHi << 32) | info.IndexLo);
        }

        internal static FileIdentity Of(string path, bool directory = false)
        {
            if (!OperatingSystem.IsWindows()) return default;
            using var handle = CreateFile(path, 0, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, 0x02200000, 0);
            return ValidateHandle(handle, path, directory);
        }

        internal void Check(string path, bool directory = false)
        {
            if (Of(path, directory) != this) throw new IOException("Файл или папка изменились после подтверждения.");
        }

        internal static IDisposable LockParents(string path)
        {
            var locks = new ParentLocks();
            if (!OperatingSystem.IsWindows()) return locks;
            try
            {
                var folders = new Stack<string>();
                for (var dir = Path.GetDirectoryName(path); dir != null && dir != Path.GetPathRoot(dir); dir = Path.GetDirectoryName(dir))
                    folders.Push(dir);
                foreach (var dir in folders)
                {
                    var handle = CreateFile(dir, 0, FileShare.ReadWrite, 0, FileMode.Open, 0x02200000, 0);
                    locks.Add(handle);
                    ValidateHandle(handle, dir, true);
                }
                VerifyNoReparsePoints(path);
                return locks;
            }
            catch { locks.Dispose(); throw; }
        }

        private sealed class ParentLocks : List<SafeFileHandle>, IDisposable
        {
            public void Dispose() { foreach (var handle in this) handle.Dispose(); }
        }
    }
}
