using System.Text.Json;

namespace Rarity.Core.Runtime;

public readonly record struct NodePose(double X, double Y, double RotationDegrees, double ScaleX, double ScaleY)
{
    public static NodePose Identity => new(0, 0, 0, 1, 1);
}

public sealed record AnimationKey(double TimeMs, double Value, string? Ease = null);
public sealed record AnimationTrack(string Node, string Property, IReadOnlyList<AnimationKey> Keys);
public sealed record AnimationClip(double DurationMs, bool Loop, IReadOnlyList<AnimationTrack> Tracks);

/// <summary>Deterministic local animation and ambient behavior clock for the native renderer.</summary>
public sealed class CharacterRuntime
{
    private readonly Dictionary<string, AnimationClip> _clips;
    private readonly string[] _expressions;
    private readonly Random _random;
    private readonly Dictionary<string, NodePose> _poses = new(StringComparer.Ordinal);
    private double _time;
    private const double MinBlinkIntervalSeconds = 4;
    private const double MaxBlinkIntervalSeconds = 8;
    private double _nextBlink;
    private double _blinkStarted = double.NegativeInfinity;
    private readonly double _blinkDurationSeconds;
    private double _walkFrameRate;
    private double _nextGaze = 1.4;
    private double _gazeX;
    private double _gazeY;
    private double _gazeTargetX;
    private double _gazeTargetY;
    private double _nextGesture = 42;
    private double _nextExpression = 24;
    private double _nextWalk = 68;
    private int _walkDirection = 1;
    private double _gestureRemaining;
    private double _headTarget;
    private double _headValue;
    private string _expression = "neutral";
    private string? _bodyClip;
    private double _bodyTime;
    private double _bodyWeight;
    private bool _bodyReturning;
    private bool _walkPaused;
    private bool _bodyHeld;
    private double _expressionRemaining;
    private string? _ambientAction;
    private double _nextSquint;
    private double _squintStarted = double.NegativeInfinity;
    private double _squintDuration;
    private double _squintPeak;

    public CharacterRuntime(IReadOnlyDictionary<string, AnimationClip> clips, IEnumerable<string> expressions,
        int? seed = null, double blinkDurationMs = 292, double walkFrameRate = 8)
    {
        _clips = new(clips, StringComparer.Ordinal);
        _expressions = expressions.Where(x => x != "neutral").ToArray();
        _random = seed is { } value ? new Random(value) : Random.Shared;
        _blinkDurationSeconds = Math.Clamp(blinkDurationMs / 1000, .08, 1);
        _walkFrameRate = Math.Clamp(walkFrameRate, 1, 24);
        foreach (var node in clips.Values.SelectMany(c => c.Tracks).Select(t => t.Node)) _poses[node] = NodePose.Identity;
        _poses["body"] = _poses.GetValueOrDefault("body", NodePose.Identity);
        _poses["neck"] = _poses.GetValueOrDefault("neck", NodePose.Identity);
        _poses["head"] = _poses.GetValueOrDefault("head", NodePose.Identity);
        _poses["tail"] = _poses.GetValueOrDefault("tail", NodePose.Identity);
        _poses["mane_back"] = _poses.GetValueOrDefault("mane_back", NodePose.Identity);
        _poses["mane_front"] = _poses.GetValueOrDefault("mane_front", NodePose.Identity);
        _poses["pupil"] = _poses.GetValueOrDefault("pupil", NodePose.Identity);
        _poses["pupil_r"] = _poses.GetValueOrDefault("pupil_r", NodePose.Identity);
        _poses["lid"] = _poses.GetValueOrDefault("lid", NodePose.Identity);
        _poses["lid_r"] = _poses.GetValueOrDefault("lid_r", NodePose.Identity);
        _poses["front_leg_far"] = _poses.GetValueOrDefault("front_leg_far", NodePose.Identity);
        _poses["front_leg_near"] = _poses.GetValueOrDefault("front_leg_near", NodePose.Identity);
        _poses["hind_leg_far"] = _poses.GetValueOrDefault("hind_leg_far", NodePose.Identity);
        _poses["hind_leg_near"] = _poses.GetValueOrDefault("hind_leg_near", NodePose.Identity);
        _nextBlink = Between(MinBlinkIntervalSeconds, MaxBlinkIntervalSeconds);
        _nextGaze = Between(2, 6);
        _nextGesture = Between(40, 90);
        _nextExpression = Between(20, 40);
        _nextWalk = Between(9, 17);
        _nextSquint = Between(55, 100);
    }

