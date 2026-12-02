using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using Rarity.Desktop.Animation;
using Rarity.Desktop.Rendering;
using SkiaSharp;
using SkiaSharp.Views.Desktop;

namespace Rarity.Desktop.Windows;

public partial class MotionStudio : Window
{
    internal static readonly string[] States = ["Idle","Walk","Sleep","Sit","Lie Down","Interact","Dance","Talk"];
    private static MotionStudio? _window;
    private const string AddEntry = "＋ Добавить персонажа…";
    private readonly Dictionary<string,string> _roots = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private CharacterScene? _scene;
    private StudioPlayback? _preview;
    private StudioAnimation _clip = new();
    private Point _last;
    private double _previous;
    private double _time;
    private bool _playing = true;
    private bool _updatingTimeline;
    private double Fps => _clip.Frames.Count == 0 && ActionName == "Walk" ? _scene!.WalkFrameRate : Math.Clamp(_clip.Fps,1,120);
    private int FrameCount => _clip.Frames.Count > 1 ? _clip.Frames.Count :
        _clip.Frames.Count == 1 ? (_clip.Motions.Values.Any(m => m is "Дыхание" or "Покачивание") ? (int)Math.Ceiling(3.6*Fps) : 1) :
        ActionName == "Walk" ? _scene!.WalkFrameCount : (int)Math.Max(1,Math.Ceiling((_scene?.PreviewDuration(ActionName.ToLowerInvariant()) ?? 1)*Fps));
    private bool _sync;
    private bool _dirty;
    private string? _selectedCharacter, _selectedAction;
    private string Character => Characters.SelectedItem as string ?? "";
    private string ActionName => Actions.SelectedItem as string ?? "";
    private bool HasBase => _scene != null && (ActionName == "Idle" || _scene.BodyClipNames.Contains(ActionName.ToLowerInvariant()));
    public static void Open()
    {
        if (_window == null) { _window = new(); _window.Show(); }
        _window.WindowState = WindowState.Normal;
        _window.Activate();
    }
    private MotionStudio()
    {
        InitializeComponent();
        var portraitPath=Path.Combine(AppContext.BaseDirectory,"assets","characters","rarity","animations","walk_animate","rarity_walk-0001.png");
        if(File.Exists(portraitPath))
        {
            var art=new System.Windows.Media.Imaging.BitmapImage(new Uri(portraitPath));
            Portrait.Source=new System.Windows.Media.Imaging.CroppedBitmap(art,new Int32Rect(285,166,354,312));
        }
        Effects.ItemsSource = new[]{"Без движения","Покачивание","Дыхание"};
        foreach (var root in new[]{Path.Combine(AppContext.BaseDirectory,"assets","characters"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Rarity","Characters")})
            if (Directory.Exists(root)) foreach (var dir in Directory.GetDirectories(root))
                if (Path.GetFileName(dir)!="placeholder" && File.Exists(Path.Combine(dir,"character.json"))) _roots[Path.GetFileName(dir)] = dir;
        Characters.ItemsSource = _roots.Keys.Append(AddEntry).ToArray();
        Characters.SelectedIndex = 0;
        _timer.Tick += (_,_) => {
            var now = _clock.Elapsed.TotalSeconds;
            var dt = Math.Min(.1,now-_previous); _previous=now;
            if (!_playing || !Transport.IsEnabled) return;
            _time += dt;
            if (_clip.Frames.Count == 0) _time %= FrameCount/Fps;
            RefreshTimeline();
            Stage.InvalidateVisual();
        };
        Rate.TextChanged += (_,_) => { if (Rate.IsKeyboardFocused && int.TryParse(Rate.Text,out var fps) && fps is >=1 and <=120)
            { _clip.Fps=fps; _dirty=true; RefreshTimeline(); } };
        _timer.Start();
        Closing += (_,e) => e.Cancel = !CanDiscard();
        Closed += (_,_) => { _timer.Stop(); _scene?.Dispose(); _preview?.Dispose(); _window=null; };
    }
    private bool CanDiscard() => !_dirty || Rarity.Desktop.Services.ThemedDialog.Show(this,"Отменить несохранённые изменения?","Студия",MessageBoxButton.YesNo)==MessageBoxResult.Yes;
    private void AddCharacter()
    {
        _sync=true;
        Characters.SelectedItem=_selectedCharacter;
        _sync=false;
        var name=Microsoft.VisualBasic.Interaction.InputBox("Имя нового персонажа","Добавить персонажа").Trim();
        if(name.Length==0)return;
        if(name.Length>64 || name.Any(c=>!char.IsLetterOrDigit(c) && c!=' ' && c!='-' && c!='_') ||
            _roots.ContainsKey(name) || name.Equals("placeholder",StringComparison.OrdinalIgnoreCase))
        { Status.Text="Введите уникальное имя из букв, цифр, пробелов, дефисов или подчёркиваний."; return; }
        if(!CanDiscard())return;
        var library=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Rarity","Characters");
        var temp=Path.Combine(library,"."+Guid.NewGuid().ToString("N"));
        try {
            var template=Path.Combine(AppContext.BaseDirectory,"assets","characters","placeholder");
            var dest=Path.Combine(library,name);
            foreach(var file in Directory.EnumerateFiles(template,"*",SearchOption.AllDirectories))
            {
                var copy=Path.Combine(temp,Path.GetRelativePath(template,file));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file,copy);
            }
            var manifest=Path.Combine(temp,"character.json");
            var json=System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifest))!;
            json["id"]=name; json["name"]=name;
            File.WriteAllText(manifest,json.ToJsonString());
            using (CharacterScene.Load(temp)) { }
            Directory.Move(temp,dest);
            _roots.Add(name,dest); _dirty=false;
            Characters.ItemsSource=_roots.Keys.Append(AddEntry).ToArray();
            Characters.SelectedItem=name;
        } catch(Exception ex){Status.Text=ex.Message;}
        finally { if(Directory.Exists(temp))Directory.Delete(temp,true); }
    }

