using System.IO;
using System.Text.Json;
using Rarity.Core.Runtime;
using Rarity.Desktop.Animation;
using SkiaSharp;
using Svg.Skia;

namespace Rarity.Desktop.Rendering;

public sealed record WalkLayerSettings(string Id, int Z, int OffsetX, int OffsetY)
{
    public string DisplayName => $"{Id}    ·    z {Z}";
}

internal sealed class CharacterScene : IDisposable
{
    private readonly List<CharacterNode> _nodes;
    private readonly (CharacterNode Node, IReadOnlyList<CharacterNode> Chain)[] _drawNodes;
    private readonly Dictionary<string, SKSvg> _pictures;
    private readonly List<SKPath> _gazeClips;
    private readonly Dictionary<(string Animation, string Node), SourceFrameSequence> _sourceAnimations;
    private AnimateWalk? _animateWalk;
    private AnimateWalk? _walkLeft;
    private AnimateWalk? _walkRight;
    private readonly AnimateWalk? _idleLeft;
    private readonly AnimateWalk? _idleRight;
    private bool _directionalIdle;
    // Keep the established left-facing startup pose, then use the authored
    // rest pose that matches the last movement direction.
    private AnimateWalk? IdlePose => _directionalIdle && WalkDirection > 0
        ? _idleRight ?? _idleLeft : _idleLeft ?? _idleRight;
    private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _expressionVariants;
    private readonly Dictionary<string, string?> _defaultVariants;
    private readonly (byte[] Alpha, SKRectI Bounds) _leftMask;
    private readonly (byte[] Alpha, SKRectI Bounds) _rightMask;
    private readonly CharacterRuntime _runtime;
    private SKSurface? _supersampledSurface;
    private SKBitmap? _hitBitmap;
    private int _supersampledWidth;
    private int _supersampledHeight;
    private bool _fastRendering;
    private string _activeExpression;
    private double _gazeX;
    private double _gazeY;
    private readonly StudioCharacterArt? _studioCharacter;

    private CharacterScene(int width, int height, List<CharacterNode> nodes,
        Dictionary<string, SKSvg> pictures, List<SKPath> gazeClips,
        Dictionary<(string Animation, string Node), SourceFrameSequence> sourceAnimations,
        AnimateWalk? animateWalk,
        AnimateWalk? walkLeft,
        AnimateWalk? walkRight,
        AnimateWalk? idleLeft,
        AnimateWalk? idleRight,
        int walkCycleFrames,
        Dictionary<string, IReadOnlyDictionary<string, string>> expressionVariants,
        Dictionary<string, string?> defaultVariants,
        IReadOnlySet<string> expressions,
        IReadOnlySet<string> bodyClips,
        CharacterRuntime runtime,
        string defaultExpression, StudioCharacterArt? studioCharacter = null)
    {
        Width = width;
        Height = height;
        _nodes = nodes;
        _drawNodes = nodes.OrderBy(node => node.Z).Select(node => (node, Ancestors(node))).ToArray();
        _pictures = pictures;
        _gazeClips = gazeClips;
        _sourceAnimations = sourceAnimations;
        _animateWalk = animateWalk;
        _walkLeft = walkLeft;
        _walkRight = walkRight;
        _idleLeft = idleLeft;
        _idleRight = idleRight;
        _walkCycleFrames = Math.Max(1, walkCycleFrames);
        _expressionVariants = expressionVariants;
        _defaultVariants = defaultVariants;
        ExpressionNames = expressions;
        BodyClipNames = bodyClips;
        _runtime = runtime;
        _studioCharacter = studioCharacter;
        if (studioCharacter is not null)
        {
            _directionalIdle = true;
            _runtime.SetWalkDirection(-1);
        }
        else if (idleLeft is not null && idleRight is not null)
        {
            _directionalIdle = true;
            _runtime.SetWalkDirection(-1);
        }
        _activeExpression = defaultExpression;
        SetExpression(defaultExpression);
        _leftMask = BuildHitMask(IdlePose);
        if (studioCharacter is not null && (studioCharacter.Definition.MirrorIdle ||
            studioCharacter.Definition.Has("idle-right") || studioCharacter.Definition.Has("head-right")))
        {
            _runtime.SetWalkDirection(1);
            _rightMask = BuildHitMask(null);
            _runtime.SetWalkDirection(-1);
        }
        else _rightMask = _idleRight is not null && _idleRight != IdlePose ? BuildHitMask(_idleRight) : _leftMask;
        var body = IdlePose?.Layers.FirstOrDefault(layer => layer.Id == "body");
        var bodyBounds = body is { Paths.Length: > 0 } ? BuildHitMask(IdlePose, body).Bounds : _leftMask.Bounds;
        WalkArrivalAnchor = studioCharacter?.Definition.Arrival is { InCanvas: true } anchor
            ? anchor.ToPixels(width, height) : new SKPoint(bodyBounds.MidX, bodyBounds.MidY);
    }