    public IReadOnlyDictionary<string, NodePose> Poses => _poses;
    public string Expression => _expression;
    public string? ActiveBodyClip => _bodyClip;
    public bool IsWalking => _bodyClip == "walk" && !_bodyReturning && !_walkPaused;
    // A paused walk in the editor still needs to render its current walk pose.
    public bool HasWalkPose => _bodyClip == "walk" && !_bodyReturning;
    // The exported walk poses are meant to read as deliberate hoof steps, not
    // as a 24 fps symbol loop. Keep the source frames, but hold each pose longer.
    public double WalkFramePosition => _bodyTime * _walkFrameRate / 1000;
    public int WalkFrame => (int)Math.Floor(WalkFramePosition);
    public double AnimationTime => _time;
    public double? BlinkProgress { get; private set; }
    /// <summary>Rare, brief one-eye squint intensity for the idle face overlay.</summary>
    public double AmbientSquintStrength { get; private set; }
    public bool IsBodyActionActive => _bodyClip is not null;
    public int WalkDirection => _walkDirection;
    public double WalkFrameRate => _walkFrameRate;
    public void SetWalkPreviewFrameRate(double fps) => _walkFrameRate = Math.Clamp(fps, 1, 24);
    public void ReverseWalk() => _walkDirection *= -1;
    public void SetWalkDirection(int direction)
    {
        if (direction != 0) _walkDirection = Math.Sign(direction);
    }

    public void StartManualWalk(int direction)
    {
        if (_bodyClip != "walk" || _bodyReturning) PlayBody("walk", hold: true);
        _bodyHeld = true;
        _bodyReturning = false;
        _walkPaused = false;
        _gestureRemaining = 0;
        SetWalkDirection(direction);
    }

    public void SetWalkPaused(bool paused) => _walkPaused = paused;
    public void TriggerBlink() => _blinkStarted = _time;
    public double PreviewDuration(string action) => _clips.TryGetValue(action, out var clip) ? clip.DurationMs / 1000 : 4.3;

    public void SetPreviewTime(double seconds)
    {
        _time = seconds;
        _bodyTime = seconds * 1000;
        _bodyWeight = 1;
    }

    public void SetWalkFrame(int frame) => _bodyTime = Math.Max(0, frame) * 1000d / _walkFrameRate;

    public void PlayBody(string name, bool hold = false)
    {
        if (!_clips.ContainsKey(name) && name != "walk") return;
        _bodyClip = name;
        _bodyTime = 0;
        _bodyWeight = 0;
        _bodyReturning = false;
        _bodyHeld = hold;
        if (name == "walk" && !hold) _walkDirection = _random.Next(2) == 0 ? -1 : 1;
        _gestureRemaining = name == "walk" ? Between(3.5, 6.5) : _clips[name].DurationMs / 1000;
    }

    public void ClearBodyAction()
    {
        _bodyClip = null;
        _bodyTime = 0;
        _bodyWeight = 0;
        _bodyReturning = false;
        _walkPaused = false;
        _bodyHeld = false;
    }

    public void SetExpression(string name)
    {
        if (name is "neutral" or "happy" or "surprised" or "sad") { _expression = name; _expressionRemaining = name == "neutral" ? 0 : 3.5; }
    }

    public string? TakeAmbientAction()
    {
        var action = _ambientAction;
        _ambientAction = null;
        return action;
    }