    private void IntervalEdited(object sender,TextChangedEventArgs e)
    {
        if(sender is TextBox { IsKeyboardFocused:true })_dirty=true;
    }
    private void SelectCharacter(object sender, SelectionChangedEventArgs e)
    {
        if (_sync) return;
        if (Character==AddEntry) { AddCharacter(); return; }
        if (!_roots.TryGetValue(Character,out var root)) return;
        if (!CanDiscard()) { _sync=true; Characters.SelectedItem=_selectedCharacter; _sync=false; return; }
        try {
            var next=CharacterScene.Load(root); _scene?.Dispose(); _scene=next;
            _selectedCharacter=Character; _dirty=false; _sync=true;
            Actions.ItemsSource=States.Concat(next.BodyClipNames).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            Actions.SelectedIndex=0;
        } catch(Exception ex) { Status.Text=ex.Message; return; }
        finally { _sync=false; }
        LoadAction();
    }
    private void SelectAction(object sender, SelectionChangedEventArgs e)
    {
        if (_sync || _scene==null || ActionName=="") return;
        if (!CanDiscard()) { _sync=true; Actions.SelectedItem=_selectedAction; _sync=false; return; }
        LoadAction();
    }
    private void LoadAction()
    {
        try {
            _scene!.ClearBodyAction();
            if (ActionName=="Walk") _scene.StartManualWalk(-1);
            else if (HasBase) _scene.PlayBody(ActionName.ToLowerInvariant(),true);
            SetClip(StudioAnimation.Read(Character,ActionName) ?? new());
            MinInterval.Text=_clip.MinIntervalSeconds?.ToString() ?? "";
            MaxInterval.Text=_clip.MaxIntervalSeconds?.ToString() ?? "";
            MinInterval.IsEnabled=MaxInterval.IsEnabled=ActionName!="Idle";
            _selectedAction=ActionName; _dirty=false;
            Status.Text=HasBase || _clip.Frames.Count>0 ? "Перетащите рисунок на холсте для выравнивания." : "Импортируйте SVG для этого действия.";
        } catch(Exception ex) { Status.Text=ex.Message; }
    }
    private void SetClip(StudioAnimation clip)
    {
        var next=new StudioPlayback(clip);
        _preview?.Dispose(); _preview=next; _clip=clip;
        Rate.Text=clip.Fps.ToString();
        Parts.ItemsSource=clip.Frames.SelectMany(f=>f).Select(p=>p.Name).Distinct().ToArray();
        Parts.SelectedIndex=0;
        Effects.IsEnabled=Parts.SelectedItem!=null;
        Film.InvalidateVisual();
        _time=0;
        Transport.IsEnabled=Timeline.IsEnabled=clip.Frames.Count>0 || HasBase;
        RefreshTimeline();
    }
    private void Import(object sender,RoutedEventArgs e)
    {
        var dialog=new OpenFileDialog{Filter="Кадры SVG|*.svg",Multiselect=true};
        if(dialog.ShowDialog(this)!=true)return;
        try { SetClip(StudioAnimation.Import(dialog.FileNames)); _dirty=true; Status.Text=$"Импортировано кадров: {_clip.Frames.Count}"; }
        catch(Exception ex){ Rarity.Desktop.Services.ThemedDialog.Show(this,ex.Message,"Импорт"); }
    }
    private void SelectPart(object sender,SelectionChangedEventArgs e)
    {
        _sync=true; Effects.SelectedItem=Parts.SelectedItem is string name ? _clip.Motions.GetValueOrDefault(name,"Без движения") : null; _sync=false;
    }
    private void SelectEffect(object sender,SelectionChangedEventArgs e)
    {
        if (!_sync && Parts.SelectedItem is string part && Effects.SelectedItem is string effect) { Film.InvalidateVisual(); _clip.Motions[part]=effect; _dirty=true; RefreshTimeline(); }
    }
    private void Save(object sender,RoutedEventArgs e)
    {
        if (_scene==null || (!HasBase && _clip.Frames.Count==0)) { Status.Text="Сначала импортируйте кадры."; return; }
        if (!int.TryParse(Rate.Text,out var fps) || fps is <1 or >120) { Status.Text="Введите частоту от 1 до 120 кадров/с."; return; }
        int min=0,max=0;
        bool timed=ActionName!="Idle" && (MinInterval.Text.Trim()!="" || MaxInterval.Text.Trim()!="");
        if(timed && (!int.TryParse(MinInterval.Text,out min) || !int.TryParse(MaxInterval.Text,out max) || min<1 || max<min))
        {Status.Text="Введите оба интервала в секундах: минимум от 1, максимум не меньше минимума.";return;}
        _clip.MinIntervalSeconds=timed?min:null;
        _clip.MaxIntervalSeconds=timed?max:null;
        try { _clip.Fps=fps; _clip.Save(Character,ActionName); _dirty=false; Status.Text=$"{Character} · {ActionName} — сохранено и назначено."; }
        catch(Exception ex){Status.Text=ex.Message;}
    }
    private async void Launch(object sender,RoutedEventArgs e)
    {
        if (!_roots.TryGetValue(Character,out var root)) return;
        try
        {
            var pet=Application.Current.Windows.OfType<CharacterWindow>().FirstOrDefault(w=>w.CharacterRoot==root) ?? new CharacterWindow(root);
            await pet.LaunchCompanion();
            WindowState=WindowState.Minimized;
        }
        catch(Exception ex){Status.Text=ex.Message;}
    }

