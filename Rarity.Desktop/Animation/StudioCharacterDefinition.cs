using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Rarity.Desktop.Rendering;
using SkiaSharp;

namespace Rarity.Desktop.Animation;

internal sealed class StudioCharacterDefinition
{
    internal const string FileName = "studio-character.json";
    internal const int Version = 1;
    internal const int MaximumWalkFps = 24;
    internal const int MaxArtworkCharacters = 48_000_000;
    internal int Width { get; private set; }
    internal int Height { get; private set; }
    public int SchemaVersion { get; set; } = Version;
    public int CanvasWidth { get => Width; set => Width = value; }
    public int CanvasHeight { get => Height; set => Height = value; }
    public Dictionary<string, string[]> Art { get; set; } = new(StringComparer.Ordinal);
    public StudioPoint? Arrival { get; set; }
    public StudioPoint? Feet { get; set; }
    public StudioPoint? HeadPivot { get; set; }
    public StudioPoint? GazeOrigin { get; set; }
    public StudioPoint? TurnLeftEye { get; set; }
    public StudioPoint? TurnRightEye { get; set; }
    public StudioPoint? MagicOrigin { get; set; }
    public bool MirrorWalk { get; set; }
    public bool MirrorIdle { get; set; }
    public int SquintEye { get; set; } = 1;
    public int WalkFps { get; set; } = 12;
    public StudioLayerProject? LayerProject { get; set; }
    public bool AutoBlinkEyes { get; set; }
    public float MagicAngle { get; set; }
    public float MagicScale { get; set; } = 1;
    public Dictionary<string, StudioWalkFace[]> WalkFaces { get; set; } = new(StringComparer.Ordinal);

    internal double EffectiveWalkFps => Math.Clamp(WalkFps, 1, MaximumWalkFps);

    internal static string Library => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Rarity", "Characters");

    internal static string StudioSettings(string character)
    {
        var id = Path.GetFileName(character);
        var root = Path.Combine(Library, id);
        return File.Exists(Path.Combine(root, FileName)) ? Path.Combine(root, "studio") :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rarity", "Studio", id);
    }

    internal static StudioCharacterDefinition Read(string root) =>
        Read(File.ReadAllBytes(Path.Combine(root, FileName)));

    internal static StudioCharacterDefinition Read(ReadOnlySpan<byte> data)
    {
        var rig = JsonSerializer.Deserialize<StudioCharacterDefinition>(data);
        if (rig is null || rig.SchemaVersion != Version || rig.Art is null ||
            rig.Width is < 1 or > 1024 || rig.Height is < 1 or > 1024 || rig.Art.Count > 64 || !rig.Has("body") ||
            rig.Art.Values.Any(frames => frames is not { Length: > 0 and <= 240 } || frames.Any(string.IsNullOrWhiteSpace)) ||
            rig.Art.Values.SelectMany(frames => frames).Sum(frame => (long)frame.Length) > MaxArtworkCharacters)
            throw new InvalidDataException(UiText.L("The character package is damaged or was created in another Studio version.", "Пакет персонажа повреждён или создан в другой версии Студии."));
        return rig;
    }

    internal bool Has(string role) => Art.TryGetValue(role, out var frames) && frames is { Length: > 0 };

    internal StudioPoint? Anchor(string role) => role switch
    {
        "feet" => Feet, "arrival" => Arrival, "head" => HeadPivot, "gaze" => GazeOrigin,
        "turn-left" => TurnLeftEye, "turn-right" => TurnRightEye, "magic" => MagicOrigin,
        _ => null
    };

    internal void SetAnchor(string role, StudioPoint? point)
    {
        switch (role)
        {
            case "feet": Feet = point; break;
            case "arrival": Arrival = point; break;
            case "head": HeadPivot = point; break;
            case "gaze": GazeOrigin = point; break;
            case "turn-left": TurnLeftEye = point; break;
            case "turn-right": TurnRightEye = point; break;
            case "magic": MagicOrigin = point; break;
        }
    }

    internal static string[] OrderFrames(IEnumerable<string> files) => files
        .OrderBy(file => Regex.Replace(Path.GetFileName(file), @"\d+", match => match.Value.PadLeft(12, '0')),
            StringComparer.OrdinalIgnoreCase).ToArray();

