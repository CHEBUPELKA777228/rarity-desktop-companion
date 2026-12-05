using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Threading;
using Rarity.Core.AI;
using Rarity.Desktop.Services;

namespace Rarity.Desktop.Windows;

public partial class CharacterWindow
{
    [StructLayout(LayoutKind.Sequential)] private struct LastInputInfo { public uint Size; public uint Tick; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Rect Monitor; public Rect Work; public uint Flags; }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInputInfo info);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    private readonly DispatcherTimer _initiativeTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private readonly Random _initiativeRandom = new();
    private InitiativeToast? _initiativeToast;
    private bool _initiativeStarted;
    private DateTime _nextInitiativeUtc = DateTime.UtcNow.AddMinutes(10);
    private static readonly string InitiativeStateFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rarity", "AI", "initiative.json");

    private void StartInitiativeMonitor()
    {
        if (_initiativeStarted) return;
        _initiativeStarted = true;
        try { if (File.Exists(InitiativeStateFile)) _nextInitiativeUtc = JsonSerializer.Deserialize<DateTime>(File.ReadAllText(InitiativeStateFile)); }
        catch { }
        _initiativeTimer.Tick += InitiativeTick;
        _initiativeTimer.Start();
    }
    private void StopInitiativeMonitor() { _initiativeTimer.Stop(); _initiativeToast?.Close(); _initiativeToast=null; }

    private void InitiativeTick(object? sender, EventArgs e)
    {
        var settings = new AiSettingsStore().Load();
        if (settings.InitiativeLevel == "Off" || _dialogue is { IsVisible:true } || _dialogue is { IsBusy:true } || _initiativeToast is { IsVisible:true }) return;
        var now = DateTime.Now;
        if (IsQuiet(settings, now.Hour) || now.ToUniversalTime() < _nextInitiativeUtc) return;
        var idle = TimeSpan.FromMilliseconds(GetIdleMilliseconds());
        if (idle < TimeSpan.FromMinutes(10)) return;
        var foreground = GetForegroundWindow();
        if (!settings.InitiativeDuringFullscreen && IsFullscreen(foreground)) return;
        if (settings.BlockInitiativeDuringGames && IsLikelyGame(foreground)) return;
        var rate = settings.InitiativeLevel switch { "Minimal" => 480, "Moderate" => 240, "Active" => 120, _ => 1440 };
        var cooldown = Math.Max(rate, settings.InitiativeCooldownMinutes);
        var nudges = new[]
        {
            UiText.L("I hope your day is going well. If you’re busy, I can wait.", "Надеюсь, день проходит неплохо. Если ты занят, я подожду."),
            UiText.L("If you’d like to pick up our conversation, I’m here.", "Если захочешь продолжить наш разговор, я здесь. А пока не буду отвлекать."),
            UiText.L("You’ve been at the computer for a while. How about a short break?", "Похоже, ты давно за компьютером. Может, устроишь небольшой перерыв?")
        };
        var text = nudges[_initiativeRandom.Next(nudges.Length)];
        _nextInitiativeUtc = DateTime.UtcNow.AddMinutes(cooldown);
        PersistInitiativeDue();
        _initiativeToast = new InitiativeToast(text,
            () => { OpenDialogue(); _dialogue?.AppendInitiative(text); },
            () => { _nextInitiativeUtc = DateTime.UtcNow.AddMinutes(30); PersistInitiativeDue(); },
            DisableInitiative);
        _initiativeToast.Closed += (_,_) => _initiativeToast=null;
        _initiativeToast.Show();
    }

    private void DisableInitiative()
    {
        var store=new AiSettingsStore(); store.Save(store.Load() with { InitiativeLevel="Off" },store.LoadApiKey());
    }
    private void PersistInitiativeDue()
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(InitiativeStateFile)!); File.WriteAllText(InitiativeStateFile, JsonSerializer.Serialize(_nextInitiativeUtc)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
    private static bool IsQuiet(AiSettings settings,int hour) => settings.QuietHoursStart == settings.QuietHoursEnd ? false : settings.QuietHoursStart < settings.QuietHoursEnd
        ? hour >= settings.QuietHoursStart && hour < settings.QuietHoursEnd
        : hour >= settings.QuietHoursStart || hour < settings.QuietHoursEnd;
    private static uint GetIdleMilliseconds()
    {
        var info=new LastInputInfo { Size=(uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? unchecked((uint)Environment.TickCount - info.Tick) : 0;
    }
    private static bool IsFullscreen(IntPtr hwnd)
    {
        if (hwnd==IntPtr.Zero || !GetWindowRect(hwnd,out var rect)) return false;
        var monitor=MonitorFromWindow(hwnd,2); var info=new MonitorInfo { Size=Marshal.SizeOf<MonitorInfo>() };
        if (monitor==IntPtr.Zero || !GetMonitorInfo(monitor,ref info)) return false;
        return rect.Left <= info.Monitor.Left && rect.Top <= info.Monitor.Top && rect.Right >= info.Monitor.Right && rect.Bottom >= info.Monitor.Bottom;
    }
    private static bool IsLikelyGame(IntPtr hwnd)
    {
        try
        {
            GetWindowThreadProcessId(hwnd,out var pid);
            if(pid==0)return false;
            var name=Process.GetProcessById((int)pid).ProcessName;
            return name.Contains("game",StringComparison.OrdinalIgnoreCase) || name.Contains("unity",StringComparison.OrdinalIgnoreCase) || name.Contains("unreal",StringComparison.OrdinalIgnoreCase) ||
                new[]{"cs2","valorant","leagueclient","eldenring","cyberpunk2077","dota2","overwatch","fortnite","roblox","minecraft","steamwebhelper"}.Contains(name,StringComparer.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}
