using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using Rarity.Core.Desktop;

namespace Rarity.Desktop.Services;

internal static class DesktopGrounding
{
    private static readonly SemaphoreSlim ScanSlot = new(1, 1);
    private static readonly Regex TargetPrefix = new(
        @"^(?:(?:окно|кнопк[ауе]|иконк[ауе]|знач(?:ок|ке)|ярлык|ссылк[ауе]|пункт|(?:the )?(?:window|button|icon|shortcut|link)(?: of| for)?)\s+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex IconPrefix = new(
        @"^(?:иконк[ауе]|знач(?:ок|ке)|ярлык|(?:the )?(?:icon|shortcut)(?: of| for)?)\s+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TaskbarSuffix = new(
        @"\s+(?:на панели задач|(?:внизу|снизу)(?: экрана)?|on (?:the )?taskbar)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex WindowSuffix = new(
        @"\s+(?:в окне|in (?:the )?window)\s+(?<window>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private const RegexOptions WindowTargetOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string WindowNoun = @"(?:окно|окна|окну|окне|окном|окошко|окошка|окошку|окошке|окошком|window)";
    private static readonly Regex NamedWindowPrefix = new(
        @"^(?:the\s+)?" + WindowNoun + @"(?:(?:\s+(?:of|приложения))?\s+(?<name>.+))?$", WindowTargetOptions);
    private static readonly Regex NamedWindowSuffix = new(
        @"^(?<name>.+?)\s+" + WindowNoun + "$", WindowTargetOptions);

    private static readonly Regex NameWordBoundary = new(
        @"[^\p{L}\p{Nd}]+", RegexOptions.CultureInvariant);

    private static readonly Regex DesktopSuffix = new(
        @"\s+(?:на рабочем столе|on (?:the )?desktop)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex MonitorSuffix = new(
        @"\s+на\s+(?<number>первом|втором|третьем|основном|[1-9][0-9]?)\s+(?:экране|мониторе)[.!?]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly string[] Cyrillic =
        ["a", "b", "v", "g", "d", "e", "zh", "z", "i", "y", "k", "l", "m", "n", "o", "p",
         "r", "s", "t", "u", "f", "kh", "ts", "ch", "sh", "shch", "", "y", "", "e", "yu", "ya"];

    internal sealed record Hit(int X, int Y, string Name, IntPtr Window)
    {
        internal IntPtr NativeChild { get; init; }
    }
    internal sealed record MatchResult(Hit? Point, bool Ambiguous = false)
    {
        internal string? Failure { get; init; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativePoint(int X, int Y);

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(
        IntPtr parent, IntPtr previous, string className, string? windowName);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr handle, uint flags);

    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("oleacc.dll")] private static extern int AccessibleObjectFromWindow(
        IntPtr hwnd, int objectId, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out Accessibility.IAccessible accessible);

    internal static IntPtr ChildAt(int x, int y) => WindowFromPoint(new(x, y));
    internal static IntPtr RootAt(int x, int y) => GetAncestor(ChildAt(x, y), 2);

    internal static async Task<MatchResult> FindAsync(string target, bool click, int? monitor, CancellationToken token,
        bool walking = false)
    {
        if (target.Length is < 1 or > 200) return new(null);
        // HWND enumeration does not need the UI Automation slot or a screenshot.
        if (!click && TryReadWindowTarget(target, out var windowName))
        {
            if (string.IsNullOrEmpty(windowName)) return new(null) { Failure = UiText.L("Specify a window title.", "Укажи название окна.") };
            return await Task.Run(() => DesktopControlTools.FindWindowPoint(windowName, monitor, token, requireExposed: !walking), token)
                .ConfigureAwait(false);
        }
        if (!ScanSlot.Wait(0)) return new(null);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromMilliseconds(1600));
        var scanToken = budget.Token;
        var scan = Task.Run(() =>
        {
            try { return Find(target, click, monitor, scanToken); }
            catch (Exception ex) when (ex is ElementNotAvailableException or COMException or InvalidOperationException or ArgumentException or OperationCanceledException)
            {
                return new MatchResult(null);
            }
            finally { ScanSlot.Release(); }
        });
        try { return await scan.WaitAsync(scanToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new(null); }
    }

    private static MatchResult Find(string target, bool click, int? monitor, CancellationToken token)
    {
        var (label, surface) = ReadTarget(target);
        var taskbarOnly = surface == ShellSurface.Taskbar;
        var targetWithoutMonitor = MonitorSuffix.Replace(target.Trim(), "");
        var scope = WindowSuffix.Match(targetWithoutMonitor);
        var scopedWindow = scope.Success && surface == ShellSurface.Any;
        if (scopedWindow) label = CleanTarget(targetWithoutMonitor[..scope.Index]);
        if (label.Length == 0) return new(null);

        var displays = monitor is { } index && ScreenTools.GetMonitor(index) is { } selected
            ? new[] { selected } : DesktopScreens.GetMonitorAreas().Select(d => d.Bounds).ToArray();
        if (!scopedWindow && (surface == ShellSurface.Desktop ||
            surface == ShellSurface.Any && (!TargetPrefix.IsMatch(target.Trim()) || IconPrefix.IsMatch(target.Trim()))))
        {
            var desktopIcon = FindDesktopListItem(label, displays, token);
            if (desktopIcon.Point is not null || desktopIcon.Ambiguous || desktopIcon.Failure is not null)
                return desktopIcon;
        }
        var windows = DesktopControlTools.GetWindows(token)
            .Where(window => window.ProcessId != (uint)Environment.ProcessId)
            .ToArray();
        var foreground = GetForegroundWindow();
        if (scopedWindow)
        {
            var windowName = scope.Groups["window"].Value.Trim(' ', '"', '«', '»');
            var match = DesktopControlTools.FindWindow(windowName, token, out var ambiguous);
            if (match is null) return new(null, Ambiguous: ambiguous is not null);
            windows = [match];
        }
        var matcher = new NameMatcher(label);
        var shell = new List<IntPtr>();
        string[] shellClasses = surface switch
        {
            ShellSurface.Taskbar => ["Shell_TrayWnd", "Shell_SecondaryTrayWnd"],
            ShellSurface.Desktop => ["WorkerW", "Progman"],
            _ => ["Shell_TrayWnd", "Shell_SecondaryTrayWnd", "WorkerW"]
        };
        foreach (var className in scopedWindow ? [] : shellClasses)
        {
            var handle = IntPtr.Zero;
            while ((handle = FindWindowEx(IntPtr.Zero, handle, className, null)) != IntPtr.Zero) shell.Add(handle);
        }
        if (!taskbarOnly && !scopedWindow) shell.Add(GetShellWindow());
        var exactWindows = windows.Where(window => matcher.Score(window.Title) == 3).Select(window => window.Handle);
        var foregroundWindow = windows.FirstOrDefault(window => window.Handle == foreground) ?? windows.FirstOrDefault();
        var roots = surface != ShellSurface.Any ? shell : exactWindows
            .Concat(foregroundWindow is null ? [] : [foregroundWindow.Handle]).Concat(shell)
            .Concat(windows.Take(3).Select(window => window.Handle));
        var handles = roots.Where(handle => handle != IntPtr.Zero).Distinct().ToArray();

        var cache = new CacheRequest { TreeScope = TreeScope.Element };
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        cache.Add(AutomationElement.IsOffscreenProperty);
        cache.Add(AutomationElement.IsEnabledProperty);
        cache.Add(AutomationElement.ControlTypeProperty);
        var visible = new PropertyCondition(AutomationElement.IsOffscreenProperty, false);
        var exactName = new AndCondition(visible,
            new PropertyCondition(AutomationElement.NameProperty, label, PropertyConditionFlags.IgnoreCase));
        var namedControls = new AndCondition(visible,
            new NotCondition(new PropertyCondition(AutomationElement.NameProperty, "")),
            new OrCondition(new[] { ControlType.Button, ControlType.ListItem, ControlType.MenuItem, ControlType.TabItem,
                ControlType.Hyperlink, ControlType.Edit, ControlType.TreeItem, ControlType.CheckBox, ControlType.ComboBox,
                ControlType.RadioButton, ControlType.Custom, ControlType.Text, ControlType.Image }
                .Select(type => (System.Windows.Automation.Condition)new PropertyCondition(AutomationElement.ControlTypeProperty, type))
                .ToArray()));
        using var activeCache = cache.Activate();

        MatchResult Pick(IEnumerable<AutomationElement> elements, IntPtr handle)
        {
            var matches = elements.Select(element => (Element: element, Score: matcher.Score(element.Cached.Name)))
                .Where(match => match.Score > 0)
                .Select(match => (match.Element, Score: match.Score * 3 +
                    ControlPriority(match.Element.Cached.ControlType)))
                .OrderByDescending(match => match.Score);
            var hits = new List<Hit>();
            var best = 0;
            foreach (var match in matches.Take(40))
            {
                token.ThrowIfCancellationRequested();
                if (best > match.Score) break;
                var item = match.Element.Cached;
                var rect = item.BoundingRectangle;
                if (item.IsOffscreen || (click && !item.IsEnabled) || rect.IsEmpty) continue;
                var point = new Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
                if (click && match.Element.TryGetClickablePoint(out var clickable) && rect.Contains(clickable)) point = clickable;
                var x = (int)Math.Round(point.X);
                var y = (int)Math.Round(point.Y);
                if (!displays.Any(bounds => Contains(bounds, x, y))) continue;
                var root = RootAt(x, y);
                if (root == IntPtr.Zero || root != GetAncestor(handle, 2)) continue;
                if (hits.Any(hit => Math.Abs(hit.X - x) <= 8 && Math.Abs(hit.Y - y) <= 8)) continue;
                hits.Add(new Hit(x, y, item.Name, root) { NativeChild = ChildAt(x, y) });
                best = match.Score;
            }
            return hits.Count switch
            {
                1 => new(hits[0]),
                > 1 => new(null, Ambiguous: true),
                _ => new(null)
            };
        }

        foreach (var handle in handles)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var root = AutomationElement.FromHandle(handle);
                var result = Pick(root.FindAll(TreeScope.Subtree, exactName).Cast<AutomationElement>(), handle);
                if (result.Point is not null || result.Ambiguous) return result;
                if (!shell.Contains(handle)) continue;
                result = Pick(root.FindAll(TreeScope.Descendants, namedControls).Cast<AutomationElement>(), handle);
                if (result.Point is not null || result.Ambiguous) return result;
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or COMException or InvalidOperationException or ArgumentException) { }
        }
        // A foreground app may append shortcut hints or status to accessible names.
        if (foregroundWindow is not null && surface == ShellSurface.Any)
        {
            token.ThrowIfCancellationRequested();
            var root = AutomationElement.FromHandle(foregroundWindow.Handle);
            var result = Pick(root.FindAll(TreeScope.Descendants, namedControls).Cast<AutomationElement>(), foregroundWindow.Handle);
            if (result.Point is not null || result.Ambiguous) return result;
        }
        return !click && surface == ShellSurface.Any && !scopedWindow && !IconPrefix.IsMatch(target.Trim())
            ? DesktopControlTools.FindWindowPoint(label, monitor, token)
            : new(null);
    }

