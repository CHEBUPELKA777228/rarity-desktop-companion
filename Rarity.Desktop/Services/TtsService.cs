using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using Rarity.Core.AI;

namespace Rarity.Desktop.Services;

/// <summary>Optional OpenAI-compatible speech endpoint. Playback is local and cancellable.</summary>
internal sealed class TtsService : IDisposable
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly CosyVoiceWorker cosyVoice = new();
    private readonly RvcWorker rvc = new();
    private MediaPlayer? player;
    private CancellationTokenSource? active;
    private MouthCue[] mouthCues = [];
    private bool playing;

    public bool IsSpeaking => playing;
    public string? CurrentMouthPose => playing && player is { } media
        ? SpeechMouthTimeline.At(mouthCues, media.Position.TotalSeconds)
        : null;

    public sealed record Voice(string VoiceId, string Name);

    public static async Task<IReadOnlyList<Voice>> GetElevenLabsVoicesAsync(string baseUrl, string apiKey, CancellationToken cancellation)
    {
        var root=NormalizeElevenLabsBaseUrl(baseUrl);
        using var request=new HttpRequestMessage(HttpMethod.Get,root+"/voices");
        request.Headers.TryAddWithoutValidation("xi-api-key",apiKey);
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response=await Http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token);
        var body=await response.Content.ReadAsStringAsync(timeout.Token);
        if(!response.IsSuccessStatusCode)throw new HttpRequestException(UiText.F($"ElevenLabs вернул {(int)response.StatusCode}: {body[..Math.Min(body.Length,800)]}", "ElevenLabs returned {0}: {1}"),null,response.StatusCode);
        using var json=JsonDocument.Parse(body);
        if(!json.RootElement.TryGetProperty("voices",out var voices)||voices.ValueKind!=JsonValueKind.Array)return [];
        return voices.EnumerateArray().Where(v=>v.TryGetProperty("voice_id",out _)&&v.TryGetProperty("name",out _))
            .Select(v=>new Voice(v.GetProperty("voice_id").GetString()??"",v.GetProperty("name").GetString()??""))
            .Where(v=>v.VoiceId.Length>0).ToArray();
    }

    public async Task SpeakAsync(string text, AiSettings settings, string? apiKey, CancellationToken cancellation)
    {
        var local = settings.TtsProvider == TtsProviderKind.CosyVoice;
        var useRvc = settings.TtsEnabled && settings.RvcEnabled && SpeechProfiles.Mode(settings) == TtsMode.Local;
        if (!local || !settings.TtsEnabled) cosyVoice.Stop();
        if (!useRvc) rvc.Stop();
        if (!settings.TtsEnabled || string.IsNullOrWhiteSpace(text)) return;
        Cancel();
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        active = linked;
        var token = linked.Token;
        MediaPlayer? ownedPlayer = null;
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rarity", "AI", "cache");
        var eleven = settings.TtsProvider == TtsProviderKind.ElevenLabs;
        var file = Path.Combine(directory, "speech-" + Guid.NewGuid().ToString("N") + (eleven ? ".mp3" : ".wav"));
        var convertedFile = Path.Combine(directory, "speech-rvc-" + Guid.NewGuid().ToString("N") + ".wav");
        var playbackFile = file;
        try
        {
            Directory.CreateDirectory(directory);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 5, 600)));
            var spokenText=text.Length>8000?text[..8000]:text;
            MouthCue[] cues;
            if (local)
            {
                await cosyVoice.SynthesizeAsync(settings.CosyVoiceRoot, spokenText, file, timeout.Token);
                cues = [];
            }
            else
            {
                var (url, payload) = CreateSpeechRequest(spokenText, settings, apiKey);
                cues = await DownloadSpeechAsync(url, payload, file, eleven, apiKey, timeout.Token);
            }
            if (useRvc)
            {
                await rvc.ConvertAsync(settings, file, convertedFile, timeout.Token);
                playbackFile = convertedFile;
            }
            token.ThrowIfCancellationRequested();

            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var media = ownedPlayer = new MediaPlayer();
            media.Volume = Math.Clamp(settings.TtsVolume, 0, 1);
            if (local) media.SpeedRatio = Math.Clamp(settings.TtsSpeed, .25, 4);
            player = media;
            EventHandler opened = (_, _) =>
            {
                if (token.IsCancellationRequested || !ReferenceEquals(player, media)) return;
                mouthCues = cues.Length > 0 || !media.NaturalDuration.HasTimeSpan
                    ? cues : SpeechMouthTimeline.Estimate(spokenText, media.NaturalDuration.TimeSpan.TotalSeconds);
                playing = true;
                media.Play();
            };
            EventHandler ended = (_, _) =>
            {
                if (ReferenceEquals(player, media)) playing = false;
                completion.TrySetResult();
            };
            EventHandler<ExceptionEventArgs> failed = (_, e) =>
            {
                if (ReferenceEquals(player, media)) playing = false;
                completion.TrySetException(e.ErrorException ?? new IOException(UiText.L("Could not play speech.", "Не удалось воспроизвести речь.")));
            };
            media.MediaOpened += opened;
            media.MediaEnded += ended;
            media.MediaFailed += failed;
            using var registration = token.Register(() => completion.TrySetCanceled(token));
            try
            {
                media.Open(new Uri(playbackFile));
                await completion.Task;
            }
            finally
            {
                media.MediaOpened -= opened;
                media.MediaEnded -= ended;
                media.MediaFailed -= failed;
            }
        }
        finally
        {
            if (ownedPlayer is not null)
            {
                if (ReferenceEquals(player, ownedPlayer))
                {
                    player = null;
                    playing = false;
                    mouthCues = [];
                }
                ownedPlayer.Close();
            }
            linked.Dispose();
            if (ReferenceEquals(active, linked)) active = null;
            try { File.Delete(file); } catch (IOException) { }
            try { File.Delete(convertedFile); } catch (IOException) { }
        }
    }

    private static (string Url, string Payload) CreateSpeechRequest(string text, AiSettings settings, string? apiKey)
    {
        if (settings.TtsProvider == TtsProviderKind.ElevenLabs)
        {
            if (string.IsNullOrWhiteSpace(apiKey)) throw new InvalidOperationException(UiText.L("Enter the ElevenLabs API key in voice settings.", "Введи ElevenLabs API-ключ в настройках голоса."));
            if (string.IsNullOrWhiteSpace(settings.TtsVoice)) throw new InvalidOperationException(UiText.L("Select an ElevenLabs voice in settings.", "Выбери голос ElevenLabs в настройках."));
            var root = NormalizeElevenLabsBaseUrl(settings.TtsBaseUrl);
            var url = $"{root}/text-to-speech/{Uri.EscapeDataString(settings.TtsVoice)}?output_format=mp3_44100_128";
            var voiceSettings = settings.TtsModel.Equals("eleven_v4", StringComparison.OrdinalIgnoreCase)
                ? null : new { speed = Math.Clamp(settings.TtsSpeed, .7, 1.2) };
            return (url, JsonSerializer.Serialize(new { text, model_id = settings.TtsModel, voice_settings = voiceSettings }));
        }
        var baseUrl = SpeechProfiles.SpeechUrl(settings);
        var endpoint = baseUrl.TrimEnd('/');
        if (!endpoint.EndsWith("/audio/speech", StringComparison.OrdinalIgnoreCase)) endpoint += "/audio/speech";
        return (endpoint, JsonSerializer.Serialize(new { model = settings.TtsModel, input = text,
            voice = settings.TtsVoice, response_format = "wav", speed = Math.Clamp(settings.TtsSpeed, .25, 4) }));
    }

    public void Dispose()
    {
        Cancel();
        cosyVoice.Dispose();
        rvc.Dispose();
    }

    public void Cancel()
    {
        playing = false;
        mouthCues = [];
        try { active?.Cancel(); } catch (ObjectDisposedException) { }
        try { player?.Stop(); } catch (InvalidOperationException) { }
    }

    private static async Task<MouthCue[]> DownloadSpeechAsync(string url, string payload, string file,
        bool eleven, string? apiKey, CancellationToken token)
    {
        async Task<HttpResponseMessage> SendAsync(string address)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, address)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            if (eleven) request.Headers.TryAddWithoutValidation("xi-api-key", apiKey);
            else if (!string.IsNullOrWhiteSpace(apiKey)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            return await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        }

        if (eleven)
        {
            var query = url.IndexOf('?');
            var timedUrl = url.Insert(query < 0 ? url.Length : query, "/with-timestamps");
            using var timed = await SendAsync(timedUrl).ConfigureAwait(false);
            if (timed.IsSuccessStatusCode)
            {
                await using var stream = await timed.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
                var audio = document.RootElement.GetProperty("audio_base64").GetBytesFromBase64();
                await File.WriteAllBytesAsync(file, audio, token).ConfigureAwait(false);
                return SpeechMouthTimeline.Read(document.RootElement);
            }
            if (timed.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.UnprocessableEntity))
                timed.EnsureSuccessStatusCode();
        }
        using var response = await SendAsync(url).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
        await response.Content.CopyToAsync(output, token).ConfigureAwait(false);
        return [];
    }

    private static string NormalizeElevenLabsBaseUrl(string baseUrl)
    {
        var root=string.IsNullOrWhiteSpace(baseUrl)?"https://api.elevenlabs.io/v1":baseUrl.Trim().TrimEnd('/');
        if(!Uri.TryCreate(root,UriKind.Absolute,out var uri)||uri.Scheme!="https"||!string.IsNullOrEmpty(uri.UserInfo)||!string.IsNullOrEmpty(uri.Query)||!string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidOperationException(UiText.L("The ElevenLabs URL must use HTTPS and must not contain credentials or parameters.", "ElevenLabs URL должен быть HTTPS и не содержать учётных данных или параметров."));
        return root.EndsWith("/v1",StringComparison.OrdinalIgnoreCase)?root:root+"/v1";
    }
}
