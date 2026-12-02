using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using Rarity.Desktop.Services;

namespace Rarity.Desktop.Windows;

public partial class CharacterWindow
{
    private static readonly string VoicePreference = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RarityVoice", "enabled");
    private Process? listener;

    private void ToggleVoice(object sender, RoutedEventArgs e)
    {
        if (VoiceToggle.IsChecked) EnableVoice();
        else
        {
            StopVoice();
            try { File.Delete(VoicePreference); }
            catch (IOException ex) { Rarity.Desktop.Services.ThemedDialog.Show(ex.Message, "Настройки микрофона"); }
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
            if (!string.IsNullOrWhiteSpace(settings.SttModelPath)) start.Environment["RARITY_VOSK_MODEL"] = settings.SttModelPath;
            worker.StartInfo = start;
            worker.Start();
            VoiceToggle.IsChecked = true;
            VoiceToggle.Header = "Микрофон включается…";
            while (await worker.StandardOutput.ReadLineAsync() is string line && listener == worker)
            {
                using var message = JsonDocument.Parse(line);
                var data = message.RootElement;
                if (data.TryGetProperty("error", out var error))
                    throw new InvalidOperationException(error.GetString());
                if (data.TryGetProperty("state", out var state))
                {
                    var awake = state.GetString() == "awake";
                    VoiceToggle.Header = awake ? "Слушаю вопрос…" : "Микрофон включён · скажите «Рарити»";
                    if (awake && _dialoguePhase == DialoguePhase.Speaking) _dialogue?.Suspend();
                    if (!File.Exists(VoicePreference)) File.WriteAllText(VoicePreference, "");
                }
                if (data.TryGetProperty("command", out var command) && command.GetString() is string text)
                {
                    OnOpenDialogue(this, new RoutedEventArgs());
                    _ = _dialogue!.SubmitVoice(text);
                }
            }
            if (listener == worker) throw new IOException("Распознавание речи завершилось.");
        }
        catch (Exception ex)
        {
            if (listener == worker)
            {
                StopVoice();
                Rarity.Desktop.Services.ThemedDialog.Show(this, ex.Message, "Голосовой ввод");
            }
        }
    }

    private void StopVoice()
    {
        var worker = listener;
        listener = null;
        try { if (worker is { HasExited: false }) worker.Kill(); }
        catch (InvalidOperationException) { }
        VoiceToggle.IsChecked = false;
        VoiceToggle.Header = "Голосовой ввод «Рарити»";
    }
}
