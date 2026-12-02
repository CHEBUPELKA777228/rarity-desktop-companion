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
    public bool Has(string action)=>Get(action)!=null;
    public void Update(string action,double dt)
    {
        if(!string.Equals(_action,action,StringComparison.OrdinalIgnoreCase))_elapsed=0;
        _action=action; _elapsed+=dt;
    }
    public void Draw(SKCanvas canvas,CharacterScene scene, bool alreadySupersampled = false)
    {
        var clip=Get(_action??"Idle");
        if(clip?.Clip.Frames.Count>0)clip.Draw(canvas,scene.Width,scene.Height,_elapsed);
        else
        {
            canvas.Save();
            if(clip!=null)canvas.Translate(clip.Clip.X,clip.Clip.Y);
            scene.Draw(canvas, alreadySupersampled);canvas.Restore();
        }
    }
    public bool HitTest(CharacterScene scene,double x,double y)
    {
        var clip=Get(_action??"Idle");
        if(clip==null)return scene.HitTest(x,y);
        if(clip.Clip.Frames.Count==0)return scene.HitTest(x-clip.Clip.X,y-clip.Clip.Y);
        using var pixel=new SKBitmap(1,1);
        using var canvas=new SKCanvas(pixel);
        canvas.Clear(SKColors.Transparent);canvas.Translate(-(float)x,-(float)y);
        clip.Draw(canvas,scene.Width,scene.Height,_elapsed);
        return pixel.GetPixel(0,0).Alpha>16;
    }
    public void Dispose()
    {
        StudioAnimation.Saved-=Invalidate;
        foreach(var clip in _clips.Values)clip?.Dispose();
    }
}

