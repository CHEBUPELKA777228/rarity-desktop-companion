using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Rarity.Desktop.Rendering;
using SkiaSharp;
using Svg.Skia;

namespace Rarity.Desktop.Windows;

public partial class TestPreviewWindow : Window
{
    private static readonly string[] StandardStates = ["Idle", "Walk", "Sleep", "Sit", "Lie Down", "Interact", "Dance", "Talk"];
    private readonly CharacterScene _scene;
    private readonly StudioActions _studio;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Dictionary<string, StateSequence> _sequences = new(StringComparer.OrdinalIgnoreCase);
    private TimeSpan _previous;
    private StateSequence? _activeSequence;
    private int _frame;
    private string _state = "Idle";
    private double _x;
    private int _direction = 1;
    private bool _initialized;

    public TestPreviewWindow(string characterRoot)
    {
        InitializeComponent();
        _scene = CharacterScene.Load(characterRoot);
        _studio = new(Path.GetFileName(characterRoot));
        LoadImportedSequences(Path.GetFileName(characterRoot));
        BuildActionButtons();
        Loaded += (_, _) =>
        {
            _x = 24;
            _previous = _clock.Elapsed;
            _timer.Start();
            _initialized = true;
        };
        Closed += (_, _) => { _timer.Stop(); foreach (var sequence in _sequences.Values) sequence.Dispose(); _studio.Dispose(); _scene.Dispose(); };
        _timer.Tick += OnTick;
    }

    private void LoadImportedSequences(string characterId)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rarity", "Characters", characterId, "Animations");
        if (!Directory.Exists(root)) return;
        foreach (var manifestPath in Directory.GetFiles(root, "manifest.json", SearchOption.AllDirectories))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
                var json = doc.RootElement;
                var state = json.GetProperty("state").GetString() ?? "Idle";
                var fps = json.TryGetProperty("framesPerSecond", out var fpsValue) ? fpsValue.GetDouble() : 24;
                var loop = !json.TryGetProperty("loop", out var loopValue) || loopValue.GetBoolean();
                var basePath = Path.GetDirectoryName(manifestPath)!;
                var frames = new List<TestFrame>();
                foreach (var item in json.GetProperty("frames").EnumerateArray())
                {
                    var source = item.GetProperty("source").GetString()!;
                    var path = Path.GetFullPath(Path.Combine(basePath, source.Replace('/', Path.DirectorySeparatorChar)));
                    if (!path.StartsWith(basePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Frame path escapes clip folder.");
                    frames.Add(new TestFrame(path));
                }
                if (frames.Count > 0 && fps > 0)
                {
                    if (_sequences.Remove(state, out var previous)) previous.Dispose();
                    _sequences[state] = new StateSequence(frames, fps, loop);
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or ArgumentException or KeyNotFoundException or InvalidOperationException) { }
        }
    }

    private void BuildActionButtons()
    {
        var states = StandardStates.Concat(_sequences.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var state in states)
        {
            var supported = state.Equals("Idle", StringComparison.OrdinalIgnoreCase) ||
                            _studio.Has(state) || _sequences.ContainsKey(state) || ResolveBodyClip(state) is not null;
            var button = new Button
            {
                Content = state, IsEnabled = supported, Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(3),
                ToolTip = supported ? $"Запустить состояние {state}" : "Для этого состояния пока нет анимации"
            };
            button.Click += (_, _) => SetState(state);
            Actions.Children.Add(button);
        }
        foreach (var clip in _scene.BodyClipNames.Where(name => !StandardStates.Contains(name, StringComparer.OrdinalIgnoreCase)))
        {
            var button = new Button { Content = clip, Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(3) };
            button.Click += (_, _) => SetState(clip);
            Actions.Children.Add(button);
        }
        SetState("Idle");
    }

    private string? ResolveBodyClip(string state)
    {
        if (state.Equals("Walk", StringComparison.OrdinalIgnoreCase) && _scene.BodyClipNames.Contains("walk")) return "walk";
        return _scene.BodyClipNames.FirstOrDefault(clip => clip.Equals(state, StringComparison.OrdinalIgnoreCase));
    }

