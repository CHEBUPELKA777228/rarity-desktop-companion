using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SkiaSharp;
using Svg.Skia;

namespace Rarity.Desktop.Animation;

internal sealed record StudioPart(string Name, string Svg);
internal sealed class StudioAnimation
{
    public float X { get; set; }
    public float Y { get; set; }
    public int Fps { get; set; } = 24;
    public List<List<StudioPart>> Frames { get; set; } = [];
    public Dictionary<string,string> Motions { get; set; } = [];
    public int? MinIntervalSeconds { get; set; }
    public int? MaxIntervalSeconds { get; set; }
    public bool MirrorOtherDirection { get; set; }
    public static event Action<string,string>? Saved;
    internal static string DirectionalAction(string action, int direction) =>
        action.Equals("Walk", StringComparison.OrdinalIgnoreCase)
            ? direction > 0 ? "WalkRight" : "WalkLeft"
            : action + (direction > 0 ? "-right" : "-left");
    internal static StudioAnimation? ReadDirection(string character, string action, int direction) =>
        Read(character, DirectionalAction(action, direction)) ?? Read(character, action);

    private static string FileFor(string character, string action) => Path.Combine(
        StudioCharacterDefinition.StudioSettings(character), Uri.EscapeDataString(action.ToLowerInvariant()) + ".json");

    public static StudioAnimation? Read(string character, string action)
    {
        var path = FileFor(character, action);
        return File.Exists(path) ? JsonSerializer.Deserialize<StudioAnimation>(File.ReadAllBytes(path)) : null;
    }

    public void Save(string character, string action)
    {
        var path = FileFor(character, action);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(this));
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
        Saved?.Invoke(character, action);
    }

    public static StudioAnimation Import(string[] files)
    {
        var animation = new StudioAnimation();
        foreach (var file in files.OrderBy(f => Regex.Replace(Path.GetFileName(f), @"\d+", m => m.Value.PadLeft(12,'0')), StringComparer.OrdinalIgnoreCase))
        {
            var root = XElement.Load(file);
            XNamespace ns = root.Name.Namespace;
            var leaves = new List<(XElement Node,string Name)>();
            void Visit(XElement node, string inherited)
            {
                var tag = node.Name.LocalName;
                if (tag is "defs" or "style" or "metadata" or "title" or "desc" or "clipPath" or "mask" or "linearGradient" or "radialGradient" or "filter" or "symbol") return;
                var label = node.Attributes().FirstOrDefault(a => a.Name.LocalName == "label")?.Value;
                var id = (string?)node.Attribute("id");
                var reference = node.Attributes().FirstOrDefault(a => a.Name.LocalName == "href")?.Value ?? "";
                string name = label ?? id ?? inherited;
                var known = Regex.Match(reference, "Tail|Mane|Hair|HindLeg|FrontLeg|Torso|Shadow|Neck|Skull|Ear|Eye|Iris|Pupil|Nose|Horn|Blink|Highlight|Nostril", RegexOptions.IgnoreCase);
                if (known.Success) name = known.Value switch { "Tail" => "Хвост", "Mane" or "Hair" => "Грива", "Skull" or "Ear" or "Eye" or "Iris" or "Pupil" or "Nose" or "Horn" or "Blink" or "Highlight" or "Nostril" => "Голова", "Torso" => "Туловище", "Neck" => "Шея", "Shadow" => "Тень", _ => known.Value };
                if (tag == "g") { foreach (var child in node.Elements()) Visit(child,name); }
                else leaves.Add((node,name));
            }
            int ordinal = 0;
            foreach (var child in root.Elements()) Visit(child, $"Объект {++ordinal}");
            if (leaves.Count == 0) throw new InvalidDataException(UiText.F($"В {Path.GetFileName(file)} нет рисунка.", "{0} contains no artwork."));
            List<StudioPart> frame = [];
            for (int first=0; first<leaves.Count;)
            {
                var name = leaves[first].Name;
                var keep = new HashSet<XElement>();
                do { keep.UnionWith(leaves[first++].Node.AncestorsAndSelf()); }
                while (first<leaves.Count && leaves[first].Name == name);
                XElement? Copy(XElement e)
                {
                    if (e.Name.LocalName is "defs" or "style" or "clipPath" or "mask" or "linearGradient" or "radialGradient" or "filter" or "symbol") return new XElement(e);
                    if (!keep.Contains(e)) return null;
                    return e == root || e.Name == ns+"g"
                        ? new XElement(e.Name,e.Attributes(),e.Elements().Select(Copy)) : new XElement(e);
                }
                frame.Add(new(name,Copy(root)!.ToString(SaveOptions.DisableFormatting)));
            }
            animation.Frames.Add(frame);
        }
        return animation;
    }
}

