using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rarity.Desktop.Animation;

internal sealed partial class StudioCharacterPackage
{
    private const int MaxUncompressedBytes = 96 * 1024 * 1024;
    private const int MaxEntries = 96;
    private const string NameEntry = "name.txt";
    private const string ScaleEntry = "studio/appearance/scale.json";
    private const string RigEntry = StudioCharacterDefinition.FileName;
    private readonly Dictionary<string, byte[]> _settings;

    private StudioCharacterPackage(string name, StudioCharacterDefinition definition, Dictionary<string, byte[]> settings)
    {
        Name = name;
        Definition = definition;
        _settings = settings;
    }

    internal string Name { get; }
    internal StudioCharacterDefinition Definition { get; }

    internal static void Export(string root, string dest)
    {
        var name = StudioCharacterDefinition.ValidateName(Path.GetFileName(root));
        var rig = StudioCharacterDefinition.Read(root);
        var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [NameEntry] = Encoding.UTF8.GetBytes(name),
            [RigEntry] = rig.Serialize()
        };
        var profile = Path.Combine(root, "studio");
        var scale = Path.Combine(profile, "appearance", "scale.json");
        if (File.Exists(scale)) entries.Add(ScaleEntry, LoadEntry(scale));
        if (Directory.Exists(profile))
            foreach (var clip in Directory.EnumerateFiles(profile, "*.json"))
            {
                var nameInPackage = "studio/" + Path.GetFileName(clip);
                if (ClipEntry().IsMatch(nameInPackage)) entries.Add(nameInPackage, LoadEntry(clip));
            }
        if (entries.Count > MaxEntries || entries.Values.Sum(data => (long)data.Length) > MaxUncompressedBytes)
            throw new InvalidDataException(UiText.L("The package is too large. Reduce the number of frames or simplify the SVGs.", "Пакет слишком большой. Сократите число кадров или размер SVG."));

        var temp = dest + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
                foreach (var (nameInPackage, data) in entries)
                {
                    using var file = archive.CreateEntry(nameInPackage, CompressionLevel.Optimal).Open();
                    file.Write(data);
                }
            File.Move(temp, dest, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    internal static StudioCharacterPackage Open(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        if (archive.Entries.Count is < 2 or > MaxEntries ||
            archive.Entries.Sum(entry => (double)entry.Length) > MaxUncompressedBytes)
            throw new InvalidDataException(UiText.L("The character package has an invalid size or structure.", "Размер или структура пакета персонажа неверны."));
        var entries = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName;
            if (name is not (NameEntry or RigEntry or ScaleEntry) && !ClipEntry().IsMatch(name))
                throw new InvalidDataException(UiText.L("The package contains an unknown file.", "В пакете найден неизвестный файл."));
            using var stream = entry.Open();
            var bytes = new byte[checked((int)entry.Length)];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1 || !entries.TryAdd(name, bytes))
                throw new InvalidDataException(UiText.L("The package contains damaged or duplicate files.", "Повреждённые или повторяющиеся файлы в пакете."));
        }
        if (!entries.Remove(NameEntry, out var nameBytes) || nameBytes.Length > 256 || !entries.Remove(RigEntry, out var rigBytes))
            throw new InvalidDataException(UiText.L("The package has no character name or artwork.", "В пакете нет имени или рисунков персонажа."));
        var title = StudioCharacterDefinition.ValidateName(Encoding.UTF8.GetString(nameBytes));
        var rig = StudioCharacterDefinition.Read(rigBytes);
        foreach (var (name, data) in entries)
        {
            if (name == ScaleEntry)
            {
                if (JsonSerializer.Deserialize<int>(data) is < StudioCharacterScale.Minimum or > StudioCharacterScale.Maximum)
                    throw new InvalidDataException(UiText.L("The package contains an invalid character scale.", "В пакете неверный масштаб персонажа."));
            }
            else ValidateClip(data);
        }
        return new StudioCharacterPackage(title, rig, entries);
    }

    internal string Install(string library, string name, StudioCharacterDefinition? edited = null) =>
        (edited ?? Definition).Save(name, library, writeSettings: root =>
    {
        foreach (var (relative, data) in _settings)
        {
            var file = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, data);
        }
    });

    private static byte[] LoadEntry(string path)
    {
        if (new FileInfo(path).Length > MaxUncompressedBytes)
            throw new InvalidDataException(UiText.L("A file exceeds the package size limit.", "Один из файлов превышает лимит размера пакета."));
        return File.ReadAllBytes(path);
    }

    private static void ValidateClip(byte[] data)
    {
        var clip = JsonSerializer.Deserialize<StudioAnimation>(data);
        if (clip is null || clip.Frames is null || clip.Motions is null || clip.Frames.Count > 240 ||
            clip.Fps is < 1 or > 120 || !float.IsFinite(clip.X) || !float.IsFinite(clip.Y) ||
            clip.Frames.Any(frame => frame is null || frame.Count > 256))
            throw new InvalidDataException(UiText.L("The package contains a damaged Studio animation.", "В пакете повреждена анимация Студии."));
        foreach (var part in clip.Frames.SelectMany(frame => frame))
        {
            if (part is null || string.IsNullOrWhiteSpace(part.Name) || string.IsNullOrWhiteSpace(part.Svg))
                throw new InvalidDataException(UiText.L("A Studio animation has a missing layer.", "В анимации Студии отсутствует слой."));
            using var svg = new MemoryStream(Encoding.UTF8.GetBytes(part.Svg));
            StudioSvgArtwork.Load(svg);
        }
    }

    [GeneratedRegex(@"^studio/[a-z0-9_% -]{1,120}\.json$", RegexOptions.CultureInvariant)]
    private static partial Regex ClipEntry();
}
