using System.IO;
using System.Text.Json;
using Rarity.Core.Desktop;

namespace Rarity.Desktop.Services;

internal static class WindowPositionStore
{
    private static readonly string PathName = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rarity", "window-position.json");

    public static SavedWindowPosition? Load(string? characterRoot = null)
    {
        try
        {
            var file = characterRoot is null ? PathName : Path.Combine(characterRoot, "window-position.json");
            return File.Exists(file)
                ? JsonSerializer.Deserialize<SavedWindowPosition>(File.ReadAllText(file))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static void Save(ScreenRect bounds, string monitorDevice, bool fittedViewport, string? characterRoot = null)
    {
        try
        {
            var file = characterRoot is null ? PathName : Path.Combine(characterRoot, "window-position.json");
            var directory = Path.GetDirectoryName(file)!;
            Directory.CreateDirectory(directory);
            var temporaryPath = file + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(new SavedWindowPosition(bounds.Left, bounds.Top, monitorDevice, fittedViewport)));
            File.Move(temporaryPath, file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Position persistence is best effort; it must not prevent app exit.
        }
    }
}