    public void Update(double dt, double? lookX = null, double? lookY = null, bool allowAmbientBlink = true, bool allowAmbientSquint = true)
    {
        dt = double.IsFinite(dt) ? Math.Clamp(dt, 0, .1) : 0;
        foreach (var key in _poses.Keys.ToArray()) _poses[key] = NodePose.Identity;
        _time += dt;
        if (_time >= _nextSquint)
        {
            if (allowAmbientSquint)
            {
                _squintStarted = _time;
                _squintDuration = Between(.85, 1.35);
                _squintPeak = Between(.18, .23);
            }
            _nextSquint = _time + Between(55, 100);
        }
        var squintElapsed = _time - _squintStarted;
        if (allowAmbientSquint && squintElapsed >= 0 && squintElapsed < _squintDuration)
        {
            // Ease in, hold briefly, ease out. Strength .18-.23 selects the
            // existing shallow curious presets (frames 2-3) without closing both eyes.
            var progress = squintElapsed / _squintDuration;
            var envelope = Math.Min(1, Math.Min(progress / .28, (1 - progress) / .34));
            envelope = envelope * envelope * (3 - 2 * envelope);
            AmbientSquintStrength = _squintPeak * envelope;
        }
        else AmbientSquintStrength = 0;
        var pauseWalk = _walkPaused && _bodyClip == "walk";
        if (!pauseWalk && !_bodyHeld && _gestureRemaining > 0 && (_gestureRemaining -= dt) <= 0) _bodyReturning = true;
        if (_expressionRemaining > 0 && (_expressionRemaining -= dt) <= 0) _expression = "neutral";
        if (_bodyClip is not null)
        {
            if (!pauseWalk)
            {
                _bodyTime += dt * 1000;
                if (_bodyReturning && (_bodyWeight -= dt / .35) <= 0) { _bodyClip = null; _bodyWeight = 0; _bodyReturning = false; }
                else if (!_bodyReturning) _bodyWeight = Math.Min(1, _bodyWeight + dt / .35);
            }
            if (_bodyClip is not null && _clips.TryGetValue(_bodyClip, out var clip) && !clip.Loop && _bodyTime >= clip.DurationMs)
                _bodyClip = null;
        }

        if (_time >= _nextGesture)
        {
            _nextGesture = _time + Between(40, 90);
            _ambientAction = "tilt";
        }
        if (_time >= _nextExpression)
        {
            _nextExpression = _time + Between(20, 40);
            if (_expressions.Length > 0)
            {
                var choices = _expressions.Where(name => name != _expression).ToArray();
                if (choices.Length > 0) _ambientAction = choices[_random.Next(choices.Length)];
            }
        }
        if (_time >= _nextWalk)
        {
            _nextWalk = _time + Between(9, 17);
            _ambientAction = "walk";
        }
        if (_time >= _nextGaze)
        {
            _gazeTargetX = Between(-1, 1) * .6; _gazeTargetY = Between(-1, 1) * .6;
            _nextGaze = _time + Between(2, 6);
        }
        var gazeLerp = 1 - Math.Exp(-dt / .08);
        var gazeTargetX = lookX is { } cursorX ? Math.Clamp(cursorX, -1, 1) * .6 : _gazeTargetX;
        var gazeTargetY = lookY is { } cursorY ? Math.Clamp(cursorY, -1, 1) * .6 : _gazeTargetY;
        _gazeX += (gazeTargetX - _gazeX) * gazeLerp;
        _gazeY += (gazeTargetY - _gazeY) * gazeLerp;
        if (_time >= _nextBlink)
        {
            if (allowAmbientBlink) _blinkStarted = _time;
            _nextBlink = _time + Between(MinBlinkIntervalSeconds, MaxBlinkIntervalSeconds);
        }
        var blinkElapsed = _time - _blinkStarted;
        BlinkProgress = blinkElapsed is >= 0 && blinkElapsed < _blinkDurationSeconds
            ? Math.Clamp(blinkElapsed / _blinkDurationSeconds, 0, .999999)
            : null;

        var breathe = Math.Sin(_time * Math.PI * 2 / 4.3) * .88 + Math.Sin(_time * Math.PI * 4 / 4.3 - .35) * .12;
        Set("body", "scale_y", 1 + .018 * breathe);
        Set("body", "y", -.8 * breathe);
        Set("neck", "scale_y", 1 + .006 * breathe);
        var trailingBreath = Math.Sin((_time - .18) * Math.Tau / 4.3);
        var headLift = -1.8 * breathe;
        var maneLift = headLift - .55 * trailingBreath;
        Set("breath_head", "y", headLift);
        Set("breath_mane", "y", maneLift);
        Set("breath_tail", "y", -1.45 * trailingBreath);
        Set("breath_body", "y", -.45 * breathe);
        Set("idle_mane_back", "y", maneLift);
        Set("idle_mane_front", "y", maneLift);
        Set("idle_tail", "y", -1.45 * trailingBreath);
        Set("idle_body", "scale_y", 1 + .006 * breathe);
        Set("idle_body", "y", -.65 * breathe);
        Set("idle_neck", "scale_y", 1 + .006 * breathe);
        Set("idle_neck", "y", -.35 * breathe);
        Set("head", "rotation_deg", SpringHead(dt, lookX, lookY));
        Set("tail", "rotation_deg", 2.4 * Math.Sin(_time * Math.PI * 2 / 5.2));
        Set("mane_back", "rotation_deg", .9 * Math.Sin(_time * Math.PI * 2 / 6.4));
        Set("mane_front", "rotation_deg", .75 * Math.Sin(_time * Math.PI * 2 / 5.8));
        Set("idle_tail", "rotation_deg", 1.8 * Math.Sin(_time * Math.PI * 2 / 5.2));
        Set("idle_mane_back", "rotation_deg", .65 * Math.Sin(_time * Math.PI * 2 / 6.4));
        Set("idle_mane_front", "rotation_deg", .5 * Math.Sin(_time * Math.PI * 2 / 5.8));
        Set("pupil", "x", _gazeX * 5);
        Set("pupil", "y", _gazeY * 4);
        Set("pupil_r", "x", _gazeX * 5);
        Set("pupil_r", "y", _gazeY * 4);
        ApplyClip();
    }

