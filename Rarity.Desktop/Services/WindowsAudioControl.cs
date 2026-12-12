using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Rarity.Core.AI;
using Windows.Media;
using Windows.Media.Control;
using PlaybackState = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace Rarity.Desktop.Services;

internal static class WindowsAudioControl
{
    internal static async Task<string> ExecuteAsync(AudioCommand command, CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        var token = limit.Token;
        try
        {
            return await Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                return command.Kind is AudioCommandKind.SetVolume or AudioCommandKind.IncreaseVolume or
                    AudioCommandKind.DecreaseVolume or AudioCommandKind.Mute or AudioCommandKind.Unmute or AudioCommandKind.VolumeStatus
                    ? ChangeVolume(command)
                    : await ChangePlaybackAsync(command, token).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return Denied(command, "Windows не успела подтвердить аудиокоманду.", "Windows did not confirm the audio command in time.");
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Denied(command, $"Управление звуком Windows недоступно (0x{ex.HResult:X8}).",
                $"Windows audio control is unavailable (0x{ex.HResult:X8}).");
        }
    }

    private static async Task<string> ChangePlaybackAsync(AudioCommand command, CancellationToken token)
    {
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(token).ConfigureAwait(false);
        var sessions = manager.GetSessions().Select(s => (Session: s, Info: s.GetPlaybackInfo())).ToArray();
        GlobalSystemMediaTransportControlsSession? session;
        if (command.Source=="@video")
        {
            var videos=sessions.Where(s=>s.Info.PlaybackType==MediaPlaybackType.Video).ToArray();
            if(videos.Length!=1)return Denied(command,"Нужен один активный видеоплеер.","Select a single video player.");
            session=videos[0].Session;
        }
        else if (command.Source.Length > 0)
        {
            var matches = sessions.Select(candidate => (candidate.Session,
                Score: SourceScore(command.Source, candidate.Session.SourceAppUserModelId)))
                .Where(candidate => candidate.Score > 0).OrderByDescending(candidate => candidate.Score).ToArray();
            if (matches.Length > 1 && matches[0].Score == matches[1].Score)
                return Denied(command, "Найдено несколько медиасеансов этого приложения.",
                    "Several media sessions match that application.");
            session = matches.FirstOrDefault().Session;
        }
        else
        {
            var current = manager.GetCurrentSession();
            var playable = sessions.Where(candidate => candidate.Info.PlaybackType != MediaPlaybackType.Video &&
                candidate.Info.PlaybackStatus is not (PlaybackState.Closed or PlaybackState.Changing)).ToArray();
            session = playable.FirstOrDefault(candidate => candidate.Info.PlaybackType == MediaPlaybackType.Music &&
                candidate.Info.PlaybackStatus == PlaybackState.Playing).Session
                ?? playable.FirstOrDefault(candidate => candidate.Session.SourceAppUserModelId == current?.SourceAppUserModelId &&
                    candidate.Info.PlaybackStatus == PlaybackState.Playing).Session
                ?? playable.FirstOrDefault(candidate => candidate.Info.PlaybackType == MediaPlaybackType.Music).Session
                ?? playable.FirstOrDefault(candidate => candidate.Session.SourceAppUserModelId == current?.SourceAppUserModelId).Session
                ?? (playable.Length == 1 ? playable[0].Session : null);
        }

        if (session is null)
            return Denied(command, "Нет подходящего медиасеанса. Открой плеер и выбери трек.",
                "No matching media session. Open a player and select a track.");

        var playback = session.GetPlaybackInfo();
        if (command.Kind == AudioCommandKind.PlaybackStatus)
        {
            var current = await session.TryGetMediaPropertiesAsync().AsTask(token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(current?.Title))
                return Denied(command, "Плеер не передал название трека.", "The player did not provide a track title.");
            return DescribeTrack(command, playback.PlaybackStatus, current.Title,
                string.IsNullOrWhiteSpace(current.Artist) ? current.AlbumArtist : current.Artist);
        }

        var intent = command.Kind;
        if (intent == AudioCommandKind.TogglePlayback)
            intent = playback.PlaybackStatus == PlaybackState.Playing ? AudioCommandKind.Pause : AudioCommandKind.Play;
        if (intent == AudioCommandKind.Stop && !playback.Controls.IsStopEnabled &&
            playback.PlaybackStatus is not (PlaybackState.Stopped or PlaybackState.Paused))
            intent = AudioCommandKind.Pause;

        if (PlaybackReached(intent, playback.PlaybackStatus))
            return intent == AudioCommandKind.Play
                ? Say(command, "Музыка уже играет.", "Music is already playing.")
                : Say(command, "Музыка уже не играет.", "Music is already paused or stopped.");

        token.ThrowIfCancellationRequested();
        var action = intent switch
        {
            AudioCommandKind.Play when playback.Controls.IsPlayEnabled => session.TryPlayAsync(),
            AudioCommandKind.Pause when playback.Controls.IsPauseEnabled => session.TryPauseAsync(),
            AudioCommandKind.Stop when playback.Controls.IsStopEnabled => session.TryStopAsync(),
            AudioCommandKind.Next when playback.Controls.IsNextEnabled => session.TrySkipNextAsync(),
            AudioCommandKind.Previous when playback.Controls.IsPreviousEnabled => session.TrySkipPreviousAsync(),
            AudioCommandKind.Play or AudioCommandKind.Pause when playback.Controls.IsPlayPauseToggleEnabled &&
                playback.PlaybackStatus is PlaybackState.Playing or PlaybackState.Paused or PlaybackState.Stopped
                => session.TryTogglePlayPauseAsync(),
            _ => null
        };
        if (action is null || !await action.AsTask(token).ConfigureAwait(false))
            return Denied(command, "Плеер не принял команду.", "The player did not accept the command.");

        if (intent is AudioCommandKind.Next or AudioCommandKind.Previous)
            return Say(command, "Плеер принял команду переключить трек.", "The player accepted the track change.");

        for (var attempt = 0; attempt < 12; attempt++)
        {
            if (PlaybackReached(intent, session.GetPlaybackInfo().PlaybackStatus))
                return intent switch
                {
                    AudioCommandKind.Play => Say(command, "Музыка играет.", "Music is playing."),
                    AudioCommandKind.Stop => Say(command, "Музыка остановлена.", "Music stopped."),
                    _ => Say(command, "Музыка на паузе.", "Music paused.")
                };
            await Task.Delay(75, token).ConfigureAwait(false);
        }

        return Denied(command, "Команда отправлена, но плеер не подтвердил новое состояние.",
            "The command was sent, but the player did not confirm its new state.");
    }

