using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using Rarity.Desktop.Services;

namespace Rarity.Desktop.Windows;

public partial class CharacterWindow
{
    private static readonly string VoicePreference = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RarityVoice", "enabled");
    private Process? listener;
    private MediaPlayer? wakeSoundPlayer;
    private int lastWakeSound = -1;

    private void ToggleVoice(object sender, RoutedEventArgs e)
    {
        if (VoiceToggle.IsChecked) EnableVoice();
        else
        {
            StopVoice();
            try { File.Delete(VoicePreference); }
            catch (IOException ex) { Rarity.Desktop.Services.ThemedDialog.Show(ex.Message, UiText.L("Microphone settings", "Настройки микрофона")); }
        }
    }

    private async void EnableVoice()
    {
        if (listener != null) return;
        using var worker = new Process();
        listener = worker;
        try
        {
            var settings = new AiSettingsStore().Load();
            var start = new ProcessStartInfo(string.IsNullOrWhiteSpace(settings.SttPythonPath) ? "python" : settings.SttPythonPath)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
            };
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Voice", "listen.py"));
            start.Environment["RARITY_VOICE_PARENT"] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(settings.SttModelPath)) start.Environment["RARITY_VOSK_MODEL"] = settings.SttModelPath;
            worker.StartInfo = start;
            worker.Start();
            VoiceToggle.IsChecked = true;
            VoiceToggle.Header = UiText.L("Starting microphone…", "Микрофон включается…");
            while (await worker.StandardOutput.ReadLineAsync() is string line && listener == worker)
            {
                using var message = JsonDocument.Parse(line);
                var data = message.RootElement;
                if (data.TryGetProperty("error", out var error))
                    throw new InvalidOperationException(error.GetString());
                if (data.TryGetProperty("state", out var state))
                {
                    var awake = state.GetString() == "awake";
                    VoiceToggle.Header = awake ? UiText.L("Listening…", "Слушаю вопрос…") : UiText.L("Microphone on · say “Jarvis” or “Rarity”", "Микрофон включён · скажите «Джарвис» или «Рарити»");
                    if (awake)
                    {
                        if (_dialoguePhase == DialoguePhase.Speaking) _dialogue?.Suspend();
                        PlayRandomWakeSound();
                    }
                    if (!File.Exists(VoicePreference)) File.WriteAllText(VoicePreference, "");
                }
                if (data.TryGetProperty("command", out var command) && command.GetString() is string text)
                {
                    if (IsQuickPromptOpen || _quickPromptReply is { IsCompleted: false } || DialogueClient.IsBackgroundVoiceCommand(text)) EnsureDialogue();
                    else OpenDialogue();
                    _ = _dialogue!.SubmitVoice(text);
                }
            }
            if (listener == worker) throw new IOException(UiText.L("Speech recognition ended.", "Распознавание речи завершилось."));
        }
        catch (Exception ex)
        {
            if (listener == worker)
            {
                StopVoice();
                Rarity.Desktop.Services.ThemedDialog.Show(this, ex.Message, UiText.L("Voice input", "Голосовой ввод"));
            }
        }
    }

    private void StopVoice()
    {
        var worker = listener;
        listener = null;
        try { if (worker is { HasExited: false }) worker.Kill(); }
        catch (InvalidOperationException) { }
        StopWakeSound();
        VoiceToggle.IsChecked = false;
        VoiceToggle.Header = UiText.L("Voice input: “Jarvis” / “Rarity”", "Голосовой ввод «Джарвис» / «Рарити»");
    }

    private void PlayRandomWakeSound()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "Voice", "wake-responses");
        string[] clips;
        try { clips = Directory.GetFiles(directory, "*.mp3"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        if (clips.Length == 0) return;

        var index = Random.Shared.Next(clips.Length);
        if (clips.Length > 1 && index == lastWakeSound) index = (index + 1 + Random.Shared.Next(clips.Length - 1)) % clips.Length;
        lastWakeSound = index;
        StopWakeSound();

        var media = new MediaPlayer { Volume = 1 };
        wakeSoundPlayer = media;
        media.MediaOpened += (_, _) =>
        {
            if (ReferenceEquals(wakeSoundPlayer, media)) media.Play();
        };
        media.MediaEnded += (_, _) => StopWakeSoundIfOwned(media);
        media.MediaFailed += (_, _) => StopWakeSoundIfOwned(media);
        try { media.Open(new Uri(clips[index], UriKind.Absolute)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or UriFormatException)
        { StopWakeSoundIfOwned(media); }
    }

    private void StopWakeSoundIfOwned(MediaPlayer media)
    {
        if (!ReferenceEquals(wakeSoundPlayer, media)) return;
        wakeSoundPlayer = null;
        media.Stop();
        media.Close();
    }

    private void StopWakeSound()
    {
        if (wakeSoundPlayer is not { } media) return;
        wakeSoundPlayer = null;
        media.Stop();
        media.Close();
    }
}
