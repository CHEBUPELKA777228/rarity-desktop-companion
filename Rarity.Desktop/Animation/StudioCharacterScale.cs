using System.IO;
using System.Text.Json;

namespace Rarity.Desktop.Animation;

internal static class StudioCharacterScale
{
    internal const int Minimum = 25;
    internal const int Maximum = 300;
    internal static event Action<string, int>? Saved;

    internal static int Read(string character)
    {
        try
        {
            var path = FileFor(character);
            return File.Exists(path) ? Math.Clamp(JsonSerializer.Deserialize<int>(File.ReadAllText(path)), Minimum, Maximum) : 100;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return 100;
        }
    }

    internal static void Save(string character, int percent)
    {
        percent = Math.Clamp(percent, Minimum, Maximum);
        var path = FileFor(character);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(percent));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
        Saved?.Invoke(character, percent);
    }

    private static string FileFor(string character) => Path.Combine(
        StudioCharacterDefinition.StudioSettings(character), "appearance", "scale.json");
}
