using System.Runtime.InteropServices;
using System.Text.Json;
using System.Diagnostics;
using Rarity.Core.AI;

namespace Rarity.Desktop.Services;

internal static partial class DesktopControlTools
{
    [StructLayout(LayoutKind.Sequential)] private struct ClientBox { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool GetClientRect(nint h, out ClientBox box);
    [DllImport("user32.dll")] static extern bool ClientToScreen(nint h, ref System.Drawing.Point p);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out System.Drawing.Point p);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern nint WindowFromPoint(System.Drawing.Point p);
    [DllImport("user32.dll")] static extern nint GetAncestor(nint h, uint flag);
    private static readonly SemaphoreSlim PointerGate = new(1, 1);
    internal static WindowInfo? Exact(IEnumerable<WindowInfo> windows, string title)
    {
        var found = windows.Where(w => w.Title.Equals(title, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return found.Length == 1 ? found[0] : null;
    }
    internal static bool Allowed(WindowInfo w) => w.ProcessName.ToLowerInvariant() is
        "notepad" or "mspaint" or "calculatorapp" or "calculator" or "spotify";
    internal static CaptureTarget? ForegroundCaptureTarget(CancellationToken token)
    {
        var handle = GetForegroundWindow();
        var windows = GetWindows(token);
        var selected = windows.FirstOrDefault(w => w.Handle == handle);
        return selected is not null && Allowed(selected) && Exact(windows, selected.Title) == selected
            ? new CaptureTarget(Title: selected.Title, Detailed: true) : null;
    }

    private static string ObserveWindow(string title, CancellationToken token)
    {
        var window = Exact(GetWindows(token), title);
        if (window is null || !Allowed(window) || !GetClientRect(window.Handle, out var bounds))
            return UiText.L("Denied: Give the exact title of one allowed window.", "Denied: укажи уникальный заголовок разрешённого окна.");
        var state = IsIconic(window.Handle) ? UiText.L("minimized", "свёрнуто") : GetForegroundWindow() == window.Handle ? UiText.L("active", "активно") : UiText.L("open", "открыто");
        return $"{window.Title} ({window.ProcessName}) — {state}, {bounds.Right} × {bounds.Bottom}.";
    }

    private static string ScrollWindow(string title, JsonElement args, Func<string, string, bool> confirm, CancellationToken token)
    {
        if (!args.TryGetProperty("delta", out var amount) || amount.ValueKind != JsonValueKind.Number ||
            !amount.TryGetInt32(out var delta) || delta is not (360 or -360)) return UiText.L("Denied: Specify a scroll direction.", "Denied: укажи направление прокрутки.");
        var point = JsonSerializer.SerializeToElement(new { title, x = 500, y = 500 });
        return ScopedPointer(point, false, confirm, token, delta);
    }

    private static string ScopedPointer(JsonElement args, bool drag, Func<string, string, bool> confirm, CancellationToken token, int scroll = 0)
    {
        var stop = UiText.L("Denied: Control interrupted. Check the target position.", "Denied: управление прервано. Проверь положение объекта.");
        if (!args.TryGetProperty("title", out var rawTitle) || rawTitle.ValueKind != JsonValueKind.String)
            return UiText.L("Denied: A window title is required.", "Denied: требуется заголовок окна.");
        var title = rawTitle.GetString()!;
        foreach (var key in drag ? new[] { "x", "y", "to_x", "to_y" } : new[] { "x", "y" })
            if (!args.TryGetProperty(key, out var field) || field.ValueKind != JsonValueKind.Number ||
                !field.TryGetInt32(out var coordinate) || coordinate is < 0 or > 1000)
                return UiText.L("Denied: Invalid position in the window.", "Denied: неверная точка в окне.");
        var w = Exact(GetWindows(token), title);
        if (w is null || !Allowed(w)) return UiText.L("Denied: Give the exact title of one allowed window.", "Denied: укажи уникальный заголовок разрешённого окна.");
        if (!PointerGate.Wait(0, token)) return UiText.L("Denied: The pointer is busy.", "Denied: курсор занят.");
        bool held = false;
        try
        {
            var h = w.Handle;
            bool Bounds(out System.Drawing.Point origin, out ClientBox rect)
            {
                origin = default;
                return GetClientRect(h, out rect) && ClientToScreen(h, ref origin);
            }
            if (!Bounds(out var start, out var box) || box.Right < 4 || box.Bottom < 4) return stop;
            System.Drawing.Point At(string prefix)
            {
                int Axis(string key, int size)
                {
                    var n = args.GetProperty(prefix + key).GetInt32();
                    if (n is < 0 or > 1000) throw new ArgumentOutOfRangeException();
                    return 1 + (size - 3) * n / 1000;
                }
                return new(start.X + Axis("x", box.Right), start.Y + Axis("y", box.Bottom));
            }
            var a = At(""); var b = drag ? At("to_") : a;
            if (drag && a == b) return UiText.L("Denied: Choose different start and end points.", "Denied: совпадают начало и конец.");
            if (scroll != 0 && !confirm(UiText.L("Scroll this window?", "Прокрутить окно?"), title + (scroll > 0 ? " ↑" : " ↓"))) return UiText.L("Denied: Canceled.", "Denied: отменено.");
            if (scroll == 0 && !confirm(UiText.L("Pointer control", "Управление мышью"), UiText.L($"{title}\n{a} → {b}\nDrag: {drag}. Press Esc to stop.", $"{title}\n{a} → {b}\nПеретаскивание: {drag}. Esc — остановить."))) return UiText.L("Denied: Canceled.", "Denied: отменено.");
            token.ThrowIfCancellationRequested();
            if (Exact(GetWindows(token), title) != w || !GetCursorPos(out var last)) return stop;
            if (GetForegroundWindow() != h && !SetForegroundWindow(h)) return stop;
            if (!WaitForWindow(w, () => GetForegroundWindow() == h, token)) return stop;
            bool Ready(System.Drawing.Point p) => GetForegroundWindow() == h && SameWindow(w) &&
                Bounds(out var o, out var r) && o == start && r.Right == box.Right && r.Bottom == box.Bottom &&
                GetAncestor(WindowFromPoint(p), 2) == h && GetAsyncKeyState(27) >= 0 && GetAsyncKeyState(2) >= 0 &&
                GetAsyncKeyState(17) >= 0 && GetAsyncKeyState(18) >= 0 && GetAsyncKeyState(16) >= 0 &&
                (GetAsyncKeyState(1) < 0) == held && GetCursorPos(out var current) && current == last;
            if (!Ready(a) || !Ready(b) || !SetCursorPos(a.X, a.Y)) return stop;
            last = a;
            if (!Ready(a)) return stop;
            token.ThrowIfCancellationRequested();
            if (scroll != 0)
            {
                var wheel = new Input { Type = InputMouse, Data = new InputUnion
                    { Mouse = new MouseInput { MouseData = unchecked((uint)scroll), Flags = MouseWheel } } };
                return SendInputs([wheel]) ? UiText.L("Sent a scroll event to the window.", "Окну передана прокрутка.") : stop;
            }
            if (!drag) return UiText.L("Pointer moved.", "Курсор перемещён.");
            token.ThrowIfCancellationRequested();
            return DragSteps(
                () => SendInputs([MouseEvent(MouseLeftDown)]),
                () => SendInputs([MouseEvent(MouseLeftUp)]),
                i =>
                {
                    token.WaitHandle.WaitOne(12);
                    token.ThrowIfCancellationRequested();
                    var t = i / 40d; t = t * t * (3 - 2 * t);
                    System.Drawing.Point p = new(a.X + (int)Math.Round((b.X - a.X) * t), a.Y + (int)Math.Round((b.Y - a.Y) * t));
                    if (!Ready(p) || !SetCursorPos(p.X, p.Y)) return false;
                    last = p;
                    return i < 40 || Ready(b);
                }, token, () => held = true) ? UiText.L("Drag completed. I could not verify whether the window accepted the drop.", "Жест завершён. Приняло ли окно объект, неизвестно.") : stop;
        }
        finally
        {
            PointerGate.Release();
        }
    }

    internal static bool DragSteps(Func<bool> down, Func<bool> up, Func<int, bool> move, CancellationToken token, Action? started = null)
    {
        token.ThrowIfCancellationRequested();
        if (!down()) return false;
        var released = false;
        try
        {
            started?.Invoke();
            for (int i = 1; i <= 40; i++)
            {
                token.ThrowIfCancellationRequested();
                if (!move(i)) return false;
            }
            token.ThrowIfCancellationRequested();
            released = up();
            return released;
        }
        finally
        {
            if (!released) up();
        }
    }
    private static string InsertInWindow(string title, string text, Func<string, string, bool> confirm, CancellationToken token)
    {
        var blocked = UiText.L("Denied: Select an empty Notepad field in the specified window.", "Denied: выбери пустое поле Блокнота в указанном окне.");
        if (text.Length is 0 or > 500 || text.Any(char.IsControl)) return blocked;
        var w = Exact(GetWindows(token), title);
        if (w is null || !w.ProcessName.Equals("notepad", StringComparison.OrdinalIgnoreCase)) return blocked;
        var root = System.Windows.Automation.AutomationElement.FromHandle(w.Handle);
        var edits = root.FindAll(System.Windows.Automation.TreeScope.Descendants,
            new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.ControlTypeProperty,
                System.Windows.Automation.ControlType.Edit));
        if (edits.Count != 1 || edits[0].Current.IsPassword || !edits[0].Current.IsEnabled || edits[0].Current.IsOffscreen ||
            !edits[0].TryGetCurrentPattern(System.Windows.Automation.ValuePattern.Pattern, out var pattern) ||
            pattern is not System.Windows.Automation.ValuePattern field || field.Current.IsReadOnly || field.Current.Value != "") return blocked;
        if (!confirm(UiText.L("Type into the empty field?", "Ввод в пустое поле"), title + "\n" + text)) return UiText.L("Denied: Canceled.", "Denied: отменено.");
        token.ThrowIfCancellationRequested();
        if (Exact(GetWindows(token), title) != w || !SameWindow(w) || field.Current.Value != "" || edits[0].Current.IsOffscreen) return blocked;
        field.SetValue(text);
        return field.Current.Value == text ? UiText.L("Text entered.", "Текст введён.") : UiText.L("Could not confirm the result.", "Результат не подтверждён.");
    }
    private static string Media(string action, CancellationToken token)
    {
        AudioCommandKind? kind = action switch
        {
            "pause" => AudioCommandKind.Pause,
            "resume" => AudioCommandKind.Play,
            "next" => AudioCommandKind.Next,
            "previous" => AudioCommandKind.Previous,
            _ => null
        };
        return kind is { } k ? WindowsAudioControl.ExecuteAsync(new AudioCommand(k, Source: "@video"), token).GetAwaiter().GetResult() : "Denied: unknown media action.";
    }
    private static string OpenTab(string url, Func<string, string, bool> confirm, CancellationToken token)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo != "" || uri.IsLoopback ||
            !confirm(UiText.L("Open in your browser?", "Открыть в браузере?"), uri.AbsoluteUri)) return UiText.L("Denied: Canceled.", "Denied: отменено.");
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        return UiText.L("Sent the link to your browser.", "Передала ссылку браузеру.");
    }
}
