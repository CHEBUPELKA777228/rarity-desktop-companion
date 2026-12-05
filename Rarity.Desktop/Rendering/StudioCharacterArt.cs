using System.IO;
using System.Text;
using Rarity.Desktop.Animation;
using SkiaSharp;
using Svg.Skia;

namespace Rarity.Desktop.Rendering;

internal sealed class StudioCharacterArt : IDisposable
{
    private readonly Dictionary<string, List<SKSvg>> _art = new(StringComparer.Ordinal);
    private readonly Dictionary<int, SKRect> _eyeBounds = [];
    private readonly SKPaint _eyeMask = new() { BlendMode = SKBlendMode.DstIn };

    internal StudioCharacterArt(StudioCharacterDefinition definition)
    {
        Definition = definition;
        try
        {
            foreach (var (role, frames) in definition.Art)
            {
                if (frames is not { Length: > 0 and <= 240 }) throw new InvalidDataException(UiText.L("Frames are empty or the sequence is too long.", "Пустые или слишком длинные кадры."));
                var pictures = _art[role] = [];
                foreach (var frame in frames)
                {
                    using var data = new MemoryStream(Encoding.UTF8.GetBytes(frame));
                    StudioSvgArtwork.Load(data);
                    data.Position = 0;
                    var svg = new SKSvg();
                    pictures.Add(svg);
                    if (svg.Load(data) is null) throw new InvalidDataException(UiText.F($"Не удалось прочитать SVG для «{role}».", "Could not read the SVG for “{0}.”"));
                }
            }
            for (var eye = 1; eye <= 2; eye++)
            {
                if (!Has($"eye{eye}.open")) continue;
                var mask = $"eye{eye}.mask";
                _eyeBounds.Add(eye, Measure(Has(mask) ? mask : $"eye{eye}.open"));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal StudioCharacterDefinition Definition { get; }
    internal bool CanBlink => Has("blink") || Has("blink-right") || Has("eye1.closed") || Has("eye2.closed") ||
        Definition.AutoBlinkEyes && (Has("eye1.open") || Has("eye2.open"));
    internal bool CanTurn => Has("head") && (Definition.HeadPivot is { InCanvas: true } || Has("turn-left") || Has("turn-right"));
    internal bool CanTalk => Has("mouth.closed") && Has("mouth.open");
    internal bool HasMagic => Has("magic");
    internal int MagicFrames => _art.GetValueOrDefault("magic")?.Count ?? 0;
    internal bool HasCursorMagic => Has("magic-cursor");
    internal bool CanWalk => Has("walk-left") || Has("walk-right");
    internal bool CanSquint => Has($"eye{SquintEye}.squint");
    internal IEnumerable<string> Emotions => new[] { "happy", "sad", "worried", "curious", "surprised", "cast" }.Where(HasEmotion);
    private int SquintEye => Math.Clamp(Definition.SquintEye, 1, 2);
    private float MirrorX => Definition.Width / 2f;

    internal int WalkFrames(int direction) => _art.GetValueOrDefault(Body(direction, true).Role)?.Count ?? 1;

    internal bool HasEmotion(string emotion) => Has("mood." + emotion) || Has("mouth." + emotion);

    internal void Draw(SKCanvas canvas, bool walking, int direction, int walkFrame, double time, double? blink,
        double turn, double gazeX, double gazeY, string? mouth, string? emotion, double emotionStrength, double squint,
        double magicTime, float magicStrength)
    {
        var (body, mirror) = Body(direction, walking);
        canvas.Save();
        if (mirror)
        {
            canvas.Translate(2 * MirrorX, 0);
            canvas.Scale(-1, 1);
        }
        var blinkPhase = BlinkPhase(blink);
        // Full poses can replace the rest artwork. A layered rig keeps the face active on walk frames.
        var blinkSuffix = body == "idle-right" ? "-right" : "";
        if (!walking && !Has("head") && !Has("head-right") && !Has("eye1.open") && !Has("eye2.open") &&
            (blinkPhase == 2 && DrawRole(canvas, "blink" + blinkSuffix) || blinkPhase == 1 && DrawRole(canvas, "blink-half" + blinkSuffix)))
        {
            canvas.Restore();
            return;
        }
        DrawRole(canvas, body, walking ? walkFrame : 0);

        var walkFace = walking ? WalkFace(body, walkFrame) : default;
        if (walkFace.FullFrame)
        {
            canvas.Restore();
            return;
        }
        canvas.Translate(walkFace.X * Definition.Width, walkFace.Y * Definition.Height);
        var motion = HeadMotion(walking, mirror, turn, time, walkFrame);
        if (motion.Bob != 0) canvas.Translate(0, motion.Bob);
        if (motion.Angle != 0) canvas.RotateDegrees(motion.Angle, motion.Pivot.X, motion.Pivot.Y);
        if (motion.TurnRole is { } turnRole)
        {
            var count = _art[turnRole].Count;
            var index = Math.Clamp((int)(motion.Amount * count), 0, count - 1);
            DrawRole(canvas, turnRole, index);
        }
        else if (!(direction > 0 && !mirror && DrawRole(canvas, "head-right")))
            DrawRole(canvas, "head");
        canvas.Save();
        canvas.Translate(motion.FaceShift.X, motion.FaceShift.Y);

        var activeEmotion = magicStrength > 0 && HasEmotion("cast") ? "cast" : emotionStrength >= .45 ? emotion : null;
        var squintStrength = Math.Max(squint, emotion == "curious" ? emotionStrength : 0);
        for (var eye = 1; eye <= 2; eye++)
            DrawEye(canvas, eye, blinkPhase, blink, gazeX * (mirror ? -1 : 1), gazeY,
                eye == SquintEye ? squintStrength : 0);
        if (activeEmotion is not null) DrawRole(canvas, "mood." + activeEmotion);
        if (mouth is not null && CanTalk)
        {
            if (!DrawRole(canvas, "mouth." + mouth)) DrawRole(canvas, "mouth.open");
        }
        else if (activeEmotion is null || !DrawRole(canvas, "mouth." + activeEmotion))
            DrawRole(canvas, "mouth.closed");
        canvas.Restore();
        if (magicStrength > 0 && HasMagic)
        {
            // Spell frames are drawn in the same coordinates as the character.
            // Clicking a joint in the editor can reposition artwork centered in its SVG.
            canvas.Save();
            if (Definition.MagicOrigin is { InCanvas: true } point)
            {
                var location = point.ToPixels(Definition.Width, Definition.Height);
                canvas.Translate(location.X - Definition.Width / 2f, location.Y - Definition.Height / 2f);
            }
            var centerX = Definition.Width / 2f;
            var centerY = Definition.Height / 2f;
            if (float.IsFinite(Definition.MagicAngle))
                canvas.RotateDegrees(Definition.MagicAngle, centerX, centerY);
            if (float.IsFinite(Definition.MagicScale))
                canvas.Scale(Math.Clamp(Definition.MagicScale, .05f, 10), Math.Clamp(Definition.MagicScale, .05f, 10), centerX, centerY);
            using var opacity = new SKPaint { Color = SKColors.White.WithAlpha((byte)(255 * Math.Clamp(magicStrength, 0, 1))) };
            canvas.SaveLayer(opacity);
            DrawRole(canvas, "magic", (int)(Math.Max(0, magicTime) * 12));
            canvas.Restore();
            canvas.Restore();
        }
        canvas.Restore();
    }

    internal void DrawCursorMagic(SKCanvas canvas, float x, float y, double time, float strength)
    {
        if (!HasCursorMagic || strength <= 0) return;
        var scale = 94f / Math.Max(Definition.Width, Definition.Height);
        canvas.Save();
        canvas.Translate(x - Definition.Width * scale / 2, y - Definition.Height * scale / 2);
        canvas.Scale(scale);
        using var paint = new SKPaint { Color = SKColors.White.WithAlpha((byte)(255 * Math.Clamp(strength, 0, 1))) };
        canvas.SaveLayer(paint);
        DrawRole(canvas, "magic-cursor", (int)(Math.Max(0, time) * 12));
        canvas.Restore();
        canvas.Restore();
    }

    internal SKPoint? GazeOrigin(bool walking, int direction, int walkFrame, double turn, double time)
    {
        if (!Has("eye1.pupil") && !Has("eye2.pupil")) return null;
        var (role, mirror) = Body(direction, walking);
        var walkFace = walking ? WalkFace(role, walkFrame) : default;
        if (walkFace.FullFrame) return null;
        var motion = HeadMotion(walking, mirror, turn, time, walkFrame);
        var origin = GazeRest() + motion.FaceShift;
        origin = SKMatrix.CreateRotationDegrees(motion.Angle, motion.Pivot.X, motion.Pivot.Y).MapPoint(origin);
        origin += new SKPoint(walkFace.X * Definition.Width, walkFace.Y * Definition.Height);
        return new SKPoint(mirror ? 2 * MirrorX - origin.X : origin.X, origin.Y + motion.Bob);
    }

    private StudioWalkFace WalkFace(string role, int frame) =>
        Definition.WalkFaces?.GetValueOrDefault(role) is { Length: > 0 } poses
            ? poses[frame % poses.Length] : default;

    private SKPoint GazeRest() => Definition.GazeOrigin is { InCanvas: true } point
        ? point.ToPixels(Definition.Width, Definition.Height)
        : _eyeBounds.Count > 0
            ? new SKPoint(_eyeBounds.Values.Average(bounds => bounds.MidX), _eyeBounds.Values.Average(bounds => bounds.MidY))
            : new SKPoint(Definition.Width / 2f, Definition.Height / 3f);

    private (string Role, bool Mirror) Body(int direction, bool walking)
    {
        if (walking)
        {
            var requested = direction > 0 ? "walk-right" : "walk-left";
            if (Has(requested)) return (requested, false);
            var other = direction > 0 ? "walk-left" : "walk-right";
            if (Definition.MirrorWalk && Has(other)) return (other, true);
        }
        if (direction > 0 && Has("idle-right")) return ("idle-right", false);
        return ("body", direction > 0 && Definition.MirrorIdle);
    }

    private (float Angle, float Bob, SKPoint Pivot, string? TurnRole, float Amount, SKPoint FaceShift) HeadMotion(
        bool walking, bool mirrored, double turn, double time, int frame)
    {
        var pivot = Definition.HeadPivot is { InCanvas: true } anchor
            ? anchor.ToPixels(Definition.Width, Definition.Height)
            : GazeRest();
        var localTurn = mirrored ? -turn : turn;
        var amount = (float)Math.Abs(localTurn);
        var turnRole = localTurn < 0 ? "turn-left" : "turn-right";
        var authoredTurn = !walking && amount >= .12 && Has(turnRole) ? turnRole : null;
        var sway = Has("head") ? walking ? 1.15 * Math.Sin(time * Math.Tau * 2.4) : .42 * Math.Sin(time * Math.Tau / 15) : 0;
        var angle = (float)(sway + (!walking && Definition.HeadPivot is { InCanvas: true } && authoredTurn is null ? 9 * localTurn : 0));
        var bob = walking && Has("head") ? (float)(Math.Sin(frame * Math.Tau / 8) * Definition.Height * .003) : 0;
        var target = authoredTurn switch { "turn-left" => Definition.TurnLeftEye, "turn-right" => Definition.TurnRightEye, _ => null };
        var delta = target is { InCanvas: true } point
            ? point.ToPixels(Definition.Width, Definition.Height) - GazeRest() : default;
        var shift = new SKPoint(delta.X * amount, delta.Y * amount);
        return (angle, bob, pivot, authoredTurn, amount, shift);
    }

    private void DrawEye(SKCanvas canvas, int eye, int blink, double? blinkProgress, double gazeX, double gazeY, double squint)
    {
        var prefix = $"eye{eye}.";
        if (blink == 2 && DrawRole(canvas, prefix + "closed")) return;
        if (blink == 1 && DrawRole(canvas, prefix + "half")) return;
        if (squint >= .65 && DrawRole(canvas, prefix + "squint")) return;
        if (squint is >= .30 and < .65 && DrawRole(canvas, prefix + "squint-half")) return;
        if (!Has(prefix + "open")) return;
        var bounds = _eyeBounds.GetValueOrDefault(eye);
        canvas.Save();
        if (Definition.AutoBlinkEyes && !Has(prefix + "closed") && !bounds.IsEmpty && blinkProgress is { } time)
        {
            var closure = Math.Clamp(Math.Min(time / .27, (1 - time) / .32), 0, 1);
            canvas.Scale(1, (float)(1 - .94 * closure * closure * (3 - 2 * closure)), bounds.MidX, bounds.MidY);
        }
        if (squint > 0 && Has(prefix + "squint") && !bounds.IsEmpty)
            canvas.Scale(1, (float)(1 - .5 * squint), bounds.MidX, bounds.MidY);
        DrawRole(canvas, prefix + "open");
        if (!bounds.IsEmpty && Has(prefix + "pupil"))
        {
            canvas.SaveLayer(bounds, null);
            canvas.Save();
            canvas.Translate((float)(gazeX * bounds.Width * .21), (float)(gazeY * bounds.Height * .18));
            DrawRole(canvas, prefix + "pupil");
            canvas.Restore();
            canvas.SaveLayer(bounds, _eyeMask);
            if (!DrawRole(canvas, prefix + "mask")) DrawRole(canvas, prefix + "open");
            canvas.Restore();
            canvas.Restore();
        }
        DrawRole(canvas, prefix + "outline");
        canvas.Restore();
    }

    private SKRect Measure(string role)
    {
        using var bitmap = new SKBitmap(Definition.Width, Definition.Height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        DrawRole(canvas, role);
        canvas.Flush();
        var pixels = bitmap.GetPixelSpan();
        var bounds = SKRect.Empty;
        for (var y = 0; y < bitmap.Height; y++)
        for (var x = 0; x < bitmap.Width; x++)
            if (pixels[y * bitmap.RowBytes + x * 4 + 3] > 16)
            {
                var point = SKRect.Create(x, y, 1, 1);
                bounds = bounds.IsEmpty ? point : SKRect.Union(bounds, point);
            }
        return bounds;
    }

    private static int BlinkPhase(double? phase) => phase is >= .30 and <= .70 ? 2 : phase is >= .15 and <= .85 ? 1 : 0;

    private bool Has(string role) => _art.ContainsKey(role);

    private bool DrawRole(SKCanvas canvas, string role, int frame = 0)
    {
        if (!_art.TryGetValue(role, out var pictures)) return false;
        canvas.DrawPicture(pictures[frame % pictures.Count].Picture!);
        return true;
    }

    public void Dispose()
    {
        foreach (var svg in _art.Values.SelectMany(pictures => pictures)) svg.Dispose();
        _art.Clear();
        _eyeMask.Dispose();
    }
}
