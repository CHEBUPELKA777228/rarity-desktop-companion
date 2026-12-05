using Rarity.Desktop.Animation;
using SkiaSharp;

namespace Rarity.Desktop.Rendering;

internal sealed class StudioActions : IDisposable
{
    private readonly string _character;
    private readonly Dictionary<string,StudioPlayback?> _clips = new(StringComparer.OrdinalIgnoreCase);
    private string? _action;
    private double _elapsed;
    public StudioActions(string character)
    {
        _character = character;
        StudioAnimation.Saved += Invalidate;
    }
    private void Invalidate(string character,string action)
    {
        if(character==_character && _clips.Remove(action,out var old))old?.Dispose();
    }
    private StudioPlayback? Get(string action)
    {
        if (!_clips.TryGetValue(action,out var playback))
        {
            var clip=StudioAnimation.Read(_character,action);
            playback=clip==null?null:new StudioPlayback(clip);
            _clips[action]=playback;
        }
        return playback;
    }
    public bool Has(string action) => Has(action, -1) || Has(action, 1);
    public bool Has(string action, int direction) => Get(StudioAnimation.DirectionalAction(action, direction)) is not null || Get(action) is not null;

    private (StudioPlayback? Clip, bool Mirror) Resolve(CharacterScene scene)
    {
        var action = _action ?? "Idle";
        var clip = Get(StudioAnimation.DirectionalAction(action, scene.WalkDirection)) ?? Get(action);
        if (clip?.Clip.MirrorOtherDirection != true) return (clip, false);
        var source = Get(StudioAnimation.DirectionalAction(action, -scene.WalkDirection)) ?? Get(action);
        return source?.Clip.MirrorOtherDirection == true ? (clip, false) : (source, true);
    }
    public void Update(string action,double dt)
    {
        if(!string.Equals(_action,action,StringComparison.OrdinalIgnoreCase))_elapsed=0;
        _action=action; _elapsed+=dt;
    }
    internal void ResetPlayback() => _elapsed = 0;
    internal bool DrawsBaseScene(CharacterScene scene) => Resolve(scene).Clip?.Clip.Frames.Count is null or 0;
    public void Draw(SKCanvas canvas,CharacterScene scene, bool alreadySupersampled = false)
    {
        var (clip, mirror) = Resolve(scene);
        canvas.Save();
        if (mirror)
        {
            canvas.Translate(2 * scene.WalkMirrorAxis, 0);
            canvas.Scale(-1, 1);
        }
        if(clip?.Clip.Frames.Count>0)clip.Draw(canvas,scene.Width,scene.Height,_elapsed);
        else
        {
            if(clip!=null)canvas.Translate(clip.Clip.X,clip.Clip.Y);
            if (mirror) scene.DrawFacingDirection(canvas, -scene.WalkDirection, alreadySupersampled);
            else scene.Draw(canvas, alreadySupersampled);
        }
        canvas.Restore();
    }
    public bool HitTest(CharacterScene scene,double x,double y)
    {
        var (clip, mirror) = Resolve(scene);
        if (!mirror && (clip is null || clip.Clip.Frames.Count == 0))
            return scene.HitTest(x - (clip?.Clip.X ?? 0), y - (clip?.Clip.Y ?? 0));
        using var pixel=new SKBitmap(1,1);
        using var canvas=new SKCanvas(pixel);
        canvas.Clear(SKColors.Transparent);canvas.Translate(-(float)x,-(float)y);
        Draw(canvas, scene, alreadySupersampled: true);
        return pixel.GetPixel(0,0).Alpha>16;
    }
    public void Dispose()
    {
        StudioAnimation.Saved-=Invalidate;
        foreach(var clip in _clips.Values)clip?.Dispose();
    }
}

