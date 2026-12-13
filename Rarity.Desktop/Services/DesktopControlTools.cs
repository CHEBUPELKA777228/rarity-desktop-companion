using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.CSharp.RuntimeBinder;
using Rarity.Core.AI;
using Rarity.Core.Desktop;

namespace Rarity.Desktop.Services;

/// <summary>Local desktop actions offered only when screen tools are enabled for a loopback model.</summary>
internal static partial class DesktopControlTools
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
    private const int DwmwaCloaked = 14;
    private static readonly TimeSpan WindowStateWait = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan StartupCatalogAge = TimeSpan.FromMinutes(2);
    private static readonly object CatalogLock = new();
    private static (DateTimeOffset Updated, AppTarget[] Entries)? AppCatalog;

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
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, [In] Input[] inputs, int inputSize);

    internal static bool IsTool(string name) => name is "observe_window" or "window_scroll" or "youtube_play" or "youtube_next" or "window_text" or "open_tab" or "youtube_search" or "window_pointer" or "window_drag" or "media_control" or "list_windows" or "open_application" or "focus_window" or "minimize_window" or "close_window" or
        "click_at" or "scroll_at" or "type_text" or "press_keys";

    internal static string Execute(AiToolCall call, AiSettings settings, Func<string, string, bool> confirmAction, CancellationToken token)
    {
        if (!settings.AllowScreenTools || !AiToolRegistry.Get(settings, forDirectCommands: true).Any(tool => tool.Name == call.Name))
            return UiText.L("Denied: This action is disabled in settings.", "Denied: действие отключено в настройках.");
        if (!AiToolRegistry.TryReadArgs(call.ArgumentsJson, out var args)) return "Denied: invalid tool arguments.";
        string Text(string name, bool trim = true)
        {
            var text = args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? "" : "";
            return trim ? text.Trim() : text;
        }
        token.ThrowIfCancellationRequested();
        if (call.Name is "focus_window" or "minimize_window")
        {
            var selected = FindWindow(Text("title"), token, out var matches);
            if (matches is not null) return MultipleWindows(matches);
            if (selected is null) return UiText.L("Denied: Window not found.", "Denied: окно не найдено.");
            if (!Allowed(selected) || Exact(GetWindows(token),selected.Title)!=selected)
                return UiText.L("Denied: Specify one allowed window.", "Denied: укажи уникальное разрешённое окно.");
            if (!confirmAction(UiText.L("Confirm window action", "Подтверждение"),call.Name+" — "+selected.Title)) return UiText.L("Denied: Canceled.", "Denied: отменено.");
            token.ThrowIfCancellationRequested();
            if (Exact(GetWindows(token),selected.Title)!=selected) return UiText.L("Denied: The window changed.", "Denied: окно изменилось.");
            return call.Name=="focus_window" ? ActivateWindow(selected,token) : MinimizeSelected(selected,token);
        }
        if (call.Name=="open_application")
        {
            var target=Text("target");
            if (!AppAliases.ContainsKey(target)) return UiText.L("Denied: Specify an allowed app by name.", "Denied: выбери разрешённое приложение по имени.");
            if (!confirmAction(UiText.L("Open this app?", "Открыть приложение?"),target)) return UiText.L("Denied: Canceled.", "Denied: отменено.");
            token.ThrowIfCancellationRequested();
        }
        return call.Name switch
        {
            "observe_window" => ObserveWindow(Text("title"), token),
            "window_scroll" => ScrollWindow(Text("title"), args, confirmAction, token),
            "window_text" => InsertInWindow(Text("title"),Text("text",false),confirmAction,token),
            "open_tab" => OpenTab(Text("url"),confirmAction,token),
            "youtube_next" or "youtube_play" => YouTubePlayer.ExecuteAsync(call.Name,Text("query"),confirmAction,token).GetAwaiter().GetResult(),
            "youtube_search" => OpenTab("https://www.youtube.com/results?search_query="+Uri.EscapeDataString(Text("query")),confirmAction,token),
            "window_drag" or "window_pointer" => ScopedPointer(args,call.Name=="window_drag",confirmAction,token),
            "media_control" => Media(Text("action"),token),
            "list_windows" => ListWindows(token),
            "open_application" => OpenApplication(Text("target"), settings, token),


            "close_window" => CloseWindow(Text("title"), confirmAction, token),
            "click_at" => ClickAt(args, confirmAction, token),
            "scroll_at" => ScrollAt(args, token),
            _ => "Denied: unknown desktop tool."
        };
    }

    private static string ListWindows(CancellationToken token)
    {
        var windows = GetWindows(token).Where(Allowed).ToList();
        if (windows.Count == 0) return UiText.L("I did not find any windows on the current desktop.", "Не нашла окон на текущем рабочем столе.");
        return string.Join("\n", windows.Take(80).Select(w =>
            $"{w.Title} — {w.ProcessName}{(IsIconic(w.Handle) ? UiText.L(" (minimized)", " (свёрнуто)") : "")}"));
    }

    private static string OpenApplication(string target, AiSettings settings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        target = target.Trim(' ', '"', '«', '»');
        if (target.Length is < 1 or > 500 || target.Any(char.IsControl) || target.Contains('"'))
            return UiText.L("Denied: enter an app name, website address, or file path.", "Denied: укажи имя приложения, адрес сайта или путь к файлу.");

        var isName = target.IndexOfAny(['\\', '/', ':']) < 0 && !File.Exists(target) && !Directory.Exists(target);
        string launchTarget = target;

        if (isName)
        {
            var existing = FindWindow(target, token, out var ambiguous);
            if (ambiguous is not null) return MultipleWindows(ambiguous);
            if (existing is not null && Allowed(existing) && existing.ProcessName.Equals(target,StringComparison.OrdinalIgnoreCase)) return ActivateWindow(existing, token);
            if (!AppAliases.TryGetValue(target, out var alias))
            {
                var app = FindInstalledApp(target, token, out var candidates);
                if (candidates is not null)
                    return UiText.L("Denied: multiple apps matched. Specify the name: ", "Denied: найдено несколько приложений. Уточни название: ") + string.Join(" | ", candidates);
                if (app is null) return UiText.L("Denied: I could not find the installed app “", "Denied: не нашла установленное приложение «") + target + "».";
                if (app.IsPackaged) return StartPackagedApp(app, token);
                launchTarget = app.Target;
            }
            else launchTarget = alias;
        }

        try
        {
            if (!Path.IsPathRooted(launchTarget) && Uri.TryCreate(launchTarget, UriKind.Absolute, out var uri))
            {
                var allowed = uri.Scheme is "https" or "http" || (isName && uri.Scheme is "spotify" or "ms-settings");
                if (!allowed || uri.UserInfo.Length != 0)
                    return UiText.L("Denied: this type of link cannot be opened.", "Denied: такие ссылки нельзя открыть.");
            }
            else
            {
                var extension = Path.GetExtension(launchTarget);
                if (BlockedExecutables.Contains(Path.GetFileName(launchTarget)) || IsExecutableScript(extension))
                    return UiText.L("Denied: launching shells or scripts with this command is disabled.", "Denied: запуск командных оболочек и скриптов через эту команду выключен.");
                if (!isName && !Path.IsPathFullyQualified(launchTarget))
                    return UiText.L("Denied: enter the full path.", "Denied: укажи полный путь.");
                if (!isName && !IsInAllowedFolder(launchTarget, settings.AllowedFolders ?? []))
                    return UiText.L("Denied: the path is outside the allowed folders.", "Denied: путь находится вне разрешённых папок.");
                if (!isName && !Directory.Exists(launchTarget) && !File.Exists(launchTarget))
                    return UiText.L("Denied: the file or folder was not found.", "Denied: файл или папка не найдены.");
            }

            token.ThrowIfCancellationRequested();
            using var process = Process.Start(new ProcessStartInfo(launchTarget) { UseShellExecute = true });
            return UiText.F($"Windows приняла запрос на открытие «{target}».", "Windows accepted the request to open “{0}.”");
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return UiText.L("Denied: Windows could not open “", "Denied: Windows не смогла открыть «") + target + "». " + ex.Message;
        }
    }

    private static bool IsExecutableScript(string extension) => extension.ToLowerInvariant() is
        ".bat" or ".cmd" or ".ps1" or ".psm1" or ".vbs" or ".vbe" or ".js" or ".jse" or ".wsf" or ".wsh" or ".hta" or ".com" or ".msc";

    private sealed record AppTarget(string Name, string Target, bool IsPackaged = false);

    private static AppTarget? FindInstalledApp(string query, CancellationToken token, out string[]? ambiguous)
    {
        AppTarget[] entries;
        lock (CatalogLock)
        {
            if (AppCatalog is null || DateTimeOffset.UtcNow - AppCatalog.Value.Updated >= StartupCatalogAge)
                AppCatalog = (DateTimeOffset.UtcNow, ReadInstalledApps(token));
            entries = AppCatalog.Value.Entries;
        }
        var matcher = new DesktopGrounding.NameMatcher(query);
        var matches = entries.Select(app => (App: app, Score: matcher.Score(app.Name)))
            .Where(item => item.Score > 0).ToArray();
        if (matches.Length == 0)
        {
            ambiguous = null;
            return null;
        }
        var best = matches.Max(item => item.Score);
        var selected = matches.Where(item => item.Score == best).Select(item => item.App)
            .GroupBy(app => app.Name, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToArray();
        ambiguous = selected.Length > 1 ? selected.Take(8).Select(app => app.Name).ToArray() : null;
        return selected.Length == 1 ? selected[0] : null;
    }

    private static AppTarget[] ReadInstalledApps(CancellationToken token)
    {
        var entries = new List<AppTarget>();
        foreach (var root in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu)
        }.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var shortcut in Directory.EnumerateFiles(root, "*.lnk", new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }))
            {
                token.ThrowIfCancellationRequested();
                entries.Add(new(Path.GetFileNameWithoutExtension(shortcut), shortcut));
            }
        }

        object? shell = null;
        object? folder = null;
        object? items = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType is null) return entries.ToArray();
            shell = Activator.CreateInstance(shellType);
            if (shell is null) return entries.ToArray();
            folder = ((dynamic)shell).NameSpace("shell:AppsFolder");
            if (folder is null) return entries.ToArray();
            items = ((dynamic)folder).Items();
            if (items is null) return entries.ToArray();
            var count = (int)((dynamic)items).Count;
            for (var index = 0; index < count; index++)
            {
                token.ThrowIfCancellationRequested();
                object? item = null;
                try
                {
                    item = ((dynamic)items).Item(index);
                    if (item is null) continue;
                    string? path = ((dynamic)item).Path;
                    string? name = ((dynamic)item).Name;
                    // Restrict activation to package IDs supplied by the installed-app catalog.
                    if (!string.IsNullOrWhiteSpace(name) && path is not null && path.Contains('!') &&
                        path.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '!'))
                        entries.Add(new(name, path, IsPackaged: true));
                }
                finally { ReleaseCom(item); }
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or RuntimeBinderException) { }
        finally
        {
            ReleaseCom(items);
            ReleaseCom(folder);
            ReleaseCom(shell);
        }
        return entries.ToArray();
    }

    [ComImport, Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [PreserveSig]
        int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [MarshalAs(UnmanagedType.LPWStr)] string? arguments, uint options, out uint processId);
    }

    private static string StartPackagedApp(AppTarget app, CancellationToken token)
    {
        object? manager = null;
        try
        {
            token.ThrowIfCancellationRequested();
            manager = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"))!);
            if (manager is IApplicationActivationManager activation &&
                activation.ActivateApplication(app.Target, null, 0, out _) >= 0)
                return UiText.F($"Windows приняла запрос на открытие «{app.Name}».", "Windows accepted the request to open “{0}.”");
        }
        catch (COMException) { }
        finally { ReleaseCom(manager); }
        return UiText.F($"Denied: Windows не смогла открыть «{app.Name}».", "Denied: Windows could not open “{0}.”");
    }

    private static void ReleaseCom(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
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

    private static string ActivateWindow(WindowInfo window, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!SameWindow(window) || Exact(GetWindows(token),window.Title)!=window) return UiText.L("Denied: the window has already closed.", "Denied: окно уже закрылось.");
        if (IsIconic(window.Handle) &&
            (!ShowWindowAsync(window.Handle, SwRestore) || !WaitForWindow(window, () => !IsIconic(window.Handle), token)))
            return UiText.F($"Denied: окно «{window.Title}» не развернулось.", "Denied: the “{0}” window did not restore.");
        if (GetForegroundWindow() == window.Handle) return UiText.F($"Окно «{window.Title}» уже открыто.", "The “{0}” window is already open.");
        _ = SetForegroundWindow(window.Handle);
        return WaitForWindow(window, () => GetForegroundWindow() == window.Handle, token)
            ? UiText.F($"Открыла окно «{window.Title}».", "Opened the “{0}” window.")
            : UiText.F($"Denied: Windows не перевела окно «{window.Title}» на передний план.", "Denied: Windows did not bring the “{0}” window to the front.");
    }

    private static string MinimizeSelected(WindowInfo window, CancellationToken token)
    {
        if (!SameWindow(window) || Exact(GetWindows(token),window.Title)!=window) return UiText.L("Denied: the window has already closed.", "Denied: окно уже закрылось.");
        if (IsIconic(window.Handle)) return UiText.F($"Окно «{window.Title}» уже свёрнуто.", "The “{0}” window is already minimized.");
        return ShowWindowAsync(window.Handle, SwMinimize) && WaitForWindow(window, () => IsIconic(window.Handle), token)
            ? UiText.F($"Свернула окно «{window.Title}».", "Minimized the “{0}” window.")
            : UiText.F($"Denied: окно «{window.Title}» не свернулось.", "Denied: the “{0}” window did not minimize.");
    }

    private static string CloseWindow(string title, Func<string, string, bool> confirmAction, CancellationToken token)
    {
        var window = Exact(GetWindows(token), title);
        if (window is null || !Allowed(window)) return UiText.L("Denied: Give the exact title of one allowed window.", "Denied: укажи уникальный точный заголовок разрешённого окна.");
        if (window.ProcessId == (uint)Environment.ProcessId) return UiText.L("Denied: Rarity cannot close her own windows with this command.", "Denied: Рарити не закрывает собственные окна этой командой.");
        if (!confirmAction(UiText.L("Close window", "Закрытие окна"), UiText.F($"Закрыть окно «{window.Title}»? Приложение может показать собственный запрос о сохранении.", "Close “{0}”? The application may prompt you to save your work.")))
            return UiText.L("Denied: closing the window was canceled.", "Denied: закрытие окна отменено.");
        token.ThrowIfCancellationRequested();
        if (!SameWindow(window) || Exact(GetWindows(token),window.Title)!=window) return UiText.L("Denied: the window has already closed.", "Denied: окно уже закрылось.");
        return PostMessage(window.Handle, WmClose, IntPtr.Zero, IntPtr.Zero)
            ? UiText.F($"Отправила окну «{window.Title}» команду закрытия.", "Sent a close request to the “{0}” window.")
            : UiText.L("Denied: Windows did not accept the close request.", "Denied: Windows не приняла команду закрытия.");
    }

    private static string MultipleWindows(IEnumerable<string> candidates) =>
        UiText.L("Denied: several windows matched. Specify the title: ", "Denied: нашла несколько окон. Уточни название: ") + string.Join(" | ", candidates);

    private static bool SameWindow(WindowInfo window) =>
        IsWindow(window.Handle) && GetWindowThreadProcessId(window.Handle, out var process) != 0 && process == window.ProcessId;

    private static bool WaitForWindow(WindowInfo window, Func<bool> reached, CancellationToken token)
    {
        var start = Stopwatch.GetTimestamp();
        while (SameWindow(window))
        {
            token.ThrowIfCancellationRequested();
            if (reached()) return true;
            if (Stopwatch.GetElapsedTime(start) >= WindowStateWait) break;
            token.WaitHandle.WaitOne(15);
        }
        return false;
    }

    internal sealed record WindowInfo(IntPtr Handle, string Title, string ProcessName, uint ProcessId);

    internal static List<WindowInfo> GetWindows(CancellationToken token)
    {
        var windows = new List<WindowInfo>();
        var processes = new Dictionary<uint, string>();
        EnumWindows((hwnd, _) =>
        {
            if (token.IsCancellationRequested) return false;
            if (!IsWindowVisible(hwnd) ||
                DwmGetWindowAttribute(hwnd, DwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            var length = GetWindowTextLength(hwnd);
            if (length <= 0) return true;
            var title = new StringBuilder(Math.Min(length + 1, 2048));
            GetWindowText(hwnd, title, title.Capacity);
            var text = title.ToString().Trim();
            if (text.Length == 0) return true;
            GetWindowThreadProcessId(hwnd, out var processId);
            if (processId == 0) return true;
            if (!processes.TryGetValue(processId, out var processName))
            {
                processName = "unknown";
                try { using var process = Process.GetProcessById((int)processId); processName = process.ProcessName; }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { }
                processes.Add(processId, processName);
            }
            windows.Add(new(hwnd, text, processName, processId));
            return windows.Count < 300;
        }, IntPtr.Zero);
        token.ThrowIfCancellationRequested();
        return windows;
    }

    internal static WindowInfo? FindWindow(string title, CancellationToken token, out string[]? ambiguous)
    {
        ambiguous = null;
        if (title.Length > 200) return null;
        var windows = GetWindows(token);
        if (title.ToLowerInvariant() is "" or "текущее" or "текущее окно" or "активное окно" or "current" or "current window" or "active window")
        {
            var foreground = GetForegroundWindow();
            return windows.FirstOrDefault(window => window.Handle == foreground && window.ProcessId != (uint)Environment.ProcessId)
                ?? windows.FirstOrDefault(window => window.ProcessId != (uint)Environment.ProcessId && !IsIconic(window.Handle));
        }
        var matcher = new DesktopGrounding.NameMatcher(title);
        var ranked = windows.Select(window => (Window: window, Score: RankWindow(title, matcher, window)))
            .Where(item => item.Score > 0).ToArray();
        if (ranked.Length == 0) return null;
        var best = ranked.Max(item => item.Score);
        var matches = ranked.Where(item => item.Score == best).Select(item => item.Window).ToArray();
        if (matches.Length == 1) return matches[0];
        if (matches.Length > 1) ambiguous = matches.Take(12).Select(w => $"{w.Title} — {w.ProcessName}").ToArray();
        return null;
    }

    private static int RankWindow(string query, DesktopGrounding.NameMatcher matcher, WindowInfo window)
    {
        if (window.Title.Equals(query, StringComparison.OrdinalIgnoreCase)) return 8;
        if (window.ProcessName.Equals(query, StringComparison.OrdinalIgnoreCase)) return 7;
        var title = matcher.Score(window.Title);
        var process = matcher.Score(window.ProcessName);
        if (process > 0 && title > 0) return title + process;
        return Math.Max(title, process);
    }

    internal static DesktopGrounding.MatchResult FindWindowPoint(string title, int? monitor, CancellationToken token,
        bool requireExposed = true)
    {
        var window = FindWindow(title, token, out var ambiguous);
        if (window is null)
            return new(null, Ambiguous: ambiguous is not null) { Failure = UiText.L("I could not find a window with that title.", "Не нашла окно с таким названием.") };
        if (IsIconic(window.Handle))
            return new(null) { Failure = UiText.L("This window is minimized. Restore it first.", "Это окно свёрнуто. Сначала разверни его.") };

        ScreenRect bounds;
        try { bounds = DesktopScreens.GetWindowBounds(window.Handle); }
        catch (InvalidOperationException)
        {
            return new(null) { Failure = UiText.L("The window is no longer available.", "Окно уже недоступно.") };
        }
        var displays = DesktopScreens.GetMonitorAreas().Select(d => d.Bounds).ToArray();
        if (monitor is { } index)
        {
            if (ScreenTools.GetMonitor(index) is not { } requested)
                return new(null) { Failure = UiText.L("That monitor is unavailable.", "Указанный монитор недоступен.") };
            displays = [requested];
        }
        var intersections = displays.Where(bounds.Intersects)
            .Select(display => new ScreenRect(Math.Max(bounds.Left, display.Left), Math.Max(bounds.Top, display.Top),
                Math.Min(bounds.Right, display.Right), Math.Min(bounds.Bottom, display.Bottom)))
            .OrderByDescending(rect => (long)rect.Width * rect.Height);

        foreach (var visible in intersections)
        {
            // Moving the character to a real window's bounds is valid even while another window covers it.
            // Input still requires a point where Windows reports the intended HWND as the hit-test target.
            if (!requireExposed && SameWindow(window) && !IsIconic(window.Handle))
                return new(new DesktopGrounding.Hit(visible.Left + visible.Width / 2, visible.Top + visible.Height / 2,
                    window.Title, window.Handle));

            foreach (var y in WindowSampleFractions)
            foreach (var x in WindowSampleFractions)
            {
                token.ThrowIfCancellationRequested();
                var px = visible.Left + (int)Math.Round((visible.Width - 1) * x);
                var py = visible.Top + (int)Math.Round((visible.Height - 1) * y);
                if (DesktopGrounding.RootAt(px, py) == window.Handle && SameWindow(window))
                    return new(new DesktopGrounding.Hit(px, py, window.Title, window.Handle)
                        { NativeChild = DesktopGrounding.ChildAt(px, py) });
            }
        }
        return new(null) { Failure = UiText.L("I can’t see this window on that display. Another window may be covering it.", "Не вижу это окно на указанном экране. Возможно, его закрывает другое окно.") };
    }

    private static readonly double[] WindowSampleFractions = [.5, .15, .85, .03, .97];

    private static string ClickAt(JsonElement args, Func<string, string, bool> confirmAction, CancellationToken token)
    {
        var button = args.TryGetProperty("button", out var raw) && raw.ValueKind == JsonValueKind.String
            ? raw.GetString()?.ToLowerInvariant() : "left";
        uint[]? flags = button switch
        {
            "right" => [MouseRightDown, MouseRightUp],
            "double" => [MouseLeftDown, MouseLeftUp, MouseLeftDown, MouseLeftUp],
            "left" or null or "" => [MouseLeftDown, MouseLeftUp],
            _ => null
        };
        if (flags is null) return UiText.L("Denied: choose a left, right, or double click.", "Denied: укажи тип нажатия: левое, правое или двойное.");
        if (!TryScreenPoint(args, out var x, out var y)) return UiText.L("Denied: the target is off-screen or the window under it has changed.", "Denied: точка вне экрана или окно под ней изменилось.");
        var root = DesktopGrounding.RootAt(x, y);
        var child = DesktopGrounding.ChildAt(x, y);
        if (!StillAtPoint(args, x, y, root, child)) return UiText.L("Denied: the item under the target has changed.", "Denied: элемент под целью уже изменился.");
        var label = args.TryGetProperty("target_name", out var target) && target.ValueKind == JsonValueKind.String
            ? target.GetString() ?? "" : "";
        var sensitive = System.Text.RegularExpressions.Regex.IsMatch(label,
            @"(?i)удал|стереть|очист|сброс|отправ|купить|оплат|грохни|delete|erase|clear|reset|send|purchase|pay now");
        if (sensitive && !confirmAction(UiText.L("Confirm click", "Подтверждение нажатия"), UiText.F($"Нажать «{label}»?", "Click “{0}”?")))
            return UiText.L("Denied: click canceled.", "Denied: нажатие отменено.");

        token.ThrowIfCancellationRequested();
        if (ScreenTools.MouseButtonHeld) return UiText.L("Denied: a mouse button is already pressed.", "Denied: кнопка мыши уже нажата.");
        if (!StillAtPoint(args, x, y, root, child) || !MoveToPoint(x, y) ||
            !StillAtPoint(args, x, y, root, child))
            return UiText.L("Denied: the item under the target changed, so the click was canceled.", "Denied: элемент под целью изменился, нажатие отменено.");

        var inputs = flags.Select(MouseEvent).ToArray();
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
        if (sent == inputs.Length)
            return AiToolRegistry.ReadTargetLabel(args) is { } display ? UiText.F($"Нажала на «{display}».", "Clicked “{0}.”") : UiText.L("Clicked the requested spot.", "Нажала в указанном месте.");
        // When Windows accepts only the first event in a pair, release the synthetic press.
        if (sent % 2 == 1) SendInputs([MouseEvent(flags[1])]);
        return UiText.L("Denied: Windows did not accept the click.", "Denied: Windows не приняла нажатие.");
    }

    private static bool StillAtPoint(JsonElement args, int x, int y, IntPtr root, IntPtr child)
    {
        if (root == IntPtr.Zero || DesktopGrounding.RootAt(x, y) != root ||
            DesktopGrounding.ChildAt(x, y) != child) return false;
        return !args.TryGetProperty("expected_child", out var expected) ||
            expected.ValueKind == JsonValueKind.Number && expected.TryGetInt64(out var handle) &&
            (handle == 0 || child.ToInt64() == handle);
    }

    private static Input MouseEvent(uint flags) =>
        new() { Type = InputMouse, Data = new InputUnion { Mouse = new MouseInput { Flags = flags } } };

    private static string ScrollAt(JsonElement args, CancellationToken token)
    {
        if (!TryScreenPoint(args, out var x, out var y) || !args.TryGetProperty("delta", out var raw) ||
            raw.ValueKind != JsonValueKind.Number || !raw.TryGetInt32(out var delta) || delta is < -1200 or > 1200 || delta == 0)
            return "Denied: provide valid x/y values and a nonzero scroll delta from -1200 to 1200.";
        token.ThrowIfCancellationRequested();
        var root = DesktopGrounding.RootAt(x, y);
        var child = DesktopGrounding.ChildAt(x, y);
        if (!StillAtPoint(args, x, y, root, child) || !MoveToPoint(x, y) ||
            !StillAtPoint(args, x, y, root, child)) return UiText.L("Denied: the scroll target is unavailable.", "Denied: точка прокрутки недоступна.");
        var input = new Input { Type = InputMouse, Data = new InputUnion { Mouse = new MouseInput { MouseData = unchecked((uint)delta), Flags = MouseWheel } } };
        var direction = delta > 0 ? UiText.L("up", "вверх") : UiText.L("down", "вниз");
        return SendInputs([input]) ? UiText.F($"Прокрутила {direction}.", "Scrolled {0}.") : UiText.L("Denied: Windows did not accept the scroll.", "Denied: Windows не приняла прокрутку.");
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

    private static string TypeText(string text, CancellationToken token)
    {
        if (text.Length > 4000 || text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            return "Denied: text is too long or contains unsupported control characters.";
        if (text.Length == 0) return UiText.L("There is no text to type.", "Текст для ввода пуст.");
        token.ThrowIfCancellationRequested();
        var foregroundHandle = GetForegroundWindow();
        var foreground = GetForegroundTitle(foregroundHandle);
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
        if (GetForegroundWindow() != foregroundHandle) return UiText.L("Denied: the active window has changed.", "Denied: активное окно изменилось.");
        return SendInputs(inputs.ToArray()) ? UiText.F($"Ввела текст в {foreground}.", "Typed text into {0}.") : UiText.L("Denied: Windows did not accept the text input.", "Denied: Windows не приняла ввод текста.");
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
        var foregroundHandle = GetForegroundWindow();
        var foreground = GetForegroundTitle(foregroundHandle);
        if (regular.Contains((ushort)0x2E) && !confirmAction(UiText.L("Confirm deletion", "Подтверждение удаления"), UiText.F($"Разрешить нажатие DELETE в окне {foreground}? Это может удалить выбранный файл.", "Allow pressing Delete in {0}? This may delete the selected file.")))
            return UiText.L("Denied: pressing Delete was canceled.", "Denied: нажатие DELETE отменено.");
        token.ThrowIfCancellationRequested();
        if (GetForegroundWindow() != foregroundHandle) return UiText.L("Denied: the active window has changed.", "Denied: активное окно изменилось.");
        var ordered = modifiers.Concat(regular).ToArray();
        var inputs = ordered.Select(key => KeyInput(key, 0)).Concat(ordered.Reverse().Select(key => KeyInput(key, KeyUp))).ToArray();
        return SendInputs(inputs) ? UiText.F($"Нажала {string.Join("+", names)} в {foreground}.", "Pressed {0} in {1}.") : UiText.L("Denied: Windows did not accept the keystroke.", "Denied: Windows не приняла нажатие клавиш.");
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

    private static string GetForegroundTitle(IntPtr hwnd)
    {
        var length = GetWindowTextLength(hwnd);
        if (hwnd == IntPtr.Zero || length <= 0) return UiText.L("the active window", "активном окне");
        var title = new StringBuilder(Math.Min(length + 1, 2048));
        GetWindowText(hwnd, title, title.Capacity);
        return string.IsNullOrWhiteSpace(title.ToString()) ? UiText.L("the active window", "активном окне") : $"‘{title}’";
    }
}