    private static MatchResult FindDesktopListItem(string label, ScreenRect[] displays, CancellationToken token)
    {
        var matcher = new NameMatcher(label);
        var shell = new HashSet<IntPtr> { GetShellWindow() };
        for (var worker = IntPtr.Zero;
            (worker = FindWindowEx(IntPtr.Zero, worker, "WorkerW", null)) != IntPtr.Zero;)
            shell.Add(worker);

        Hit? best = null;
        var bestScore = 0;
        var bestCoveredScore = 0;
        string? coveredName = null;
        var ambiguous = false;
        foreach (var host in shell)
        {
            token.ThrowIfCancellationRequested();
            if (host == IntPtr.Zero) continue;
            var view = FindWindowEx(host, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (view == IntPtr.Zero) continue;
            var list = FindWindowEx(view, IntPtr.Zero, "SysListView32", null);
            if (list == IntPtr.Zero || !IsWindowVisible(list)) continue;
            var iid = typeof(Accessibility.IAccessible).GUID;
            if (AccessibleObjectFromWindow(list, -4, ref iid, out var accessible) < 0 || accessible is null) continue;
            try
            {
                var count = Math.Min(4000, accessible.accChildCount);
                var desktopRoot = GetAncestor(list, 2);
                for (var id = 1; id <= count; id++)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var name = accessible.get_accName(id);
                        var score = matcher.Score(name);
                        if (name is null || score < 2 || score < bestScore) continue;
                        accessible.accLocation(out var left, out var top, out var width, out var height, id);
                        if (width <= 0 || height <= 0) continue;
                        var x = left + width / 2;
                        foreach (var y in new[] { top + height / 3, top + height / 2 })
                        {
                            if (!displays.Any(bounds => Contains(bounds, x, y)) ||
                                !Equals(accessible.accHitTest(x, y), id)) continue;
                            if (RootAt(x, y) != desktopRoot)
                            {
                                if (score > bestCoveredScore)
                                {
                                    bestCoveredScore = score;
                                    coveredName = name;
                                }
                                continue;
                            }
                            if (score > bestScore || best is null)
                            {
                                best = new Hit(x, y, name, desktopRoot) { NativeChild = ChildAt(x, y) };
                                bestScore = score;
                                ambiguous = false;
                            }
                            else if (best.X != x || best.Y != y)
                                ambiguous = true;
                            break;
                        }
                    }
                    catch (Exception ex) when (ex is COMException or ArgumentException) { }
                }
            }
            catch (COMException) { }
            finally { if (Marshal.IsComObject(accessible)) Marshal.ReleaseComObject(accessible); }
        }
        if (coveredName is not null && bestCoveredScore > bestScore)
            return new(null) { Failure = UiText.L($"The {coveredName} icon is covered. Show the desktop and try again.", $"Значок «{coveredName}» закрыт окном. Покажи рабочий стол и повтори команду.") };
        return ambiguous ? new(null, Ambiguous: true) : new(best);
    }

    private static int ControlPriority(ControlType type)
    {
        if (type == ControlType.Window || type == ControlType.Pane) return 0;
        if (type == ControlType.Text || type == ControlType.Image) return 1;
        return 2;
    }

    internal static bool Contains(ScreenRect bounds, int x, int y) =>
        x >= bounds.Left && x < bounds.Right && y >= bounds.Top && y < bounds.Bottom;

    internal static string CleanTarget(string target) =>
        TargetPrefix.Replace(DesktopSuffix.Replace(TaskbarSuffix.Replace(MonitorSuffix.Replace(target.Trim(), ""), ""), ""), "")
            .Trim(' ', '"', '«', '»', '.', '!', '?');

    internal static bool IsNamedWindowTarget(string target) => TryReadWindowTarget(target, out _);

    internal static bool TryReadWindowTarget(string target, out string windowName)
    {
        windowName = "";
        var text = MonitorSuffix.Replace(target.Trim().TrimEnd('.', '!', '?'), "").Trim();
        if (TaskbarSuffix.IsMatch(text) || DesktopSuffix.IsMatch(text) || WindowSuffix.IsMatch(text))
            return false;
        var prefix = NamedWindowPrefix.Match(text);
        if (!prefix.Success && TargetPrefix.IsMatch(text)) return false;
        var match = prefix.Success ? prefix : NamedWindowSuffix.Match(text);
        if (!match.Success) return false;
        windowName = match.Groups["name"].Value.Trim(' ', '"', '«', '»');
        if (windowName.ToLowerInvariant() is "текущее" or "текущему" or "текущем" or "активное" or "активному" or "активном" or "this" or "current" or "active")
            windowName = "текущее окно";
        return true;
    }

    private enum ShellSurface { Any, Desktop, Taskbar }

    internal static bool RequiresShellMatch(string target) =>
        ReadTarget(target).Surface != ShellSurface.Any || IconPrefix.IsMatch(target.Trim());

    private static (string Label, ShellSurface Surface) ReadTarget(string target)
    {
        var label = CleanTarget(target);
        var scope = MonitorSuffix.Replace(target.Trim(), "");
        if (label.ToLowerInvariant() is "виндовс" or "виндоус" or "windows" or "пуск" or "start menu")
            return ("Пуск", ShellSurface.Taskbar);
        if (DesktopSuffix.IsMatch(scope) || label.ToLowerInvariant() is "корзина" or "корзину" or "recycle bin")
            return (label, ShellSurface.Desktop);
        return (label, TaskbarSuffix.IsMatch(scope) ? ShellSurface.Taskbar : ShellSurface.Any);
    }

    internal static int? RequestedMonitor(string text)
    {
        var match = MonitorSuffix.Match(text);
        if (!match.Success) return null;
        var label = match.Groups["number"].Value.ToLowerInvariant();
        if (int.TryParse(label, out var number)) return number;
        return label switch { "втором" => 2, "третьем" => 3, _ => 1 };
    }

    internal static int MatchName(string query, string? name) => new NameMatcher(query).Score(name);

    internal sealed class NameMatcher
    {
        private readonly string _query;
        private readonly string[] _forms;
        private readonly HashSet<string> _pronunciation;

        internal NameMatcher(string query)
        {
            _query = query;
            _forms = Forms(query).Where(form => form.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
            _pronunciation = _forms.Select(PronunciationKey).Where(key => key.Length >= 4).ToHashSet(StringComparer.Ordinal);
        }

        internal int Score(string? name)
        {
            if (_forms.Length == 0 || string.IsNullOrWhiteSpace(name)) return 0;
            if (_query.Equals(name, StringComparison.OrdinalIgnoreCase)) return 3;
            if (_query.Equals("Пуск", StringComparison.OrdinalIgnoreCase) &&
                name.Trim().ToLowerInvariant() is "start" or "start menu") return 3;
            if (IsRecycleBin(_query) && IsRecycleBin(name)) return 3;

            var nameForms = Forms(name);
            if (_forms.Any(q => nameForms.Contains(q))) return 3;
            var nameWords = NameWordBoundary.Split(name).Where(word => word.Length > 0).ToArray();
            var words = nameWords.SelectMany(Forms).ToArray();
            if (_forms.Any(q => q.Length >= 4 && words.Contains(q))) return 2;
            if (nameForms.Select(PronunciationKey).Any(_pronunciation.Contains)) return 2;
            for (var length = 2; length < Math.Min(nameWords.Length, 5); length++)
            {
                var prefix = Forms(string.Join(' ', nameWords.Take(length)));
                if (_forms.Intersect(prefix, StringComparer.Ordinal).Any() ||
                    prefix.Select(PronunciationKey).Any(_pronunciation.Contains)) return 2;
            }
            if (_forms.Any(q => q.Length >= 3 && words.Any(word => word.Length > q.Length &&
                word.EndsWith(q, StringComparison.Ordinal)))) return 1;
            return nameForms.Concat(words).Select(PronunciationKey).Any(_pronunciation.Contains) ? 1 : 0;
        }

        private static bool IsRecycleBin(string value) =>
            value.Trim().ToLowerInvariant() is "корзина" or "корзину" or "recycle bin";
    }

    private static string PronunciationKey(string value)
    {
        if (value.Length < 4 || !value.All(char.IsAsciiLetter)) return "";
        // Match common Russian transcriptions of Latin application names.
        var key = value.Replace("au", "o").Replace("ph", "f").Replace("ck", "k")
            .Replace("zh", "s").Replace("iy", "y");
        if (key.Length >= 5 && key.EndsWith('e')) key = key[..^1];
        return key.Replace('c', 'k');
    }

    private static string[] Forms(string value)
    {
        var text = new string(value.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray()).Replace('ё', 'е');
        var latin = new StringBuilder();
        foreach (var c in text) latin.Append(c is >= 'а' and <= 'я' ? Cyrillic[c - 'а'] : c.ToString());
        var translit = latin.ToString().Replace("ay", "y").Replace("ai", "y");
        if (text.Length >= 5 && text[^1] is 'а' or 'я' or 'у' or 'ю' or 'е')
        {
            var suffix = Cyrillic[text[^1] - 'а'];
            var stem = latin.ToString()[..^suffix.Length].Replace("ay", "y").Replace("ai", "y");
            return [text, translit, stem, translit[..^1]];
        }
        return [text, translit];
    }
}
