using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Rarity.Desktop.Services;

internal sealed class CosyVoiceWorker : IDisposable
{
    private const string ReplyPrefix = "RARITY_COSYVOICE ";
    private readonly SemaphoreSlim _queue = new(1, 1);
    private Process? _process;
    private string? _root;
    private bool _disposed;

    public async Task SynthesizeAsync(string root, string text, string output, CancellationToken token)
    {
        await _queue.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token.ThrowIfCancellationRequested();
            if (_process is not { HasExited: false } || !string.Equals(root, _root, StringComparison.OrdinalIgnoreCase))
            {
                Stop();
                _process = Start(root);
                _root = root;
                await ReadReplyAsync(_process, "ready", token);
            }
            var worker = _process;
            var request = JsonSerializer.Serialize(new { text, output });
            await worker.StandardInput.WriteLineAsync(request.AsMemory(), token);
            await worker.StandardInput.FlushAsync(token);
            await ReadReplyAsync(worker, "ok", token);
        }
        catch
        {
            Stop();
            throw;
        }
        finally { _queue.Release(); }
    }

    internal static void ValidateRoot(string root)
    {
        if (!Path.IsPathFullyQualified(root) || !File.Exists(Path.Combine(root, "Python310", "python.exe")) ||
            !File.Exists(Path.Combine(root, "rarity-voice.json")))
            throw new InvalidOperationException(UiText.L("Choose the CosyVoice folder containing Python310 and rarity-voice.json.", "Укажи папку CosyVoice с Python310 и файлом rarity-voice.json."));
    }

    private static Process Start(string root)
    {
        ValidateRoot(root);
        var script = Path.Combine(AppContext.BaseDirectory, "Voice", "cosyvoice_worker.py");
        if (!File.Exists(script)) throw new FileNotFoundException(UiText.L("The CosyVoice launcher was not found.", "Не найден модуль запуска CosyVoice."), script);
        var start = new ProcessStartInfo(Path.Combine(root, "Python310", "python.exe"))
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add(script);
        start.ArgumentList.Add(root);
        start.Environment["HF_HUB_OFFLINE"] = "1";
        start.Environment["TRANSFORMERS_OFFLINE"] = "1";
        start.Environment["HF_HOME"] = Path.Combine(root, "hf_cache");
        var process = Process.Start(start) ?? throw new InvalidOperationException(UiText.L("Could not start CosyVoice.", "Не удалось запустить CosyVoice."));
        process.BeginErrorReadLine();
        return process;
    }

    private static async Task ReadReplyAsync(Process worker, string expected, CancellationToken token)
    {
        while (await worker.StandardOutput.ReadLineAsync(token) is { } line)
        {
            if (!line.StartsWith(ReplyPrefix, StringComparison.Ordinal)) continue;
            using var json = JsonDocument.Parse(line[ReplyPrefix.Length..]);
            if (json.RootElement.TryGetProperty(expected, out var value) && value.ValueKind == JsonValueKind.True)
                return;
            if (json.RootElement.TryGetProperty("error", out var error))
                throw new InvalidOperationException("CosyVoice: " + error.GetString());
            break;
        }
        throw new IOException(UiText.L("CosyVoice exited without returning a result.", "Процесс CosyVoice завершился без ответа."));
    }

    public void Stop()
    {
        var process = _process;
        _process = null;
        if (process is null) return;
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        finally { process.Dispose(); }
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