    internal static string DescribeTrack(AudioCommand command, PlaybackState state, string title, string? artist)
    {
        var lead = state switch
        {
            PlaybackState.Playing => Say(command, "Сейчас играет", "Now playing"),
            PlaybackState.Paused => Say(command, "На паузе", "Paused"),
            _ => Say(command, "Последний трек", "Last track"),
        };
        var performer = string.IsNullOrWhiteSpace(artist)
            ? Say(command, "исполнитель не указан", "artist unavailable")
            : SafeText(artist);
        return $"{lead} «{SafeText(title)}» — {performer}.";
    }

    private static bool PlaybackReached(AudioCommandKind command, PlaybackState state) => command switch
    {
        AudioCommandKind.Play => state == PlaybackState.Playing,
        AudioCommandKind.Pause or AudioCommandKind.Stop => state is PlaybackState.Paused or PlaybackState.Stopped,
        _ => false,
    };

    private static int SourceScore(string target, string source)
    {
        var score = DesktopGrounding.MatchName(target, source);
        foreach (var part in Regex.Split(source, @"[.!_\\/]"))
        {
            score = Math.Max(score, DesktopGrounding.MatchName(target, part));
            foreach (var word in Regex.Matches(part, "[A-Z]?[a-z]+|[A-Z]+(?![a-z])"))
                score = Math.Max(score, DesktopGrounding.MatchName(target, word.ToString()));
        }
        return score;
    }

