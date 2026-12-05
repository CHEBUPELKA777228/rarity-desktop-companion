using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using Rarity.Core.AI;

namespace Rarity.Desktop.Services;

internal sealed class RvcWorker : IDisposable
{
    private const string ReplyPrefix = "RARITY_RVC ";
    private static readonly string RuntimeRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rarity", "RVC");
    private readonly SemaphoreSlim _queue = new(1, 1);
    private Process? _process;
    private string? _workerKey;
    private bool _disposed;

    internal static string DefaultPythonPath(string cosyVoiceRoot)
    {
        var candidates = new[]
        {
            Environment.GetEnvironmentVariable("RARITY_PYTHON310"),
            string.IsNullOrWhiteSpace(cosyVoiceRoot) ? null : Path.Combine(cosyVoiceRoot, "Python310", "python.exe")
        };
        return candidates.FirstOrDefault(File.Exists) ?? "";
    }

    internal static void ValidateSettings(AiSettings settings)
    {
        var model = settings.RvcModelPath.Trim();
        var index = settings.RvcIndexPath.Trim();
        var python = string.IsNullOrWhiteSpace(settings.RvcPythonPath)
            ? DefaultPythonPath(settings.CosyVoiceRoot) : settings.RvcPythonPath.Trim();
        if (!File.Exists(model) || !string.Equals(Path.GetExtension(model), ".pth", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(UiText.L("Choose an existing RVC .pth model.", "Укажи существующую модель RVC с расширением .pth."));
        if (!File.Exists(index) || !string.Equals(Path.GetExtension(index), ".index", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(UiText.L("Choose an existing RVC .index file.", "Укажи существующий файл индекса RVC с расширением .index."));
        if (!double.IsFinite(settings.RvcIndexRate) || settings.RvcIndexRate is < 0 or > 1)
            throw new InvalidOperationException(UiText.L("RVC index strength must be between 0 and 1.", "Сила индекса RVC должна быть от 0 до 1."));
        if (string.IsNullOrWhiteSpace(python) || !Path.IsPathFullyQualified(python) || !File.Exists(python))
            throw new InvalidOperationException(UiText.L("Choose the Python 3.10 runtime used by local speech.", "Укажи Python 3.10, используемый локальным синтезом."));
        var script = Path.Combine(AppContext.BaseDirectory, "Voice", "rvc_worker.py");
        if (!File.Exists(script)) throw new FileNotFoundException(UiText.L("The RVC worker script was not found.", "Не найден модуль запуска RVC."), script);
        if (!File.Exists(Path.Combine(RuntimeRoot, "infer", "vc", "modules.py")) ||
            !File.Exists(Path.Combine(RuntimeRoot, "assets", "hubert_base", "pytorch_model.bin")) ||
            !File.Exists(Path.Combine(RuntimeRoot, "assets", "rmvpe", "rmvpe.pt")) ||
            !Directory.Exists(Path.Combine(RuntimeRoot, "pydeps")))
            throw new InvalidOperationException(UiText.L("The local RVC runtime is incomplete.", "Локальная среда RVC установлена не полностью."));
    }

    public async Task ConvertAsync(AiSettings settings, string input, string output, CancellationToken token)
    {
        ValidateSettings(settings);
        await _queue.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token.ThrowIfCancellationRequested();
            var model = Path.GetFullPath(settings.RvcModelPath.Trim());
            var index = Path.GetFullPath(settings.RvcIndexPath.Trim());
            var python = string.IsNullOrWhiteSpace(settings.RvcPythonPath)
                ? DefaultPythonPath(settings.CosyVoiceRoot) : settings.RvcPythonPath.Trim();
            var workerKey = $"{python}|{model}|{index}|{settings.RvcIndexRate:F4}";
            if (_process is not { HasExited: false } || !string.Equals(workerKey, _workerKey, StringComparison.OrdinalIgnoreCase))
            {
                Stop();
                _process = Start(python, model, index, settings.RvcIndexRate);
                _workerKey = workerKey;
                await ReadReplyAsync(_process, "ready", token);
            }
            var worker = _process;
            await worker.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { input, output }).AsMemory(), token);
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

    private static Process Start(string python, string model, string index, double indexRate)
    {
        var script = Path.Combine(AppContext.BaseDirectory, "Voice", "rvc_worker.py");
        var start = new ProcessStartInfo(python)
        {
            WorkingDirectory = RuntimeRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add(script);
        start.ArgumentList.Add(RuntimeRoot);
        start.ArgumentList.Add(model);
        start.ArgumentList.Add(index);
        start.ArgumentList.Add(indexRate.ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.Environment["PYTHONPATH"] = Path.Combine(RuntimeRoot, "pydeps");
        start.Environment["HF_HUB_OFFLINE"] = "1";
        start.Environment["TRANSFORMERS_OFFLINE"] = "1";
        start.Environment["RVC_CUDA_GRAPH"] = "0";
        start.Environment["OPENBLAS_NUM_THREADS"] = "1";
        var process = Process.Start(start) ?? throw new InvalidOperationException(UiText.L("Could not start the RVC voice converter.", "Не удалось запустить преобразование голоса RVC."));
        process.BeginErrorReadLine();
        return process;
    }

    private static async Task ReadReplyAsync(Process worker, string expected, CancellationToken token)
    {
        while (await worker.StandardOutput.ReadLineAsync(token) is { } line)
        {
            if (!line.StartsWith(ReplyPrefix, StringComparison.Ordinal)) continue;
            using var json = JsonDocument.Parse(line[ReplyPrefix.Length..]);
            if (json.RootElement.TryGetProperty(expected, out var value) && value.ValueKind == JsonValueKind.True) return;
            if (json.RootElement.TryGetProperty("error", out var error))
                throw new InvalidOperationException("RVC: " + error.GetString());
            break;
        }
        throw new IOException(UiText.L("RVC exited without returning a result.", "Процесс RVC завершился без ответа."));
    }

    public void Stop()
    {
        var process = _process;
        _process = null;
        _workerKey = null;
        if (process is null) return;
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        finally { process.Dispose(); }
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