    private void SeekFilm(object sender,MouseButtonEventArgs e)
    {
        if (!Timeline.IsEnabled || Film.ActualWidth<=0) return;
        _playing=false;
        _time=Math.Clamp((int)(e.GetPosition(Film).X/Film.ActualWidth*FrameCount),0,FrameCount-1)/Fps;
        RefreshTimeline();
    }

    private void PaintFilm(object? sender,SKPaintSurfaceEventArgs e)
    {
        var c=e.Surface.Canvas;
        c.Clear(new SKColor(0x12,0x12,0x16));
        if (_scene==null || e.Info.Width<1 || e.Info.Height<1) return;
        var width=(float)e.Info.Width;
        var height=(float)e.Info.Height;
        var slots=Math.Clamp((int)(Film.ActualWidth/70),3,10);
        using var paint=new SKPaint{IsAntialias=true};
        for(int i=0;i<slots;i++)
        {
            float l=i*width/slots,r=(i+1)*width/slots;
            paint.Color=new SKColor(0x2A,0x2A,0x34);
            c.DrawRoundRect(new SKRect(l+2,5,r-2,height-5),3,3,paint);
            paint.Color=new SKColor(0x5E,0x5E,0x70);
            for(float x=l+5;x<r-3;x+=12)
            { c.DrawRect(x,1,5,2,paint); c.DrawRect(x,height-3,5,2,paint); }
            if (!HasBase && _clip.Frames.Count==0) continue;
            c.Save();
            c.ClipRect(new SKRect(l+2,5,r-2,height-5));
            var scale=Math.Min((r-l)/_scene.Width,(height-10)/_scene.Height)*1.6f;
            c.Translate((l+r)/2-scale*_scene.Width*.5f,height/2-scale*_scene.Height*.44f);
            c.Scale(scale);
            var t=Math.Floor(i*(double)FrameCount/slots)/Fps;
            if(_clip.Frames.Count>0)_preview?.Draw(c,_scene.Width,_scene.Height,t);
            else { _scene.SamplePreview(t); _scene.Draw(c); }
            c.Restore();
        }
        if(_clip.Frames.Count==0 && HasBase)_scene.SamplePreview(_time);
    }

