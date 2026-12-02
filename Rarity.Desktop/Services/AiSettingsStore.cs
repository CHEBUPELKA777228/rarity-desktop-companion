using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rarity.Core.AI;

namespace Rarity.Desktop.Services;

/// <summary>Persists AI settings and protects API credentials with Windows DPAPI.</summary>
public sealed class AiSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("com.rarity.companion.ai-key.v1");
    private readonly string _directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rarity", "AI");
    private string SettingsPath => Path.Combine(_directory, "settings.json");
    private string ApiKeyPath => Path.Combine(_directory, "api-key.bin");
    private string TtsApiKeyPath => Path.Combine(_directory, "tts-api-key.bin");

    public AiSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return new AiSettings();
            return JsonSerializer.Deserialize<AiSettings>(File.ReadAllText(SettingsPath), JsonOptions) ?? new AiSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new AiSettings();
        }
    }

    public string LoadApiKey()
    {
        try
        {
            if (!File.Exists(ApiKeyPath)) return "";
            var encrypted = File.ReadAllBytes(ApiKeyPath);
            var clear = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(clear);
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    public string LoadTtsApiKey() => LoadProtectedKey(TtsApiKeyPath);

    public void Save(AiSettings settings, string apiKey, string? ttsApiKey = null)
    {
        Directory.CreateDirectory(_directory);
        WriteAtomic(SettingsPath, JsonSerializer.Serialize(settings, JsonOptions));
        SaveProtectedKey(ApiKeyPath, apiKey);
        if (ttsApiKey is not null) SaveProtectedKey(TtsApiKeyPath, ttsApiKey);
    }

    private void SaveProtectedKey(string path, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        var protectedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(apiKey), Entropy, DataProtectionScope.CurrentUser);
        var temporaryPath = path + ".tmp";
        File.WriteAllBytes(temporaryPath, protectedBytes);
        File.Move(temporaryPath, path, overwrite: true);
    }

    private string LoadProtectedKey(string path)
    {
        try
        {
            if (!File.Exists(path)) return "";
            var clear=ProtectedData.Unprotect(File.ReadAllBytes(path),Entropy,DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(clear);
        }
        catch(Exception ex) when(ex is IOException or CryptographicException or UnauthorizedAccessException) { return ""; }
    }

    private static void WriteAtomic(string path, string content)
    {
        var temporaryPath = path + ".tmp";
        File.WriteAllText(temporaryPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temporaryPath, path, overwrite: true);
    }
}
