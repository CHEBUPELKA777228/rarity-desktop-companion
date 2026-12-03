using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Rarity.Desktop.Rendering;
using Rarity.Desktop.Services;

namespace Rarity.Desktop.Windows;

public partial class CharacterWindow
{
    private CancellationTokenSource? _cursorSpell;
    private MagicArtwork? _magicArtwork;
    private bool _cursorMagicClosed;
    private bool IsCastingCursorSpell => _cursorSpell is not null;

    private async Task<string> MoveCursorWithMagicAsync(string arguments, CancellationToken token)
    {
        if (!AiToolRegistry.TryReadArgs(arguments, out var args))
            return "Denied: укажи приложение на панели задач или координаты.";
        ScreenTools.NativePoint target;
        string? app = null;
        if (args.TryGetProperty("taskbar_app", out var appValue))
        {
            app = appValue.ValueKind == JsonValueKind.String ? appValue.GetString()?.Trim() : null;
            if (app is not { Length: > 0 and <= 80 }) return "Denied: укажи название приложения на панели задач.";
            var button = await Task.Run(() => ScreenTools.FindTaskbarApp(app, token), token);
            if (button is not { } found) return $"Denied: значок «{app}» на панели задач не найден.";
            target = found;
        }
        else if (!ScreenTools.TryMoveTarget(arguments, out target))
            return "Denied: x и y должны быть целыми числами от 0 до 1000.";
        if (_cursorSpell is not null) return "Denied: Rarity is already moving the cursor.";
        token.ThrowIfCancellationRequested();

        using var spell = CancellationTokenSource.CreateLinkedTokenSource(token);
        _cursorSpell = spell;
        CursorMagicWindow? effect = null;
        try
        {
            try { _magicArtwork ??= new MagicArtwork(CharacterRoot); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (_magicArtwork is not null)
            {
                effect = new CursorMagicWindow(_magicArtwork);
                effect.Show();
            }
            // Tool calls may follow a click in chat. Wait briefly for the button to come up.
            for (var i = 0; i < 10 && ScreenTools.MouseButtonHeld; i++)
                await Task.Delay(25, spell.Token);
            if (ScreenTools.MouseButtonHeld || !ScreenTools.TryGetPosition(out var origin))
                return "Denied: курсор недоступен или кнопка мыши ещё зажата.";

            var time = Stopwatch.StartNew();
            var dx = (double)target.X - origin.X;
            var dy = (double)target.Y - origin.Y;
            const double windup = .24;
            const double release = .24;
            var travel = Math.Clamp(.55 + Math.Sqrt(dx * dx + dy * dy) / 1200, .65, 2.3);
            var last = origin;
            var reached = false;
            while (true)
            {
                spell.Token.ThrowIfCancellationRequested();
                if (!ScreenTools.TryGetPosition(out var pointer))
                    return "Denied: не удалось прочитать положение курсора.";
                if (ScreenTools.MouseButtonHeld || Math.Abs(pointer.X - last.X) > 8 || Math.Abs(pointer.Y - last.Y) > 8)
                {
                    if (reached) break;
                    return "Denied: перемещение отменено, ты взял управление курсором.";
                }

                var elapsed = time.Elapsed.TotalSeconds;
                var phase = Math.Clamp((elapsed - windup) / travel, 0, 1);
                var eased = phase * phase * (3 - 2 * phase);
                var next = new ScreenTools.NativePoint
                {
                    X = origin.X + (int)Math.Round(dx * eased),
                    Y = origin.Y + (int)Math.Round(dy * eased)
                };
                if (!reached && (next.X != pointer.X || next.Y != pointer.Y))
                {
                    if (!ScreenTools.SetPosition(next) || !ScreenTools.TryGetPosition(out last))
                        return "Denied: Windows не смогла переместить курсор.";
                }
                reached = phase >= 1 && last.X == target.X && last.Y == target.Y;
                var intensity = (float)Math.Clamp(Math.Min(elapsed / windup, (windup + travel + release - elapsed) / release), 0, 1);
                effect?.Follow(last, elapsed, intensity);
                _scene?.SetHornMagic(_magicArtwork, elapsed, intensity);
                if (elapsed >= windup + travel + release) break;
                await Task.Delay(16, spell.Token);
            }
            if (!reached) return "Denied: Windows ограничила перемещение курсора.";
            return app is null ? $"Курсор перемещён в ({target.X}, {target.Y})." : $"Курсор наведён на «{app}» на панели задач.";
        }
        finally
        {
            if (!_cursorMagicClosed) _scene?.SetHornMagic(null, 0, 0);
            effect?.Close();
            _cursorSpell = null;
            if (_cursorMagicClosed) ReleaseMagicArtwork();
        }
    }

    private void CloseCursorMagic()
    {
        _cursorMagicClosed = true;
        if (_cursorSpell is { } active) active.Cancel();
        else ReleaseMagicArtwork();
    }

    private void ReleaseMagicArtwork()
    {
        _magicArtwork?.Dispose();
        _magicArtwork = null;
    }
}