    private void SetState(string state)
    {
        _state = state;
        _frame = 0;
        _activeSequence = _studio.Has(state) ? null : _sequences.GetValueOrDefault(state);
        _studio.Update(state,0);
        var bodyClip = ResolveBodyClip(state);
        if (_activeSequence is null)
        {
            if (bodyClip is not null) _scene.PlayBody(bodyClip, hold: state.Equals("Walk", StringComparison.OrdinalIgnoreCase));
            else _scene.ClearBodyAction();
        }
        else _scene.ClearBodyAction();
        _direction = 1;
        if (state.Equals("Walk", StringComparison.OrdinalIgnoreCase) && _activeSequence is null && _scene.WalkDirection < 0)
            _scene.ReverseWalk();
        Status.Text = _studio.Has(state) ? $"{state} · сохранено в студии" : _activeSequence is not null ? $"{state} · импортированный клип" :
            bodyClip is not null ? $"{state} · анимация проекта" : "Idle · базовая поза";
        foreach (var chip in Actions.Children.OfType<Button>())
            chip.Style = (Style)FindResource(string.Equals(chip.Content as string, state, StringComparison.OrdinalIgnoreCase) ? "PrimaryButton" : "RarityDarkButton");
        Stage.InvalidateVisual();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!_initialized) return;
        var now = _clock.Elapsed;
        var dt = Math.Clamp((now - _previous).TotalSeconds, 0, .1);
        _previous = now;
        if (_state.Equals("Walk", StringComparison.OrdinalIgnoreCase))
        {
            _x += _direction * 130 * dt;
            var displayScale = Math.Min(Stage.ActualWidth * .34 / _scene.Width, Stage.ActualHeight * .78 / _scene.Height);
            var maximum = Math.Max(24, Stage.ActualWidth - _scene.Width * displayScale - 24);
            if (_x <= 24) { _x = 24; _direction = 1; _scene.ReverseWalk(); }
            else if (_x >= maximum) { _x = maximum; _direction = -1; _scene.ReverseWalk(); }
        }
        if (_activeSequence is { } sequence)
        {
            _frameAccumulator += dt;
            var frameDuration = 1 / sequence.Fps;
            while (_frameAccumulator >= frameDuration)
            {
                _frameAccumulator -= frameDuration;
                if (_frame + 1 < sequence.Frames.Count) _frame++;
                else if (sequence.Loop) _frame = 0;
            }
        }
        double? lookX = null, lookY = null;
        var pointer = Mouse.GetPosition(Stage);
        if (Stage.ActualWidth > 0 && Stage.ActualHeight > 0)
        {
            lookX = Math.Clamp((pointer.X / Stage.ActualWidth - .5) * 2, -1, 1);
            lookY = Math.Clamp((pointer.Y / Stage.ActualHeight - .5) * 2, -1, 1);
        }
        _studio.Update(_state,dt);
        _scene.Update(dt, lookX, lookY);
        Stage.InvalidateVisual();
    }
    private double _frameAccumulator;

    private void OnPaintSurface(object? sender, SkiaSharp.Views.Desktop.SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        canvas.Clear(new SKColor(0x0F, 0x0F, 0x13));
        var width = e.Info.Width; var height = e.Info.Height;
        using var floor = new SKPaint { Color = new SKColor(0x4A, 0x4A, 0x5C), StrokeWidth = 2, IsAntialias = true };
        canvas.DrawLine(24, height * .82f, width - 24, height * .82f, floor);
        using var guide = new SKPaint { Color = new SKColor(0x26, 0x26, 0x31), StrokeWidth = 1, PathEffect = SKPathEffect.CreateDash([5, 8], 0) };
        canvas.DrawLine(24, height * .82f + 8, width - 24, height * .82f + 8, guide);
        var scale = Math.Min(width / (float)_scene.Width * .34f, height / (float)_scene.Height * .78f);
        var x = (float)(_x * (width / Math.Max(1, Stage.ActualWidth)));
        var y = height * .82f - _scene.Height * scale;
        canvas.Save();
        canvas.Translate(x, y);
        canvas.Scale(scale);
        if (_activeSequence is { Frames.Count: > 0 } sequence) sequence.Frames[Math.Clamp(_frame, 0, sequence.Frames.Count - 1)].Draw(canvas, _scene.Width, _scene.Height);
        else _studio.Draw(canvas,_scene);
        canvas.Restore();
    }

    private sealed class StateSequence(List<TestFrame> frames, double fps, bool loop) : IDisposable
    {
        public List<TestFrame> Frames { get; } = frames;
        public double Fps { get; } = fps;
        public bool Loop { get; } = loop;
        public void Dispose() { foreach (var frame in Frames) frame.Dispose(); }
    }

    private sealed class TestFrame : IDisposable
    {
        private readonly SKBitmap? _bitmap;
        private readonly SKSvg? _svg;
        public TestFrame(string path)
        {
            if (Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase))
                _bitmap = SKBitmap.Decode(path) ?? throw new InvalidDataException($"Cannot load {path}");
            else
            {
                _svg = new SKSvg();
                if (_svg.Load(path) is null) throw new InvalidDataException($"Cannot load {path}");
            }
        }
        public void Draw(SKCanvas canvas, int width, int height)
        {
            if (_bitmap is not null) canvas.DrawBitmap(_bitmap, new SKRect(0, 0, width, height), SKSamplingOptions.Default);
            else if (_svg?.Picture is { } picture) canvas.DrawPicture(picture);
        }
        public void Dispose() { _bitmap?.Dispose(); _svg?.Dispose(); }
    }
}
