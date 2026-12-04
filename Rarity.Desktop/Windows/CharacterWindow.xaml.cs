using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using System.Windows.Input;
using Rarity.Core.Behavior;
using Rarity.Core.Desktop;
using Rarity.Desktop.Rendering;
using Rarity.Desktop.Animation;
using Rarity.Desktop.Services;
using SkiaSharp;

namespace Rarity.Desktop.Windows;

public partial class CharacterWindow : Window
{
    private const int WmNcHitTest = 0x0084;
    private const int HtTransparent = -1;
    private const int HtCaption = 2;
    private const int WmEnterSizeMove = 0x0231;
    private const int WmExitSizeMove = 0x0232;
    private const int WmMoving = 0x0216;
    private const int WmDisplayChange = 0x007E;
    private const int WmDpiChanged = 0x02E0;
    private const int WmCancelMode = 0x001F;
    private const int WmNcLeftButtonDown = 0x00A1;
    private const int WmNcLeftButtonUp = 0x00A2;
    private const int WmNcLeftButtonDoubleClick = 0x00A3;
    private const int WmNcRightButtonUp = 0x00A5;
    private CharacterScene? _scene;
    private BehaviorCore? _behavior;
    private SKSurface? _supersampleSurface;
    private int _supersampleWidth;
    private int _supersampleHeight;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TimeSpan? _lastRenderTime;
    private TimeSpan _previousFrame;
    private TimeSpan _nextIdleHeadTurn;
    private string? _dialogueFace;
    private string? _displayedDialogueFace;
    private double _dialogueFaceProgress;
    private TimeSpan? _idleHeadTurnStarted;
    private HeadTurnKey[]? _idleHeadTurn;
    private double _idleHeadTurnSpeed;
    private int _idleHeadTurnDirection;
    private readonly int[] _headTurnOrder = [1, 2, 3, 0];
    private int _nextHeadTurnPattern;
    private readonly record struct HeadTurnKey(double Time, double Amount);
    private static readonly HeadTurnKey[][] IdleHeadTurns =
    [
        [new(0, 0), new(.38, .38), new(.53, .38), new(1.02, 0)],
        [new(0, 0), new(.48, .72), new(.76, .72), new(1.36, 0)],
        [new(0, 0), new(.58, 1), new(.96, 1), new(1.64, 0)],
        [new(0, 0), new(.58, .91), new(1.17, .91), new(2.16, -1), new(2.87, -1), new(3.57, 0)]
    ];
    private bool _userDragging;
    private bool _moveLoopActive;
    private bool _gestureWasDragged;
    private bool _mouseDown;
    private bool _ignoreNextNcButtonUp;
    private bool _keyboardControlEnabled;
    private readonly StudioActions _studio;
    internal string CharacterRoot { get; }
    private Task? _loading;
    private sealed record Schedule(int Min,int Max,double Duration,TimeSpan Due);
    private readonly Dictionary<string,Schedule> _schedules=new(StringComparer.OrdinalIgnoreCase);
    private TimeSpan? _scheduledEnd;
    private string? _chosenAction;
    private Vector _velocity;
    private Vector _walkHeading;
    private Vector _walkRemainder;
    private Point? _aiWalkDestination;
    private double _walkSpeedMultiplier = 1;
    private bool _manualWalkActive;
    private bool _aiWalkActive;
    private TimeSpan? _aiWalkUntil;
    private BehaviorPriority? _activeBodyPriority;
    private bool _activeBodyInterruptible = true;
    private TimeSpan _mouseDownAt;
    private TimeSpan _lastClickAt = TimeSpan.MinValue;
    private NativePoint _mouseDownPoint;
    private NativePoint _lastClickPoint;
    private (BehaviorChannel Channel, string Action, BehaviorPriority Priority, string Key)? _pendingReaction;
    private NativeRect _gestureStartBounds;
    private readonly Random _reactionRandom = new();

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern uint GetDoubleClickTime();
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    public CharacterWindow() : this(Path.Combine(AppContext.BaseDirectory, "assets", "characters", "rarity")) { }