    private (byte[] Alpha, SKRectI Bounds) BuildHitMask(AnimateWalk? idle, AnimateWalkLayer? body = null)
    {
        var (width, height) = (Width, Height);
        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            if (idle is not null && body is not null)
            {
                canvas.Translate(idle.OffsetX, idle.OffsetY);
                canvas.Scale((float)idle.Scale);
                canvas.Translate(body.OffsetX, body.OffsetY);
                DrawLayerPicture(canvas, body, body.Paths[0]);
            }
            else if (idle is null) Draw(canvas, alreadySupersampled: true);
            else DrawIdle(canvas, idle);
            canvas.Flush();
        }
        var mask = new byte[width * height];
        var pixels = bitmap.GetPixelSpan();
        var rowBytes = bitmap.RowBytes;
        var minX = width;
        var minY = height;
        var maxX = -1;
        var maxY = -1;
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var alpha = pixels[y * rowBytes + x * 4 + 3]; // BGRA8888
            mask[y * width + x] = alpha;
            if (alpha <= 16) continue;
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }
        var bounds = maxX >= minX && maxY >= minY
            ? new SKRectI(minX, minY, maxX + 1, maxY + 1)
            : new SKRectI(0, 0, width, height);
        return (mask, bounds);
    }

    private readonly Dictionary<bool, (byte[] Alpha, SKRectI Bounds)> _seatedMasks = new();
    public bool IsSeated { get; set; }
    private (byte[] Alpha, SKRectI Bounds) CurrentMask
    {
        get
        {
            var right = _runtime.WalkDirection > 0;
            if (!IsSeated) return _directionalIdle && right ? _rightMask : _leftMask;
            if (!_seatedMasks.TryGetValue(right, out var mask))
                _seatedMasks[right] = mask = BuildHitMask(IdlePose);
            return mask;
        }
    }

    public int Width { get; }
    public int Height { get; }
    public string? SpeechMouthPose { get; set; }
    public double IdleHeadTurnAmount { get; set; }
    public string? IdleFaceExpression { get; set; }
    public double IdleFaceStrength { get; set; }
    private MagicArtwork? _hornMagic;
    private double _hornMagicTime;
    private float _hornMagicStrength;
    private bool IsSquinting => _hornMagicStrength > 0 || _runtime.AmbientSquintStrength > 0 ||
        (IdleFaceExpression == "curious" && IdleFaceStrength > 0);

    public void SetHornMagic(MagicArtwork? artwork, double time, float strength)
    {
        _hornMagic = artwork;
        _hornMagicTime = time;
        _hornMagicStrength = artwork is null && _studioCharacter is null ? 0 : strength;
    }
    public SKRectI VisibleBounds => CurrentMask.Bounds;
    public SKPoint WalkArrivalAnchor { get; }
    internal SKPoint FeetAnchor => _studioCharacter?.Definition.Feet is { InCanvas: true } feet
        ? feet.ToPixels(Width, Height) : new SKPoint(VisibleBounds.MidX, VisibleBounds.Bottom);
    internal bool CanPreviewBlink => _studioCharacter?.CanBlink ?? true;
    internal bool IsStudioCharacter => _studioCharacter is not null;
    internal bool CanPreviewTalk => _studioCharacter?.CanTalk ?? true;
    internal bool CanPreviewSquint => _studioCharacter?.CanSquint ?? true;
    internal bool CanPreviewMagic => _studioCharacter?.HasMagic ?? false;
    internal bool HasStudioCursorMagic => _studioCharacter?.HasCursorMagic ?? false;
    internal IEnumerable<string> StudioEmotions => _studioCharacter?.Emotions ?? [];
    internal bool SupportsFace(string name) => name=="neutral" || (_studioCharacter is not null
        ? _studioCharacter.HasEmotion(name) : IdlePose?.Layers.Any(layer=>layer.FaceFrames?.ContainsKey(name)==true)==true);
    internal bool HasStudioEmotion(string emotion) => _studioCharacter?.HasEmotion(emotion) == true;
    internal void PreviewBlink() => _runtime.TriggerBlink();
    internal void DrawStudioCursorMagic(SKCanvas canvas, float x, float y, double time, float strength) =>
        _studioCharacter?.DrawCursorMagic(canvas, x, y, time, strength);
    internal float WalkMirrorAxis => _rightMask.Bounds.MidX;

    internal SKRectI MeasureDesktopViewport()
    {
        // Measure the artwork at half resolution once. The desktop uses one stable
        // viewport, so switching poses won't resize or shift the character.
        const int downsample = 2;
        const int padding = 12;
        using var bitmap = new SKBitmap((Width + 1) / downsample, (Height + 1) / downsample,
            SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Scale(1f / downsample);
        var left = Math.Min(_leftMask.Bounds.Left, _rightMask.Bounds.Left);
        var top = Math.Min(_leftMask.Bounds.Top, _rightMask.Bounds.Top);
        var right = Math.Max(_leftMask.Bounds.Right, _rightMask.Bounds.Right);
        var bottom = Math.Max(_leftMask.Bounds.Bottom, _rightMask.Bounds.Bottom);
        var direction = WalkDirection;
        try
        {
            foreach (var turn in new[] { -1d, -.5, .5, 1d })
            {
                IdleHeadTurnAmount = turn;
                IncludePose();
            }
            IdleHeadTurnAmount = 0;
            if (CanPreviewMagic)
            {
                for (var frame = 0; frame < _studioCharacter!.MagicFrames; frame++)
                {
                    SetHornMagic(null, (frame + .25) / 12d, 1);
                    IncludePose();
                }
                SetHornMagic(null, 0, 0);
            }
            IsSeated = true;
            IncludePose();
            IsSeated = false;
            foreach (var walkDirection in new[] { -1, 1 })
            {
                StartManualWalk(walkDirection);
                for (var frame = 0; frame < WalkFrameCount; frame++)
                {
                    SetWalkFrame(frame);
                    IncludePose();
                }
            }
        }
        finally
        {
            StopManualAction();
            _runtime.SetWalkDirection(direction);
            IdleHeadTurnAmount = 0;
            IsSeated = false;
        }
        var mirroredLeft = (int)Math.Floor(2 * WalkMirrorAxis - right);
        var mirroredRight = (int)Math.Ceiling(2 * WalkMirrorAxis - left);
        if (_studioCharacter is null)
        {
            left = Math.Min(left, mirroredLeft);
            right = Math.Max(right, mirroredRight);
        }
        return new SKRectI(Math.Max(0, left - padding), Math.Max(0, top - padding),
            Math.Min(Width, right + padding), Math.Min(Height, bottom + padding));

        void IncludePose()
        {
            canvas.Clear(SKColors.Transparent);
            Draw(canvas, alreadySupersampled: true);
            canvas.Flush();
            var pixels = bitmap.GetPixelSpan();
            var stride = bitmap.RowBytes;
            for (var y = 0; y < bitmap.Height; y++)
            for (var x = 0; x < bitmap.Width; x++)
            {
                if (pixels[y * stride + x * 4 + 3] <= 12) continue;
                left = Math.Min(left, x * downsample);
                top = Math.Min(top, y * downsample);
                right = Math.Max(right, (x + 1) * downsample);
                bottom = Math.Max(bottom, (y + 1) * downsample);
            }
        }
    }
    public IReadOnlySet<string> ExpressionNames { get; }
    public IReadOnlySet<string> BodyClipNames { get; }
    public string? TakeAmbientAction() => _runtime.TakeAmbientAction();
    public void PlayBody(string name, bool hold = false) => _runtime.PlayBody(name, hold);
    public void StartManualWalk(int direction) => _runtime.StartManualWalk(direction);
    public void StopManualAction() => _runtime.ClearBodyAction();
    public void ClearBodyAction() => _runtime.ClearBodyAction();
    private AnimateWalk? DirectionalWalk => _runtime.WalkDirection > 0 ? _walkRight : _walkLeft;
    private AnimateWalk? ActiveWalk => DirectionalWalk ?? _animateWalk;
    public bool CanIdleHeadTurn
    {
        get
        {
            if (_studioCharacter is { } studio) return studio.CanTurn;
            var idle = IdlePose;
            if (idle is null) return false;
            var headLayers = idle.Layers.Where(layer => layer.Id is "head" or "mane_front" or "mane_front_rear").ToArray();
            var head = headLayers.FirstOrDefault(layer => layer.Id == "head");
            if (head is null || head.TurnToward.Length == 0 || head.TurnToward.Length != head.TurnAway.Length) return false;
            // Some authored poses keep part of the mane static throughout the turn.
            return headLayers.Where(layer => layer.Id != "head").All(layer =>
                layer is { TurnToward.Length: 0, TurnAway.Length: 0 } ||
                layer.TurnToward.Length == head.TurnToward.Length && layer.TurnAway.Length == head.TurnAway.Length);
        }
    }
    private double VisibleHeadTurn => _hornMagicStrength > .15 ? 0 : Math.Clamp(IdleHeadTurnAmount, -1, 1);

    public int WalkFrameCount => _studioCharacter?.WalkFrames(WalkDirection) ?? ActiveWalk?.FrameCount ?? _walkCycleFrames;
    public int WalkFrame => _runtime.WalkFrame;
    public double WalkFrameRate => _runtime.WalkFrameRate;
    public void SetWalkPreviewFrameRate(double fps) => _runtime.SetWalkPreviewFrameRate(fps);
    public double WalkStageScale => ActiveWalk?.Scale ?? 1;
    public double PreviewDuration(string action) => _runtime.PreviewDuration(action);
    public void SamplePreview(double seconds)
    {
        _runtime.SetPreviewTime(seconds);
        Update(0, null, null);
    }
    public void SetWalkFrame(int frame) => _runtime.SetWalkFrame(Math.Max(0, frame));
    public IReadOnlyList<WalkLayerSettings> GetWalkLayers() => ActiveWalk?.Layers
        .Select(layer => new WalkLayerSettings(layer.Id, layer.Z, layer.OffsetX, layer.OffsetY)).ToArray() ?? [];

    public void SetWalkLayerOffset(string id, int x, int y)
    {
        if (ActiveWalk is not { } animation) return;
        ReplaceActiveWalk(animation with { Layers = animation.Layers.Select(layer => layer.Id == id
            ? layer with { OffsetX = x, OffsetY = y } : layer).OrderBy(layer => layer.Z).ToArray() });
    }

    public void SetFastRendering(bool enabled) => _fastRendering = enabled;

    public bool MoveWalkLayer(string id, int direction)
    {
        if (ActiveWalk is not { } animation) return false;
        var layers = animation.Layers.OrderBy(layer => layer.Z).ToList();
        var index = layers.FindIndex(layer => layer.Id == id);
        var target = index + Math.Sign(direction);
        if (index < 0 || target < 0 || target >= layers.Count) return false;
        (layers[index], layers[target]) = (layers[target], layers[index]);
        ReplaceActiveWalk(animation with { Layers = layers.Select((layer, order) => layer with { Z = order * 10 }).ToArray() });
        return true;
    }
    private void ReplaceActiveWalk(AnimateWalk animation)
    {
        if (DirectionalWalk is null) _animateWalk = animation;
        else if (_runtime.WalkDirection > 0) _walkRight = animation;
        else _walkLeft = animation;
    }

    public void Update(double dt, double? lookX, double? lookY)
    {
        var allowIdleSquint = SpeechMouthPose is null && _hornMagicStrength <= 0 &&
            (IdleFaceExpression is null or "neutral") && !_runtime.IsBodyActionActive;
        _runtime.Update(dt, lookX, lookY, allowAmbientBlink: !IsSquinting,
            allowAmbientSquint: allowIdleSquint);
        if (_activeExpression == _runtime.Expression) return;
        _activeExpression = _runtime.Expression;
        var variants = _expressionVariants.GetValueOrDefault(_activeExpression);
        foreach (var node in _nodes)
            node.ActiveVariant = variants?.GetValueOrDefault(node.Id) ?? _defaultVariants.GetValueOrDefault(node.Id);
    }

    public SKPoint? GetGazeOrigin()
    {
        if (_studioCharacter is { } studio)
            return studio.GazeOrigin(_runtime.HasWalkPose, WalkDirection, WalkFrame, VisibleHeadTurn, _runtime.AnimationTime);
        var direction = _runtime.WalkDirection;
        var directionalWalk = direction > 0 ? _walkRight : _walkLeft;
        var walking = !IsSeated && _runtime.HasWalkPose && (directionalWalk ?? _animateWalk) is not null;
        var animation = walking ? directionalWalk ?? _animateWalk : IdlePose;
        var layer = animation?.GazeLayer;
        if (animation is null || layer?.Gaze is not { } gaze) return null;

        var origin = gaze.Origin;
        if (!walking && SelectHeadTurn(layer, VisibleHeadTurn) is { } turn && gaze.Variants.TryGetValue(turn, out var variant))
        {
            var eye = variant.Eyes[^1].Bounds;
            origin = new SKPoint(eye.MidX, eye.MidY);
        }
        var x = animation.OffsetX + (origin.X + layer.OffsetX) * animation.Scale;
        var y = animation.OffsetY + (origin.Y + layer.OffsetY + (IsSeated ? SeatedHeadDrop : 0)) * animation.Scale;
        if (walking && directionalWalk is null && direction > 0) x = 2 * animation.MirrorAxisX - x;
        return new SKPoint((float)x, (float)y);
    }

    public void UpdatePointerGaze(double dt, double x, double y)
    {
        var follow = 1 - Math.Exp(-dt / .11);
        _gazeX += (x - _gazeX) * follow;
        _gazeY += (y - _gazeY) * follow;
        if (x == 0 && Math.Abs(_gazeX) < .001) _gazeX = 0;
        if (y == 0 && Math.Abs(_gazeY) < .001) _gazeY = 0;
    }

    public string CurrentAction => _runtime.HasWalkPose ? "walk" : _runtime.ActiveBodyClip == "walk" ? "idle" : _runtime.ActiveBodyClip ?? "idle";
    public bool IsWalking => _runtime.IsWalking;
    public bool IsBlinking => _runtime.BlinkProgress.HasValue;
    public bool IsBodyActionActive => _runtime.IsBodyActionActive;
    public int WalkDirection => _runtime.WalkDirection;
    internal void SetFacingDirection(int direction)
    {
        _directionalIdle = true;
        _runtime.SetWalkDirection(direction);
    }
    public void ReverseWalk() => _runtime.ReverseWalk();
    public void SetWalkPaused(bool paused) => _runtime.SetWalkPaused(paused);

    public bool HitTest(double x, double y)
    {
        if (!(x >= 0 && y >= 0 && x < Width && y < Height)) return false;
        _hitBitmap ??= new SKBitmap(Width, Height);
        using var canvas = new SKCanvas(_hitBitmap);
        canvas.Clear(SKColors.Transparent);
        Draw(canvas, alreadySupersampled: true);
        canvas.Flush();
        return _hitBitmap.GetPixel((int)x, (int)y).Alpha > 16;
    }

    public static CharacterScene Load(string basePath) => Load(basePath, includeBothIdleDirections: true);

    internal static CharacterScene LoadForStudio(string basePath) => Load(basePath, includeBothIdleDirections: true);

    internal static CharacterScene CreateFromStudioArtwork(StudioCharacterDefinition definition)
    {
        var art = new StudioCharacterArt(definition);
        try
        {
            var expressions = new HashSet<string>(StringComparer.Ordinal) { "neutral" };
            var clips = new Dictionary<string, AnimationClip>(StringComparer.Ordinal);
            var bodyClips = new HashSet<string>();
            if (art.CanWalk) bodyClips.Add("walk");
            return new CharacterScene(definition.Width, definition.Height, [], new(StringComparer.OrdinalIgnoreCase), [],
                [], null, null, null, null, null, 1, new(StringComparer.Ordinal), new(StringComparer.Ordinal),
                expressions, bodyClips, new CharacterRuntime(clips, expressions, walkFrameRate: definition.EffectiveWalkFps), "neutral", art);
        }
        catch
        {
            art.Dispose();
            throw;
        }
    }

    private static CharacterScene Load(string basePath, bool includeBothIdleDirections)
    {
        if (File.Exists(Path.Combine(basePath, StudioCharacterDefinition.FileName)))
            return CreateFromStudioArtwork(StudioCharacterDefinition.Read(basePath));
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(basePath, "character.json")));
        var root = manifest.RootElement;
        var canvas = root.GetProperty("canvas");
        var width = canvas.GetProperty("width").GetInt32();
        var height = canvas.GetProperty("height").GetInt32();
        var defaultExpression = root.GetProperty("default_expression").GetString()!;
        var bodyClips = root.GetProperty("clips").EnumerateObject()
            .Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        bodyClips.Add("walk");
        var clips = root.GetProperty("clips").EnumerateObject().ToDictionary(
            property => property.Name,
            property => CharacterRuntime.ParseClip(File.ReadAllText(Path.Combine(basePath, property.Value.GetString()!))),
            StringComparer.Ordinal);

        using var expressionData = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(basePath, root.GetProperty("expressions").GetString()!)));
        var expressionDefinitions = expressionData.RootElement.GetProperty("expressions");
        var expressionNames = new HashSet<string>(StringComparer.Ordinal);
        var expressionVariants = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var expression in expressionDefinitions.EnumerateObject())
        {
            expressionNames.Add(expression.Name);
            if (expression.Value.TryGetProperty("variants", out var variants))
                expressionVariants[expression.Name] = variants.EnumerateObject().ToDictionary(
                    property => property.Name,
                    property => property.Value.GetString()!,
                    StringComparer.Ordinal);
        }

        List<CharacterNode> nodes = [];
        Dictionary<string, string?> defaultVariants = new(StringComparer.Ordinal);
        foreach (var element in root.GetProperty("nodes").EnumerateArray())
        {
            var pivot = Pair(element.GetProperty("pivot"));
            var node = new CharacterNode(element.GetProperty("id").GetString()!,
                element.TryGetProperty("parent", out var parent) && parent.ValueKind != JsonValueKind.Null
                    ? parent.GetString() : null,
                pivot.X, pivot.Y,
                element.TryGetProperty("z", out var z) ? z.GetInt32() : 0,
                element.TryGetProperty("offset", out var offset) ? Pair(offset) : (0, 0));
            if (element.TryGetProperty("layer", out var layer))
            {
                var origin = Pair(layer.GetProperty("origin"));
                node.BaseLayer = (layer.GetProperty("src").GetString()!, origin.X, origin.Y);
            }
            if (element.TryGetProperty("variants", out var variants))
            {
                var defaultVariant = element.TryGetProperty("default_variant", out var dv) ? dv.GetString() : null;
                defaultVariants[node.Id] = defaultVariant;
                foreach (var variant in variants.EnumerateObject())
                {
                    var origin = Pair(variant.Value.GetProperty("origin"));
                    node.Variants.Add(variant.Name,
                        (variant.Value.GetProperty("src").GetString()!, origin.X, origin.Y));
                }
            }
            nodes.Add(node);
        }

        var activeVariants = expressionVariants.GetValueOrDefault(defaultExpression);
        foreach (var node in nodes)
            node.ActiveVariant = activeVariants?.GetValueOrDefault(node.Id) ?? defaultVariants.GetValueOrDefault(node.Id);

        var pictures = new Dictionary<string, SKSvg>(StringComparer.OrdinalIgnoreCase);
        var gazeClips = new List<SKPath>();
        var sourceAnimations = new Dictionary<(string Animation, string Node), SourceFrameSequence>();
        AnimateWalk? animateWalk = null;
        AnimateWalk? walkLeft = null;
        AnimateWalk? walkRight = null;
        AnimateWalk? idleLeft = null;
        AnimateWalk? idleRight = null;
        try
        {
            foreach (var path in nodes.SelectMany(n => n.Resources).Select(layer => layer.Path).Distinct())
            {
                var fullPath = Path.GetFullPath(Path.Combine(basePath, path.Replace('/', Path.DirectorySeparatorChar)));
                if (!fullPath.StartsWith(Path.GetFullPath(basePath) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Resource path escapes the character folder: {path}");
                var svg = new SKSvg();
                if (svg.Load(fullPath) is null) throw new InvalidDataException($"Unable to parse SVG: {path}");
                pictures.Add(path, svg);
            }

            var blinkDurationMs = 292d;
            var walkCycleFrames = 7;
            var walkFrameRate = 8d;
            if (root.TryGetProperty("source_animations", out var animationDefinitions))
            {
                foreach (var animation in animationDefinitions.EnumerateObject())
                {
                    var animationName = animation.Name;
                    if (animationName == "blink" && animation.Value.TryGetProperty("duration_ms", out var duration))
                        blinkDurationMs = duration.GetDouble();
                    if (animationName == "walk" && animation.Value.TryGetProperty("cycle_frames", out var cycle))
                        walkCycleFrames = Math.Max(1, cycle.GetInt32());
                    if (animationName == "walk" && animation.Value.TryGetProperty("frame_rate", out var frameRate))
                        walkFrameRate = frameRate.GetDouble();
                    foreach (var nodeDefinition in animation.Value.GetProperty("nodes").EnumerateObject())
                    {
                        if (!nodes.Any(node => node.Id == nodeDefinition.Name))
                            throw new InvalidDataException($"Source animation references unknown node: {nodeDefinition.Name}");
                        var origin = Pair(nodeDefinition.Value.GetProperty("origin"));
                        var phase = nodeDefinition.Value.TryGetProperty("phase", out var phaseValue)
                            ? phaseValue.GetDouble() : 0;
                        var frameMap = nodeDefinition.Value.TryGetProperty("frame_map", out var frameMapValues)
                            ? frameMapValues.EnumerateArray().Select(frame => frame.GetInt32()).ToArray()
                            : null;
                        var pattern = nodeDefinition.Value.GetProperty("pattern").GetString()!;
                        var frames = nodeDefinition.Value.TryGetProperty("frames", out var frameValues)
                            ? frameValues.EnumerateArray().Select(frame => frame.GetInt32()).ToArray()
                            : null;
                        var sequence = LoadSourceSequence(basePath, pattern, origin.X, origin.Y, phase, frames, frameMap);
                        sourceAnimations.Add((animationName, nodeDefinition.Name), sequence);
                    }
                }
            }
            foreach (var ((animationName, nodeId), sequence) in sourceAnimations)
            {
                if (animationName != "walk" || sequence.FrameMap is null) continue;
                if (sequence.FrameMap.Length != walkCycleFrames ||
                    sequence.FrameMap.Any(index => index < 0 || index >= sequence.Frames.Length))
                    throw new InvalidDataException($"Invalid walk frame map for node '{nodeId}'.");
            }
            if (root.TryGetProperty("animate_walk", out var animateWalkPath))
                animateWalk = LoadAnimateWalk(basePath, animateWalkPath.GetString()!, pictures, gazeClips);
            if (root.TryGetProperty("walk_directions", out var walkDirections))
            {
                if (walkDirections.TryGetProperty("left", out var leftWalkPath))
                    walkLeft = LoadAnimateWalk(basePath, leftWalkPath.GetString()!, pictures, gazeClips);
                if (walkDirections.TryGetProperty("right", out var rightWalkPath))
                    walkRight = LoadAnimateWalk(basePath, rightWalkPath.GetString()!, pictures, gazeClips);
            }
            if (root.TryGetProperty("idle_directions", out var idleDirections))
            {
                if (idleDirections.TryGetProperty("left", out var leftPath))
                    idleLeft = LoadAnimateWalk(basePath, leftPath.GetString()!, pictures, gazeClips);
                if ((includeBothIdleDirections || idleLeft is null) && idleDirections.TryGetProperty("right", out var rightPath))
                    idleRight = LoadAnimateWalk(basePath, rightPath.GetString()!, pictures, gazeClips);
            }
            return new CharacterScene(width, height, nodes, pictures, gazeClips, sourceAnimations, animateWalk, walkLeft, walkRight, idleLeft, idleRight, walkCycleFrames,
                expressionVariants, defaultVariants, expressionNames, bodyClips, new CharacterRuntime(clips, expressionNames,
                    blinkDurationMs: blinkDurationMs, walkFrameRate: walkFrameRate), defaultExpression);
        }
        catch
        {
            foreach (var picture in pictures.Values) picture.Dispose();
            foreach (var clip in gazeClips) clip.Dispose();
            foreach (var sequence in sourceAnimations.Values) sequence.Dispose();
            throw;
        }
    }

    private static AnimateWalk LoadAnimateWalk(string basePath, string manifestPath, Dictionary<string, SKSvg> pictures,
        List<SKPath> gazeClips)
    {
        if (Path.IsPathRooted(manifestPath) || manifestPath.Contains("..", StringComparison.Ordinal))
            throw new InvalidDataException($"Invalid Animate walk manifest path: {manifestPath}");
        var fullManifest = Path.GetFullPath(Path.Combine(basePath, manifestPath.Replace('/', Path.DirectorySeparatorChar)));
        if (!fullManifest.StartsWith(Path.GetFullPath(basePath) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Animate walk manifest escapes the character folder: {manifestPath}");
        using var document = JsonDocument.Parse(File.ReadAllText(fullManifest));
        var root = document.RootElement;
        var stage = root.GetProperty("stage_transform");
        var offset = Pair(stage.GetProperty("offset"));
        var scale = stage.GetProperty("scale").GetDouble();
        if (!double.IsFinite(scale) || scale <= 0) throw new InvalidDataException("Animate walk scale must be positive.");

        var frames = root.GetProperty("frames").EnumerateArray()
            .Select(frame => frame.EnumerateObject().ToDictionary(
                property => property.Name, property => property.Value.GetString()!, StringComparer.Ordinal))
            .ToArray();
        if (frames.Length == 0) throw new InvalidDataException("Animate walk has no frames.");

        var layerList = new List<AnimateWalkLayer>();
        var manifestDirectory = Path.GetDirectoryName(manifestPath) ?? string.Empty;
        string AssetPath(string path) => Path.Combine(manifestDirectory, path).Replace('\\', '/');
        foreach (var definition in root.GetProperty("layers").EnumerateArray())
        {
            var id = definition.GetProperty("id").GetString()!;
            var paths = frames.Select(frame => frame.TryGetValue(id, out var path)
                ? AssetPath(path)
                : throw new InvalidDataException($"Animate walk frame is missing layer '{id}'.")).ToArray();
            var mouthFrames = definition.TryGetProperty("mouth_frames", out var mouthElement)
                ? mouthElement.EnumerateObject().ToDictionary(
                    property => property.Name,
                    property => AssetPath(property.Value.GetString()!),
                    StringComparer.Ordinal)
                : null;
            WalkSpeechOverlay? speech = null;
            if (definition.TryGetProperty("speech_overlay", out var speechElement))
            {
                var speechPoses = speechElement.GetProperty("poses").EnumerateObject()
                    .ToDictionary(item => item.Name, item => AssetPath(item.Value.GetString()!), StringComparer.Ordinal);
                var speechFrames = speechElement.GetProperty("frames").EnumerateArray().Select(item =>
                {
                    return new WalkSpeechFrame(
                        AssetPath(item.GetProperty("before").GetString()!),
                        AssetPath(item.GetProperty("after").GetString()!),
                        ReadSvgMatrix(item.GetProperty("matrix")));
                }).ToArray();
                if (speechFrames.Length != frames.Length)
                    throw new InvalidDataException($"Speech overlay frame count does not match layer '{id}'.");
                speech = new(speechPoses, speechFrames);
            }
            var seatedArt = definition.TryGetProperty("seated_art", out var seated) ? seated.GetString() : null;
            var layerPaths = paths.Concat(seatedArt is null ? [] : new[] { seatedArt }).Concat(mouthFrames?.Values.AsEnumerable() ?? []);
            if (speech is not null)
                layerPaths = layerPaths.Concat(speech.Poses.Values)
                    .Concat(speech.Frames.SelectMany(item => new[] { item.Before, item.After }));
            BlinkOverlay? blink = null;
            if (definition.TryGetProperty("blink_overlay", out var blinkElement))
            {
                var eyes = blinkElement.GetProperty("eyes");
                var small = eyes.GetProperty("small").EnumerateArray().Select(item => AssetPath(item.GetString()!)).ToArray();
                var large = eyes.GetProperty("large").EnumerateArray().Select(item => AssetPath(item.GetString()!)).ToArray();
                var blinkFrames = blinkElement.GetProperty("frames").EnumerateArray().Select(item =>
                {
                    var matrices = item.GetProperty("matrices").EnumerateArray().Select(ReadSvgMatrix).ToArray();
                    if (matrices.Length != 2) throw new InvalidDataException($"Invalid eye transforms in layer '{id}'.");
                    return new BlinkFrame(AssetPath(item.GetProperty("art").GetString()!),
                        item.TryGetProperty("before_mouth", out var before) ? AssetPath(before.GetString()!) : null,
                        matrices[0], matrices[1]);
                }).ToArray();
                if (blinkFrames.Length != frames.Length || small.Length == 0 || small.Length != large.Length)
                    throw new InvalidDataException($"Incomplete blink animation in layer '{id}'.");
                var blinkMouths = blinkElement.TryGetProperty("mouths", out var mouthPoses)
                    ? mouthPoses.EnumerateObject().ToDictionary(item => item.Name, item => AssetPath(item.Value.GetString()!), StringComparer.Ordinal)
                    : null;
                blink = new(small, large, blinkFrames, blinkMouths);
                layerPaths = layerPaths.Concat(small).Concat(large).Concat(blinkFrames.Select(item => item.Art))
                    .Concat(blinkFrames.Select(item => item.BeforeMouth).OfType<string>())
                    .Concat(blinkMouths?.Values.AsEnumerable() ?? []);
            }
            string[] ReadHeadTurn(string field) => definition.TryGetProperty(field, out var variants)
                ? variants.EnumerateArray().Select(item => AssetPath(item.GetString()!)).ToArray()
                : [];
            var turnToward = ReadHeadTurn("head_turn_toward");
            var turnAway = ReadHeadTurn("head_turn_away");
            var faceFrames = definition.TryGetProperty("expression_frames", out var expressions)
                ? expressions.EnumerateObject().ToDictionary(item => item.Name,
                    item => item.Value.ValueKind == JsonValueKind.Array
                        ? item.Value.EnumerateArray().Select(frame => AssetPath(frame.GetString()!)).ToArray()
                        : new[] { AssetPath(item.Value.GetString()!) }, StringComparer.Ordinal)
                : null;
            var headSway = definition.TryGetProperty("head_sway", out var sway) && sway.GetBoolean();
            var facePaths = faceFrames is null ? [] : faceFrames.Values.SelectMany(items => items);
            GazeOverlay? gaze = null;
            if (definition.TryGetProperty("gaze_tracking", out var tracking))
            {
                GazeEye[] ReadEyes(JsonElement list) => list.EnumerateArray().Select(eye =>
                {
                    var matrix = ReadSvgMatrix(eye.GetProperty("matrix"));
                    var clip = SKPath.ParseSvgPathData(eye.GetProperty("clip_path").GetString())
                        ?? throw new InvalidDataException($"Invalid eye outline in layer '{id}'.");
                    gazeClips.Add(clip);
                    clip.Transform(matrix);
                    return new GazeEye(AssetPath(eye.GetProperty("art").GetString()!), clip, clip.TightBounds);
                }).ToArray();
                var eyes = ReadEyes(tracking.GetProperty("eyes"));
                var variants = tracking.GetProperty("variants").EnumerateObject().ToDictionary(
                    item => AssetPath(item.Name),
                    item => new GazeFrame(eyes, item.Value.EnumerateArray().Select(part => AssetPath(part.GetString()!)).ToArray()),
                    StringComparer.OrdinalIgnoreCase);
                if (tracking.TryGetProperty("turn_variants", out var turns))
                    foreach (var turn in turns.EnumerateObject())
                    {
                        var frame = turn.Value;
                        TurnFaceFrame? face = null;
                        if (frame.TryGetProperty("face_tail", out var tail))
                        {
                            var deltas = frame.GetProperty("face_deltas").EnumerateArray().Select(ReadSvgMatrix).ToArray();
                            var blinks = frame.GetProperty("blink_matrices").EnumerateArray().Select(ReadSvgMatrix).ToArray();
                            if (deltas.Length != 3 || blinks.Length != 2)
                                throw new InvalidDataException($"Invalid face transforms in '{turn.Name}'.");
                            face = new TurnFaceFrame(AssetPath(tail.GetString()!), deltas, blinks);
                            layerPaths = layerPaths.Append(face.Tail);
                        }
                        variants.Add(AssetPath(turn.Name), new GazeFrame(ReadEyes(turn.Value.GetProperty("eyes")),
                            frame.GetProperty("parts").EnumerateArray().Select(part => AssetPath(part.GetString()!)).ToArray(), face));
                    }
                if (eyes.Length != 2 || variants.Values.Any(variant => variant.Eyes.Length != 2 || variant.Parts.Length != 3))
                    throw new InvalidDataException($"Invalid gaze layers for '{id}'.");
                var nearEye = eyes[1].Bounds;
                TurnFaceArtwork? faceArtwork = null;
                if (tracking.TryGetProperty("turn_face", out var turnFace))
                {
                    var neutral = turnFace.GetProperty("neutral").EnumerateArray().Select(item => AssetPath(item.GetString()!)).ToArray();
                    if (neutral.Length != 3) throw new InvalidDataException($"Invalid neutral face artwork for '{id}'.");
                    var mouths = turnFace.GetProperty("speech").EnumerateObject().ToDictionary(
                        item => item.Name, item => AssetPath(item.Value.GetString()!), StringComparer.Ordinal);
                    var moods = turnFace.GetProperty("expressions").EnumerateObject().ToDictionary(
                        item => AssetPath(item.Name), item => new TurnFaceExpression(
                            item.Value.TryGetProperty("lid", out var lid) ? AssetPath(lid.GetString()!) : null,
                            item.Value.TryGetProperty("mouth", out var mouth) ? AssetPath(mouth.GetString()!) : null),
                        StringComparer.OrdinalIgnoreCase);
                    faceArtwork = new(neutral, mouths, moods);
                    layerPaths = layerPaths.Concat(neutral).Concat(mouths.Values)
                        .Concat(moods.Values.SelectMany(mood => new[] { mood.Lid, mood.Mouth }).OfType<string>());
                }
                gaze = new(variants, new SKPoint(nearEye.MidX, nearEye.MidY), faceArtwork);
                layerPaths = layerPaths.Concat(variants.Values.SelectMany(variant => variant.Parts.Concat(variant.Eyes.Select(eye => eye.Art))));
            }
            foreach (var path in layerPaths.Concat(turnToward).Concat(turnAway).Concat(facePaths.Where(path => gaze?.Variants.ContainsKey(path) != true))
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (Path.IsPathRooted(path) || path.Contains("..", StringComparison.Ordinal))
                    throw new InvalidDataException($"Invalid Animate walk layer path: {path}");
                var fullPath = Path.GetFullPath(Path.Combine(basePath, path.Replace('/', Path.DirectorySeparatorChar)));
                if (!fullPath.StartsWith(Path.GetFullPath(basePath) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Animate walk layer escapes the character folder: {path}");
                if (pictures.ContainsKey(path)) continue;
                var svg = new SKSvg();
                if (svg.Load(fullPath) is null) throw new InvalidDataException($"Unable to parse Animate walk SVG: {path}");
                pictures.Add(path, svg);
            }
            var pivot = definition.TryGetProperty("pivot", out var pivotElement) ? Pair(pivotElement) : (0, 0);
            var layerOffset = definition.TryGetProperty("offset", out var offsetElement) ? Pair(offsetElement) : (0, 0);
            layerList.Add(new AnimateWalkLayer(id, definition.GetProperty("z").GetInt32(),
                definition.TryGetProperty("motion", out var motion) ? motion.GetString() : null,
                pivot.Item1, pivot.Item2, layerOffset.Item1, layerOffset.Item2, paths, mouthFrames, speech, blink,
                turnToward, turnAway, headSway, faceFrames, gaze, seatedArt));
        }
        var mirrorAxisX = root.TryGetProperty("mirror_axis_x", out var mirrorAxis)
            ? mirrorAxis.GetDouble() : 300d;
        var headTurnLean = root.TryGetProperty("head_turn_lean", out var lean)
            ? new HeadTurnLean(Pair(lean.GetProperty("pivot")), lean.GetProperty("degrees").GetSingle())
            : null;
        (int X, int Y)? swayPivot = root.TryGetProperty("head_sway_pivot", out var pivotJson) ? Pair(pivotJson) : null;
        HornPlacement? magic = null;
        if (root.TryGetProperty("horn_magic", out var horn))
        {
            var position = horn.GetProperty("position").EnumerateArray().Select(value => value.GetSingle()).ToArray();
            if (position.Length == 2) magic = new(position[0], position[1], horn.GetProperty("angle").GetSingle());
        }
        return new AnimateWalk(offset.X, offset.Y, scale, mirrorAxisX, frames.Length,
            layerList.OrderBy(layer => layer.Z).ToArray(), headTurnLean, swayPivot, magic);
    }

    private static SKMatrix ReadSvgMatrix(JsonElement transform)
    {
        var m = transform.EnumerateArray().Select(value => value.GetSingle()).ToArray();
        if (m.Length != 6 || m.Any(value => !float.IsFinite(value))) throw new InvalidDataException("Invalid SVG transform.");
        return new SKMatrix(m[0], m[2], m[4], m[1], m[3], m[5], 0, 0, 1);
    }

    private static SourceFrameSequence LoadSourceSequence(string basePath, string pattern, int originX, int originY, double phase,
        int[]? selectedFrames, int[]? frameMap)
    {
        if (Path.IsPathRooted(pattern) || pattern.Contains("..", StringComparison.Ordinal))
            throw new InvalidDataException($"Invalid source animation path: {pattern}");
        var normalized = pattern.Replace('/', Path.DirectorySeparatorChar);
        var directory = Path.GetDirectoryName(normalized);
        var searchPattern = Path.GetFileName(normalized);
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(searchPattern) ||
            searchPattern.Contains("..", StringComparison.Ordinal))
            throw new InvalidDataException($"Invalid source animation pattern: {pattern}");
        var fullDirectory = Path.GetFullPath(Path.Combine(basePath, directory));
        if (!fullDirectory.StartsWith(Path.GetFullPath(basePath) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Source animation path escapes the character folder: {pattern}");

        var files = Directory.GetFiles(fullDirectory, searchPattern)
            .Select(path => (Path: path, Frame: ParseSourceFrameNumber(path)))
            .Where(file => file.Frame > 0)
            .Where(file => selectedFrames is null || selectedFrames.Contains(file.Frame))
            .OrderBy(file => selectedFrames is null ? file.Frame : Array.IndexOf(selectedFrames, file.Frame))
            .ToArray();
        if (files.Length == 0) throw new InvalidDataException($"No source animation frames match: {pattern}");

        var frames = new List<(int Frame, SKBitmap Bitmap)>();
        try
        {
            foreach (var file in files)
            {
                var bitmap = SKBitmap.Decode(file.Path);
                if (bitmap is null) throw new InvalidDataException($"Unable to load source animation frame: {file.Path}");
                frames.Add((file.Frame, bitmap));
            }
            return new SourceFrameSequence(frames.ToArray(), originX, originY, phase, frameMap);
        }
        catch
        {
            foreach (var frame in frames) frame.Bitmap.Dispose();
            throw;
        }
    }

    private static int ParseSourceFrameNumber(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var separator = name.LastIndexOf('-');
        return separator >= 0 && int.TryParse(name[(separator + 1)..], out var frame) ? frame : 0;
    }

    public bool SetExpression(string name)
    {
        if (!ExpressionNames.Contains(name)) return false;
        _runtime.SetExpression(name);
        _activeExpression = name;
        var variants = _expressionVariants.GetValueOrDefault(name);
        foreach (var node in _nodes)
            node.ActiveVariant = variants?.GetValueOrDefault(node.Id) ?? _defaultVariants.GetValueOrDefault(node.Id);
        return true;
    }

    public void Draw(SKCanvas canvas, bool alreadySupersampled = false)
    {
        if (_studioCharacter is { } studio)
        {
            studio.Draw(canvas, _runtime.HasWalkPose, WalkDirection, WalkFrame, _runtime.AnimationTime,
                _runtime.BlinkProgress, VisibleHeadTurn, _gazeX, _gazeY, SpeechMouthPose,
                IdleFaceExpression, IdleFaceStrength, _runtime.AmbientSquintStrength, _hornMagicTime, _hornMagicStrength);
            return;
        }
        canvas.Save();
        // The character always faces left in the source art. When it walks
        // right, mirror the complete assembled rig around the canvas center.
        var directionalWalk = _runtime.WalkDirection > 0 ? _walkRight : _walkLeft;
        var authoredWalk = directionalWalk ?? _animateWalk;
        if (!IsSeated && _runtime.HasWalkPose && authoredWalk is not null)
        {
            var mirrorAxisX = authoredWalk.MirrorAxisX;
            var shouldMirror = directionalWalk is null && _runtime.WalkDirection > 0;
            if (_fastRendering || alreadySupersampled)
            {
                if (shouldMirror)
                {
                    canvas.Translate((float)(mirrorAxisX * 2), 0);
                    canvas.Scale(-1, 1);
                }
                DrawAnimateWalk(canvas, authoredWalk);
            }
            else
                DrawSupersampled(canvas, highCanvas => DrawAnimateWalk(highCanvas, authoredWalk),
                    shouldMirror ? mirrorAxisX : null);
            canvas.Restore();
            return;
        }
        if (!IsSeated && _runtime.HasWalkPose && _runtime.WalkDirection > 0)
        {
            var mirrorAxisX = _animateWalk?.MirrorAxisX ?? Width / 2d;
            canvas.Translate((float)(mirrorAxisX * 2), 0);
            canvas.Scale(-1, 1);
        }
        if (IdlePose is { } idlePose)
        {
            if (_fastRendering || alreadySupersampled) DrawIdle(canvas, idlePose);
            else DrawSupersampled(canvas, highCanvas => DrawIdle(highCanvas, idlePose));
            canvas.Restore();
            return;
        }
        // The manifest z values describe a global order, including nodes in different branches.
        foreach (var (node, ancestors) in _drawNodes)
        {
            canvas.Save();
            foreach (var ancestor in ancestors)
            {
                var pose = _runtime.Poses.GetValueOrDefault(ancestor.Id, NodePose.Identity);
                canvas.Translate((float)(ancestor.PivotX + pose.X + ancestor.OffsetX),
                    (float)(ancestor.PivotY + pose.Y + ancestor.OffsetY));
                canvas.RotateDegrees((float)pose.RotationDegrees);
                canvas.Scale((float)pose.ScaleX, (float)pose.ScaleY);
                canvas.Translate(-ancestor.PivotX, -ancestor.PivotY);
            }
            if (!IsSeated && _runtime.HasWalkPose && _sourceAnimations.TryGetValue(("walk", node.Id), out var walkSequence))
            {
                var frameIndex = walkSequence.FrameMap is { } frameMap
                    ? frameMap[_runtime.WalkFrame % frameMap.Length]
                    : GetPhasedFrame(walkSequence, _runtime.WalkFrame);
                DrawSourceFrame(canvas, walkSequence, frameIndex);
            }
            else if (_runtime.BlinkProgress is { } blinkProgress &&
                     _sourceAnimations.TryGetValue(("blink", node.Id), out var blinkSequence))
            {
                var frameIndex = Math.Min(blinkSequence.Frames.Length - 1,
                    (int)(blinkProgress * blinkSequence.Frames.Length));
                DrawSourceFrame(canvas, blinkSequence, frameIndex);
            }
            else if (node.BaseLayer is { } baseLayer) DrawLayer(canvas, baseLayer);
            if (node.ActiveVariant is { } variant && node.Variants.TryGetValue(variant, out var layer)) DrawLayer(canvas, layer);
            canvas.Restore();
        }
        canvas.Restore();
    }

    internal void DrawFacingDirection(SKCanvas canvas, int direction, bool alreadySupersampled)
    {
        var previous = WalkDirection;
        _runtime.SetWalkDirection(direction);
        try { Draw(canvas, alreadySupersampled); }
        finally { _runtime.SetWalkDirection(previous); }
    }

    private void DrawAnimateWalk(SKCanvas canvas, AnimateWalk animation)
    {
        var frame = (_runtime.WalkFrame % animation.FrameCount + animation.FrameCount) % animation.FrameCount;
        var stride = _runtime.WalkFramePosition * Math.Tau / (2 * animation.FrameCount);
        var ramp = Math.Clamp(_runtime.WalkFramePosition / 5, 0, 1);
        var headAngle = IdleHeadSway() * (1 - ramp) + Math.Sin(stride - .45) * 1.2 * ramp;
        var headBob = Math.Sin(stride - .8) * .62 * ramp;
        foreach (var layer in animation.Layers)
        {
            var pose = layer.Motion is { } motion ? _runtime.Poses.GetValueOrDefault(motion, NodePose.Identity) : NodePose.Identity;
            if (layer.Motion is "walk_tail" or "walk_mane")
            {
                var phase = Math.Tau * frame / Math.Max(1, animation.FrameCount);
                var isMane = layer.Motion == "walk_mane";
                var sway = Math.Sin(phase + (isMane ? -.5 : .35));
                pose = pose with { RotationDegrees = pose.RotationDegrees + (isMane ? 1.0 : 2.4) * sway };
            }
            if (layer.Motion is "breath_tail" or "breath_mane")
            {
                var phase = Math.Tau * frame / animation.FrameCount;
                var angle = layer.Motion == "breath_tail"
                    ? 1.35 * Math.Sin(phase - .45)
                    : .65 * Math.Sin(phase - .75);
                pose = pose with { RotationDegrees = pose.RotationDegrees + _runtime.WalkDirection * angle };
            }
            canvas.Save();
            canvas.Translate(animation.OffsetX, animation.OffsetY);
            canvas.Scale((float)animation.Scale);
            if (layer.HeadSway && animation.SwayPivot is { } pivot)
            {
                canvas.Translate(0, (float)headBob);
                canvas.RotateDegrees((float)headAngle, pivot.X, pivot.Y);
            }
            canvas.Translate(layer.OffsetX, layer.OffsetY);
            canvas.Translate((float)pose.X, (float)pose.Y);
            if (pose.RotationDegrees != 0 || pose.ScaleX != 1 || pose.ScaleY != 1)
            {
                canvas.Translate(layer.PivotX, layer.PivotY);
                canvas.RotateDegrees((float)pose.RotationDegrees);
                canvas.Scale((float)pose.ScaleX, (float)pose.ScaleY);
                canvas.Translate(-layer.PivotX, -layer.PivotY);
            }
            DrawFaceLayer(canvas, layer, frame);
            canvas.Restore();
        }
    }

    private const float SeatedHeadDrop = 26;

    private void DrawIdle(SKCanvas canvas, AnimateWalk animation)
    {
        var turnAmount = VisibleHeadTurn;
        var headAngle = (float)IdleHeadSway();
        foreach (var layer in animation.Layers)
        {
            if (IsSeated && layer.Id is ("front_leg_far" or "front_leg_near" or "hind_leg_far" or "hind_leg_near" or "body_overlap" or "neck"))
                continue;
            var turn = SelectHeadTurn(layer, turnAmount);
            var pose = layer.Motion is { } motion
                ? _runtime.Poses.GetValueOrDefault(motion, NodePose.Identity)
                : NodePose.Identity;
            canvas.Save();
            canvas.Translate(animation.OffsetX, animation.OffsetY);
            canvas.Scale((float)animation.Scale);
            if (IsSeated)
            {
                if (layer.SeatedArt is { } art)
                {
                    if (animation == _idleLeft)
                    {
                        canvas.Translate(883, 0);
                        canvas.Scale(-1, 1);
                    }
                    canvas.DrawPicture(_pictures[art].Picture!);
                    canvas.Restore();
                    continue;
                }
                if (layer.Id == "tail")
                {
                    var anchor = animation == _idleLeft ? 481f : 402f;
                    canvas.Translate(anchor, 401);
                    canvas.Scale(.83f, .54f);
                    canvas.Translate(-anchor, -380);
                }
                else if (layer.Id != "shadow") canvas.Translate(0, SeatedHeadDrop);
            }
            if (layer.HeadSway && animation.SwayPivot is { } pivot)
                canvas.RotateDegrees(headAngle, pivot.X, pivot.Y);
            if ((layer.TurnAway.Length > 0 || layer.TurnToward.Length > 0) && turnAmount != 0 && animation.Lean is { } lean)
                canvas.RotateDegrees(lean.Degrees * (float)turnAmount, lean.Pivot.X, lean.Pivot.Y);
            canvas.Translate(layer.OffsetX, layer.OffsetY);
            canvas.Translate(layer.PivotX + (float)pose.X, layer.PivotY + (float)pose.Y);
            canvas.RotateDegrees((float)pose.RotationDegrees);
            canvas.Scale((float)pose.ScaleX, (float)pose.ScaleY);
            canvas.Translate(-layer.PivotX, -layer.PivotY);
            if (turn is not null)
                DrawLayerPicture(canvas, layer, turn);
            else if (FindIdleExpression(layer) is { } face)
                DrawLayerPicture(canvas, layer, face);
            else
                DrawFaceLayer(canvas, layer, 0);
            if (layer.Id == "head" && _hornMagic is { } spell && animation.Horn is { } horn)
            {
                canvas.Save();
                canvas.Translate(horn.X, horn.Y);
                canvas.RotateDegrees(horn.Angle);
                spell.DrawHorn(canvas, _hornMagicTime, _hornMagicStrength);
                canvas.Restore();
            }
            canvas.Restore();
        }
    }

    private double IdleHeadSway()
    {
        var time = _runtime.AnimationTime;
        return .28 * Math.Sin(time * Math.Tau / 19.5) + .07 * Math.Sin(time * Math.Tau / 27.3);
    }

    private static string? SelectHeadTurn(AnimateWalkLayer layer, double amount)
    {
        var frames = amount < 0 ? layer.TurnAway : layer.TurnToward;
        var index = (int)Math.Round(Math.Clamp(Math.Abs(amount), 0, 1) * frames.Length) - 1;
        return index >= 0 ? frames[index] : null;
    }

    private string? FindIdleExpression(AnimateWalkLayer layer, bool separateFeatures = false)
    {
        var casting = _hornMagicStrength > 0;
        if ((!separateFeatures && (SpeechMouthPose is not null || (_runtime.BlinkProgress.HasValue && !IsSquinting))) ||
            (casting ? "cast" : _runtime.AmbientSquintStrength > 0 ? "curious" : IdleFaceExpression) is not { } expression || layer.FaceFrames is not { } poses ||
            !poses.TryGetValue(expression, out var frames))
            return null;
        var strength = casting ? _hornMagicStrength : _runtime.AmbientSquintStrength > 0
            ? _runtime.AmbientSquintStrength : IdleFaceStrength;
        var frame = (int)Math.Round(Math.Clamp(strength, 0, 1) * frames.Length) - 1;
        return frame >= 0 ? frames[frame] : null;
    }

    private void DrawLayerPicture(SKCanvas canvas, AnimateWalkLayer layer, string path)
    {
        if (layer.Gaze is not { } gaze || !gaze.Variants.TryGetValue(path, out var variant))
        {
            DrawArt(path);
            return;
        }

        var eyes = variant.Eyes;
        var parts = variant.Parts;
        var x = canvas.TotalMatrix.ScaleX < 0 ? -_gazeX : _gazeX;
        for (var i = 0; i < eyes.Length; i++)
        {
            var eye = eyes[i];
            DrawArt(parts[i]);
            canvas.Save();
            canvas.ClipPath(eye.Clip, SKClipOperation.Intersect, antialias: true);
            canvas.Translate((float)(x * (i == 0 ? 2.2 : 5.2)), (float)(_gazeY * (i == 0 ? 1.6 : 3.5)));
            DrawArt(eye.Art);
            canvas.Restore();
        }
        if (variant.Turn is not { } turn || gaze.TurnFace is not { } face || !DrawTurnExpression(canvas, layer, turn, face))
            DrawArt(parts[^1]);

        void DrawArt(string art)
        {
            if (_pictures[art].Picture is { } picture) canvas.DrawPicture(picture);
        }
    }

    private bool DrawTurnExpression(SKCanvas canvas, AnimateWalkLayer layer, TurnFaceFrame turn, TurnFaceArtwork face)
    {
        var moodPath = FindIdleExpression(layer, separateFeatures: true);
        var mood = moodPath is not null ? face.Moods.GetValueOrDefault(moodPath) : null;
        var mouth = SpeechMouthPose is { } speech && face.Speech.TryGetValue(speech, out var viseme)
            ? viseme : mood?.Mouth;
        var blink = !IsSquinting && _runtime.BlinkProgress.HasValue ? layer.Blink : null;
        if (mouth is null && mood?.Lid is null && blink is null) return false;

        if (_pictures[turn.Tail].Picture is { } tail) canvas.DrawPicture(tail);
        if (blink is null)
        {
            DrawFeature(face.Neutral[0], turn.Deltas[0]);
            DrawFeature(mood?.Lid ?? face.Neutral[1], turn.Deltas[1]);
        }
        else
        {
            var phase = Math.Min(blink.Small.Length - 1, (int)(_runtime.BlinkProgress!.Value * blink.Small.Length));
            DrawFeature(blink.Small[phase], turn.BlinkMatrices[0]);
            DrawFeature(blink.Large[phase], turn.BlinkMatrices[1]);
        }
        DrawFeature(mouth ?? face.Neutral[2], turn.Deltas[2]);
        return true;

        void DrawFeature(string art, SKMatrix transform)
        {
            canvas.Save();
            canvas.Concat(transform);
            if (_pictures[art].Picture is { } picture) canvas.DrawPicture(picture);
            canvas.Restore();
        }
    }

    private void DrawFaceLayer(SKCanvas canvas, AnimateWalkLayer layer, int frame)
    {
        var blink = _runtime.BlinkProgress.HasValue && !IsSquinting ? layer.Blink : null;
        var blinkFrame = blink?.Frames[frame];
        var mouth = SpeechMouthPose;
        if (mouth is not null && layer.Speech is { } speech && speech.Poses.TryGetValue(mouth, out var mouthPath))
        {
            var overlay = speech.Frames[frame];
            DrawArt(blinkFrame?.BeforeMouth ?? overlay.Before);
            DrawTransformed(mouthPath, overlay.Matrix);
            DrawArt(overlay.After);
        }
        else
        {
            var mouths = blink?.Mouths ?? layer.MouthFrames;
            var path = mouth is not null && mouths?.TryGetValue(mouth, out var idleMouth) == true
                ? idleMouth : blinkFrame?.Art ?? layer.Paths[frame];
            DrawArt(path);
        }
        if (blink is null || blinkFrame is null) return;
        var phase = Math.Min(blink.Small.Length - 1, (int)(_runtime.BlinkProgress!.Value * blink.Small.Length));
        DrawTransformed(blink.Small[phase], blinkFrame.Small);
        DrawTransformed(blink.Large[phase], blinkFrame.Large);

        void DrawArt(string path) => DrawLayerPicture(canvas, layer, path);

        void DrawTransformed(string path, SKMatrix matrix)
        {
            canvas.Save();
            canvas.Concat(matrix);
            DrawArt(path);
            canvas.Restore();
        }
    }

    private void DrawSupersampled(SKCanvas canvas, Action<SKCanvas> draw, double? mirrorAxisX = null)
    {
        // Composite the SVG layers at a higher resolution in device space.
        // Rendering at scene resolution and then letting WPF shrink the result
        // again softens fine mane and tail details, so downsample only once.
        var supersampling = canvas.DeviceClipBounds.Width <= 320 ? 2 : 3;
        var targetBounds = canvas.DeviceClipBounds;
        var targetMatrix = canvas.TotalMatrix;
        var targetWidth = targetBounds.Width;
        var targetHeight = targetBounds.Height;
        if (targetWidth <= 0 || targetHeight <= 0) return;
        var highWidth = checked(targetWidth * supersampling);
        var highHeight = checked(targetHeight * supersampling);
        if (_supersampledSurface is null || _supersampledWidth != highWidth ||
            _supersampledHeight != highHeight)
        {
            _supersampledSurface?.Dispose();
            _supersampledSurface = SKSurface.Create(new SKImageInfo(
                highWidth, highHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
            _supersampledWidth = highWidth;
            _supersampledHeight = highHeight;
        }
        var surface = _supersampledSurface;
        var highResolutionCanvas = surface.Canvas;
        highResolutionCanvas.ResetMatrix();
        highResolutionCanvas.Clear(SKColors.Transparent);
        highResolutionCanvas.Scale(supersampling);
        highResolutionCanvas.Translate(-targetBounds.Left, -targetBounds.Top);
        highResolutionCanvas.Concat(targetMatrix);
        if (mirrorAxisX is { } axis)
        {
            highResolutionCanvas.Translate((float)(axis * 2), 0);
            highResolutionCanvas.Scale(-1, 1);
        }
        draw(highResolutionCanvas);

        using var image = surface.Snapshot();
        canvas.Save();
        canvas.ResetMatrix();
        canvas.DrawImage(image,
            new SKRect(0, 0, highWidth, highHeight),
            new SKRect(targetBounds.Left, targetBounds.Top, targetBounds.Right, targetBounds.Bottom),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        canvas.Restore();
    }

    private int GetPhasedFrame(SourceFrameSequence sequence, int walkFrame)
    {
        var cycleFrames = Math.Max(1, _walkCycleFrames);
        var progress = ((walkFrame % cycleFrames) / (double)cycleFrames + sequence.Phase) % 1;
        return Math.Min(sequence.Frames.Length - 1, (int)(progress * sequence.Frames.Length));
    }

    private IReadOnlyList<CharacterNode> Ancestors(CharacterNode node)
    {
        var chain = new List<CharacterNode> { node };
        var parentId = node.Parent;
        while (parentId is not null)
        {
            var parent = _nodes.FirstOrDefault(candidate => candidate.Id == parentId);
            if (parent is null) break;
            if (chain.Contains(parent)) throw new InvalidDataException($"Cyclic character node hierarchy: {node.Id}");
            chain.Add(parent);
            parentId = parent.Parent;
        }
        chain.Reverse();
        return chain;
    }

    private void DrawLayer(SKCanvas canvas, (string Path, int X, int Y) layer)
    {
        canvas.Save();
        canvas.Translate(layer.X, layer.Y);
        if (_pictures[layer.Path].Picture is { } picture) canvas.DrawPicture(picture);
        canvas.Restore();
    }

    private static void DrawSourceFrame(SKCanvas canvas, SourceFrameSequence sequence, int index)
    {
        var bitmap = sequence.Frames[index].Bitmap;
        canvas.DrawBitmap(bitmap, new SKRect(sequence.OriginX, sequence.OriginY,
            sequence.OriginX + bitmap.Width, sequence.OriginY + bitmap.Height), SKSamplingOptions.Default);
    }

    private readonly int _walkCycleFrames;

    private static (int X, int Y) Pair(JsonElement value) =>
        (value[0].GetInt32(), value[1].GetInt32());

    public void Dispose()
    {
        _studioCharacter?.Dispose();
        _hitBitmap?.Dispose();
        _supersampledSurface?.Dispose();
        _supersampledSurface = null;
        foreach (var picture in _pictures.Values) picture.Dispose();
        foreach (var clip in _gazeClips) clip.Dispose();
        foreach (var sequence in _sourceAnimations.Values) sequence.Dispose();
    }

    private sealed class SourceFrameSequence((int Frame, SKBitmap Bitmap)[] frames, int originX, int originY, double phase,
        int[]? frameMap) : IDisposable
    {
        public (int Frame, SKBitmap Bitmap)[] Frames { get; } = frames;
        public int OriginX { get; } = originX;
        public int OriginY { get; } = originY;
        public double Phase { get; } = ((phase % 1) + 1) % 1;
        public int[]? FrameMap { get; } = frameMap;
        public void Dispose()
        {
            foreach (var frame in Frames) frame.Bitmap.Dispose();
        }
    }

    private sealed record AnimateWalk(int OffsetX, int OffsetY, double Scale, double MirrorAxisX,
        int FrameCount, AnimateWalkLayer[] Layers, HeadTurnLean? Lean, (int X, int Y)? SwayPivot, HornPlacement? Horn)
    {
        public AnimateWalkLayer? GazeLayer => Array.Find(Layers, static layer => layer.Gaze is not null);
    }
    private sealed record HornPlacement(float X, float Y, float Angle);
    private sealed record HeadTurnLean((int X, int Y) Pivot, float Degrees);
    private sealed record AnimateWalkLayer(string Id, int Z, string? Motion, int PivotX, int PivotY,
        int OffsetX, int OffsetY, string[] Paths, IReadOnlyDictionary<string, string>? MouthFrames, WalkSpeechOverlay? Speech,
        BlinkOverlay? Blink, string[] TurnToward, string[] TurnAway, bool HeadSway,
        IReadOnlyDictionary<string, string[]>? FaceFrames, GazeOverlay? Gaze, string? SeatedArt);
    private sealed record GazeEye(string Art, SKPath Clip, SKRect Bounds);
    private sealed record GazeFrame(GazeEye[] Eyes, string[] Parts, TurnFaceFrame? Turn = null);
    private sealed record GazeOverlay(IReadOnlyDictionary<string, GazeFrame> Variants, SKPoint Origin, TurnFaceArtwork? TurnFace);
    private sealed record TurnFaceFrame(string Tail, SKMatrix[] Deltas, SKMatrix[] BlinkMatrices);
    private sealed record TurnFaceExpression(string? Lid, string? Mouth);
    private sealed record TurnFaceArtwork(string[] Neutral, IReadOnlyDictionary<string, string> Speech,
        IReadOnlyDictionary<string, TurnFaceExpression> Moods);
    private sealed record WalkSpeechOverlay(IReadOnlyDictionary<string, string> Poses, WalkSpeechFrame[] Frames);
    private sealed record WalkSpeechFrame(string Before, string After, SKMatrix Matrix);
    private sealed record BlinkOverlay(string[] Small, string[] Large, BlinkFrame[] Frames, IReadOnlyDictionary<string, string>? Mouths);
    private sealed record BlinkFrame(string Art, string? BeforeMouth, SKMatrix Small, SKMatrix Large);

    private sealed class CharacterNode(string id, string? parent, int pivotX, int pivotY, int z, (int X, int Y) offset)
    {
        public string Id { get; } = id;
        public string? Parent { get; } = parent;
        public int PivotX { get; } = pivotX;
        public int PivotY { get; } = pivotY;
        public int Z { get; } = z;
        public int OffsetX { get; } = offset.X;
        public int OffsetY { get; } = offset.Y;
        public (string Path, int X, int Y)? BaseLayer { get; set; }
        public Dictionary<string, (string Path, int X, int Y)> Variants { get; } = new(StringComparer.Ordinal);
        public string? ActiveVariant { get; set; }
        public IEnumerable<(string Path, int X, int Y)> Resources
        {
            get
            {
                if (BaseLayer is { } baseLayer) yield return baseLayer;
                foreach (var variant in Variants.Values) yield return variant;
            }
        }
    }
}