internal sealed class StudioPlayback : IDisposable
{
    private readonly List<List<(string Name, SKSvg Art)>> _frames = [];
    private readonly Dictionary<string,SKPoint> _pivots = [];
    public StudioAnimation Clip { get; }
    public StudioPlayback(StudioAnimation clip)
    {
        Clip = clip;
        try
        {
            foreach (var source in clip.Frames)
            {
                List<(string,SKSvg)> parts = [];
                _frames.Add(parts);
                foreach (var part in source)
                {
                    var svg = new SKSvg();
                    parts.Add((part.Name,svg));
                    using var stream = new MemoryStream(Encoding.UTF8.GetBytes(part.Svg));
                    var picture = svg.Load(stream) ?? throw new InvalidDataException(UiText.L("Could not open the SVG.", "Не удалось открыть SVG."));
                    if (!_pivots.ContainsKey(part.Name))
                    {
                        var bounds = picture.CullRect;
                        using var bitmap = new SKBitmap(96,96);
                        using var canvas = new SKCanvas(bitmap);
                        canvas.Clear(SKColors.Transparent);
                        canvas.Scale(96 / Math.Max(1,bounds.Width),96 / Math.Max(1,bounds.Height));
                        canvas.Translate(-bounds.Left,-bounds.Top);
                        canvas.DrawPicture(picture);
                        var pixels = bitmap.Pixels;
                        var visible = Enumerable.Range(0,pixels.Length).Where(i => pixels[i].Alpha > 32).ToArray();
                        if (visible.Length > 0) _pivots[part.Name] = new(
                            bounds.Left + (float)visible.Average(i => i%96)*bounds.Width/96,
                            bounds.Top + visible.Min(i => i/96)*bounds.Height/96);
                    }
                }
            }
        }
        catch { Dispose(); throw; }
    }

    public void Draw(SKCanvas canvas, int width, int height, double time)
    {
        if (_frames.Count == 0) return;
        DrawFrame(canvas, width, height, (int)(time * Math.Clamp(Clip.Fps, 1, 120) % _frames.Count), time);
    }

    public void DrawFrame(SKCanvas canvas, int width, int height, int frame, double time)
    {
        if (_frames.Count == 0) return;
        var parts = _frames[Math.Clamp(frame, 0, _frames.Count - 1)];
        var bounds = parts[0].Art.Picture!.CullRect;
        float scale = Math.Min(width/Math.Max(1,bounds.Width),height/Math.Max(1,bounds.Height));
        canvas.Save();
        canvas.Translate(width/2f+Clip.X,height/2f+Clip.Y);
        canvas.Scale(scale);
        canvas.Translate(-bounds.MidX,-bounds.MidY);
        foreach (var (name,art) in parts)
        {
            canvas.Save();
            var wave = (float)Math.Sin(time*Math.Tau/3.6);
            var pivot = _pivots.GetValueOrDefault(name);
            if (Clip.Motions.GetValueOrDefault(name) == "Покачивание")
                canvas.RotateDegrees(4*wave,pivot.X,pivot.Y);
            else if (Clip.Motions.GetValueOrDefault(name) == "Дыхание")
                canvas.Scale(1,1+.018f*wave,pivot.X,pivot.Y);
            canvas.DrawPicture(art.Picture!);
            canvas.Restore();
        }
        canvas.Restore();
    }
    public void Dispose() { foreach(var frame in _frames) foreach(var part in frame) part.Art.Dispose(); }
}