    internal CharacterWindow(string root)
    {
        CharacterRoot = root;
        _studio = new StudioActions(Path.GetFileName(root));
        InitializeComponent();
        Loaded += (_, _) => { if (File.Exists(VoicePreference) || Environment.GetCommandLineArgs().Contains("--voice")) EnableVoice(); };
        Loaded += (_, _) => StartInitiativeMonitor();
        Closed += (_, _) => StopInitiativeMonitor();
        Loaded += (_, _) => _loading ??= LoadSceneAsync();
        Activated += (_, _) => UpdateFocus(true);
        Deactivated += (_, _) => UpdateFocus(false);
        SourceInitialized += (_, _) =>
        {
            if (PresentationSource.FromVisual(this) is HwndSource source) source.AddHook(WindowProc);
        };
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.A && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                args.Handled = true;
                MotionStudio.Open();
                return;
            }
            UpdateArrowWalk(args);
        };
        PreviewKeyUp += (_, args) => UpdateArrowWalk(args);
    }

    private void UpdateArrowWalk(KeyEventArgs args)
    {
        if (!_keyboardControlEnabled || _scene is null ||
            args.Key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return;
        args.Handled = true;
        if (args.IsRepeat || _scene.IsSeated || IsQuickPromptOpen || _ttsService.IsSpeaking || IsCastingCursorSpell) return;
        _scheduledEnd=null;
        _chosenAction = null;
        var x = (Keyboard.IsKeyDown(Key.Right) ? 1 : 0) - (Keyboard.IsKeyDown(Key.Left) ? 1 : 0);
        var y = (Keyboard.IsKeyDown(Key.Down) ? 1 : 0) - (Keyboard.IsKeyDown(Key.Up) ? 1 : 0);
        if (x == 0 && y == 0 && (!_manualWalkActive || _aiWalkActive)) return;
        if (x != 0 || y != 0)
        {
            _aiWalkActive = false;
            _aiWalkUntil = null;
            _aiWalkDestination = null;
            _walkSpeedMultiplier = 1;
            var facing = x == 0 || (Math.Abs(_velocity.X) > 4 && Math.Sign(_velocity.X) != x)
                ? _scene.WalkDirection : x;
            _scene.StartManualWalk(facing);
            _manualWalkActive = true;
        }
        _walkHeading = new Vector(x, y);
        if (_walkHeading.LengthSquared > 0) _walkHeading.Normalize();
        Stage.InvalidateVisual();
    }

    internal async Task LaunchCompanion()
    {
        Show();
        await (_loading ??= LoadSceneAsync());
        if (_scene == null) throw new InvalidOperationException("Не удалось загрузить персонажа.");
        _scene.ClearBodyAction();
        _manualWalkActive = false;
        _aiWalkDestination = null;
        _walkSpeedMultiplier = 1;
        _velocity = _walkRemainder = default;
        _scheduledEnd=null;
        _chosenAction = null;
        _studio.Update("Idle", 0);
        WindowState = WindowState.Normal;
        Activate();
        EnableKeyboardControl();
        Stage.InvalidateVisual();
    }

    private async Task LoadSceneAsync()
    {
        try
        {
            var assets = CharacterRoot;
            _scene = await Task.Run(() => CharacterScene.Load(assets));
            foreach (var action in MotionStudio.States.Concat(_scene.BodyClipNames).Distinct(StringComparer.OrdinalIgnoreCase))
                ReloadSchedule(Path.GetFileName(CharacterRoot), action);
            StudioAnimation.Saved += ReloadSchedule;
            _behavior = new BehaviorCore();
            _behavior.SetAvailable(new BehaviorCapabilities(_scene.BodyClipNames, _scene.ExpressionNames), _clock.Elapsed);
            _behavior.SetWindowFocused(IsActive, _clock.Elapsed);
            RestoreWindowPosition();
            _previousFrame = _clock.Elapsed;
            ScheduleIdleHeadTurn(_previousFrame);
            System.Windows.Media.CompositionTarget.Rendering += OnRendering;
            DispatchNextProposal();
            Stage.InvalidateVisual();
        }
        catch (Exception ex)
        {
            Rarity.Desktop.Services.ThemedDialog.Show(this, $"Не удалось загрузить ресурсы персонажа:\n{ex.Message}", "Rarity", MessageBoxButton.OK, MessageBoxImage.Error);
            Close();
        }
    }

    private void UpdateFocus(bool focused)
    {
        if (focused && _keyboardControlEnabled)
        {
            Dispatcher.BeginInvoke(() =>
            {
                Focus();
                Stage.Focus();
                Keyboard.Focus(Stage);
            });
        }
        else if (!focused)
        {
            _keyboardControlEnabled = false;
        }
        if (!focused && _manualWalkActive)
        {
            _scene?.StopManualAction();
            _velocity = _walkRemainder = default;
            _manualWalkActive = false;
            _aiWalkActive = false;
            _aiWalkUntil = null;
            Stage.InvalidateVisual();
        }
        if (_behavior is null) return;
        _behavior.SetWindowFocused(focused, _clock.Elapsed);
        DispatchNextProposal();
    }

    private DialogueWindow? _dialogue;
    private QuickPromptWindow? _quickPrompt;
    private bool IsQuickPromptOpen => _quickPrompt is { IsVisible: true };
    private ResponseBubbleWindow? _responseBubble;
    private DialoguePhase _dialoguePhase;

    private void OnOpenDialogue(object sender, RoutedEventArgs e) => OpenDialogue();

    internal void OpenDialogue()
    {
        EnsureDialogue();
        _dialogue!.Show();
        if (_dialogue.WindowState == WindowState.Minimized) _dialogue.WindowState = WindowState.Normal;
        _dialogue.Activate();
    }

    private void EnsureDialogue()
    {
        if (_dialogue == null)
        {
            _dialogue = new DialogueWindow(phase =>
            {
                _dialoguePhase = phase;
                if (phase == DialoguePhase.Waiting)
                    QueueInteractionReaction(BehaviorChannel.Body, "perk", BehaviorPriority.Reactive, "dialogue-start");
            }, CaptureAiState, ExecuteAiToolAsync, SpeakAiTextAsync, _ttsService.Cancel, ReactToDialogueEmotion, text =>
            {
                if (!new AiSettingsStore().Load().ShowSpeechBubble || string.IsNullOrWhiteSpace(text)) return;
                _responseBubble?.Close();
                var bubble = new ResponseBubbleWindow(this, text);
                _responseBubble = bubble;
                bubble.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_responseBubble, bubble)) _responseBubble = null;
                };
                bubble.Show();
            });
            _dialogue.Closing += (_, args) =>
            {
                if (_dialogue == null) return;
                args.Cancel = true;
                _dialogue.Suspend();
                _dialogue.Hide();
            };
        }
    }

    private bool ShowQuickPrompt()
    {
        if (!new AiSettingsStore().Load().QuickPromptEnabled) return false;
        if (_quickPrompt is { IsVisible: true }) { _quickPrompt.Activate(); _quickPrompt.FocusInput(); return true; }
        _scene?.StopManualAction();
        _manualWalkActive = _aiWalkActive = false;
        _aiWalkUntil = null;
        _chosenAction = null;
        _scheduledEnd = null;
        _velocity = _walkRemainder = default;
        _pendingReaction = null;
        _walkHeading = default;
        _activeBodyPriority = null;
        _quickPrompt = new QuickPromptWindow(this, SendQuickPromptAsync, () => _dialogue?.IsBusy != true);
        _quickPrompt.Closed += (_, _) => _quickPrompt = null;
        _quickPrompt.Show();
        _quickPrompt.FocusInput();
        return true;
    }

    private Task SendQuickPromptAsync(string text)
    {
        EnsureDialogue();
        return _dialogue!.SubmitPromptAsync(text);
    }

    internal System.Windows.Rect GetCharacterVisualBoundsOnScreen()
    {
        if (_scene is null || Stage.ActualWidth <= 0 || Stage.ActualHeight <= 0)
            return new System.Windows.Rect(Left, Top, ActualWidth, ActualHeight);

        var scale = Math.Min(Stage.ActualWidth / _scene.Width, Stage.ActualHeight / _scene.Height);
        var offsetX = (Stage.ActualWidth - _scene.Width * scale) / 2;
        var offsetY = (Stage.ActualHeight - _scene.Height * scale) / 2;
        var bounds = _scene.VisibleBounds;
        return new System.Windows.Rect(
            Left + offsetX + bounds.Left * scale,
            Top + offsetY + bounds.Top * scale,
            Math.Max(1, bounds.Width * scale),
            Math.Max(1, bounds.Height * scale));
    }

    private string CaptureAiState() =>
        _scene is null ? "персонаж загружается" :
            $"действие: {_scene.CurrentAction}; перемещение: {(_scene.IsWalking ? "да" : "нет")}; " +
            $"занята пользовательским перетаскиванием: {(_userDragging ? "да" : "нет")}; " +
            $"чат открыт: {(_dialogue is { IsVisible: true } ? "да" : "нет")}; " +
            $"состояние генерации: {_dialoguePhase}";
    private void ReactToDialogueEmotion(string emotion)
    {
        _dialogueFace = emotion.ToLowerInvariant() switch
        {
            "sad" => "sad",
            "concerned" or "embarrassed" => "worried",
            "thinking" or "annoyed" or "angry" => "curious",
            "happy" or "excited" or "surprised" => "happy",
            _ => null
        };
        Stage.InvalidateVisual();
    }

    private async Task<string> ExecuteAiToolAsync(Rarity.Core.AI.AiToolCall call, CancellationToken cancellation)
    {
        var settings = new AiSettingsStore().Load();
        if (AiComputerTools.IsWebFetch(call) && AiToolRegistry.Get(settings).Any(t => t.Name == call.Name))
            return await AiComputerTools.ExecuteAsync(call, settings, cancellation);
        var operation = Dispatcher.InvokeAsync(() => ExecuteAiTool(call, cancellation), DispatcherPriority.Normal, cancellation);
        return await await operation.Task;
    }

    private async Task<string> ExecuteAiTool(Rarity.Core.AI.AiToolCall call, CancellationToken cancellation)
    {
        var settings = new AiSettingsStore().Load();
        bool safe = AiToolRegistry.Get(settings).Any(t => t.Name == call.Name);
        if (!safe) return "Denied: this tool is disabled in AI settings.";
        switch (call.Name)
        {
            case "capture_screen":
                var monitor = AiToolRegistry.TryReadArgs(call.ArgumentsJson, out var captureArgs) &&
                    captureArgs.TryGetProperty("screen", out var screenValue) &&
                    screenValue.ValueKind == System.Text.Json.JsonValueKind.Number &&
                    screenValue.TryGetInt32(out var index) && index is >= 1 and <= 16 ? index : 1;
                return await Task.Run(() => ScreenTools.Capture(cancellation, monitor), cancellation);
            case "move_cursor":
                cancellation.ThrowIfCancellationRequested();
                return await MoveCursorWithMagicAsync(call.ArgumentsJson, cancellation);
            case "get_time": return DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss zzz");
            case "get_character_state": return AiContext.Build(CaptureAiState(), settings.IncludeActiveWindow);
            case "open_chat": OpenDialogue(); return "Dialogue window opened.";
            case "change_expression":
                if (!AiToolRegistry.TryReadName(call.ArgumentsJson, out var expression) || _scene is null || !_scene.ExpressionNames.Contains(expression))
                    return "Denied: expression is invalid or unavailable.";
                _scene.SetExpression(expression); Stage.InvalidateVisual(); return "Expression changed.";
            case "play_animation":
                if (_scene?.IsSeated == true) return "Denied: Rarity is seated.";
                if (IsQuickPromptOpen) return "Denied: the quick prompt is open.";
                if (!AiToolRegistry.TryReadName(call.ArgumentsJson, out var animation) || _scene is null || !_scene.BodyClipNames.Contains(animation) || animation.Equals("walk", StringComparison.OrdinalIgnoreCase))
                    return "Denied: animation is invalid or unavailable.";
                if (_userDragging || _manualWalkActive || (_activeBodyPriority is { Authority: > 2 } && !_activeBodyInterruptible))
                    return "Denied: a higher-priority user action is active.";
                StartBody(animation); _activeBodyPriority = BehaviorPriority.UserRequested; _activeBodyInterruptible = true;
                return "Animation started.";
            case "walk":
                if (_scene?.IsSeated == true) return "Denied: Rarity is seated.";
                if (IsQuickPromptOpen) return "Denied: the quick prompt is open.";
                if (_ttsService.IsSpeaking) return "Denied: Rarity is speaking and stays in place during audio playback.";
                if (IsCastingCursorSpell) return "Denied: Rarity is casting a spell.";
                if (_scene is null || _userDragging || _manualWalkActive || _moveLoopActive) return "Denied: movement is currently blocked.";
                _scene.StartManualWalk(_scene.WalkDirection); _manualWalkActive = _aiWalkActive = true;
                _walkHeading = new Vector(_scene.WalkDirection, 0); _walkRemainder = default;
                _walkSpeedMultiplier = 1;
                _aiWalkUntil = _clock.Elapsed + TimeSpan.FromSeconds(4);
                return "Rarity started a bounded walk; it will stop automatically within four seconds.";
            case "walk_to":
                if (_scene?.IsSeated == true) return "Denied: Rarity is seated.";
                if (IsQuickPromptOpen) return "Denied: the quick prompt is open.";
                if (_ttsService.IsSpeaking) return "Denied: Rarity is speaking and stays in place during audio playback.";
                if (IsCastingCursorSpell) return "Denied: Rarity is casting a spell.";
                if (_scene is null || _userDragging || _manualWalkActive || _moveLoopActive) return "Denied: movement is currently blocked.";
                if (!TryReadWalkDestination(call.ArgumentsJson, out var destination))
                    return "Denied: provide x and y as screen percentages from 0 to 1000.";
                return StartAiWalkTo(destination);
            case "stop_movement":
                if (!_aiWalkActive) return "No AI-requested movement is active.";
                _scene?.StopManualAction(); _manualWalkActive = _aiWalkActive = false; _aiWalkUntil = null; _aiWalkDestination = null; _walkSpeedMultiplier = 1; _velocity = _walkRemainder = default;
                return "AI-requested movement stopped.";
            case "list_files": case "read_text_file": case "write_text_file": case "delete_file":
                return await AiComputerTools.ExecuteAsync(call, settings, cancellation);
            default:
                if (DesktopControlTools.IsTool(call.Name))
                    return DesktopControlTools.Execute(call, settings, (title, message) => ThemedDialog.Show(this,
                        message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes, cancellation);
                return "Denied: unknown tool.";
        }
    }

    private void OnOpenAnimationStudio(object sender, RoutedEventArgs e) => MotionStudio.Open();

    private bool TryReadWalkDestination(string arguments, out Point destination)
    {
        destination = default;
        if (!AiToolRegistry.TryReadArgs(arguments, out var args) ||
            !ReadScreenFraction(args, "x", out var x) || !ReadScreenFraction(args, "y", out var y)) return false;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return false;
        var monitor = DesktopScreens.GetCurrentMonitorBounds(hwnd);
        var window = DesktopScreens.GetWindowBounds(hwnd);
        if (monitor.IsEmpty || window.IsEmpty) return false;
        var desiredX = monitor.Left + (int)Math.Round((monitor.Width - 1) * x / 1000d);
        var desiredY = monitor.Top + (int)Math.Round((monitor.Height - 1) * y / 1000d);
        var bounded = monitor.ClampWindow(desiredX - window.Width / 2, desiredY - window.Height / 2, window.Width, window.Height);
        destination = new Point(bounded.Left + window.Width / 2d, bounded.Top + window.Height / 2d);
        return true;
    }

    private static bool ReadScreenFraction(System.Text.Json.JsonElement args, string name, out int fraction)
    {
        fraction = 0;
        return args.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.Number &&
            value.TryGetInt32(out fraction) && fraction is >= 0 and <= 1000;
    }

    private string StartAiWalkTo(Point destination)
    {
        if (_scene is null) return "Denied: Rarity is not ready to move.";
        var hwnd = new WindowInteropHelper(this).Handle;
        var bounds = DesktopScreens.GetWindowBounds(hwnd);
        var dx = destination.X - (bounds.Left + bounds.Width / 2d);
        var dy = destination.Y - (bounds.Top + bounds.Height / 2d);
        var distance = Math.Sqrt(dx * dx + dy * dy);
        var scale = DesktopScreens.GetDpiScale(hwnd);
        if (distance <= 14 * scale) return "Rarity is already at that point.";
        var heading = new Vector(dx, dy);
        heading.Normalize();
        _scene.StartManualWalk(dx < 0 ? -1 : dx > 0 ? 1 : _scene.WalkDirection);
        _manualWalkActive = _aiWalkActive = true;
        _aiWalkDestination = destination;
        _walkHeading = heading;
        _walkSpeedMultiplier = 1;
        _velocity = _walkRemainder = default;
        var duration = Math.Clamp(distance / (70 * scale) + 5, 4, 90);
        _aiWalkUntil = _clock.Elapsed + TimeSpan.FromSeconds(duration);
        _scheduledEnd = null;
        _chosenAction = null;
        return $"Rarity is walking toward screen point ({destination.X:0}, {destination.Y:0}); she will stop at the point or at the monitor edge.";
    }

    private void DispatchNextProposal()
    {
        if (_behavior is null || _scene is null || _userDragging || _moveLoopActive || _scene.IsSeated || IsQuickPromptOpen || _ttsService.IsSpeaking || IsCastingCursorSpell) return;
        if (!_scene.IsBodyActionActive) _activeBodyPriority = null;
        var selection = _behavior.SelectNext(_clock.Elapsed, bodyChannelAvailable: !_scene.IsBodyActionActive,
            activeBodyPriority: _activeBodyPriority, activeBodyInterruptible: _activeBodyInterruptible);
        if (selection.Selected is not { } proposal) return;

        foreach (var action in proposal.Actions)
            if (action.Channel == BehaviorChannel.Expression)
            {
                _scene.SetExpression(action.Name);
            }
            else if (action.Channel == BehaviorChannel.Body && !_manualWalkActive && _chosenAction == null)
            {
                StartBody(action.Name);
                _activeBodyPriority = proposal.Priority;
                _activeBodyInterruptible = proposal.Interruptible;
            }
        Stage.InvalidateVisual();
    }

    private void StartBody(string name)
    {
        if (_scene==null)return;
        _scene.PlayBody(name);
                if (name == "walk")
                {
                    // Four diagonals, two horizontal and two vertical directions.
                    var axis = _reactionRandom.Next(4);
                    var y = _reactionRandom.Next(2) == 0 ? -1 : 1;
                    _walkHeading = new Vector(axis == 0 ? 0 : _scene.WalkDirection, axis == 1 ? 0 : y);
                    _walkHeading.Normalize();
                    _walkRemainder = default;
                }
    }

    private TimeSpan NextDelay(int min,int max) =>
        TimeSpan.FromSeconds(min + _reactionRandom.NextDouble() * (max-(double)min));

    private void ReloadSchedule(string character,string action)
    {
        if (!character.Equals(Path.GetFileName(CharacterRoot),StringComparison.OrdinalIgnoreCase))return;
        var clip=StudioAnimation.Read(character,action);
        if(clip?.MinIntervalSeconds is int min && clip.MaxIntervalSeconds is int max && min>=1 && max>=min)
            _schedules[action]=new(min,max,Math.Max(1,clip.Frames.Count/(double)Math.Max(1,clip.Fps)),_clock.Elapsed+NextDelay(min,max));
        else _schedules.Remove(action);
    }

    private void RunScheduledAction(TimeSpan now)
    {
        if(_scheduledEnd is { } end && now>=end){_scheduledEnd=null;_chosenAction=null;}
        if(_scene==null || _userDragging || _moveLoopActive || _manualWalkActive || _chosenAction!=null || _scene.IsBodyActionActive)return;
        var due=_schedules.Where(pair=>pair.Value.Due<=now).OrderBy(pair=>pair.Value.Due).FirstOrDefault();
        if(due.Value==null)return;
        var name=due.Key.ToLowerInvariant();
        if(_scene.BodyClipNames.Contains(name))StartBody(name);
        else { _chosenAction=name; _scheduledEnd=now+TimeSpan.FromSeconds(due.Value.Duration); }
        _schedules[name]=due.Value with { Due=now+NextDelay(due.Value.Min,due.Value.Max) };
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (e is not System.Windows.Media.RenderingEventArgs frame || frame.RenderingTime == _lastRenderTime) return;
        if (_dialoguePhase == DialoguePhase.Waiting && !_userDragging && !_manualWalkActive && !IsCastingCursorSpell &&
            _lastRenderTime is { } previous && (frame.RenderingTime - previous).TotalMilliseconds < 31) return;
        _lastRenderTime = frame.RenderingTime;
        TickFrame();
    }

    private void TickFrame()
    {
        if (_scene is null || _behavior is null) return;
        var now = _clock.Elapsed;
        var speaking = _ttsService.IsSpeaking;
        var casting = IsCastingCursorSpell;
        var stopWalking = (speaking || casting) && (_scene.CurrentAction == "walk" || _manualWalkActive || _aiWalkActive);
        if (stopWalking || (_aiWalkUntil is { } stopAt && now >= stopAt))
        {
            _scene.StopManualAction();
            _manualWalkActive = _aiWalkActive = false;
            _aiWalkUntil = null;
            _aiWalkDestination = null;
            _walkSpeedMultiplier = 1;
            _walkHeading = default;
            _velocity = _walkRemainder = default;
        }
        var dt = Math.Clamp((now - _previousFrame).TotalSeconds, 0, .05);
        _previousFrame = now;
        double? lookX = null; double? lookY = null;
        Point? pointer = null;
        if (GetCursorPos(out var cursor))
        {
            var screenPoint = new Point(cursor.X, cursor.Y);
            pointer = Stage.PointFromScreen(screenPoint);
            var local = PointFromScreen(screenPoint);
            var dx = local.X - ActualWidth / 2;
            var dy = local.Y - ActualHeight / 2;
            const double cursorRadius = 170;
            if (dx * dx + dy * dy <= cursorRadius * cursorRadius)
            {
                lookX = Math.Clamp(dx / cursorRadius, -1, 1);
                lookY = Math.Clamp(dy / cursorRadius, -1, 1);
            }
        }
        if (_dialoguePhase != DialoguePhase.Idle && _dialogue is { IsVisible: true, WindowState: WindowState.Normal } chat)
        {
            var target = PointFromScreen(chat.PointToScreen(new Point(chat.ActualWidth / 2, chat.ActualHeight / 2)));
            lookX = Math.Clamp((target.X - ActualWidth / 2) / 170, -1, 1);
            lookY = Math.Clamp((target.Y - ActualHeight / 2) / 170, -1, 1);
        }
        var promptOpen = IsQuickPromptOpen;
        if (!_scene.IsSeated && !promptOpen && !speaking && !casting && _idleHeadTurnStarted is null) RunScheduledAction(now);
        _scene.Update(dt, lookX, lookY);
        _scene.SpeechMouthPose = _ttsService.CurrentMouthPose;
        if (!_scene.IsSeated && !promptOpen && !speaking && !casting) AdvanceWalk(dt, _scene);
        var canGesture = !promptOpen && !speaking && !casting && !_userDragging && !_moveLoopActive &&
            !_scene.IsWalking && !_scene.IsBodyActionActive && _chosenAction is null && _dialoguePhase == DialoguePhase.Idle;
        UpdateIdleHeadTurn(now, _scene, canGesture);
        UpdateDialogueFace(dt, _scene);
        var pointerWeight = 0d;
        var gazeX = 0d;
        var gazeY = 0d;
        if (pointer is { } mouse && _scene.GetGazeOrigin() is { } origin)
        {
            var scale = Math.Min(Stage.ActualWidth / _scene.Width, Stage.ActualHeight / _scene.Height);
            var dx = mouse.X - (Stage.ActualWidth - _scene.Width * scale) / 2 - origin.X * scale;
            var dy = mouse.Y - (Stage.ActualHeight - _scene.Height * scale) / 2 - origin.Y * scale;
            var distance = Math.Sqrt(dx * dx + dy * dy);
            var proximity = Math.Clamp((170 - distance) / 55, 0, 1);
            pointerWeight = proximity * proximity * (3 - 2 * proximity);
            gazeX = Math.Clamp(dx / 65, -1, 1) * pointerWeight;
            gazeY = Math.Clamp(dy / 56, -1, 1) * pointerWeight;
        }
        _scene.UpdatePointerGaze(dt, gazeX, gazeY);
        var talk = _dialoguePhase == DialoguePhase.Speaking && !speaking &&
            !_scene.IsBodyActionActive && !_scene.IsWalking && !_userDragging && _studio.Has("Talk");
        _studio.Update(promptOpen || speaking || casting ? "Idle" : _chosenAction ?? (talk ? "Talk" : _scene.CurrentAction), dt);
        var ambientAction = _scene.TakeAmbientAction();
        if (!_scene.IsSeated && !promptOpen && !speaking && !casting && !_userDragging && _idleHeadTurnStarted is null && ambientAction is { } name && !_schedules.ContainsKey(name))
        {
            var channel = _scene.BodyClipNames.Contains(name) ? BehaviorChannel.Body : BehaviorChannel.Expression;
            var proposal = new BehaviorProposal(Guid.NewGuid(), Guid.NewGuid(), [new(channel, name)],
                BehaviorPriority.Autonomous, Interruptible: true, $"ambient:{channel}:{name}",
                TimeSpan.FromSeconds(name == "walk" ? 8 : channel == BehaviorChannel.Body ? 30 : 10), TimeSpan.FromSeconds(5));
            _behavior.Submit(proposal, now, out _);
        }
        DispatchNextProposal();
        Stage.InvalidateVisual();
    }

    private void AdvanceWalk(double dt, CharacterScene scene)
    {
        if (_aiWalkDestination is { } destination)
        {
            if (_userDragging)
            {
                StopAiWalkTo();
                return;
            }
            var targetHwnd = new WindowInteropHelper(this).Handle;
            var bounds = DesktopScreens.GetWindowBounds(targetHwnd);
            var targetScale = DesktopScreens.GetDpiScale(targetHwnd);
            var dxToDestination = destination.X - (bounds.Left + bounds.Width / 2d);
            var dyToDestination = destination.Y - (bounds.Top + bounds.Height / 2d);
            var distance = Math.Sqrt(dxToDestination * dxToDestination + dyToDestination * dyToDestination);
            if (distance <= 14 * targetScale)
            {
                StopAiWalkTo();
                return;
            }
            _walkHeading = new Vector(dxToDestination / distance, dyToDestination / distance);
            _walkSpeedMultiplier = Math.Clamp(distance / (115 * targetScale), .18, 1);
            if (Math.Abs(dxToDestination) > 1 && (dxToDestination < 0 ? -1 : 1) != scene.WalkDirection)
                scene.ReverseWalk();
        }
        else _walkSpeedMultiplier = 1;

        if (!scene.IsWalking || _userDragging)
        {
            _velocity = _walkRemainder = default;
            return;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        var scale = DesktopScreens.GetDpiScale(hwnd);
        var target = _walkHeading * (70 * scale * _walkSpeedMultiplier);
        var smoothingTime = target.LengthSquared == 0 ? .055 : .10;
        var decay = Math.Exp(-dt / smoothingTime);
        // Integrate the eased velocity over the whole frame and carry fractional pixels.
        var velocityOffset = _velocity - target;
        var delta = _walkRemainder + target * dt + velocityOffset * (smoothingTime * (1 - decay));
        _velocity = target + velocityOffset * decay;
        if (target.X != 0 && Math.Sign(_velocity.X) == Math.Sign(target.X) &&
            Math.Sign(target.X) != scene.WalkDirection)
            scene.ReverseWalk();
        var dx = (int)Math.Round(delta.X);
        var dy = (int)Math.Round(delta.Y);
        _walkRemainder = new Vector(delta.X - dx, delta.Y - dy);

        if (dx != 0 || dy != 0)
        {
            var bounds = DesktopScreens.GetWindowBounds(hwnd);
            var monitor = DesktopScreens.GetCurrentMonitorBounds(hwnd);
            var nextLeft = bounds.Left + dx;
            var nextTop = bounds.Top + dy;
            var left = Math.Clamp(nextLeft, monitor.Left, Math.Max(monitor.Left, monitor.Right - bounds.Width));
            var top = Math.Clamp(nextTop, monitor.Top, Math.Max(monitor.Top, monitor.Bottom - bounds.Height));
            if (left != bounds.Left || top != bounds.Top) DesktopScreens.MoveTo(hwnd, left, top);

            if (left != nextLeft)
            {
                _velocity.X = _walkRemainder.X = 0;
                if (!_manualWalkActive && Math.Sign(_walkHeading.X) == Math.Sign(dx))
                {
                    _walkHeading.X *= -1;
                    scene.ReverseWalk();
                }
            }
            if (top != nextTop)
            {
                _velocity.Y = _walkRemainder.Y = 0;
                if (!_manualWalkActive && Math.Sign(_walkHeading.Y) == Math.Sign(dy)) _walkHeading.Y *= -1;
            }
        }

        if (_manualWalkActive && !_aiWalkActive && target.LengthSquared == 0 && _velocity.Length < 4 * scale)
        {
            scene.StopManualAction();
            _manualWalkActive = false;
            _velocity = _walkRemainder = default;
        }
    }

    private void StopAiWalkTo()
    {
        _scene?.StopManualAction();
        _manualWalkActive = _aiWalkActive = false;
        _aiWalkUntil = null;
        _aiWalkDestination = null;
        _walkSpeedMultiplier = 1;
        _walkHeading = _velocity = _walkRemainder = default;
    }

    private void ScheduleIdleHeadTurn(TimeSpan now) =>
        _nextIdleHeadTurn = now + TimeSpan.FromSeconds(30);

    private void UpdateDialogueFace(double dt, CharacterScene scene)
    {
        if (_displayedDialogueFace != _dialogueFace)
        {
            _dialogueFaceProgress = Math.Max(0, _dialogueFaceProgress - dt / .55);
            if (_dialogueFaceProgress == 0) _displayedDialogueFace = _dialogueFace;
        }
        else if (_displayedDialogueFace is not null)
        {
            _dialogueFaceProgress = Math.Min(1, _dialogueFaceProgress + dt / .45);
        }

        scene.IdleFaceExpression = _displayedDialogueFace;
        var progress = _dialogueFaceProgress;
        scene.IdleFaceStrength = progress * progress * (3 - 2 * progress);
    }

    private void UpdateIdleHeadTurn(TimeSpan now, CharacterScene scene, bool canTurn)
    {
        scene.IdleHeadTurnAmount = 0;
        if (!scene.CanIdleHeadTurn)
        {
            _idleHeadTurnStarted = null;
            _idleHeadTurn = null;
            ScheduleIdleHeadTurn(now);
            return;
        }
        if (canTurn && _idleHeadTurnStarted is null && now >= _nextIdleHeadTurn)
        {
            _idleHeadTurnStarted = now;
            if (_nextHeadTurnPattern == _headTurnOrder.Length)
            {
                _reactionRandom.Shuffle(_headTurnOrder.AsSpan());
                _nextHeadTurnPattern = 0;
            }
            _idleHeadTurn = IdleHeadTurns[_headTurnOrder[_nextHeadTurnPattern++]];
            _idleHeadTurnSpeed = .92 + _reactionRandom.NextDouble() * .16;
            _idleHeadTurnDirection = _reactionRandom.Next(2) == 0 ? -1 : 1;
            ScheduleIdleHeadTurn(now);
        }
        if (_idleHeadTurnStarted is not { } start || _idleHeadTurn is not { } turn) return;
        var elapsed = (now - start).TotalSeconds * _idleHeadTurnSpeed;
        if (elapsed >= turn[^1].Time)
        {
            _idleHeadTurnStarted = null;
            _idleHeadTurn = null;
            return;
        }

        for (var i = 1; i < turn.Length; i++)
        {
            var to = turn[i];
            if (elapsed >= to.Time) continue;
            var from = turn[i - 1];
            var progress = Math.Clamp((elapsed - from.Time) / (to.Time - from.Time), 0, 1);
            var eased = progress * progress * progress * (10 + progress * (-15 + progress * 6));
            scene.IdleHeadTurnAmount = _idleHeadTurnDirection * (from.Amount + (to.Amount - from.Amount) * eased);
            return;
        }
    }

    private IntPtr WindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmEnterSizeMove)
        {
            _moveLoopActive = true;
            _gestureStartBounds = ReadNativeRect(DesktopScreens.GetWindowBounds(hwnd));
            _userDragging = true;
            _scene?.SetWalkPaused(true);
            _scene?.SetFastRendering(true);
            return IntPtr.Zero;
        }
        if (message == WmMoving && _moveLoopActive && lParam != IntPtr.Zero)
        {
            var proposed = Marshal.PtrToStructure<NativeRect>(lParam);
            var dpi = DesktopScreens.GetDpiScale(hwnd);
            var dragThresholdX = (int)Math.Ceiling(SystemParameters.MinimumHorizontalDragDistance * dpi);
            var dragThresholdY = (int)Math.Ceiling(SystemParameters.MinimumVerticalDragDistance * dpi);
            if (!_gestureWasDragged && (Math.Abs(proposed.Left - _gestureStartBounds.Left) >= dragThresholdX ||
                                        Math.Abs(proposed.Top - _gestureStartBounds.Top) >= dragThresholdY))
            {
                _gestureWasDragged = true;
                _userDragging = true;
                _scene?.SetWalkPaused(true);
            }
            return IntPtr.Zero;
        }
        if (message == WmExitSizeMove)
        {
            _moveLoopActive = false;
            _userDragging = false;
            _scene?.SetWalkPaused(false);
            _scene?.SetFastRendering(false);
            if (_gestureWasDragged) SaveWindowPosition(hwnd);
            else EnableKeyboardControl();
            DispatchPendingReaction();
            DispatchNextProposal();
            _mouseDown = false;
            _gestureWasDragged = false;
            return IntPtr.Zero;
        }
        if (message == WmCancelMode)
        {
            var wasDragged = _gestureWasDragged;
            var wasMouseDown = _mouseDown;
            _moveLoopActive = false;
            _userDragging = false;
            _mouseDown = false;
            _gestureWasDragged = false;
            _pendingReaction = null;
            _scene?.SetWalkPaused(false);
            _scene?.SetFastRendering(false);
            if (wasDragged) SaveWindowPosition(hwnd);
            else if (wasMouseDown) EnableKeyboardControl();
            return IntPtr.Zero;
        }
        if (message == WmDisplayChange || message == WmDpiChanged)
        {
            return IntPtr.Zero;
        }
        if (message == WmNcRightButtonUp)
        {
            handled = true;
            Dispatcher.BeginInvoke(() =>
            {
                if (ContextMenu is null) return;
                CustomActions.Items.Clear();
                foreach (var state in MotionStudio.States)
                {
                    if (state!="Idle" && !_studio.Has(state)) continue;
                    var item = new System.Windows.Controls.MenuItem { Header=state };
                    item.Click += (_,_) => { _scene?.ClearBodyAction(); _manualWalkActive=false;
                        _scheduledEnd=null; _chosenAction=state=="Idle"?null:state; };
                    CustomActions.Items.Add(item);
                }
                ContextMenu.PlacementTarget = Stage;
                ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.RelativePoint;
                if (GetCursorPos(out var cursor))
                {
                    var point = Stage.PointFromScreen(new Point(cursor.X, cursor.Y));
                    ContextMenu.HorizontalOffset = point.X;
                    ContextMenu.VerticalOffset = point.Y;
                }
                ContextMenu.IsOpen = true;
            });
            return IntPtr.Zero;
        }
        if (message == WmNcLeftButtonDown)
        {
            _mouseDown = true;
            _gestureWasDragged = false;
            _mouseDownAt = _clock.Elapsed;
            GetCursorPos(out _mouseDownPoint);
            return IntPtr.Zero;
        }
        if (message == WmNcLeftButtonDoubleClick)
        {
            _mouseDown = false;
            _gestureWasDragged = false;
            _lastClickAt = TimeSpan.MinValue;
            _ignoreNextNcButtonUp = true;
            if (!ShowQuickPrompt()) QueueInteractionReaction(BehaviorChannel.Body, "perk", BehaviorPriority.UserDirect, "mouse-double-click");
            handled = true;
            return IntPtr.Zero;
        }
        if (message == WmNcLeftButtonUp)
        {
            if (_ignoreNextNcButtonUp) { _ignoreNextNcButtonUp = false; return IntPtr.Zero; }
            var heldFor = _clock.Elapsed - _mouseDownAt;
            var gesture = _gestureWasDragged ? PointerGestureKind.Drag : ClassifyCurrentMouseGesture(hwnd, heldFor);
            if (gesture == PointerGestureKind.Drag) _gestureWasDragged = true;
            if (_mouseDown && gesture != PointerGestureKind.Drag)
            {
                if (gesture == PointerGestureKind.Hold)
                    QueueInteractionReaction(BehaviorChannel.Body, "tilt", BehaviorPriority.UserDirect, "mouse-hold");
                else
                {
                    var now = _clock.Elapsed;
                    var dpi = (uint)Math.Round(96 * DesktopScreens.GetDpiScale(hwnd));
                    var doubleExtentX = GetSystemMetricsForDpi(36, dpi);
                    var doubleExtentY = GetSystemMetricsForDpi(37, dpi);
                    var isDoubleClick = _lastClickAt != TimeSpan.MinValue && PointerGesture.IsDoubleClick(
                        _lastClickPoint.X, _lastClickPoint.Y, _mouseDownPoint.X, _mouseDownPoint.Y,
                        doubleExtentX, doubleExtentY, now - _lastClickAt, TimeSpan.FromMilliseconds(GetDoubleClickTime()));
                    if (isDoubleClick)
                    {
                        if (!ShowQuickPrompt()) QueueInteractionReaction(BehaviorChannel.Body, "perk", BehaviorPriority.UserDirect, "mouse-double-click");
                        _lastClickAt = TimeSpan.MinValue;
                    }
                    else
                    {
                        EnableKeyboardControl();
                        QueueInteractionReaction(BehaviorChannel.Body, "tilt", BehaviorPriority.UserRequested, "mouse-click");
                        if (GetCursorPos(out var releasedAt)) _lastClickPoint = releasedAt;
                        else _lastClickPoint = _mouseDownPoint;
                        _lastClickAt = now;
                    }
                }
            }
            _mouseDown = false;
            if (!_moveLoopActive) _gestureWasDragged = false;
            return IntPtr.Zero;
        }
        if (message != WmNcHitTest) return IntPtr.Zero;

        var packed = lParam.ToInt64();
        var screenPoint = new Point(unchecked((short)(packed & 0xFFFF)), unchecked((short)((packed >> 16) & 0xFFFF)));
        var local = Stage.PointFromScreen(screenPoint);
        if (_scene is not null && Stage.ActualWidth > 0 && Stage.ActualHeight > 0 &&
            _supersampleSurface?.PeekPixels() is { } pixels)
        {
            using (pixels)
            {
                var x = (int)Math.Floor(local.X * pixels.Width / Stage.ActualWidth);
                var y = (int)Math.Floor(local.Y * pixels.Height / Stage.ActualHeight);
                var hitVisiblePixel = x >= 0 && y >= 0 && x < pixels.Width && y < pixels.Height &&
                    pixels.GetPixelColor(x, y).Alpha > 16;
                handled = true;
                return new IntPtr(hitVisiblePixel ? HtCaption : HtTransparent);
            }
        }
        var sceneWidth = _scene?.Width ?? 400;
        var sceneHeight = _scene?.Height ?? 500;
        var scale = Math.Min(Stage.ActualWidth / sceneWidth, Stage.ActualHeight / sceneHeight);
        var offsetX = (Stage.ActualWidth - sceneWidth * scale) / 2;
        var offsetY = (Stage.ActualHeight - sceneHeight * scale) / 2;
        var characterX = (local.X - offsetX) / scale;
        var characterY = (local.Y - offsetY) / scale;

        handled = true;
        var hit = _scene != null && _studio.HitTest(_scene,characterX,characterY);
        return new IntPtr(hit ? HtCaption : HtTransparent);
    }

    private void EnableKeyboardControl()
    {
        _keyboardControlEnabled = true;
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsActive) Activate();
            Focus();
            Stage.Focus();
            Keyboard.Focus(Stage);
        });
    }

    private void QueueInteractionReaction(BehaviorChannel channel, string action, BehaviorPriority priority, string cooldownKey)
    {
        if (_gestureWasDragged || _behavior is null || _scene is null) return;
        if (_moveLoopActive)
        {
            _pendingReaction = (channel, action, priority, cooldownKey);
            return;
        }
        SubmitInteractionReaction(channel, action, priority, cooldownKey);
    }

    private void SubmitInteractionReaction(BehaviorChannel channel, string action, BehaviorPriority priority, string cooldownKey)
    {
        if (_behavior is null || _scene is null) return;
        var proposal = new BehaviorProposal(Guid.NewGuid(), Guid.NewGuid(), [new(channel, action)], priority,
            Interruptible: false, cooldownKey, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(8));
        _behavior.Submit(proposal, _clock.Elapsed, out _);
        DispatchNextProposal();
    }

    private void DispatchPendingReaction()
    {
        if (_pendingReaction is not { } reaction || _gestureWasDragged) { _pendingReaction = null; return; }
        _pendingReaction = null;
        SubmitInteractionReaction(reaction.Channel, reaction.Action, reaction.Priority, reaction.Key);
    }

    private PointerGestureKind ClassifyCurrentMouseGesture(IntPtr hwnd, TimeSpan heldFor)
    {
        if (!GetCursorPos(out var current)) current = _mouseDownPoint;
        var dpi = DesktopScreens.GetDpiScale(hwnd);
        var thresholdX = (int)Math.Ceiling(SystemParameters.MinimumHorizontalDragDistance * dpi);
        var thresholdY = (int)Math.Ceiling(SystemParameters.MinimumVerticalDragDistance * dpi);
        return PointerGesture.Classify(_mouseDownPoint.X, _mouseDownPoint.Y, current.X, current.Y,
            thresholdX, thresholdY, heldFor);
    }

    private void RestoreWindowPosition()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var bounds = DesktopScreens.GetWindowBounds(hwnd);
        var saved = WindowPositionStore.Load();
        var displays = saved is null ? DesktopScreens.GetWorkAreas() : DesktopScreens.GetMonitorAreas();
        if (displays.Count == 0) return;
        var position = WindowPlacement.Restore(saved, bounds.Width, bounds.Height, displays);
        DesktopScreens.MoveTo(hwnd, position.Left, position.Top);
    }

    private void EnsureWindowVisible()
    {
        if (!IsLoaded) return;
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var displays = DesktopScreens.GetMonitorAreas();
        if (displays.Count == 0) return;
        var bounds = DesktopScreens.GetWindowBounds(hwnd);
        if (displays.Any(display => bounds.Left >= display.Bounds.Left && bounds.Top >= display.Bounds.Top &&
                                    bounds.Right <= display.Bounds.Right && bounds.Bottom <= display.Bounds.Bottom)) return;
        var position = WindowPlacement.KeepVisible(bounds, bounds.Width, bounds.Height, displays);
        DesktopScreens.MoveTo(hwnd, position.Left, position.Top);
        SaveWindowPosition(hwnd);
    }

    private static NativeRect ReadNativeRect(ScreenRect rect) => new() { Left = rect.Left, Top = rect.Top, Right = rect.Right, Bottom = rect.Bottom };

    private static void SaveWindowPosition(IntPtr hwnd)
    {
        try { WindowPositionStore.Save(DesktopScreens.GetWindowBounds(hwnd), DesktopScreens.GetWindowMonitorName(hwnd)); }
        catch (InvalidOperationException) { }
    }

    private void OnPaintSurface(object? sender, SkiaSharp.Views.Desktop.SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        if (_scene is null || e.Info.Width <= 0 || e.Info.Height <= 0) return;

        const int supersample = 3;
        var targetWidth = e.Info.Width * supersample;
        var targetHeight = e.Info.Height * supersample;
        if (_supersampleSurface is null || _supersampleWidth != targetWidth || _supersampleHeight != targetHeight)
        {
            _supersampleSurface?.Dispose();
            _supersampleSurface = SKSurface.Create(new SKImageInfo(targetWidth, targetHeight, e.Info.ColorType, e.Info.AlphaType));
            _supersampleWidth = targetWidth;
            _supersampleHeight = targetHeight;
        }

        if (_supersampleSurface is { } ssSurface)
        {
            var ssCanvas = ssSurface.Canvas;
            ssCanvas.Clear(SKColors.Transparent);
            var ssScale = Math.Min(targetWidth / (float)_scene.Width, targetHeight / (float)_scene.Height);
            var ssOffsetX = (targetWidth - _scene.Width * ssScale) / 2;
            var ssOffsetY = (targetHeight - _scene.Height * ssScale) / 2;
            ssCanvas.Save();
            ssCanvas.Translate(ssOffsetX, ssOffsetY);
            ssCanvas.Scale(ssScale);
            _studio.Draw(ssCanvas,_scene, alreadySupersampled: true);
            ssCanvas.Restore();
            ssCanvas.Flush();

            using var snapshot = ssSurface.Snapshot();
            canvas.DrawImage(snapshot, new SKRect(0, 0, e.Info.Width, e.Info.Height),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            return;
        }

        var scale = Math.Min(e.Info.Width / (float)_scene.Width, e.Info.Height / (float)_scene.Height);
        var offsetX = (e.Info.Width - _scene.Width * scale) / 2;
        var offsetY = (e.Info.Height - _scene.Height * scale) / 2;
        canvas.Save();
        canvas.Translate(offsetX, offsetY);
        canvas.Scale(scale);
        _studio.Draw(canvas,_scene);
        canvas.Restore();
    }

    protected override void OnClosed(EventArgs e)
    {
        CloseCursorMagic();
        StopVoice();
        var chat = _dialogue;
        _dialogue = null;
        chat?.Close();
        System.Windows.Media.CompositionTarget.Rendering -= OnRendering;
        SaveWindowPosition(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        _behavior?.SetOffline();
        _supersampleSurface?.Dispose();
        _supersampleSurface = null;
        StudioAnimation.Saved-=ReloadSchedule;
        _studio.Dispose();
        _scene?.Dispose();
        base.OnClosed(e);
    }
}
