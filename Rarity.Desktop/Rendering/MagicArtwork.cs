using System.IO;
using SkiaSharp;
using Svg.Skia;

namespace Rarity.Desktop.Rendering;

internal sealed class MagicArtwork : IDisposable
{
    private readonly SKSvg[] _horn;
    private readonly SKSvg[] _grab;
    private readonly SKColorFilter _blueMagicFilter;

    public MagicArtwork(string characterRoot)
    {
        var directory = Path.Combine(characterRoot, "animations", "magic");
        var loaded = new List<SKSvg>();
        _blueMagicFilter = SKColorFilter.CreateBlendMode(new SKColor(104, 196, 255), SKBlendMode.SrcIn);
        try
        {
            _horn = Load("horn");
            _grab = Load("grab");
        }
        catch
        {
            foreach (var art in loaded) art.Dispose();
            _blueMagicFilter.Dispose();
            throw;
        }

        SKSvg[] Load(string name)
        {
            return Directory.GetFiles(directory, name + "-*.svg").OrderBy(path => path, StringComparer.Ordinal)
                .Select(path =>
                {
                    var svg = new SKSvg();
                    loaded.Add(svg);
                    if (svg.Load(path) is null) throw new InvalidDataException("Invalid spell sprite: " + path);
                    return svg;
                }).ToArray();
        }
    }

    public void DrawHorn(SKCanvas canvas, double time, float strength)
    {
        DrawSprite(canvas, _horn, time, 0, 0, .85f, strength, _blueMagicFilter);
    }

    public void DrawCursor(SKCanvas canvas, float x, float y, double time, float strength)
    {
        DrawSprite(canvas, _grab, time, x, y, .65f, strength, _blueMagicFilter);
    }

    private static void DrawSprite(SKCanvas canvas, SKSvg[] frames, double time, float x, float y, float scale, float strength, SKColorFilter tint)
    {
        if (frames.Length == 0 || strength <= 0) return;
        // The source is 24 fps and the export contains every other frame.
        var frame = Math.Min((int)(Math.Max(0, time) * 12), frames.Length - 1);
        if (frames[frame].Picture is not { } picture) return;
        using var paint = new SKPaint { Color = SKColors.White.WithAlpha((byte)(255 * Math.Clamp(strength, 0, 1))), ColorFilter = tint };
        canvas.Save();
        canvas.Translate(x, y);
        canvas.Scale(scale);
        canvas.Translate(-120, -120);
        canvas.SaveLayer(new SKRect(0, 0, 240, 240), paint);
        canvas.DrawPicture(picture);
        canvas.Restore();
        canvas.Restore();
    }

    public void Dispose()
    {
        foreach (var frame in _horn.Concat(_grab)) frame.Dispose();
        _blueMagicFilter.Dispose();
    }
}