    private double _headVelocity;
    private double _nextHead = 5;
    private double SpringHead(double dt, double? lookX, double? lookY)
    {
        if (lookX.HasValue || lookY.HasValue)
        {
            // Cursor tracking belongs to the pupils. Keep the head nearly fixed
            // so its artwork stays seated on the neck while the eyes follow.
            var horizontal = lookX is { } lookHorizontal ? Math.Clamp(lookHorizontal, -1, 1) * 1.8 : 0;
            var vertical = lookY is { } lookVertical ? Math.Clamp(lookVertical, -1, 1) * -.6 : 0;
            _headTarget = horizontal + vertical;
        }
        else if (_time >= _nextHead)
        {
            _headTarget = Between(-.7, .7);
            if (_random.NextDouble() < .35) _headTarget = 0;
            _nextHead = _time + Between(5, 12);
        }
        var displacement = _headValue - _headTarget;
        const double omega = 1.5;
        var tangent = _headVelocity + omega * displacement;
        var decay = Math.Exp(-omega * dt);
        var value = _headTarget + (displacement + tangent * dt) * decay;
        _headVelocity = (_headVelocity - omega * tangent * dt) * decay;
        _headValue = Math.Clamp(value, -7, 7);
        return _headValue;
    }

    private void ApplyClip()
    {
        if (_bodyClip is null || !_clips.TryGetValue(_bodyClip, out var clip)) return;
        var t = clip.Loop ? _bodyTime % Math.Max(1, clip.DurationMs) : Math.Min(_bodyTime, clip.DurationMs);
        foreach (var track in clip.Tracks)
        {
            if (track.Keys.Count == 0) continue;
            var value = Sample(track.Keys, t);
            var pose = Get(track.Node);
            _poses[track.Node] = track.Property switch
            {
                "x" => pose with { X = pose.X + value * _bodyWeight },
                "y" => pose with { Y = pose.Y + value * _bodyWeight },
                "rotation_deg" when track.Node == "head" => pose with
                {
                    // A head gesture owns the head rotation while active. Blend from
                    // ambient gaze into the clip instead of stacking both angles.
                    RotationDegrees = pose.RotationDegrees * (1 - _bodyWeight) + value * _bodyWeight,
                },
                "rotation_deg" => pose with { RotationDegrees = pose.RotationDegrees + value * _bodyWeight },
                "scale_x" => pose with { ScaleX = pose.ScaleX * (1 + (value - 1) * _bodyWeight) },
                "scale_y" => pose with { ScaleY = pose.ScaleY * (1 + (value - 1) * _bodyWeight) },
                _ => pose,
            };
        }
        if (_poses.TryGetValue("head", out var headPose))
            _poses["head"] = headPose with { RotationDegrees = Math.Clamp(headPose.RotationDegrees, -2.2, 2.2) };
    }

    private void Set(string node, string prop, double value)
    {
        var pose = Get(node);
        _poses[node] = prop switch
        {
            "x" => pose with { X = value }, "y" => pose with { Y = value },
            "rotation_deg" => pose with { RotationDegrees = value },
            "scale_x" => pose with { ScaleX = value }, "scale_y" => pose with { ScaleY = value }, _ => pose,
        };
    }
    private NodePose Get(string node) => _poses.GetValueOrDefault(node, NodePose.Identity);
    private double Between(double min, double max) => min + _random.NextDouble() * (max - min);
    private static double Sample(IReadOnlyList<AnimationKey> keys, double time)
    {
        if (time <= keys[0].TimeMs) return keys[0].Value;
        for (var i = 0; i < keys.Count - 1; i++)
        {
            var a = keys[i]; var b = keys[i + 1]; if (time > b.TimeMs) continue;
            var t = Math.Clamp((time - a.TimeMs) / Math.Max(1, b.TimeMs - a.TimeMs), 0, 1);
            if (a.Ease == "sine_in_out") t = -(Math.Cos(Math.PI * t) - 1) / 2;
            return a.Value + (b.Value - a.Value) * t;
        }
        return keys[^1].Value;
    }

    public static AnimationClip ParseClip(string json)
    {
        using var doc = JsonDocument.Parse(json); var root = doc.RootElement;
        return new(root.GetProperty("duration_ms").GetDouble(), root.GetProperty("loop").GetBoolean(),
            root.GetProperty("tracks").EnumerateArray().Select(track => new AnimationTrack(
                track.GetProperty("node").GetString()!, track.GetProperty("prop").GetString()!,
                track.GetProperty("keys").EnumerateArray().Select(key => new AnimationKey(
                    key.GetProperty("t").GetDouble(), key.GetProperty("v").GetDouble(),
                    key.TryGetProperty("ease", out var ease) ? ease.GetString() : null)).ToArray())).ToArray());
    }
}
