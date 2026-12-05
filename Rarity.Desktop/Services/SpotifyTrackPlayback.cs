using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using Rarity.Core.AI;
using Windows.Media.Control;
using State = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace Rarity.Desktop.Services;

internal static class SpotifyTrackPlayback
{
    private static readonly SemaphoreSlim Operation = new(1, 1);
    private static readonly Regex RussianTrack = new(
        @"^(?:включить|воспроизвести|слушать|(?<pause>приостановить|поставить на паузу)) трек «(?<title>.+)» исполнител[ьяи]\s+(?<artists>.+)$", RegexOptions.IgnoreCase);
    private static readonly Regex EnglishTrack = new(
        "^(?:play|resume|(?<pause>pause)) (?:track )?[“\"]?(?<title>.+?)[”\"]? by (?<artists>.+)$", RegexOptions.IgnoreCase);
    private static readonly string[] SearchNames = ["Что хочешь включить?", "Что хочешь послушать?", "What do you want to play?"];

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);

    internal static async Task<string> PlayAsync(SpotifyTrackCommand command, CancellationToken cancellation)
    {
        if (!await Operation.WaitAsync(0, cancellation).ConfigureAwait(false))
            return Denied(command, "Spotify уже ищет другой трек.", "Spotify is already searching for another track.");

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(14));
        var token = limit.Token;
        var work = Task.Run(async () =>
        {
            try { return await PlayCoreAsync(command, token).ConfigureAwait(false); }
            finally { Operation.Release(); }
        });
        try { return await work.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return Denied(command, "Spotify не успел подтвердить запуск трека.", "Spotify did not confirm the requested track in time.");
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException or
                                   System.ComponentModel.Win32Exception or ElementNotAvailableException or ElementNotEnabledException)
        {
            return Denied(command, "Не удалось управлять приложением Spotify.", "I could not control the Spotify desktop app.");
        }
    }

    private static async Task<string> PlayCoreAsync(SpotifyTrackCommand command, CancellationToken token)
    {
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(token).ConfigureAwait(false);

        var window = FindSpotifyWindow(token);
        if (window == IntPtr.Zero)
        {
            token.ThrowIfCancellationRequested();
            using var started = Process.Start(new ProcessStartInfo("spotify:") { UseShellExecute = true });
            for (var attempt = 0; attempt < 20 && window == IntPtr.Zero; attempt++)
            {
                await Task.Delay(150, token).ConfigureAwait(false);
                window = FindSpotifyWindow(token);
            }
            if (window == IntPtr.Zero)
                return Denied(command, "Не нашла окно приложения Spotify.", "I could not find a Spotify desktop window.");
        }
        if (IsIconic(window))
        {
            token.ThrowIfCancellationRequested();
            _ = ShowWindowAsync(window, 9); // SW_RESTORE
        }

        var root = AutomationElement.FromHandle(window);
        if (ExitFullScreenPlayer(root, token)) await Task.Delay(150, token).ConfigureAwait(false);
        var query = command.SearchText;
        var grid = FindTrackGrid(root, query);
        var results = grid is null ? FindSearchNavigation(root, query, tracks: true) : null;
        if (grid is null && results is null)
        {
            var box = FindSearchBox(root);
            if (box is null)
            {
                var searchButton = FindNamed(root, ControlType.Button, ["Поиск", "Search"]);
                if (searchButton is not null) _ = Invoke(searchButton, token);
                for (var attempt = 0; attempt < 8 && box is null; attempt++)
                {
                    await Task.Delay(100, token).ConfigureAwait(false);
                    box = FindSearchBox(root);
                }
            }

            if (box is null || !box.TryGetCurrentPattern(ValuePattern.Pattern, out var value) ||
                ((ValuePattern)value).Current.IsReadOnly)
                return Denied(command, "В Spotify не найдено поле поиска.", "I could not find the Spotify search field.");

            token.ThrowIfCancellationRequested();
            ((ValuePattern)value).SetValue(query);
            var submitted = false;
            for (var attempt = 0; attempt < 8; attempt++)
            {
                await Task.Delay(120, token).ConfigureAwait(false);
                grid = FindTrackGrid(root, query);
                if (grid is not null) break;
                results = FindSearchNavigation(root, query, tracks: true);
                if (results is not null) break;
                var allResults = FindNamed(root, ControlType.Button,
                    [$"Показать все результаты по запросу «{query}»", $"Show all results for \"{query}\"", $"Show all results for {query}"]);
                if (allResults is not null && Invoke(allResults, token))
                {
                    submitted = true;
                    break;
                }
            }
            if (grid is null && results is null && !submitted)
            {
                var suggestion = FindSearchNavigation(root, query, tracks: false);
                submitted = suggestion is not null && Invoke(suggestion, token);
            }
            if (grid is null && results is null && !submitted)
            {
                // Older clients expose no exact suggestion; submit only while the Spotify edit field has focus.
                token.ThrowIfCancellationRequested();
                if (GetForegroundWindow() != window && !SetForegroundWindow(window))
                    return Denied(command, "Spotify не получил фокус для отправки поиска.", "Spotify did not receive focus to submit the search.");
                box.SetFocus();
                var focused = AutomationElement.FocusedElement;
                if (GetForegroundWindow() != window || focused is null || !Automation.Compare(focused, box))
                    return Denied(command, "Spotify не подтвердил фокус на строке поиска.", "Spotify did not confirm focus on its search field.");
                var key = new AiToolCall("", "press_keys", """{"keys":["ENTER"]}""");
                if (DesktopControlTools.Execute(key, new AiSettings(), (_, _) => false, token)
                    .StartsWith("Denied:", StringComparison.OrdinalIgnoreCase))
                    return Denied(command, "Spotify не принял поиск.", "Spotify did not accept the search.");
            }
        }

        for (var attempt = 0; attempt < 14 && grid is null && results is null; attempt++)
        {
            await Task.Delay(120, token).ConfigureAwait(false);
            grid = FindTrackGrid(root, query);
            if (grid is null) results = FindSearchNavigation(root, query, tracks: true);
        }
        if (grid is null && (results is null || !Invoke(results, token)))
            return Denied(command, "Spotify не открыл результаты поиска треков.", "Spotify did not open the track search results.");

        TrackResult? first = null;
        for (var attempt = 0; attempt < 14 && first is null; attempt++)
        {
            await Task.Delay(120, token).ConfigureAwait(false);
            grid = FindTrackGrid(root, query);
            if (grid is not null) first = FindFirstTrack(grid, token);
        }
        if (first is null)
            return Denied(command, "Spotify не показал треки по этому запросу.", "Spotify did not return tracks for that search.");

        // Verify against the selected row. Spotify may have corrected the voice transcript in its results.
        var selected = new SpotifyTrackCommand(first.Title, first.Artists, command.English);
        var alreadyPlaying = await FindPlayingTrackAsync(manager, selected, token).ConfigureAwait(false);
        if (alreadyPlaying is not null) return Playing(command, alreadyPlaying);
        if (first.IsPauseButton || !Invoke(first.Button, token))
            return Denied(command, "Spotify не смог включить первый трек.", "Spotify could not play the first track.");

        for (var attempt = 0; attempt < 18; attempt++)
        {
            var playing = await FindPlayingTrackAsync(manager, selected, token).ConfigureAwait(false);
            if (playing is not null) return Playing(command, playing);
            await Task.Delay(140, token).ConfigureAwait(false);
        }
        return Denied(command, "Spotify не подтвердил, что играет именно этот трек.", "Spotify did not confirm that this track is playing.");
    }

    private static IntPtr FindSpotifyWindow(CancellationToken token) =>
        DesktopControlTools.GetWindows(token)
            .Where(window => window.ProcessName.Equals("Spotify", StringComparison.OrdinalIgnoreCase))
            .OrderBy(window => IsIconic(window.Handle))
            .Select(window => window.Handle).FirstOrDefault();

    private static bool ExitFullScreenPlayer(AutomationElement root, CancellationToken token)
    {
        var buttons = root.FindAll(TreeScope.Descendants, Named(ControlType.Button,
            ["Выйти из полноэкранного режима", "Exit full screen", "Exit fullscreen"]));
        foreach (AutomationElement button in buttons)
            if (!button.Current.IsOffscreen && Invoke(button, token)) return true;
        foreach (AutomationElement button in buttons)
        {
            token.ThrowIfCancellationRequested();
            if (button.Current.IsOffscreen || !button.Current.IsEnabled ||
                !button.TryGetCurrentPattern(TogglePattern.Pattern, out var pattern)) continue;
            ((TogglePattern)pattern).Toggle();
            return true;
        }
        return false;
    }

    private static AutomationElement? FindSearchBox(AutomationElement root) =>
        FindNamed(root, ControlType.ComboBox, SearchNames) ?? FindNamed(root, ControlType.Edit, SearchNames);

    private static AutomationElement? FindNamed(AutomationElement root, ControlType type, string[] names) =>
        root.FindFirst(TreeScope.Descendants, Named(type, names));

    private static Condition Named(ControlType type, string[] names) =>
        new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, type),
            new OrCondition(names.Select(name => (Condition)new PropertyCondition(AutomationElement.NameProperty,
                name, PropertyConditionFlags.IgnoreCase)).ToArray()));

    private static AutomationElement? FindSearchNavigation(AutomationElement root, string query, bool tracks)
    {
        var links = root.FindAll(TreeScope.Descendants, new PropertyCondition(
            AutomationElement.ControlTypeProperty, ControlType.Hyperlink));
        foreach (AutomationElement link in links)
        {
            try
            {
                if (link.Current.IsOffscreen || tracks && link.Current.Name is not ("Треки" or "Songs" or "Tracks") ||
                    !link.TryGetCurrentPattern(ValuePattern.Pattern, out var value) ||
                    !Uri.TryCreate(((ValuePattern)value).Current.Value, UriKind.Absolute, out var address) ||
                    address.Scheme != Uri.UriSchemeHttps ||
                    address.Host is not ("xpui.app.spotify.com" or "open.spotify.com")) continue;
                const string prefix = "/search/";
                var path = address.AbsolutePath;
                if (!path.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var text = path[prefix.Length..];
                if (tracks)
                {
                    const string suffix = "/tracks";
                    if (!text.EndsWith(suffix, StringComparison.Ordinal)) continue;
                    text = text[..^suffix.Length];
                }
                else if (text.Contains('/')) continue;
                if (SpotifyTrackCommand.Key(Uri.UnescapeDataString(text)) == SpotifyTrackCommand.Key(query)) return link;
            }
            catch (ElementNotAvailableException) { }
        }
        return null;
    }

    private static AutomationElement? FindTrackGrid(AutomationElement root, string query)
    {
        var grids = root.FindAll(TreeScope.Descendants, new PropertyCondition(
            AutomationElement.ControlTypeProperty, ControlType.DataGrid));
        var queryKey = SpotifyTrackCommand.Key(query);
        foreach (AutomationElement grid in grids)
        {
            try
            {
                var info = grid.Current;
                if (!info.IsOffscreen && SpotifyTrackCommand.Key(info.Name)
                    .Contains(queryKey, StringComparison.Ordinal)) return grid;
            }
            catch (ElementNotAvailableException) { }
        }
        return null;
    }

    private sealed record TrackResult(AutomationElement Button, string Title, string Artists, bool IsPauseButton);

    private static TrackResult? FindFirstTrack(AutomationElement grid, CancellationToken cancellation)
    {
        if (grid.TryGetCurrentPattern(ScrollPattern.Pattern, out var pattern))
        {
            var scroll = (ScrollPattern)pattern;
            if (scroll.Current.VerticallyScrollable && scroll.Current.VerticalScrollPercent > 0)
            {
                cancellation.ThrowIfCancellationRequested();
                scroll.SetScrollPercent(ScrollPattern.NoScroll, 0);
                return null; // Let Spotify rebuild the visible rows before reading them.
            }
        }

        // The UI Automation tree follows the order of the rows in Spotify's search grid.
        var buttons = grid.FindAll(TreeScope.Descendants, new PropertyCondition(
            AutomationElement.ControlTypeProperty, ControlType.Button));
        foreach (AutomationElement element in buttons)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                var data = element.Current;
                if (!data.IsEnabled || data.Name.Length == 0) continue;
                var label = RussianTrack.Match(data.Name);
                if (!label.Success) label = EnglishTrack.Match(data.Name);
                if (label.Success)
                    return new(element, label.Groups["title"].Value, label.Groups["artists"].Value, label.Groups["pause"].Success);
            }
            catch (ElementNotAvailableException) { }
        }
        return null;
    }

    private static bool Invoke(AutomationElement element, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!element.Current.IsEnabled || !element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern)) return false;
        ((InvokePattern)pattern).Invoke();
        return true;
    }

    private static async Task<GlobalSystemMediaTransportControlsSessionMediaProperties?> FindPlayingTrackAsync(
        GlobalSystemMediaTransportControlsSessionManager manager, SpotifyTrackCommand command, CancellationToken token)
    {
        foreach (var session in manager.GetSessions())
        {
            if (!session.SourceAppUserModelId.Contains("Spotify", StringComparison.OrdinalIgnoreCase) ||
                session.GetPlaybackInfo().PlaybackStatus != State.Playing) continue;
            var track = await session.TryGetMediaPropertiesAsync().AsTask(token).ConfigureAwait(false);
            if (track is not null && command.Matches(track.Title, track.Artist)) return track;
        }
        return null;
    }

    private static string Playing(SpotifyTrackCommand command, GlobalSystemMediaTransportControlsSessionMediaProperties track)
    {
        var title = track.Title.Replace('[', '(').Replace(']', ')');
        var artist = track.Artist.Replace('[', '(').Replace(']', ')');
        return command.English ? $"Spotify is playing {artist} — {title}." : $"В Spotify играет {artist} — {title}.";
    }

    private static string Denied(SpotifyTrackCommand command, string russian, string english) =>
        "Denied: " + (command.English ? english : russian);
}
