using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SkiaSharp;
using Svg.Skia;

namespace Rarity.Desktop.Animation;

internal sealed class StudioLayerEdit
{
    public string Role { get; set; } = "";
    public float X { get; set; }
    public float Y { get; set; }
    public float Rotation { get; set; }
    public float Scale { get; set; } = 1;
    public StudioPoint? Pivot { get; set; }
    internal bool IsIdentity => X == 0 && Y == 0 && Rotation == 0 && Scale == 1;
}

internal sealed partial class StudioLayerProject
{
    public string Source { get; set; } = "";
    public Dictionary<string, StudioLayerEdit> Edits { get; set; } = new(StringComparer.Ordinal);
    internal sealed record Layer(string Key, string Name, int Depth, XElement Element)
    {
        public string DisplayName => new string(' ', Math.Min(Depth * 3, 24)) + Name;
    }

    internal static StudioLayerProject Import(XElement source)
    {
        var project = new StudioLayerProject { Source = source.ToString(SaveOptions.DisableFormatting) };
        var claimed = new HashSet<string>();
        foreach (var layer in Layers(source))
        {
            var role = Guess(layer.Name);
            if (role.Length != 0 && claimed.Add(role)) project.Edit(layer.Key).Role = role;
        }
        return project;
    }

    internal XElement ReadSource()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Source));
        return StudioSvgArtwork.Load(stream);
    }

    internal StudioLayerEdit Edit(string key)
    {
        if (!Edits.TryGetValue(key, out var edit)) Edits.Add(key, edit = new());
        return edit;
    }

    internal static Layer[] Layers(XElement root)
    {
        var items = new List<Layer>();
        void Visit(XElement element, string key, int depth)
        {
            foreach (var (child, index) in element.Elements().Select((child, index) => (child, index)))
            {
                var name = child.Name.LocalName;
                if (name is not ("g" or "path" or "rect" or "circle" or "ellipse" or "polygon" or "polyline" or "line" or "image" or "text" or "use" or "svg"))
                    continue;
                var path = key.Length == 0 ? index.ToString(CultureInfo.InvariantCulture) : $"{key}/{index}";
                var label = Label(child) ?? $"{(name is "g" or "svg" ? "Группа" : "Фигура")} {index + 1}";
                items.Add(new(path, label, depth, child));
                if (name is "g" or "svg") Visit(child, path, depth + 1);
            }
        }
        Visit(root, "", 0);
        return items.ToArray();
    }

    internal XElement DrawSource(string? only = null, IEnumerable<string>? exclude = null)
    {
        var source = ReadSource();
        return Draw(source, only, exclude?.ToHashSet(StringComparer.Ordinal) ?? [], Layers(source));
    }

    internal void Apply(StudioCharacterDefinition draft, StudioLayerProject? previous)
    {
        var source = ReadSource();
        var layers = Layers(source);
        var assignments = layers.Where(layer => Edits.TryGetValue(layer.Key, out var edit) && CompiledRole(edit.Role))
            .ToDictionary(layer => layer.Key, layer => Edits[layer.Key].Role, StringComparer.Ordinal);
        if (previous is not null)
            foreach (var old in previous.Edits.Values.Where(edit => CompiledRole(edit.Role)))
                if (!assignments.ContainsValue(old.Role)) draft.Art.Remove(old.Role);
        draft.SetArtwork("body", [Draw(source, null, assignments.Keys.ToHashSet(), layers)]);
        foreach (var (key, role) in assignments)
            draft.SetArtwork(role, [Draw(source, key, assignments.Keys.Where(other => other != key).ToHashSet(), layers)]);
        if (draft.HeadPivot is null && assignments.FirstOrDefault(item => item.Value == "head").Key is { } head &&
            Center(Draw(source, head, [], layers)) is { } headCenter)
            draft.HeadPivot = new(headCenter.X, Math.Clamp(headCenter.Y + .10, 0, 1));
        draft.AutoBlinkEyes = assignments.Values.Any(role => role is "eye1.open" or "eye2.open");
        draft.LayerProject = this;
    }

    internal void ApplyWalk(StudioCharacterDefinition draft, string role, XElement[] frames)
    {
        var source = ReadSource();
        var assignments = Layers(source).Where(layer =>
            Edits.TryGetValue(layer.Key, out var edit) && CompiledRole(edit.Role)).ToArray();
        var topLevel = assignments.Where(layer => !assignments.Any(parent => layer.Key.StartsWith(parent.Key + "/", StringComparison.Ordinal))).ToArray();
        var head = topLevel.FirstOrDefault(layer => Edits[layer.Key].Role == "head") ?? topLevel.FirstOrDefault();
        if (head is null)
        {
            draft.SetArtwork(role, frames);
            draft.WalkFaces.Remove(role);
            return;
        }
        var rest = Center(Draw(source, head.Key, [], Layers(source)));
        var metadata = new List<StudioWalkFace>(frames.Length);
        var artwork = new List<XElement>(frames.Length);
        foreach (var frame in frames)
        {
            var layers = Layers(frame);
            var matches = topLevel.Select(assigned =>
            {
                var label = Label(assigned.Element);
                var matches = label is null ? [] : layers.Where(layer => Label(layer.Element) == label).ToArray();
                return matches.Length == 1 ? matches[0] : null;
            }).ToArray();
            if (matches.Any(layer => layer is null) || rest is null ||
                Center(Draw(frame, matches[Array.IndexOf(topLevel, head)]!.Key, [], layers, applyEdits: false)) is not { } moved)
            {
                metadata.Add(new(true, 0, 0));
                artwork.Add(frame);
                continue;
            }
            metadata.Add(new(false, moved.X - rest.Value.X, moved.Y - rest.Value.Y));
            artwork.Add(Draw(frame, null, matches.Select(match => match!.Key).ToHashSet(), layers, applyEdits: false));
        }
        draft.SetArtwork(role, artwork);
        draft.WalkFaces[role] = metadata.ToArray();
    }

    private static SKPoint? Center(XElement artwork)
    {
        var box = StudioSvgArtwork.ViewBox(artwork);
        var scale = 160 / Math.Max(box.Width, box.Height);
        var width = Math.Max(1, (int)Math.Round(box.Width * scale));
        var height = Math.Max(1, (int)Math.Round(box.Height * scale));
        var thumbnail = new XElement(artwork);
        thumbnail.SetAttributeValue("viewBox", FormattableString.Invariant($"{box.Left} {box.Top} {box.Width} {box.Height}"));
        thumbnail.SetAttributeValue("width", width);
        thumbnail.SetAttributeValue("height", height);
        var svg = thumbnail.ToString(SaveOptions.DisableFormatting);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(svg));
        using var picture = new SKSvg();
        if (picture.Load(stream) is not { } drawing) return null;
        using var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        canvas.DrawPicture(drawing);
        canvas.Flush();
        var pixels = bitmap.GetPixelSpan();
        var bounds = SKRect.Empty;
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
            if (pixels[y * bitmap.RowBytes + x * 4 + 3] > 16)
                bounds = bounds.IsEmpty ? SKRect.Create(x, y, 1, 1) : SKRect.Union(bounds, SKRect.Create(x, y, 1, 1));
        return bounds.IsEmpty ? null : new SKPoint(bounds.MidX / width, bounds.MidY / height);
    }

    private XElement Draw(XElement root, string? only, HashSet<string> exclude, Layer[] layers, bool applyEdits = true)
    {
        var byElement = layers.ToDictionary(layer => layer.Element);
        var selection = only is null ? null : layers.FirstOrDefault(layer => layer.Key == only)?.Element;
        var lineage = selection?.AncestorsAndSelf().ToHashSet();
        XElement? Copy(XElement element, bool included)
        {
            if (StudioSvgArtwork.IsDefinition(element)) return new XElement(element);
            byElement.TryGetValue(element, out var layer);
            included = included || element == selection;
            // An assigned parent is omitted from the body, but kept as a transform
            // when extracting an independently assigned descendant.
            if (layer is not null && exclude.Contains(layer.Key) && !(lineage?.Contains(element) ?? false)) return null;
            if (!included && !(lineage?.Contains(element) ?? false)) return null;
            var copy = new XElement(element.Name, element.Attributes(),
                element.Nodes().Select(node => node is XElement child ? Copy(child, included) : node));
            if (!applyEdits || layer is null || !Edits.TryGetValue(layer.Key, out var edit) || edit.IsIdentity) return copy;
            var bound = StudioSvgArtwork.ViewBox(root);
            var pivot = edit.Pivot is { InCanvas: true } point
                ? new SKPoint(bound.Left + (float)point.X * bound.Width, bound.Top + (float)point.Y * bound.Height)
                : new SKPoint(bound.MidX, bound.MidY);
            var placement = SKMatrix.CreateTranslation(edit.X * bound.Width, edit.Y * bound.Height)
                .PreConcat(SKMatrix.CreateRotationDegrees(edit.Rotation, pivot.X, pivot.Y))
                .PreConcat(SKMatrix.CreateScale(edit.Scale, edit.Scale, pivot.X, pivot.Y));
            var parent = ParentTransform(element);
            if (parent.TryInvert(out var inverse))
                placement = inverse.PreConcat(placement).PreConcat(parent);
            return new XElement(root.Name.Namespace + "g",
                new XAttribute("transform", FormattableString.Invariant(
                    $"matrix({placement.ScaleX} {placement.SkewY} {placement.SkewX} {placement.ScaleY} {placement.TransX} {placement.TransY})")),
                copy);
        }
        return Copy(root, only is null) ?? throw new InvalidDataException(UiText.L("Layer not found.", "Слой не найден."));
    }

    private static SKMatrix ParentTransform(XElement element)
    {
        var result = SKMatrix.Identity;
        foreach (var ancestor in element.Ancestors().Reverse())
        foreach (Match match in SvgTransform().Matches((string?)ancestor.Attribute("transform") ?? ""))
        {
            var values = SvgNumber().Matches(match.Groups[2].Value)
                .Select(value => float.TryParse(value.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0)
                .ToArray();
            var transform = match.Groups[1].Value switch
            {
                "matrix" when values.Length == 6 => new SKMatrix(values[0], values[2], values[4], values[1], values[3], values[5], 0, 0, 1),
                "translate" when values.Length > 0 => SKMatrix.CreateTranslation(values[0], values.ElementAtOrDefault(1)),
                "scale" when values.Length > 0 => SKMatrix.CreateScale(values[0], values.Length > 1 ? values[1] : values[0]),
                "rotate" when values.Length > 0 => SKMatrix.CreateRotationDegrees(values[0], values.ElementAtOrDefault(1), values.ElementAtOrDefault(2)),
                "skewX" when values.Length == 1 => SKMatrix.CreateSkew(MathF.Tan(values[0] * MathF.PI / 180), 0),
                "skewY" when values.Length == 1 => SKMatrix.CreateSkew(0, MathF.Tan(values[0] * MathF.PI / 180)),
                _ => SKMatrix.Identity
            };
            result = result.PreConcat(transform);
        }
        return result;
    }

    internal static bool CompiledRole(string role) => role is "head" or "eye1.open" or "eye2.open" or
        "eye1.pupil" or "eye2.pupil" or "mouth.closed";

    private static string? Label(XElement element) =>
        element.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName is "label" or "data-name")?.Value ??
        (string?)element.Attribute("id");

    private static string Guess(string name)
    {
        var value = RoleName().Replace(name.ToLowerInvariant(), "");
        return value switch
        {
            "horn" or "unicornhorn" or "рог" => "horn",
            "head" or "skull" or "голова" => "head",
            "eye" or "eyewhite" or "eyeleft" or "lefteye" or "eye1" or "глаз" or "глаз1" => "eye1.open",
            "eyeright" or "righteye" or "eyewhiter" or "eye2" or "глаз2" => "eye2.open",
            "pupil" or "pupilleft" or "pupil1" or "зрачок" or "зрачок1" => "eye1.pupil",
            "pupilright" or "pupilr" or "pupil2" or "зрачок2" => "eye2.pupil",
            "mouth" or "mouthclosed" or "рот" => "mouth.closed",
            _ => ""
        };
    }

    [GeneratedRegex(@"[^\p{L}\d]+")]
    private static partial Regex RoleName();
    [GeneratedRegex(@"(\w+)\s*\(([^)]*)\)")]
    private static partial Regex SvgTransform();
    [GeneratedRegex(@"[-+]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][-+]?\d+)?")]
    private static partial Regex SvgNumber();
}
