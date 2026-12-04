using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Rarity.Core.AI;

namespace Rarity.Desktop.Services;

/// <summary>Local desktop actions offered only when screen tools are enabled for a loopback model.</summary>
internal static class DesktopControlTools
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;
    private const uint KeyUp = 0x0002;
    private const uint KeyUnicode = 0x0004;
    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;
    private const uint MouseRightDown = 0x0008;
    private const uint MouseRightUp = 0x0010;
    private const uint MouseWheel = 0x0800;
    private const uint WmClose = 0x0010;
    private const int SwRestore = 9;
    private const int SwMinimize = 6;

    private static readonly IReadOnlyDictionary<string, string> AppAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["проводник"] = "explorer.exe", ["папки"] = "explorer.exe", ["file explorer"] = "explorer.exe", ["explorer"] = "explorer.exe",
        ["блокнот"] = "notepad.exe", ["notepad"] = "notepad.exe",
        ["калькулятор"] = "calc.exe", ["calculator"] = "calc.exe",
        ["paint"] = "mspaint.exe", ["паинт"] = "mspaint.exe",
        ["диспетчер задач"] = "taskmgr.exe", ["task manager"] = "taskmgr.exe",
        ["настройки"] = "ms-settings:", ["settings"] = "ms-settings:",
        ["spotify"] = "spotify:", ["спотифай"] = "spotify:",
        ["edge"] = "msedge.exe", ["microsoft edge"] = "msedge.exe",
        ["chrome"] = "chrome.exe", ["google chrome"] = "chrome.exe",
    };

    private static readonly HashSet<string> BlockedExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd.exe", "powershell.exe", "pwsh.exe", "wscript.exe", "cscript.exe", "mshta.exe",
        "rundll32.exe", "regedit.exe", "reg.exe", "schtasks.exe", "wmic.exe"
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx, Dy;
        public uint MouseData, Flags, Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey, ScanCode;
        public uint Flags, Time;
        public UIntPtr ExtraInfo;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr state);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr state);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, [In] Input[] inputs, int inputSize);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);

    internal static bool IsTool(string name) => name is "list_windows" or "open_application" or "focus_window" or "minimize_window" or "close_window" or
        "click_at" or "scroll_at" or "type_text" or "press_keys";

    internal static string Execute(AiToolCall call, AiSettings settings, Func<string, string, bool> confirmAction, CancellationToken token)
    {
        if (!AiToolRegistry.TryReadArgs(call.ArgumentsJson, out var args)) return "Denied: invalid tool arguments.";
        string Text(string name) => args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() ?? "" : "";
        return call.Name switch
        {
            "list_windows" => ListWindows(token),
            "open_application" => OpenApplication(Text("target"), settings, token),
            "focus_window" => FocusWindow(Text("title"), token),
            "minimize_window" => MinimizeWindow(Text("title"), token),
            "close_window" => CloseWindow(Text("title"), confirmAction, token),
            "click_at" => ClickAt(args, confirmAction, token),
            "scroll_at" => ScrollAt(args, token),
            "type_text" => TypeText(Text("text"), token),
            "press_keys" => PressKeys(args, confirmAction, token),
            _ => "Denied: unknown desktop tool."
        };
    }

    private static string ListWindows(CancellationToken token)
    {
        var windows = GetWindows(token);
        if (windows.Count == 0) return "No visible titled windows were found.";
        return string.Join("\n", windows.Take(80).Select(w => $"{w.Title} — {w.ProcessName} (PID {w.ProcessId})"));
    }

    private static string OpenApplication(string target, AiSettings settings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (target.Length is < 1 or > 500 || target.Any(char.IsControl) || target.Contains('"') || target.Contains('\''))
            return "Denied: invalid application name or path.";

        if (target.IndexOfAny(['\\', '/', ':']) < 0 && !Path.HasExtension(target))
        {
            var existing = FindWindow(target, token, out var ambiguous);
            if (ambiguous is not null) return "Denied: найдено несколько окон. " + string.Join(" | ", ambiguous);
            if (existing is not null) return ActivateWindow(existing);
        }

        var launchTarget = AppAliases.TryGetValue(target, out var alias) ? alias : target;
        if (!Path.IsPathRooted(launchTarget) && Uri.TryCreate(launchTarget, UriKind.Absolute, out var uri))
        {
            var allowedUri = uri.Scheme is "https" or "http" ||
                uri.Scheme.Equals("spotify", StringComparison.OrdinalIgnoreCase) ||
                uri.Scheme.Equals("ms-settings", StringComparison.OrdinalIgnoreCase);
            if (!allowedUri || !string.IsNullOrEmpty(uri.UserInfo)) return "Denied: only web URLs and known application links can be opened.";
            Process.Start(new ProcessStartInfo(launchTarget) { UseShellExecute = true });
            return $"Opened {launchTarget}.";
        }

        var extension = Path.GetExtension(launchTarget);
        if (extension.Equals(".bat", StringComparison.OrdinalIgnoreCase) || extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".ps1", StringComparison.OrdinalIgnoreCase) || extension.Equals(".psm1", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".vbs", StringComparison.OrdinalIgnoreCase) || extension.Equals(".js", StringComparison.OrdinalIgnoreCase))
            return "Denied: script and command files are not launched as applications.";
        if (BlockedExecutables.Contains(Path.GetFileName(launchTarget)))
            return "Denied: command shells and system configuration tools cannot be launched through this action.";

        if ((Directory.Exists(launchTarget) || File.Exists(launchTarget) &&
             !extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase)) &&
            !IsInAllowedFolder(launchTarget, settings.AllowedFolders ?? []))
            return "Denied: opening documents and folders is limited to the enabled folders.";

        var shortcut = File.Exists(launchTarget) ? launchTarget : FindStartMenuShortcut(target, token);
        launchTarget = shortcut ?? launchTarget;
        try
        {
            var process = Process.Start(new ProcessStartInfo(launchTarget) { UseShellExecute = true });
            return process is null ? $"Launch requested for {target}." : $"Started {target} (PID {process.Id}).";
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "Denied: Windows could not open that application or target. " + ex.Message;
        }
    }

    private static bool IsInAllowedFolder(string target, IEnumerable<string> allowedFolders)
    {
        string full;
        try { full = Path.GetFullPath(target); }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException) { return false; }
        foreach (var configured in allowedFolders.Where(folder => !string.IsNullOrWhiteSpace(folder)))
        {
            try
            {
                var root = Path.GetFullPath(configured).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (full.Equals(root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) ||
                    full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException) { }
        }
        return false;
    }

    private static string? FindStartMenuShortcut(string name, CancellationToken token)
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu)
        }.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                foreach (var shortcut in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
                    token.ThrowIfCancellationRequested();
                    var label = Path.GetFileNameWithoutExtension(shortcut);
                    if (label.Equals(name, StringComparison.OrdinalIgnoreCase)) return shortcut;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    private static string FocusWindow(string title, CancellationToken token)
    {
        var window = FindWindow(title, token, out var ambiguous);
        if (ambiguous is not null) return "Several windows match. Use a more specific title: " + string.Join(" | ", ambiguous);
        if (window is null) return "Denied: no visible window matches that title.";
        return ActivateWindow(window);
    }

    private static string ActivateWindow(WindowInfo window)
    {
        if (IsIconic(window.Handle)) ShowWindow(window.Handle, SwRestore);
        if (!SetForegroundWindow(window.Handle) && GetForegroundWindow() != window.Handle)
            return "Denied: Windows did not allow that window to come to the foreground.";
        return $"Activated {window.Title}.";
    }

    private static string MinimizeWindow(string title, CancellationToken token)
    {
        var window = FindWindow(title, token, out var ambiguous);
        if (ambiguous is not null) return "Several windows match. Use a more specific title: " + string.Join(" | ", ambiguous);
        if (window is null) return "Denied: no visible window matches that title.";
        ShowWindow(window.Handle, SwMinimize);
        return IsIconic(window.Handle)
            ? $"Minimized {window.Title}."
            : $"Denied: Windows could not minimize {window.Title}.";
    }

    private static string CloseWindow(string title, Func<string, string, bool> confirmAction, CancellationToken token)
    {
        var window = FindWindow(title, token, out var ambiguous);
        if (ambiguous is not null) return "Several windows match. Use a more specific title: " + string.Join(" | ", ambiguous);
        if (window is null) return "Denied: no visible window matches that title.";
        if (window.ProcessId == (uint)Environment.ProcessId) return "Denied: Rarity cannot close its own window through this action.";
        if (!confirmAction("Закрытие окна", $"Закрыть окно «{window.Title}»? Приложение может показать собственный запрос о сохранении."))
            return "User declined closing that window.";
        return PostMessage(window.Handle, WmClose, IntPtr.Zero, IntPtr.Zero)
            ? $"Close requested for {window.Title}. The app may ask whether to save changes."
            : "Denied: Windows could not send the close request.";
    }

    internal sealed record WindowInfo(IntPtr Handle, string Title, string ProcessName, uint ProcessId);

    internal static List<WindowInfo> GetWindows(CancellationToken token)
    {
        var windows = new List<WindowInfo>();
        EnumWindows((hwnd, _) =>
        {
            if (token.IsCancellationRequested) return false;
            if (!IsWindowVisible(hwnd)) return true;
            var length = GetWindowTextLength(hwnd);
            if (length <= 0) return true;
            var title = new StringBuilder(Math.Min(length + 1, 2048));
            GetWindowText(hwnd, title, title.Capacity);
            var text = title.ToString().Trim();
            if (text.Length == 0) return true;
            GetWindowThreadProcessId(hwnd, out var processId);
            var processName = "unknown";
            try { using var process = Process.GetProcessById((int)processId); processName = process.ProcessName; }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            windows.Add(new(hwnd, text, processName, processId));
            return windows.Count < 300;
        }, IntPtr.Zero);
        token.ThrowIfCancellationRequested();
        return windows;
    }

    private static WindowInfo? FindWindow(string title, CancellationToken token, out string[]? ambiguous)
    {
        ambiguous = null;
        if (title.Length is < 1 or > 200) return null;
        var ranked = GetWindows(token).Select(window => (Window: window, Score: Math.Max(
            DesktopGrounding.MatchName(title, window.Title), DesktopGrounding.MatchName(title, window.ProcessName))))
            .Where(item => item.Score > 0).ToArray();
        if (ranked.Length == 0) return null;
        var best = ranked.Max(item => item.Score);
        var matches = ranked.Where(item => item.Score == best).Select(item => item.Window).ToArray();
        if (matches.Length == 1) return matches[0];
        if (matches.Length > 1) ambiguous = matches.Take(12).Select(w => $"{w.Title} — {w.ProcessName}").ToArray();
        return null;
    }

    internal static DesktopGrounding.MatchResult FindWindowPoint(string title, int? monitor, CancellationToken token)
    {
        var window = FindWindow(title, token, out var ambiguous);
        if (window is null) return new(null, Ambiguous: ambiguous is not null);
        if (IsIconic(window.Handle)) return new(null);
        var bounds = DesktopScreens.GetWindowBounds(window.Handle);
        var displays = DesktopScreens.GetMonitorAreas().Select(d => d.Bounds).ToArray();
        if (monitor is { } index && ScreenTools.GetMonitor(index) is { } requested) displays = [requested];
        foreach (var y in new[] { .5, .15, .85 })
        foreach (var x in new[] { .5, .15, .85 })
        {
            var px = bounds.Left + (int)Math.Round(bounds.Width * x);
            var py = bounds.Top + (int)Math.Round(bounds.Height * y);
            if (displays.Any(d => DesktopGrounding.Contains(d, px, py)) &&
                DesktopGrounding.RootAt(px, py) == window.Handle)
                return new(new DesktopGrounding.Hit(px, py, window.Title, window.Handle));
        }
        return new(null);
    }

    private static string ClickAt(JsonElement args, Func<string, string, bool> confirmAction, CancellationToken token)
    {
        if (!TryScreenPoint(args, out var x, out var y)) return "Denied: provide valid screen x and y values from 0 to 1000.";
        var label = args.TryGetProperty("target_name", out var target) && target.ValueKind == JsonValueKind.String
            ? target.GetString() ?? "" : "";
        var sensitive = System.Text.RegularExpressions.Regex.IsMatch(label,
            @"(?i)удал|стереть|очист|сброс|отправ|купить|оплат|грохни|delete|erase|clear|reset|send|purchase|pay now");
        if (sensitive)
        {
            var root = DesktopGrounding.RootAt(x, y);
            if (!confirmAction("Подтверждение нажатия", $"Нажать «{label}»?")) return "Denied: нажатие отменено.";
            if (root == IntPtr.Zero || DesktopGrounding.RootAt(x, y) != root)
                return "Denied: окно под целью изменилось. Повтори команду.";
        }
        if (MouseButtonHeld()) return "Denied: the mouse is already held; click cancelled.";
        token.ThrowIfCancellationRequested();
        if (!MoveToPoint(x, y)) return "Denied: Windows did not place the pointer at the click location.";
        var button = args.TryGetProperty("button", out var raw) && raw.ValueKind == JsonValueKind.String ? raw.GetString() : "left";
        var flags = button?.ToLowerInvariant() switch
        {
            "right" => new[] { MouseRightDown, MouseRightUp },
            "double" => new[] { MouseLeftDown, MouseLeftUp, MouseLeftDown, MouseLeftUp },
            "left" or null or "" => new[] { MouseLeftDown, MouseLeftUp },
            _ => null
        };
        if (flags is null) return "Denied: button must be left, right, or double.";
        var inputs = flags.Select(flag => new Input { Type = InputMouse, Data = new InputUnion { Mouse = new MouseInput { Flags = flag } } }).ToArray();
        return SendInputs(inputs)
            ? $"{(button ?? "left")} click sent at ({x}, {y})."
            : "Denied: Windows rejected the click.";
    }

    private static string ScrollAt(JsonElement args, CancellationToken token)
    {
        if (!TryScreenPoint(args, out var x, out var y) || !args.TryGetProperty("delta", out var raw) ||
            raw.ValueKind != JsonValueKind.Number || !raw.TryGetInt32(out var delta) || delta is < -1200 or > 1200 || delta == 0)
            return "Denied: provide valid x/y values and a nonzero scroll delta from -1200 to 1200.";
        token.ThrowIfCancellationRequested();
        if (!MoveToPoint(x, y)) return "Denied: Windows did not place the pointer at the scroll location.";
        var input = new Input { Type = InputMouse, Data = new InputUnion { Mouse = new MouseInput { MouseData = unchecked((uint)delta), Flags = MouseWheel } } };
        return SendInputs([input]) ? $"Scrolled at ({x}, {y}) by {delta}." : "Denied: Windows rejected the scroll.";
    }

    private static bool TryScreenPoint(JsonElement args, out int x, out int y)
    {
        var valid = ScreenTools.TryPointerPoint(args, out var point);
        x = point.X;
        y = point.Y;
        return valid;
    }

    private static bool MoveToPoint(int x, int y) =>
        ScreenTools.SetPosition(new ScreenTools.NativePoint { X = x, Y = y }) &&
        ScreenTools.TryGetPosition(out var actual) && actual.X == x && actual.Y == y;

    private static bool MouseButtonHeld() => GetAsyncKeyState(1) < 0 || GetAsyncKeyState(2) < 0 || GetAsyncKeyState(4) < 0;

    private static string TypeText(string text, CancellationToken token)
    {
        if (text.Length > 4000 || text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            return "Denied: text is too long or contains unsupported control characters.";
        if (text.Length == 0) return "Nothing to type.";
        token.ThrowIfCancellationRequested();
        var foreground = GetForegroundTitle();
        var inputs = new List<Input>(text.Length * 2);
        foreach (var character in text)
        {
            token.ThrowIfCancellationRequested();
            if (character == '\r') continue;
            if (character == '\n' || character == '\t')
            {
                var key = character == '\n' ? (ushort)0x0D : (ushort)0x09;
                inputs.Add(KeyInput(key, 0));
                inputs.Add(KeyInput(key, KeyUp));
            }
            else
            {
                inputs.Add(UnicodeInput(character, 0));
                inputs.Add(UnicodeInput(character, KeyUp));
            }
        }
        return SendInputs(inputs.ToArray()) ? $"Typed {text.Length} characters into {foreground}." : "Denied: Windows rejected text input (the target may be elevated).";
    }

    private static string PressKeys(JsonElement args, Func<string, string, bool> confirmAction, CancellationToken token)
    {
        if (!args.TryGetProperty("keys", out var raw) || raw.ValueKind != JsonValueKind.Array || raw.GetArrayLength() is < 1 or > 4)
            return "Denied: provide one to four key names.";
        var names = raw.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() ?? "" : "").ToArray();
        if (names.Any(string.IsNullOrWhiteSpace)) return "Denied: invalid key name.";
        var keys = new List<ushort>();
        foreach (var name in names)
        {
            if (!TryVirtualKey(name, out var key)) return $"Denied: unsupported key '{name}'.";
            keys.Add(key);
        }
        var modifiers = keys.Where(IsModifier).ToArray();
        var regular = keys.Where(key => !IsModifier(key)).ToArray();
        if (regular.Length == 0 || regular.Length > 2 || regular.Any(key => key == 0x2E && modifiers.Contains((ushort)0x11) && modifiers.Contains((ushort)0x12)) ||
            regular.Contains((ushort)0x73) && modifiers.Contains((ushort)0x12))
            return "Denied: unsafe or incomplete key combination.";
        if (regular.Contains((ushort)0x2E) && !confirmAction("Подтверждение удаления", $"Разрешить нажатие DELETE в окне {GetForegroundTitle()}? Это может удалить выбранный файл."))
            return "User declined the delete key action.";
        token.ThrowIfCancellationRequested();
        var ordered = modifiers.Concat(regular).ToArray();
        var inputs = ordered.Select(key => KeyInput(key, 0)).Concat(ordered.Reverse().Select(key => KeyInput(key, KeyUp))).ToArray();
        return SendInputs(inputs) ? $"Pressed {string.Join("+", names)} in {GetForegroundTitle()}." : "Denied: Windows rejected key input.";
    }

    internal static bool TryVirtualKey(string name, out ushort key)
    {
        key = 0;
        var upper = name.ToUpperInvariant();
        key = upper switch
        {
            "CTRL" or "CONTROL" => 0x11,
            "SHIFT" => 0x10,
            "ALT" => 0x12,
            "ENTER" or "RETURN" => 0x0D,
            "ESC" or "ESCAPE" => 0x1B,
            "TAB" => 0x09,
            "BACKSPACE" => 0x08,
            "DELETE" or "DEL" => 0x2E,
            "HOME" => 0x24,
            "END" => 0x23,
            "PAGEUP" => 0x21,
            "PAGEDOWN" => 0x22,
            "UP" => 0x26,
            "DOWN" => 0x28,
            "LEFT" => 0x25,
            "RIGHT" => 0x27,
            "SPACE" => 0x20,
            _ => 0
        };
        if (key != 0) return true;
        if (upper.Length == 1 && (char.IsAsciiLetterOrDigit(upper[0]))) { key = upper[0]; return true; }
        if (upper.Length is 2 or 3 && upper[0] == 'F' && byte.TryParse(upper[1..], out var function) && function is >= 1 and <= 12)
        { key = (ushort)(0x70 + function - 1); return true; }
        return false;
    }

    private static bool IsModifier(ushort key) => key is 0x10 or 0x11 or 0x12;
    private static Input KeyInput(ushort key, uint flags) => new() { Type = InputKeyboard, Data = new InputUnion { Keyboard = new KeyboardInput { VirtualKey = key, Flags = flags } } };
    private static Input UnicodeInput(char value, uint flags) => new() { Type = InputKeyboard, Data = new InputUnion { Keyboard = new KeyboardInput { ScanCode = value, Flags = KeyUnicode | flags } } };
    private static bool SendInputs(Input[] inputs) => inputs.Length > 0 && SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) == inputs.Length;

    private static string GetForegroundTitle()
    {
        var hwnd = GetForegroundWindow();
        var length = GetWindowTextLength(hwnd);
        if (hwnd == IntPtr.Zero || length <= 0) return "the foreground window";
        var title = new StringBuilder(Math.Min(length + 1, 2048));
        GetWindowText(hwnd, title, title.Capacity);
        return string.IsNullOrWhiteSpace(title.ToString()) ? "the foreground window" : $"‘{title}’";
    }
}
