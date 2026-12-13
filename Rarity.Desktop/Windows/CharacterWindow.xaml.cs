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
    private SKRectI _viewport;
    private Vector _legacyViewportOffset;
    private double _baseViewportScale;
    private int? _pendingCharacterSize;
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
    private int _idleHeadTurn;
    private double _idleHeadTurnSpeed;
    private int _idleHeadTurnDirection;
    private readonly int[] _headTurnOrder = [IdleHeadMotion.LookAround, 1, 2, 0];
    private int _nextHeadTurnPattern;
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
    private readonly Queue<WalkLeg> _aiWalkRoute = new();
    private ScreenRect? _aiWalkBounds;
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
        ShowActivated = !DisplayPreferences.Current.OverGames;
        DisplayPreferences.Changed += OnDisplayPreferencesChanged;
        Loaded += (_, _) => { if (Application.Current.MainWindow == this) EnableConfiguredVoice(); };
        Loaded += (_, _) => StartInitiativeMonitor();
        Closed += (_, _) => StopInitiativeMonitor();
        Loaded += (_, _) => _loading ??= LoadSceneAsync();
        Activated += (_, _) => UpdateFocus(true);
        Deactivated += (_, _) => UpdateFocus(false);
        SourceInitialized += (_, _) =>
        {
            if (PresentationSource.FromVisual(this) is HwndSource source) source.AddHook(WindowProc);
            ApplyGameOverlay();
        };
        PreviewKeyDown += (_, args) => UpdateArrowWalk(args);
        PreviewKeyUp += (_, args) => UpdateArrowWalk(args);
    }

    internal string CompanionName => Path.GetFileName(CharacterRoot).Equals("rarity", StringComparison.OrdinalIgnoreCase)
        ? UiText.L("Rarity", "Рарити") : Path.GetFileName(CharacterRoot);

    internal void EnableConfiguredVoice()
    {
        if (File.Exists(VoicePreference) || Environment.GetCommandLineArgs().Contains("--voice")) EnableVoice();
    }

    internal async Task ReloadStudioCharacterAsync()
    {
        var loaded = await Task.Run(() =>
        {
            var scene = CharacterScene.Load(CharacterRoot);
            try { return (Scene: scene, Viewport: scene.MeasureDesktopViewport()); }
            catch { scene.Dispose(); throw; }
        });
        if (!IsLoaded)
        {
            loaded.Scene.Dispose();
            return;
        }
        StopAiWalkTo();
        _chosenAction = null;
        _scheduledEnd = null;
        var previous = _scene;
        _scene = loaded.Scene;
        _viewport = loaded.Viewport;
        _behavior?.SetAvailable(new BehaviorCapabilities(_scene.BodyClipNames, _scene.ExpressionNames), _clock.Elapsed);
        FitWindowToViewport();
        EnsureWindowVisible();
        Stage.InvalidateVisual();
        _cursorSpell?.Cancel();
        previous?.Dispose();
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
        if (_scene == null) throw new InvalidOperationException(UiText.L("Could not load the character.", "Не удалось загрузить персонажа."));
        _scene.ClearBodyAction();
        _manualWalkActive = false;
        _aiWalkDestination = null;
        _walkSpeedMultiplier = 1;
        _velocity = _walkRemainder = default;
        _scheduledEnd=null;
        _chosenAction = null;
        _studio.Update("Idle", 0);
        WindowState = WindowState.Normal;
        if (!DisplayPreferences.Current.OverGames)
        {
            Activate();
            EnableKeyboardControl();
        }
        Stage.InvalidateVisual();
    }

    private async Task LoadSceneAsync()
    {
        try
        {
            var assets = CharacterRoot;
            (_scene, _viewport) = await Task.Run(() =>
            {
                var scene = CharacterScene.Load(assets);
                try { return (scene, scene.MeasureDesktopViewport()); }
                catch { scene.Dispose(); throw; }
            });
            FitWindowToViewport();
            StudioCharacterScale.Saved += OnCharacterSizeSaved;
            foreach (var action in CharacterMotionStates.All.Concat(_scene.BodyClipNames).Distinct(StringComparer.OrdinalIgnoreCase))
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
            Rarity.Desktop.Services.ThemedDialog.Show(this, UiText.F($"Не удалось загрузить ресурсы персонажа:\n{ex.Message}", "Could not load the character assets:\n{0}"), "Rarity", MessageBoxButton.OK, MessageBoxImage.Error);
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
    private Task? _quickPromptReply;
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
            }, CaptureAiState, ExecuteAiToolAsync, SpeakAiTextAsync, _ttsService.Cancel, ReactToDialogueEmotion, ShowReplyBubble);
            _dialogue.Closing += (_, args) =>
            {
                if (_dialogue == null) return;
                args.Cancel = true;
                _dialogue.Suspend();
                _dialogue.Hide();
            };
        }
    }

    internal void ShowReplyBubble(string text)
    {
        if (DisplayPreferences.Current.OverGames || !DisplayPreferences.Current.ShowReplyBubble || string.IsNullOrWhiteSpace(text)) return;
        _responseBubble?.Close();
        var bubble = new ResponseBubbleWindow(this, text);
        _responseBubble = bubble;
        bubble.Closed += (_, _) =>
        {
            if (ReferenceEquals(_responseBubble, bubble)) _responseBubble = null;
        };
        bubble.Show();
    }

    private void OnDisplayPreferencesChanged()
    {
        ApplyGameOverlay();
        if (!DisplayPreferences.Current.ShowReplyBubble || DisplayPreferences.Current.OverGames) _responseBubble?.Close();
    }

    private bool ShowQuickPrompt()
    {
        if (!new AiSettingsStore().Load().QuickPromptEnabled) return false;
        _dialogue?.Suspend();
        if (_quickPrompt is { IsVisible: true }) { _quickPrompt.Activate(); _quickPrompt.FocusInput(); return true; }
        StopAiWalkTo();
        _chosenAction = null;
        _scheduledEnd = null;
        _velocity = _walkRemainder = default;
        _pendingReaction = null;
        _walkHeading = default;
        _activeBodyPriority = null;
        _quickPrompt = new QuickPromptWindow(this, SendQuickPromptAsync, () => _dialogue?.CanSubmitQuickPrompt != false);
        _quickPrompt.Closed += (_, _) => _quickPrompt = null;
        _quickPrompt.Show();
        _quickPrompt.FocusInput();
        return true;
    }

    private Task SendQuickPromptAsync(string text)
    {
        EnsureDialogue();
        return _quickPromptReply = _dialogue!.SubmitPromptAsync(text);
    }

    internal System.Windows.Rect GetCharacterVisualBoundsOnScreen()
    {
        if (_scene is null || Stage.ActualWidth <= 0 || Stage.ActualHeight <= 0)
            return new System.Windows.Rect(Left, Top, ActualWidth, ActualHeight);

        var (scale, offsetX, offsetY) = SceneTransform(Stage.ActualWidth, Stage.ActualHeight);
        var bounds = _scene.VisibleBounds;
        return new System.Windows.Rect(
            Left + offsetX + bounds.Left * scale,
            Top + offsetY + bounds.Top * scale,
            Math.Max(1, bounds.Width * scale),
            Math.Max(1, bounds.Height * scale));
    }

    private string CaptureAiState() =>
        _scene is null ? UiText.L("Loading character", "персонаж загружается") :
            !UiText.IsRussian ?
            $"Action: {_scene.CurrentAction}; moving: {_scene.IsWalking}; dragging: {_userDragging}; chat open: {_dialogue is { IsVisible: true }}; reply: {_dialoguePhase}; " +
            $"face: {_dialogueFace ?? "neutral"}; animation: {_scene.CurrentAction}; animations: {string.Join(",", _scene.BodyClipNames.Where(n => n != "walk"))}; faces: {string.Join(",", new[]{"happy","sad","worried","curious","neutral"}.Where(_scene.SupportsFace))}" :
            $"действие: {_scene.CurrentAction}; перемещение: {(_scene.IsWalking ? "да" : "нет")}; " +
            $"занята пользовательским перетаскиванием: {(_userDragging ? "да" : "нет")}; " +
            $"чат открыт: {(_dialogue is { IsVisible: true } ? "да" : "нет")}; " +
            $"состояние генерации: {_dialoguePhase}; face: {_dialogueFace ?? "neutral"}; animation: {_scene.CurrentAction}; animations: {string.Join(",", _scene.BodyClipNames.Where(n=>n != "walk"))}; faces: {string.Join(",", new[]{"happy","sad","worried","curious","neutral"}.Where(_scene.SupportsFace))}";
    private TimeSpan _voiceFaceUntil;
    private void ReactToDialogueEmotion(string emotion)
    {
        if (_clock.Elapsed < _voiceFaceUntil) return;
        _dialogueFace = emotion.ToLowerInvariant() switch
        {
            "sad" => "sad",
            "worried" or "concerned" or "embarrassed" => "worried",
            "curious" or "thinking" or "annoyed" or "angry" => "curious",
            "surprised" when _scene?.HasStudioEmotion("surprised") == true => "surprised",
            "happy" or "excited" or "surprised" => "happy",
            _ => null
        };
        Stage.InvalidateVisual();
    }

    private async Task<string> ExecuteAiToolAsync(Rarity.Core.AI.AiToolCall call, CancellationToken cancellation)
    {
        var settings = await Task.Run(() => new AiSettingsStore().Load(), cancellation).ConfigureAwait(false);
        if (!AiToolRegistry.Get(settings, forDirectCommands: true).Any(t => t.Name == call.Name))
            return "Denied: this tool is disabled in AI settings.";
        if (call.Name == "skill" || AiComputerTools.IsWebFetch(call) || AiComputerTools.IsFileTool(call))
            return await AiComputerTools.ExecuteAsync(call, settings, cancellation);
        if (DesktopControlTools.IsTool(call.Name))
        {
            bool Confirm(string title, string message) => Dispatcher.CheckAccess()
                ? ThemedDialog.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes
                : Dispatcher.Invoke(() => ThemedDialog.Show(this, message, title, MessageBoxButton.YesNo,
                    MessageBoxImage.Warning) == MessageBoxResult.Yes);
            return await Task.Run(() => DesktopControlTools.Execute(call, settings, Confirm, cancellation), cancellation);
        }
        var operation = Dispatcher.InvokeAsync(() => ExecuteCharacterToolAsync(call, settings, cancellation),
            DispatcherPriority.Normal, cancellation);
        return await await operation.Task;
    }

    private async Task<string> ExecuteCharacterToolAsync(Rarity.Core.AI.AiToolCall call,
        Rarity.Core.AI.AiSettings settings, CancellationToken cancellation)
    {
        if (call.Name is "change_expression" or "play_animation" or "get_character_state" or "walk" or "walk_to")
        {
            if (_scene is null && _loading is { } loading)
                await loading.WaitAsync(cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (_scene is null || !IsLoaded) return UiText.L("Denied: The character is still loading.", "Denied: персонаж ещё не загружен.");
        }
        switch (call.Name)
        {
            case "preview_capture":
            case "capture_screen":
                if (CaptureTarget.Read(call.ArgumentsJson) is not { } target) return UiText.L("Denied: Select one window or monitor.", "Denied: укажи одно окно или монитор.");
                var image = await Task.Run(() => target.Capture(cancellation), cancellation).WaitAsync(TimeSpan.FromSeconds(7), cancellation);
                if (call.Name != "preview_capture" || image.StartsWith("Denied:")) return image;
                var preview = await Task.Run(() => CaptureTarget.Decode(image), cancellation);
                cancellation.ThrowIfCancellationRequested();
                target.ShowPreview(preview);
                return UiText.L("Preview opened locally.", "Снимок открыт локально.");
            case "move_cursor":
                cancellation.ThrowIfCancellationRequested();
                return await MoveCursorWithMagicAsync(call.ArgumentsJson, cancellation);
            case "get_time": return DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss zzz");
            case "get_character_state": return AiContext.Build(CaptureAiState(), settings.IncludeActiveWindow);
            case "open_chat": OpenDialogue(); return "Dialogue window opened.";
            case "change_expression":
                if (_scene is not null && AiToolRegistry.TryReadName(call.ArgumentsJson,out var face) &&
                    _scene.SupportsFace(face) && face is "happy" or "sad" or "curious" or "worried" or "neutral" && !_userDragging && !IsCastingCursorSpell)
                {
                    _voiceFaceUntil = default;
                    ReactToDialogueEmotion(face);
                    _voiceFaceUntil = _clock.Elapsed + TimeSpan.FromSeconds(4);
                    return UiText.L("Expression changed.", "Выражение изменено.");
                }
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
                if (IsCastingCursorSpell) return "Denied: Rarity is casting a spell.";
                if (_scene is null || _userDragging || (_manualWalkActive && !_aiWalkActive) || _moveLoopActive) return "Denied: movement is currently blocked.";
                return StartAiWalkTo(call.ArgumentsJson);
            case "stop_movement":
                if (!_aiWalkActive) return "No AI-requested movement is active.";
                StopAiWalkTo();
                return UiText.L("Stopped.", "Остановилась.");
            default:
                return "Denied: unknown character tool.";
        }
    }


    private string StartAiWalkTo(string arguments)
    {
        if (_scene is null || !AiToolRegistry.TryReadArgs(arguments, out var args))
            return UiText.L("Denied: could not read the destination.", "Denied: не удалось прочитать точку назначения.");
        var hwnd = new WindowInteropHelper(this).Handle;
        var origin = DesktopScreens.GetCurrentMonitorBounds(hwnd);
        var window = DesktopScreens.GetWindowBounds(hwnd);
        var displays = DesktopScreens.GetMonitorAreas().Select(display => display.Bounds).ToArray();
        var monitor = origin;
        int x;
        int y;
        if (args.TryGetProperty("pixel_x", out _) || args.TryGetProperty("screen", out _))
        {
            if (!ScreenTools.TryPointerPoint(args, out var point))
                return UiText.L("Denied: the destination is outside the connected displays.", "Denied: точка находится за пределами подключённых экранов.");
            x = point.X;
            y = point.Y;
            monitor = displays.FirstOrDefault(display => DesktopGrounding.Contains(display, x, y));
            if (monitor.IsEmpty) return UiText.L("Denied: could not identify the target monitor.", "Denied: не удалось определить монитор цели.");
        }
        else
        {
            if (!ReadScreenFraction(args, "x", out var fx) || !ReadScreenFraction(args, "y", out var fy))
                return UiText.L("Denied: specify coordinates or a part of the screen.", "Denied: укажи координаты или часть экрана.");
            x = origin.Left + (int)Math.Round((origin.Width - 1) * fx / 1000d);
            y = origin.Top + (int)Math.Round((origin.Height - 1) * fy / 1000d);
        }
        // The route moves the canvas center so the torso in the finished pose lands on the target.
        var anchor = _scene.WalkArrivalAnchor;
        var (artScale, artLeft, artTop) = SceneTransform(window.Width, window.Height);
        var offsetX = (int)Math.Round(artLeft + anchor.X * artScale - window.Width / 2);
        var offsetY = (int)Math.Round(artTop + anchor.Y * artScale - window.Height / 2);
        var route = ScreenWalkRoute.Plan(displays, origin, monitor, x - offsetX, y - offsetY, window.Width, window.Height);
        if (route is null) return UiText.L("Denied: there is no walkable route between the monitors.", "Denied: между мониторами нет прохода, по которому Рарити может пройти.");

        var center = new Point(window.Left + window.Width / 2, window.Top + window.Height / 2);
        var final = route[^1];
        var scale = DesktopScreens.GetDpiScale(hwnd);
        if (route.Count == 1 && new Point(final.X, final.Y) == center)
        {
            if (_aiWalkActive) StopAiWalkTo();
            return UiText.L("I’m already there.", "Я уже в этой точке.");
        }

        var continuing = _aiWalkActive && _aiWalkDestination is not null;
        _aiWalkRoute.Clear();
        foreach (var leg in route) _aiWalkRoute.Enqueue(leg);
        AdvanceAiWalkLeg();
        var heading = new Point(route[0].X, route[0].Y) - center;
        if (heading.LengthSquared > 0) heading.Normalize();
        _scene.StartManualWalk(heading.X < 0 ? -1 : heading.X > 0 ? 1 : _scene.WalkDirection);
        _manualWalkActive = _aiWalkActive = true;
        _walkHeading = heading;
        _walkSpeedMultiplier = 1;
        if (!continuing) _velocity = _walkRemainder = default;
        var distance = 0d;
        foreach (var leg in route)
        {
            var point = new Point(leg.X, leg.Y);
            distance += (point - center).Length;
            center = point;
        }
        _aiWalkUntil = _clock.Elapsed + TimeSpan.FromSeconds(Math.Clamp(distance / (70 * scale) + 10, 5, 180));
        _scheduledEnd = null;
        _chosenAction = null;
        return AiToolRegistry.ReadTargetLabel(args) switch
        {
            null => UiText.L("I’m walking to the requested point.", "Иду к указанному месту."),
            "центр экрана" => UiText.L("I’m walking to the center of the screen.", "Иду к центру экрана."),
            var label => args.TryGetProperty("target_is_window", out var named) && named.ValueKind == System.Text.Json.JsonValueKind.True
                ? UiText.F($"Иду к окну «{label}».", "I’m walking to the “{0}” window.") : UiText.F($"Иду к «{label}».", "I’m walking to “{0}.”"),
        };
    }

    private bool AdvanceAiWalkLeg()
    {
        if (!_aiWalkRoute.TryDequeue(out var leg)) return false;
        _aiWalkDestination = new Point(leg.X, leg.Y);
        _aiWalkBounds = leg.Bounds;
        return true;
    }

    private static bool ReadScreenFraction(System.Text.Json.JsonElement args, string name, out int fraction)
    {
        fraction = 0;
        return args.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.Number &&
            value.TryGetInt32(out fraction) && fraction is >= 0 and <= 1000;
    }

    private void DispatchNextProposal()
    {
        if (_behavior is null || _scene is null || _userDragging || _moveLoopActive || _manualWalkActive || _scene.IsSeated || IsQuickPromptOpen || _ttsService.IsSpeaking || IsCastingCursorSpell) return;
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
        if (!IsVisible || e is not System.Windows.Media.RenderingEventArgs frame || frame.RenderingTime == _lastRenderTime) return;
        _lastRenderTime = frame.RenderingTime;
        TickFrame();
    }

    private void TickFrame()
    {
        if (_scene is null || _behavior is null) return;
        if (_pendingCharacterSize is { } size && !_moveLoopActive && !_userDragging && !_scene.IsWalking &&
            !_aiWalkActive && !IsCastingCursorSpell)
        {
            _pendingCharacterSize = null;
            ResizeCharacter(size);
        }
        var now = _clock.Elapsed;
        var speaking = _ttsService.IsSpeaking;
        var casting = IsCastingCursorSpell;
        var explicitWalk = _aiWalkActive && _aiWalkDestination is not null;
        var paused = speaking || casting;
        var elapsed = now - _previousFrame;
        if (explicitWalk && casting && _aiWalkUntil is { } deadline)
            _aiWalkUntil = deadline + elapsed;
        if ((paused && !explicitWalk && (_scene.CurrentAction == "walk" || _manualWalkActive || _aiWalkActive)) ||
            (_aiWalkUntil is { } stopAt && now >= stopAt))
            StopAiWalkTo();
        var dt = Math.Clamp(elapsed.TotalSeconds, 0, .05);
        if (explicitWalk) _scene.SetWalkPaused(casting || _userDragging || _moveLoopActive);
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
        if (!_scene.IsSeated && !promptOpen && !casting && (!speaking || explicitWalk)) AdvanceWalk(dt, _scene);
        var canGesture = !promptOpen && !speaking && !casting && !_userDragging && !_moveLoopActive &&
            !_scene.IsWalking && !_scene.IsBodyActionActive && _chosenAction is null && _dialoguePhase == DialoguePhase.Idle;
        UpdateIdleHeadTurn(now, _scene, canGesture);
        UpdateDialogueFace(dt, _scene);
        var pointerWeight = 0d;
        var gazeX = 0d;
        var gazeY = 0d;
        if (pointer is { } mouse && _scene.GetGazeOrigin() is { } origin)
        {
            var (scale, left, top) = SceneTransform(Stage.ActualWidth, Stage.ActualHeight);
            var dx = mouse.X - left - origin.X * scale;
            var dy = mouse.Y - top - origin.Y * scale;
            var distance = Math.Sqrt(dx * dx + dy * dy);
            var proximity = Math.Clamp((170 - distance) / 55, 0, 1);
            pointerWeight = proximity * proximity * (3 - 2 * proximity);
            gazeX = Math.Clamp(dx / 65, -1, 1) * pointerWeight;
            gazeY = Math.Clamp(dy / 56, -1, 1) * pointerWeight;
        }
        _scene.UpdatePointerGaze(dt, gazeX, gazeY);
        var talk = _dialoguePhase == DialoguePhase.Speaking && !speaking &&
            !_scene.IsBodyActionActive && !_scene.IsWalking && !_userDragging && _studio.Has("Talk");
        _studio.Update(promptOpen || (speaking && !explicitWalk) || casting ? "Idle" : _chosenAction ?? (talk ? "Talk" : _scene.CurrentAction), dt);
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
            var dxToDestination = destination.X - (bounds.Left + bounds.Width / 2);
            var dyToDestination = destination.Y - (bounds.Top + bounds.Height / 2);
            var distance = Math.Sqrt(dxToDestination * dxToDestination + dyToDestination * dyToDestination);
            if (distance <= Math.Max(2, 4 * targetScale))
            {
                var corridor = _aiWalkBounds ?? DesktopScreens.GetCurrentMonitorBounds(targetHwnd);
                var point = corridor.ClampWindow((int)destination.X - bounds.Width / 2,
                    (int)destination.Y - bounds.Height / 2, bounds.Width, bounds.Height);
                if (point.Left != bounds.Left || point.Top != bounds.Top)
                    DesktopScreens.MoveTo(targetHwnd, point.Left, point.Top);
                _velocity = _walkRemainder = default;
                if (!AdvanceAiWalkLeg()) StopAiWalkTo();
                return;
            }
            if (!scene.IsWalking) scene.StartManualWalk(dxToDestination < 0 ? -1 : dxToDestination > 0 ? 1 : scene.WalkDirection);
            _walkHeading = new Vector(dxToDestination / distance, dyToDestination / distance);
            _walkSpeedMultiplier = 1;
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
            var monitor = _aiWalkDestination is not null && _aiWalkBounds is { } corridor
                ? corridor : DesktopScreens.GetCurrentMonitorBounds(hwnd);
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
        _aiWalkBounds = null;
        _aiWalkRoute.Clear();
        _walkSpeedMultiplier = 1;
        _walkHeading = _velocity = _walkRemainder = default;
    }

    private void ScheduleIdleHeadTurn(TimeSpan now) =>
        _nextIdleHeadTurn = now + TimeSpan.FromSeconds(30);

    private void UpdateDialogueFace(double dt, CharacterScene scene)
    {
        if (_voiceFaceUntil != default && _clock.Elapsed >= _voiceFaceUntil)
        {
            _voiceFaceUntil = default;
            _dialogueFace = null;
        }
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
            _idleHeadTurn = _headTurnOrder[_nextHeadTurnPattern++];
            _idleHeadTurnSpeed = .92 + _reactionRandom.NextDouble() * .16;
            _idleHeadTurnDirection = _reactionRandom.Next(2) == 0 ? -1 : 1;
            ScheduleIdleHeadTurn(now);
        }
        if (_idleHeadTurnStarted is not { } start) return;
        var elapsed = (now - start).TotalSeconds * _idleHeadTurnSpeed;
        if (elapsed >= IdleHeadMotion.Duration(_idleHeadTurn))
        {
            _idleHeadTurnStarted = null;
            return;
        }
        scene.IdleHeadTurnAmount = _idleHeadTurnDirection * IdleHeadMotion.Sample(_idleHeadTurn, elapsed);
    }

    private IntPtr WindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (DisplayPreferences.Current.OverGames)
        {
            if (message is 0x0084 or 0x0021) // WM_NCHITTEST, WM_MOUSEACTIVATE
            {
                handled = true;
                return message == 0x0084 ? new IntPtr(-1) : new IntPtr(3);
            }
            if (message is 0x007e or 0x02e0) // display topology or DPI
                Dispatcher.BeginInvoke(() => { EnsureWindowVisible(); ApplyGameOverlay(); });
        }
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
                foreach (var state in CharacterMotionStates.All)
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
        handled = true;
        if (_scene is null || Stage.ActualWidth <= 0 || Stage.ActualHeight <= 0) return new IntPtr(HtTransparent);
        var (scale, offsetX, offsetY) = SceneTransform(Stage.ActualWidth, Stage.ActualHeight);
        var hit = _studio.HitTest(_scene, (local.X - offsetX) / scale, (local.Y - offsetY) / scale);
        return new IntPtr(hit ? HtCaption : HtTransparent);
    }

    private void EnableKeyboardControl()
    {
        _keyboardControlEnabled = true;
        Dispatcher.BeginInvoke(() =>
        {
            if (DisplayPreferences.Current.OverGames) return;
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
        var saved = WindowPositionStore.Load(_scene?.IsStudioCharacter == true ? CharacterRoot : null);
        if (saved is { FittedViewport: false })
        {
            var dpi = DesktopScreens.GetDpiScale(hwnd);
            saved = saved with { Left = saved.Left + (int)Math.Round(_legacyViewportOffset.X * dpi),
                Top = saved.Top + (int)Math.Round(_legacyViewportOffset.Y * dpi) };
        }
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

    private void SaveWindowPosition(IntPtr hwnd)
    {
        try { WindowPositionStore.Save(DesktopScreens.GetWindowBounds(hwnd), DesktopScreens.GetWindowMonitorName(hwnd), !_viewport.IsEmpty,
            _scene?.IsStudioCharacter == true ? CharacterRoot : null); }
        catch (InvalidOperationException) { }
    }

    private void FitWindowToViewport()
    {
        if (_scene is null || _viewport.IsEmpty) return;
        var scale = _baseViewportScale = Math.Min(Width / _scene.Width, Height / _scene.Height);
        _legacyViewportOffset = new Vector((Width - _scene.Width * scale) / 2 + _viewport.Left * scale,
            (Height - _scene.Height * scale) / 2 + _viewport.Top * scale);
        SetCharacterWindowSize(StudioCharacterScale.Read(Path.GetFileName(CharacterRoot)));
    }

    private void OnCharacterSizeSaved(string character, int size)
    {
        if (character.Equals(Path.GetFileName(CharacterRoot), StringComparison.OrdinalIgnoreCase))
            _pendingCharacterSize = size;
    }

    private void SetCharacterWindowSize(int size)
    {
        var scale = _baseViewportScale * size / 100;
        Width = _viewport.Width * scale;
        Height = _viewport.Height * scale;
        UpdateLayout();
    }

    private void ResizeCharacter(int size)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var before = DesktopScreens.GetWindowBounds(hwnd);
        var anchor = _scene!.WalkArrivalAnchor;
        var old = SceneTransform(before.Width, before.Height);
        SetCharacterWindowSize(size);
        var after = DesktopScreens.GetWindowBounds(hwnd);
        var current = SceneTransform(after.Width, after.Height);
        DesktopScreens.MoveTo(hwnd,
            before.Left + (int)Math.Round(old.X + old.Scale * anchor.X - current.X - current.Scale * anchor.X),
            before.Top + (int)Math.Round(old.Y + old.Scale * anchor.Y - current.Y - current.Scale * anchor.Y));
        EnsureWindowVisible();
        SaveWindowPosition(hwnd);
    }

    private (double Scale, double X, double Y) SceneTransform(double width, double height)
    {
        var scale = Math.Min(width / _viewport.Width, height / _viewport.Height);
        return (scale, (width - _viewport.Width * scale) / 2 - _viewport.Left * scale,
            (height - _viewport.Height * scale) / 2 - _viewport.Top * scale);
    }

    private TimeSpan _reducedQualityUntil;
    private void OnPaintSurface(object? sender, SkiaSharp.Views.Desktop.SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        if (_scene is null || e.Info.Width <= 0 || e.Info.Height <= 0) return;

        var paintStart = _clock.Elapsed;
        var supersample = _dialoguePhase == DialoguePhase.Idle && e.Info.Width > 320 ? 3 : 2;
        if (paintStart < _reducedQualityUntil) supersample = 1;
        if ((long)e.Info.Width * e.Info.Height * supersample * supersample > 4_000_000)
            supersample = 1;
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
            var (ssScale, ssOffsetX, ssOffsetY) = SceneTransform(targetWidth, targetHeight);
            ssCanvas.Save();
            ssCanvas.Translate((float)ssOffsetX, (float)ssOffsetY);
            ssCanvas.Scale((float)ssScale);
            _studio.Draw(ssCanvas,_scene, alreadySupersampled: true);
            ssCanvas.Restore();
            ssCanvas.Flush();

            using var snapshot = ssSurface.Snapshot();
            canvas.DrawImage(snapshot, new SKRect(0, 0, e.Info.Width, e.Info.Height),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            if ((_clock.Elapsed - paintStart).TotalMilliseconds > 13)
                _reducedQualityUntil = paintStart + TimeSpan.FromSeconds(2);
            return;
        }

        var (scale, offsetX, offsetY) = SceneTransform(e.Info.Width, e.Info.Height);
        canvas.Save();
        canvas.Translate((float)offsetX, (float)offsetY);
        canvas.Scale((float)scale);
        _studio.Draw(canvas,_scene);
        canvas.Restore();
    }

    protected override void OnClosed(EventArgs e)
    {
        DisplayPreferences.Changed -= OnDisplayPreferencesChanged;
        CloseCursorMagic();
        StopVoice();
        _ttsService.Dispose();
        var chat = _dialogue;
        _dialogue = null;
        chat?.Close();
        System.Windows.Media.CompositionTarget.Rendering -= OnRendering;
        SaveWindowPosition(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        _behavior?.SetOffline();
        _supersampleSurface?.Dispose();
        _supersampleSurface = null;
        StudioAnimation.Saved-=ReloadSchedule;
        StudioCharacterScale.Saved -= OnCharacterSizeSaved;
        _studio.Dispose();
        _scene?.Dispose();
        base.OnClosed(e);
    }
}