    private static string ChangeVolume(AudioCommand command)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        object? endpoint = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            enumerator.GetDefaultAudioEndpoint(dataFlow: 0, role: 1, out device);
            var interfaceId = typeof(IAudioEndpointVolume).GUID;
            device.Activate(ref interfaceId, classContext: 23, IntPtr.Zero, out endpoint);
            var volume = (IAudioEndpointVolume)endpoint;
            volume.GetMasterVolumeLevelScalar(out var initial);

            var target = command.Kind switch
            {
                AudioCommandKind.SetVolume => command.Amount / 100f,
                AudioCommandKind.IncreaseVolume => initial + command.Amount / 100f,
                AudioCommandKind.DecreaseVolume => initial - command.Amount / 100f,
                _ => (float?)null,
            };
            if (target is { } level)
            {
                target = Math.Clamp(level, 0, 1);
                volume.SetMasterVolumeLevelScalar(target.Value, IntPtr.Zero);
            }
            if (command.Kind is AudioCommandKind.Mute or AudioCommandKind.Unmute)
                volume.SetMute(command.Kind == AudioCommandKind.Mute, IntPtr.Zero);

            volume.GetMasterVolumeLevelScalar(out var actual);
            volume.GetMute(out var muted);
            if ((target is { } expected && Math.Abs(actual - expected) > .035f) ||
                (command.Kind == AudioCommandKind.Mute && !muted) ||
                (command.Kind == AudioCommandKind.Unmute && muted))
                return Denied(command, "Windows не подтвердила запрошенную громкость.", "Windows did not confirm the requested volume.");
            var percentage = (int)Math.Round(actual * 100);
            return muted
                ? Say(command, $"Звук выключен. Громкость: {percentage}%.", $"Sound is muted. Volume: {percentage}%.")
                : Say(command, $"Громкость Windows: {percentage}%.", $"Windows volume: {percentage}%.");
        }
        finally
        {
            if (endpoint is not null) Marshal.ReleaseComObject(endpoint);
            if (device is not null) Marshal.ReleaseComObject(device);
            if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
        }
    }

    private static string Say(AudioCommand command, string russian, string english) => command.English ? english : russian;
    private static string Denied(AudioCommand command, string russian, string english) => "Denied: " + Say(command, russian, english);

    private static string SafeText(string text)
    {
        // Media metadata can come from the web. Keep it as one line and neutralize dialogue markers.
        var normalized = Regex.Replace(text.Replace('[', '(').Replace(']', ')'), @"\s+", " ").Trim();
        return normalized.Length <= 200 ? normalized : normalized[..200] + "…";
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int dataFlow, uint stateMask, out IntPtr devices);
        void GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        void Activate(ref Guid iid, uint classContext, IntPtr activationParameters,
            [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        // Keep the COM vtable order, including methods Rarity doesn't call.
        void RegisterControlChangeNotify(IntPtr notify);
        void UnregisterControlChangeNotify(IntPtr notify);
        void GetChannelCount(out uint channelCount);
        void SetMasterVolumeLevel(float levelDb, IntPtr context);
        void SetMasterVolumeLevelScalar(float level, IntPtr context);
        void GetMasterVolumeLevel(out float levelDb);
        void GetMasterVolumeLevelScalar(out float level);
        void SetChannelVolumeLevel(uint channel, float levelDb, IntPtr context);
        void SetChannelVolumeLevelScalar(uint channel, float level, IntPtr context);
        void GetChannelVolumeLevel(uint channel, out float levelDb);
        void GetChannelVolumeLevelScalar(uint channel, out float level);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool muted, IntPtr context);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool muted);
    }
}