    internal void SetArtwork(string role, IEnumerable<XElement> sources)
    {
        var documents = sources.Select(source => new XElement(source)).ToArray();
        if (documents.Length is 0 or > 240) throw new InvalidDataException(UiText.L("Select between 1 and 240 SVG frames.", "Выберите от 1 до 240 кадров SVG."));
        if (role != "body" && !Has("body")) throw new InvalidDataException(UiText.L("Load the base pose first.", "Сначала загрузите базовую позу."));
        var sourceBox = StudioSvgArtwork.ViewBox(documents[0]);
        var ratio = sourceBox.Width / sourceBox.Height;
        var width = role == "body" ? Math.Max(1, (int)Math.Round(768 * Math.Min(1, ratio))) : Width;
        var height = role == "body" ? Math.Max(1, (int)Math.Round(768 / Math.Max(1, ratio))) : Height;
        if (role == "body" && Art.Keys.Any(key => key != "body") && (width != Width || height != Height))
            throw new InvalidDataException(UiText.L("The new pose has different canvas proportions. Remove the other artwork or create a new character.", "У новой позы другие пропорции холста. Удалите остальные рисунки или создайте нового персонажа."));
        var frames = documents.Select(doc => StudioSvgArtwork.Normalize(doc, width, height)).ToArray();
        if (frames.Sum(frame => (long)frame.Length) +
            Art.Where(entry => entry.Key != role).SelectMany(entry => entry.Value).Sum(frame => (long)frame.Length) > MaxArtworkCharacters)
            throw new InvalidDataException(UiText.L("There is too much artwork. Reduce the number of frames or simplify the SVGs.", "Слишком много графики. Сократите число кадров или упростите SVG."));
        Width = width;
        Height = height;
        Art[role] = frames;
    }

