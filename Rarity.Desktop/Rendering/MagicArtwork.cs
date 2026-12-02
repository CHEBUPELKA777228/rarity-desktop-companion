using System.IO;
using SkiaSharp;
using Svg.Skia;

namespace Rarity.Desktop.Rendering;

internal sealed class MagicArtwork : IDisposable
{
    private readonly SKSvg[] _horn;
    private readonly SKSvg[] _grab;
    private readonly SKSvg[] _spark;
    private static readonly SKColor AuraColor = new(97, 199, 255);
    private static readonly SKColor SparkColor = new(209, 245, 255);

    public MagicArtwork(string characterRoot)
    {
        var directory = Path.Combine(characterRoot, "animations", "magic");
        var loaded = new List<SKSvg>();
        try
        {
            _horn = Load("horn");
            _grab = Load("grab");
            _spark = Load("spark");
        }
        catch
        {
            foreach (var art in loaded) art.Dispose();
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
        DrawSprite(canvas, _horn, time, 0, 0, .85f, strength * .95f, AuraColor);
        for (var i = 0; i < 3; i++)
        {
            var orbit = time * 5 + i * Math.Tau / 3;
            DrawSprite(canvas, _spark, time + i * .12, (float)Math.Cos(orbit) * 29,
                -34 + (float)Math.Sin(orbit) * 24, .45f, strength, SparkColor);
        }
    }

    public void DrawCursor(SKCanvas canvas, float x, float y, double time, float strength)
    {
        canvas.Save();
        canvas.Translate(x, y);
        DrawSprite(canvas, _grab, time, 0, 0, .48f, strength * .8f, AuraColor);
        using var ring = new SKPaint
        {
            IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.4f,
            Color = AuraColor.WithAlpha((byte)(150 * Math.Clamp(strength, 0, 1)))
        };
        canvas.DrawCircle(0, 0, 15 + (float)Math.Sin(time * 9) * 2, ring);
        for (var i = 0; i < 3; i++)
        {
            var orbit = time * 7 + i * Math.Tau / 3;
            DrawSprite(canvas, _spark, time + i * .16, 20 * (float)Math.Cos(orbit),
                17 * (float)Math.Sin(orbit), .30f, strength, SparkColor);
        }
        canvas.Restore();
    }

    private static void DrawSprite(SKCanvas canvas, SKSvg[] frames, double time, float x, float y, float scale, float strength, SKColor color)
    {
        if (frames.Length == 0 || strength <= 0) return;
        var frame = (int)(Math.Max(0, time) * 20) % frames.Length;
        if (frames[frame].Picture is not { } picture) return;
        using var tint = SKColorFilter.CreateBlendMode(color, SKBlendMode.SrcIn);
        using var paint = new SKPaint { ColorFilter = tint, Color = SKColors.White.WithAlpha((byte)(255 * Math.Clamp(strength, 0, 1))) };
        canvas.Save();
        canvas.Translate(x, y);
        canvas.Scale(scale);
        canvas.Translate(-120, -120);
        canvas.DrawPicture(picture, paint);
        canvas.Restore();
    }

    public void Dispose()
    {
        foreach (var frame in _horn.Concat(_grab).Concat(_spark)) frame.Dispose();
    }
}
