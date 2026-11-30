using System.IO;
using System.Text.Json;
using Rarity.Core.Desktop;

namespace Rarity.Desktop.Services;

internal static class WindowPositionStore
{
    private static readonly string PathName = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rarity", "window-position.json");

    public static SavedWindowPosition? Load()
    {
        try
        {
            return File.Exists(PathName)
                ? JsonSerializer.Deserialize<SavedWindowPosition>(File.ReadAllText(PathName))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static void Save(ScreenRect bounds, string monitorDevice)
    {
        try
        {
            var directory = Path.GetDirectoryName(PathName)!;
            Directory.CreateDirectory(directory);
            var temporaryPath = PathName + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(new SavedWindowPosition(bounds.Left, bounds.Top, monitorDevice)));
            File.Move(temporaryPath, PathName, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Position persistence is best effort; it must not prevent app exit.
        }
    }
}