    internal static string ValidateName(string name)
    {
        name = name.Trim();
        if (name.Length is 0 or > 64 || name.Any(c => !char.IsLetterOrDigit(c) && c is not (' ' or '-' or '_')) ||
            Regex.IsMatch(name, @"^(?:rarity|placeholder|con|prn|aux|nul|com[0-9]|lpt[0-9])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new InvalidDataException(UiText.L("Enter a name with 1–64 letters, digits, spaces, hyphens, or underscores.", "Введите имя из 1–64 букв, цифр, пробелов, дефисов или подчёркиваний."));
        return name;
    }

    internal string SaveToLibrary(string name, string? existingRoot = null) => Save(name, Library, existingRoot);

    internal string Save(string name, string library, string? existingRoot = null, Action<string>? writeSettings = null)
    {
        name = ValidateName(name);
        if (!Has("body")) throw new InvalidDataException(UiText.L("Add an SVG for the base pose.", "Добавьте базовую позу SVG."));
        Directory.CreateDirectory(library);
        var dest = Path.Combine(library, name);
        var editing = existingRoot is not null &&
            string.Equals(Path.GetFullPath(existingRoot), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase);
        if (Directory.Exists(dest) && !editing) throw new IOException(UiText.L("A character with this name already exists.", "Персонаж с таким именем уже есть."));
        var draft = Path.Combine(library, ".draft-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(draft);
        try
        {
            Write(draft, name);
            writeSettings?.Invoke(draft);
            using (CharacterScene.LoadForStudio(draft)) { }
            if (editing)
                File.Move(Path.Combine(draft, FileName), Path.Combine(dest, FileName), overwrite: true);
            else
                Directory.Move(draft, dest);
            return dest;
        }
        finally
        {
            if (Directory.Exists(draft)) Directory.Delete(draft, recursive: true);
        }
    }

    internal void Write(string root, string name)
    {
        File.WriteAllBytes(Path.Combine(root, FileName), Serialize());
        File.WriteAllBytes(Path.Combine(root, "character.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = name, name,
            canvas = new { width = Width, height = Height },
            clips = new Dictionary<string, string>(),
            expressions = "expressions.json",
            default_expression = "neutral",
            nodes = Array.Empty<object>()
        }));
        File.WriteAllText(Path.Combine(root, "expressions.json"), """{"expressions":{"neutral":{}}}""");
    }

    internal byte[] Serialize() => JsonSerializer.SerializeToUtf8Bytes(this);
}

internal readonly record struct StudioWalkFace(bool FullFrame, float X, float Y);

internal readonly record struct StudioPoint(double X, double Y)
{
    internal SKPoint ToPixels(int width, int height) => new((float)(X * width), (float)(Y * height));
    internal bool InCanvas => double.IsFinite(X) && double.IsFinite(Y) && X is >= 0 and <= 1 && Y is >= 0 and <= 1;
}

internal static partial class StudioSvgArtwork
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";
    private static readonly HashSet<string> Definitions = new(StringComparer.Ordinal)
        { "defs", "style", "clipPath", "mask", "linearGradient", "radialGradient", "filter", "symbol", "pattern", "marker" };

    internal static XElement Load(string path)
    {
        using var stream = File.OpenRead(path);
        return Load(stream);
    }

    internal static bool IsDefinition(XElement element) => Definitions.Contains(element.Name.LocalName);

    internal static XElement Load(Stream stream)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 8_000_000
        });
        var root = XElement.Load(reader);
        if (root.Name != Svg + "svg") throw new InvalidDataException(UiText.L("The file must contain SVG artwork.", "Файл должен содержать рисунок SVG."));
        foreach (var item in root.DescendantsAndSelf())
        {
            if (item.Name.LocalName is "script" or "foreignObject")
                throw new InvalidDataException(UiText.L("The SVG must contain artwork without embedded scripts or HTML.", "SVG должен состоять из рисунка без встроенных скриптов и HTML."));
            foreach (var attribute in item.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration))
                CheckReference(attribute.Name.LocalName, attribute.Value);
            if (item.Name.LocalName == "style") CheckReference("style", item.Value);
        }
        return root;
    }

    private static void CheckReference(string name, string value)
    {
        static bool InlineReference(string reference) => reference.StartsWith('#') ||
            RasterDataUri().IsMatch(reference);
        if (name.StartsWith("on", StringComparison.OrdinalIgnoreCase) ||
            name == "base" || name is "href" or "src" && !InlineReference(value.Trim()) ||
            value.Contains("@import", StringComparison.OrdinalIgnoreCase) ||
            UrlReference().Matches(value).Any(match => !InlineReference(match.Groups[1].Value.Trim().Trim('\'', '"'))))
            throw new InvalidDataException(UiText.L("The SVG must be self-contained. Embed the images and remove external references.", "SVG должен быть автономным. Встройте изображения в файл и удалите внешние ссылки."));
    }

    internal static IEnumerable<XElement> LayerChoices(XElement root) =>
        root.Descendants().Where(node => node.Name == Svg + "g" &&
            !node.Ancestors().Any(ancestor => Definitions.Contains(ancestor.Name.LocalName)));

    internal static XElement Layer(XElement root, XElement selected)
    {
        var lineage = selected.AncestorsAndSelf().ToHashSet();
        XElement? Copy(XElement node)
        {
            if (node == selected || Definitions.Contains(node.Name.LocalName)) return new XElement(node);
            return lineage.Contains(node) ? new XElement(node.Name, node.Attributes(), node.Elements().Select(Copy)) : null;
        }
        return Copy(root)!;
    }

    internal static SKRect ViewBox(XElement root)
    {
        var raw = ((string?)root.Attribute("viewBox"))?.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        static float Number(string? value) => float.TryParse(value?.Trim().Replace("px", ""), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var result) && float.IsFinite(result) ? result : float.NaN;
        var x = raw?.Length == 4 ? Number(raw[0]) : 0;
        var y = raw?.Length == 4 ? Number(raw[1]) : 0;
        var width = Number(raw?.Length == 4 ? raw[2] : (string?)root.Attribute("width"));
        var height = Number(raw?.Length == 4 ? raw[3] : (string?)root.Attribute("height"));
        if (!float.IsFinite(x) || !float.IsFinite(y) || !(width > 0) || !(height > 0) ||
            !float.IsFinite(width / height) || width / height is > 100 or < .01f)
            throw new InvalidDataException(UiText.L("The SVG needs a valid viewBox or dimensions in pixels.", "У SVG должен быть корректный viewBox или размер в пикселях."));
        return SKRect.Create(x, y, width, height);
    }

    internal static string Normalize(XElement root, int width, int height)
    {
        var view = ViewBox(root);
        if (Math.Abs(view.Width / view.Height - (double)width / height) / (view.Width / view.Height) > .06)
            throw new InvalidDataException(UiText.L("Export layers and frames with the same canvas proportions as the base pose.", "Экспортируйте слои и кадры с такими же пропорциями страницы, как у базовой позы."));
        root.SetAttributeValue("viewBox", FormattableString.Invariant($"{view.Left} {view.Top} {view.Width} {view.Height}"));
        root.SetAttributeValue("width", width);
        root.SetAttributeValue("height", height);
        return root.ToString(SaveOptions.DisableFormatting);
    }

    [GeneratedRegex(@"url\s*\(\s*([^)]*)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlReference();

    [GeneratedRegex(@"^data:image/(?:png|jpeg|webp|gif);base64,[A-Za-z0-9+/=\s]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RasterDataUri();
}
