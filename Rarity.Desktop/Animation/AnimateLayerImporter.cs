using System.IO;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Rarity.Desktop.Animation;

internal static class AnimateLayerImporter
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";
    private static readonly XNamespace XLink = "http://www.w3.org/1999/xlink";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string ImportStageSequence(IEnumerable<string> sourceFiles, string animationDirectory,
        int offsetX = -161, int offsetY = 5, double scale = .964, double frameRate = 24)
    {
        var files = sourceFiles.OrderBy(NaturalName, StringComparer.OrdinalIgnoreCase).ToArray();
        if (files.Length == 0) throw new InvalidDataException(UiText.L("No SVG frames were found in the folder.", "В папке нет SVG-кадров."));
        Directory.CreateDirectory(animationDirectory);
        var documents = files.Select(path => XDocument.Load(path, LoadOptions.None)).ToArray();
        var roots = documents.Select(document => document.Root ?? throw new InvalidDataException(UiText.L("The SVG has no root element.", "В SVG нет корневого элемента."))).ToArray();
        var stageGroups = roots.Select(root => root.Elements(Svg + "g").ToArray()).ToArray();
        var groupCount = stageGroups[0].Length;
        if (groupCount < 2 || stageGroups.Any(groups => groups.Length != groupCount))
            throw new InvalidDataException(UiText.L("SVG frames must contain the same set of separate layers.", "В SVG-кадрах должен быть одинаковый набор отдельных слоёв на сцене."));

        var orderedLayers = ClassifyStageGroups(stageGroups[0]);
        var outputLayers = new List<LayerSource>();
        string[]? tailPaths = null;
        foreach (var layer in orderedLayers)
        {
            var paths = new string[files.Length];
            if (layer.Id == "body") tailPaths = new string[files.Length];
            for (var frame = 0; frame < files.Length; frame++)
            {
                var destination = Path.Combine(animationDirectory, $"{layer.Id}-{frame + 1:0000}.svg");
                var sourceRoot = roots[frame];
                var children = sourceRoot.Elements().Where(element => element.Name == Svg + "defs").ToList();
                var stageGroup = new XElement(stageGroups[frame][layer.GroupIndex]);
                if (layer.Id == "body")
                {
                    var tail = stageGroup.Elements(Svg + "g").FirstOrDefault(group =>
                        group.Descendants(Svg + "use").Any(use =>
                            ((string?)use.Attribute(XLink + "href") ?? (string?)use.Attribute("href") ?? "")
                            .Contains("TailBit", StringComparison.OrdinalIgnoreCase)));
                    if (tail is not null)
                    {
                        var tailPath = Path.Combine(animationDirectory, $"tail-{frame + 1:0000}.svg");
                        var tailGroup = new XElement(stageGroup.Name, stageGroup.Attributes(), new XElement(tail));
                        var tailRoot = new XElement(sourceRoot.Name, sourceRoot.Attributes(),
                            sourceRoot.Elements().Where(element => element.Name == Svg + "defs").Select(element => new XElement(element)));
                        tailRoot.Add(tailGroup);
                        var tailDocument = new XDocument(new XDeclaration("1.0", "utf-8", null), tailRoot);
                        NormalizeAnimateFilters(tailRoot);
                        CloseManeAndTailSeams(tailRoot);
                        tailDocument.Save(tailPath, SaveOptions.DisableFormatting);
                        tailPaths![frame] = tailPath;
                        tail.Remove();
                    }
                }
                children.Add(stageGroup);
                var isolatedRoot = new XElement(sourceRoot.Name, sourceRoot.Attributes(), children);
                var isolated = new XDocument(new XDeclaration("1.0", "utf-8", null), isolatedRoot);
                NormalizeAnimateFilters(isolatedRoot);
                CloseManeAndTailSeams(isolatedRoot);
                isolated.Save(destination, SaveOptions.DisableFormatting);
                paths[frame] = destination;
            }
            outputLayers.Add(new(layer.Id, layer.Name, layer.Z, paths));
        }
        if (tailPaths is { Length: > 0 } && tailPaths.All(File.Exists))
            outputLayers.Add(new("tail", "Хвост", 5, tailPaths));

        var viewBox = roots[0].Attribute("viewBox")?.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (viewBox is not { Length: 4 } || !double.TryParse(viewBox[2], CultureInfo.InvariantCulture, out var width) ||
            !double.TryParse(viewBox[3], CultureInfo.InvariantCulture, out var height))
            throw new InvalidDataException(UiText.L("Could not determine the canvas size from the SVG.", "Не удалось определить размер сцены из SVG."));
        SaveManifest(animationDirectory, (int)Math.Round(width), (int)Math.Round(height), frameRate,
            offsetX, offsetY, scale, files.Length, outputLayers);
        return Path.Combine(animationDirectory, "manifest.json");
    }

    public static string ImportExportedLayers(IReadOnlyList<(string Id, string Name, int Z, string[] Frames)> layers,
        string animationDirectory, int width, int height, int offsetX = -161, int offsetY = 5,
        double scale = .964, double frameRate = 24)
    {
        if (layers.Count == 0) throw new InvalidDataException(UiText.L("Animate did not export any layers.", "Animate не экспортировал слои."));
        var frameCount = layers[0].Frames.Length;
        if (frameCount == 0 || layers.Any(layer => layer.Frames.Length != frameCount))
            throw new InvalidDataException(UiText.L("Animate layers have different frame counts.", "У слоёв Animate разное число кадров."));
        var outputLayers = new List<LayerSource>();
        foreach (var layer in layers)
        {
            var paths = new string[frameCount];
            for (var frame = 0; frame < frameCount; frame++)
            {
                var destination = Path.Combine(animationDirectory, $"{layer.Id}-{frame + 1:0000}.svg");
                var document = XDocument.Load(layer.Frames[frame], LoadOptions.None);
                if (document.Root is not { } root) throw new InvalidDataException(UiText.F($"Пустой SVG: {layer.Frames[frame]}", "Empty SVG: {0}"));
                NormalizeAnimateFilters(root);
                document.Save(destination, SaveOptions.DisableFormatting);
                paths[frame] = destination;
            }
            outputLayers.Add(new(layer.Id, layer.Name, layer.Z, paths));
        }
        SaveManifest(animationDirectory, width, height, frameRate, offsetX, offsetY, scale, frameCount, outputLayers);
        return Path.Combine(animationDirectory, "manifest.json");
    }

    public static IReadOnlyList<(string Id, string Name, int Z, int GroupIndex)> ClassifyStageGroups(
        IReadOnlyList<XElement> groups)
    {
        var classified = new List<(string Id, string Name, int Z, int GroupIndex)>();
        var hind = 0;
        var front = 0;
        foreach (var (group, index) in groups.Select((group, index) => (group, index)))
        {
            var refs = string.Join(" ", group.Descendants(Svg + "use")
                .Select(use => (string?)use.Attribute(XLink + "href") ?? (string?)use.Attribute("href")));
            string id;
            string name;
            int z;
            if (refs.Contains("Shadow", StringComparison.OrdinalIgnoreCase))
                (id, name, z) = ("shadow", "Тень", -100);
            else if (refs.Contains("HindLeg", StringComparison.OrdinalIgnoreCase))
            {
                (id, name, z) = hind++ == 0 ? ("hind_leg_far", "Задняя нога · дальняя", 10)
                    : ("hind_leg_near", "Задняя нога · ближняя", 70);
            }
            else if (refs.Contains("FrontLeg", StringComparison.OrdinalIgnoreCase))
            {
                (id, name, z) = front++ == 0 ? ("front_leg_far", "Передняя нога · дальняя", 20)
                    : ("front_leg_near", "Передняя нога · ближняя", 80);
            }
            else if (refs.Contains("Torso", StringComparison.OrdinalIgnoreCase))
                (id, name, z) = ("body", "Тело, голова и задняя грива", 50);
            else if (refs.Contains("ManeBit", StringComparison.OrdinalIgnoreCase))
                (id, name, z) = ("mane_front", "Грива · передняя", 100);
            else if (refs.Contains("Tail", StringComparison.OrdinalIgnoreCase))
                (id, name, z) = ("tail", "Хвост", 30);
            else
                (id, name, z) = ("body", "Тело, голова и задняя грива", 50);
            if (classified.Any(layer => layer.Id == id))
                (id, name, z) = ($"layer_{index + 1:00}", UiText.F($"Слой {index + 1}", "Layer {0}"), index * 10);
            classified.Add((id, name, z, index));
        }
        return classified.OrderBy(layer => layer.Z).ToArray();
    }

    private static void SaveManifest(string directory, int width, int height, double fps,
        int offsetX, int offsetY, double scale, int frameCount, IReadOnlyList<LayerSource> layers)
    {
        Directory.CreateDirectory(directory);
        var manifest = new JsonObject
        {
            ["source_canvas"] = new JsonArray(width, height),
            ["frame_rate"] = fps,
            ["loop"] = true,
            ["stage_transform"] = new JsonObject
            {
                ["scale"] = scale,
                ["offset"] = new JsonArray(offsetX, offsetY),
            },
            ["layers"] = new JsonArray(layers.Select(layer => (JsonNode)new JsonObject
            {
                ["id"] = layer.Id,
                ["name"] = layer.Name,
                ["z"] = layer.Z,
                ["offset"] = new JsonArray(0, 0),
            }).ToArray()),
            ["frames"] = new JsonArray(Enumerable.Range(0, frameCount).Select(frame => (JsonNode)new JsonObject(
                layers.Select(layer => KeyValuePair.Create<string, JsonNode?>(layer.Id,
                    JsonValue.Create(Path.GetFileName(layer.Frames[frame])))))).ToArray()),
        };
        File.WriteAllText(Path.Combine(directory, "manifest.json"), manifest.ToJsonString(JsonOptions));
    }

    public static void NormalizeAnimateFilters(string svgPath)
    {
        var document = XDocument.Load(svgPath, LoadOptions.None);
        if (document.Root is not { } root) throw new InvalidDataException(UiText.F($"Пустой SVG: {svgPath}", "Empty SVG: {0}"));
        NormalizeAnimateFilters(root);
        document.Save(svgPath, SaveOptions.DisableFormatting);
    }

    private static void NormalizeAnimateFilters(XElement root)
    {
        var removableFilters = new HashSet<string>(StringComparer.Ordinal);
        var opacityByFilter = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var filter in root.Descendants(Svg + "filter"))
        {
            var matrix = filter.Elements(Svg + "feColorMatrix").FirstOrDefault();
            if (matrix is null || matrix.Attribute("type")?.Value != "matrix") continue;
            var values = Regex.Split(matrix.Attribute("values")?.Value.Trim() ?? string.Empty, @"\s+")
                .Select(value => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : double.NaN)
                .ToArray();
            if (values.Length != 20 || values.Any(value => !double.IsFinite(value))) continue;
            // Flatten Animate's channel-preserving color matrices. Apply alpha as
            // SVG opacity; ignore small RGB offsets that Svg.Skia cannot represent.
            var channelPreserving = values[1] == 0 && values[2] == 0 && values[3] == 0 &&
                values[5] == 0 && values[7] == 0 && values[8] == 0 &&
                values[10] == 0 && values[11] == 0 && values[13] == 0 &&
                values[15] == 0 && values[16] == 0 && values[17] == 0;
            if (!channelPreserving || values[0] != 1 || values[6] != 1 || values[12] != 1 ||
                values[18] is < 0 or > 1 || values[19] != 0) continue;
            var id = filter.Attribute("id")?.Value;
            if (string.IsNullOrWhiteSpace(id)) continue;
            removableFilters.Add(id);
            if (values[18] != 1) opacityByFilter[id] = values[18];
        }
        if (removableFilters.Count == 0) return;
        foreach (var element in root.DescendantsAndSelf())
        {
            var filter = element.Attribute("filter");
            if (filter is null) continue;
            var match = Regex.Match(filter.Value, @"url\(#(?<id>[^)]+)\)");
            if (!match.Success || !removableFilters.Contains(match.Groups["id"].Value)) continue;
            if (opacityByFilter.TryGetValue(match.Groups["id"].Value, out var opacity))
            {
                var current = double.TryParse(element.Attribute("opacity")?.Value, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var parsed) ? parsed : 1;
                element.SetAttributeValue("opacity", (current * opacity).ToString("0.######", CultureInfo.InvariantCulture));
            }
            filter.Remove();
        }
    }

    public static void CloseManeAndTailSeams(string svgPath)
    {
        var document = XDocument.Load(svgPath, LoadOptions.None);
        if (document.Root is not { } root) throw new InvalidDataException(UiText.F($"Пустой SVG: {svgPath}", "Empty SVG: {0}"));
        CloseManeAndTailSeams(root);
        document.Save(svgPath, SaveOptions.DisableFormatting);
    }

    private static void CloseManeAndTailSeams(XElement root)
    {
        foreach (var shape in root.Descendants(Svg + "g").Where(group =>
                     ((string?)group.Attribute("id")) is { } id &&
                     (id.StartsWith("RY_ManeBit", StringComparison.Ordinal) ||
                      id.StartsWith("RY_Mane_", StringComparison.Ordinal) ||
                      id.StartsWith("RY_TailBit_", StringComparison.Ordinal))))
        {
            foreach (var path in shape.Descendants(Svg + "path"))
            {
                var fill = (string?)path.Attribute("fill");
                if (string.IsNullOrWhiteSpace(fill) || fill.Equals("none", StringComparison.OrdinalIgnoreCase)) continue;
                path.SetAttributeValue("stroke", fill);
                path.SetAttributeValue("stroke-width", "0.8");
                path.SetAttributeValue("stroke-linejoin", "round");
            }
        }
    }

    private static string NaturalName(string path) => Regex.Replace(Path.GetFileName(path), @"\d+",
        match => match.Value.PadLeft(12, '0'));

    private sealed record LayerSource(string Id, string Name, int Z, string[] Frames);
}
