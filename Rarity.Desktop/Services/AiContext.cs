using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Rarity.Desktop.Services;

internal static class AiContext
{
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    public static string Build(string characterState, bool includeActiveWindow)
    {
        var result = new StringBuilder();
        result.Append(UiText.L("Local date and time: ", "Дата и время пользователя: ")).AppendLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm zzz"));
        result.Append(UiText.L("Rarity status: ", "Состояние Рарити: ")).AppendLine(characterState);
        if (includeActiveWindow)
        {
            try
            {
                var hwnd = GetForegroundWindow();
                var title = new StringBuilder(512);
                GetWindowText(hwnd, title, title.Capacity);
                GetWindowThreadProcessId(hwnd, out var pid);
                using var process = Process.GetProcessById((int)pid);
                result.Append(UiText.L("Active app (shared by user): ", "Активное приложение (разрешено пользователем): "))
                    .Append(process.ProcessName).Append(" — ").AppendLine(title.ToString());
            }
            catch { result.AppendLine(UiText.L("Active app unavailable.", "Активное приложение недоступно.")); }
        }
        return result.ToString();
    }
}
