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
    private static readonly Regex TaskbarSuffix = new(
        @"\s+(?:на панели задач|(?:внизу|снизу)(?: экрана)?|on (?:the )?taskbar)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DesktopSuffix = new(
        @"\s+(?:на рабочем столе|on (?:the )?desktop)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex MonitorSuffix = new(
        @"\s+на\s+(?<number>первом|втором|третьем|основном|[1-9][0-9]?)\s+(?:экране|мониторе)[.!?]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly string[] Cyrillic =
        ["a", "b", "v", "g", "d", "e", "zh", "z", "i", "y", "k", "l", "m", "n", "o", "p",
         "r", "s", "t", "u", "f", "kh", "ts", "ch", "sh", "shch", "", "y", "", "e", "yu", "ya"];

    internal sealed record Hit(int X, int Y, string Name, IntPtr Window);
    internal sealed record MatchResult(Hit? Point, bool Ambiguous = false);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativePoint(int X, int Y);

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(
        IntPtr parent, IntPtr previous, string className, string? windowName);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr handle, uint flags);

    internal static IntPtr RootAt(int x, int y) => GetAncestor(WindowFromPoint(new(x, y)), 2);

    internal static async Task<MatchResult> FindAsync(string target, bool click, int? monitor, CancellationToken token)
    {
        if (target.Length is < 1 or > 200 || !ScanSlot.Wait(0)) return new(null);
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
        var windowTarget = Regex.IsMatch(target.Trim(), @"^(?:окно|(?:the )?window)\s+", RegexOptions.IgnoreCase);
        if (windowTarget && !click && !taskbarOnly)
            return DesktopControlTools.FindWindowPoint(label, monitor, token);
        if (label.Length == 0) return new(null);

        var displays = monitor is { } index && ScreenTools.GetMonitor(index) is { } selected
            ? new[] { selected } : DesktopScreens.GetMonitorAreas().Select(d => d.Bounds).ToArray();
        var windows = DesktopControlTools.GetWindows(token)
            .Where(window => window.ProcessId != (uint)Environment.ProcessId)
            .ToArray();
        var foreground = GetForegroundWindow();
        var shell = new List<IntPtr>();
        string[] shellClasses = surface switch
        {
            ShellSurface.Taskbar => ["Shell_TrayWnd", "Shell_SecondaryTrayWnd"],
            ShellSurface.Desktop => ["WorkerW", "Progman"],
            _ => ["Shell_TrayWnd", "Shell_SecondaryTrayWnd", "WorkerW"]
        };
        foreach (var className in shellClasses)
        {
            var handle = IntPtr.Zero;
            while ((handle = FindWindowEx(IntPtr.Zero, handle, className, null)) != IntPtr.Zero) shell.Add(handle);
        }
        if (!taskbarOnly) shell.Add(GetShellWindow());
        var exactWindows = windows.Where(window => MatchName(label, window.Title) == 3).Select(window => window.Handle);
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
            var matches = elements.Select(element => (Element: element, Score: MatchName(label, element.Cached.Name)))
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
                hits.Add(new Hit(x, y, item.Name, root));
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
        return !click && surface == ShellSurface.Any ? DesktopControlTools.FindWindowPoint(label, monitor, token) : new(null);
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

    private enum ShellSurface { Any, Desktop, Taskbar }

    internal static bool RequiresShellMatch(string target) => ReadTarget(target).Surface != ShellSurface.Any;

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

    internal static int MatchName(string query, string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return 0;
        if (query.Equals("Пуск", StringComparison.OrdinalIgnoreCase) &&
            (name.Trim().Equals("Start", StringComparison.OrdinalIgnoreCase) ||
             name.Trim().Equals("Start menu", StringComparison.OrdinalIgnoreCase))) return 3;
        var queryForms = Forms(query);
        var nameForms = Forms(name);
        if (queryForms.Any(q => q.Length > 0 && nameForms.Contains(q))) return 3;
        var words = Regex.Split(name, @"[^\p{L}\p{Nd}]+").SelectMany(Forms).ToArray();
        if (queryForms.Any(q => q.Length >= 4 && words.Contains(q))) return 2;
        if (queryForms.Any(q => q.Length >= 3 && words.Any(word => word.Length > q.Length &&
            word.EndsWith(q, StringComparison.Ordinal)))) return 1;

        var spokenForms = nameForms.Concat(words).Select(PronunciationKey).ToHashSet(StringComparer.Ordinal);
        return queryForms.Select(PronunciationKey).Any(key => key.Length >= 4 && spokenForms.Contains(key)) ? 1 : 0;
    }

    private static string PronunciationKey(string value)
    {
        if (value.Length < 4 || !value.All(char.IsAsciiLetter)) return "";
        // Match common Russian transcriptions of Latin application names.
        var key = value.Replace("au", "o").Replace("ph", "f").Replace("ck", "k");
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
