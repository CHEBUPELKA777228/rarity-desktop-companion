namespace Rarity.Core.Animation;

public enum AnimationPlaybackMode { Loop, Once, PingPong }

public sealed record AnimationFrame(string Source, double? DurationMs = null);
public sealed record AnimationMarker(int Frame, string Name, string? Payload = null);

/// <summary>A reusable, file-format-neutral frame clip.</summary>
public sealed record FrameAnimationClip(
    string Id,
    string Name,
    string State,
    double FramesPerSecond,
    IReadOnlyList<AnimationFrame> Frames,
    AnimationPlaybackMode PlaybackMode = AnimationPlaybackMode.Loop,
    double PlaybackSpeed = 1,
    int Priority = 0,
    bool Interruptible = true,
    double BlendInMs = 0,
    double BlendOutMs = 0,
    IReadOnlySet<string>? AffectedLayers = null,
    IReadOnlyList<AnimationMarker>? Markers = null)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id)) throw new InvalidDataException("Animation clip ID is required.");
        if (string.IsNullOrWhiteSpace(Name)) throw new InvalidDataException("Animation clip name is required.");
        if (Frames.Count == 0) throw new InvalidDataException("Animation clip must contain at least one frame.");
        if (!double.IsFinite(FramesPerSecond) || FramesPerSecond <= 0) throw new InvalidDataException("FPS must be positive.");
        if (!double.IsFinite(PlaybackSpeed) || PlaybackSpeed <= 0) throw new InvalidDataException("Playback speed must be positive.");
        if (Frames.Any(frame => string.IsNullOrWhiteSpace(frame.Source) ||
                                frame.DurationMs is { } duration && (!double.IsFinite(duration) || duration <= 0)))
            throw new InvalidDataException("Every frame needs a source and a positive optional duration.");
        if (Markers?.Any(marker => marker.Frame < 0 || marker.Frame >= Frames.Count || string.IsNullOrWhiteSpace(marker.Name)) == true)
            throw new InvalidDataException("Animation markers must reference a valid frame and name.");
    }

    public double DurationOf(int frame) => Frames[frame].DurationMs ?? 1000d / FramesPerSecond;
    public double DurationMs => Enumerable.Range(0, Frames.Count).Sum(DurationOf);
}

public sealed record AnimationPlayerUpdate(IReadOnlyList<AnimationMarker> FiredMarkers, bool Completed, int FrameIndex);

/// <summary>Deterministic frame clock with priority arbitration and per-frame timing.</summary>
public sealed class FrameAnimationPlayer
{
    private double _elapsedInFrame;
    private double _elapsedTotal;
    private int _direction = 1;
    private readonly HashSet<int> _firedMarkers = [];

    public FrameAnimationClip? Clip { get; private set; }
    public int FrameIndex { get; private set; }
    public bool IsPaused { get; private set; }
    public bool IsPlaying => Clip is not null && !IsPaused;
    public double ElapsedMs => _elapsedTotal;
    public double Progress => Clip is null ? 0 : Math.Clamp(_elapsedTotal / Clip.DurationMs, 0, 1);

    public bool Play(FrameAnimationClip clip, int priority, bool force = false)
    {
        ArgumentNullException.ThrowIfNull(clip);
        clip.Validate();
        if (!force && Clip is { } current && (!current.Interruptible || priority <= current.Priority)) return false;
        clip = clip with { Priority = priority };
        Clip = clip;
        FrameIndex = 0;
        _elapsedInFrame = 0;
        _elapsedTotal = 0;
        _direction = 1;
        _firedMarkers.Clear();
        IsPaused = false;
        return true;
    }

    public void Pause() { if (Clip is not null) IsPaused = true; }
    public void Resume() { if (Clip is not null) IsPaused = false; }

    public void Stop()
    {
        Clip = null;
        FrameIndex = 0;
        _elapsedInFrame = 0;
        _elapsedTotal = 0;
        _direction = 1;
        _firedMarkers.Clear();
        IsPaused = false;
    }

    public bool SeekFrame(int frame)
    {
        if (Clip is null || frame < 0 || frame >= Clip.Frames.Count) return false;
        FrameIndex = frame;
        _elapsedInFrame = 0;
        _elapsedTotal = Enumerable.Range(0, frame).Sum(Clip.DurationOf);
        _direction = 1;
        _firedMarkers.Clear();
        return true;
    }

    public AnimationPlayerUpdate Advance(double deltaSeconds)
    {
        if (Clip is not { } clip || IsPaused || !double.IsFinite(deltaSeconds) || deltaSeconds <= 0)
            return new([], false, FrameIndex);
        var fired = new List<AnimationMarker>();
        var remaining = Math.Min(deltaSeconds, 2) * 1000 * clip.PlaybackSpeed;
        var completed = false;
        while (remaining > 0 && Clip is not null)
        {
            FireMarkers(clip, fired);
            var untilNext = clip.DurationOf(FrameIndex) - _elapsedInFrame;
            var step = Math.Min(remaining, untilNext);
            _elapsedInFrame += step;
            _elapsedTotal += step;
            remaining -= step;
            if (_elapsedInFrame + 1e-9 < clip.DurationOf(FrameIndex)) break;
            _elapsedInFrame = 0;
            var next = FrameIndex + _direction;
            if (next < 0 || next >= clip.Frames.Count)
            {
                switch (clip.PlaybackMode)
                {
                    case AnimationPlaybackMode.Loop:
                        next = next < 0 ? clip.Frames.Count - 1 : 0;
                        _elapsedTotal = 0;
                        _firedMarkers.Clear();
                        break;
                    case AnimationPlaybackMode.PingPong:
                        _direction *= -1;
                        next = Math.Clamp(FrameIndex + _direction, 0, clip.Frames.Count - 1);
                        break;
                    default:
                        FrameIndex = clip.Frames.Count - 1;
                        Clip = null;
                        IsPaused = false;
                        completed = true;
                        break;
                }
            }
            if (Clip is not null) FrameIndex = next;
        }
        if (Clip is { } active) FireMarkers(active, fired);
        return new(fired, completed, FrameIndex);
    }

    private void FireMarkers(FrameAnimationClip clip, List<AnimationMarker> fired)
    {
        if (clip.Markers is null) return;
        for (var index = 0; index < clip.Markers.Count; index++)
        {
            var marker = clip.Markers[index];
            if (marker.Frame == FrameIndex && _firedMarkers.Add(index)) fired.Add(marker);
        }
    }
}