    private void Test(object sender,RoutedEventArgs e)
    {
        if(_roots.TryGetValue(Character,out var dir)) new TestPreviewWindow(dir){Owner=this}.Show();
    }
    private void RefreshTimeline()
    {
        var count=FrameCount;
        int frame=(int)Math.Floor(_time*Fps+1e-8)%count;
        _updatingTimeline=true;
        Timeline.Maximum=count-1;
        Timeline.Value=frame;
        _updatingTimeline=false;
        FrameLabel.Text=Transport.IsEnabled ? $"{frame+1} / {count}" : "—";
        Transport.Content=_playing ? "Пауза" : "Играть";
        if (_clip.Frames.Count==0 && HasBase) _scene!.SamplePreview(_time);
        Stage.InvalidateVisual();
    }
    private void TogglePlay(object sender,RoutedEventArgs e)
    {
        _playing=!_playing;
        _previous=_clock.Elapsed.TotalSeconds;
        RefreshTimeline();
    }
    private void Seek(object sender,RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingTimeline || _scene==null || !Timeline.IsEnabled) return;
        _playing=false;
        _time=(Math.Round(e.NewValue)+1e-9)/Fps;
        RefreshTimeline();
    }
    private void Center(object sender,RoutedEventArgs e){_clip.X=_clip.Y=0;_dirty=true;}
    private void BeginDrag(object sender,MouseButtonEventArgs e){_last=e.GetPosition(Stage);Stage.CaptureMouse();}
    private void EndDrag(object sender,MouseButtonEventArgs e)=>Stage.ReleaseMouseCapture();
    private void Drag(object sender,MouseEventArgs e)
    {
        if (!Stage.IsMouseCaptured || _scene==null)return;
        var pos=e.GetPosition(Stage); var delta=pos-_last; _last=pos;
        var scale=.9*Math.Min(Stage.ActualWidth/_scene.Width,Stage.ActualHeight/_scene.Height);
        if(scale<=0)return;
        _clip.X+=(float)(delta.X/scale); _clip.Y+=(float)(delta.Y/scale); _dirty=true;
    }
    private void Paint(object? sender,SKPaintSurfaceEventArgs e)
    {
        var c=e.Surface.Canvas; c.Clear(new SKColor(0x14,0x14,0x19)); if(_scene==null)return;
        var scale=.9f*Math.Min((float)e.Info.Width/_scene.Width,(float)e.Info.Height/_scene.Height);
        if(scale<=0)return;
        var x=e.Info.Width/2f; var y=e.Info.Height/2f;
        c.Save(); c.Translate(x-scale*_scene.Width/2,y-scale*_scene.Height/2); c.Scale(scale);
        using var paint=new SKPaint{Color=new SKColor(0x1D,0x1D,0x24)};
        c.DrawRect(0,0,_scene.Width,_scene.Height,paint);
        paint.Color=new SKColor(0x6A,0x5A,0xA0);
        paint.Style=SKPaintStyle.Stroke;
        paint.StrokeWidth=1/scale;
        c.DrawRect(5,5,_scene.Width-10,_scene.Height-10,paint);
        paint.Style=SKPaintStyle.Fill;
        c.ClipRect(new SKRect(0,0,_scene.Width,_scene.Height));
        paint.Color=new SKColor(0x3A,0x3A,0x46);
        for(int gx=16;gx<_scene.Width;gx+=24)
            for(int gy=16;gy<_scene.Height;gy+=24)
                c.DrawCircle(gx,gy,1/scale,paint);
        if(_clip.Frames.Count>0)_preview?.Draw(c,_scene.Width,_scene.Height,_time);
        else if(HasBase){c.Translate(_clip.X,_clip.Y);_scene.Draw(c);}
        c.Restore();
        paint.Color=new SKColor(220,190,255,190);paint.StrokeWidth=1.5f;
        c.DrawLine(x-9,y,x+9,y,paint);c.DrawLine(x,y-9,x,y+9,paint);
    }
}

