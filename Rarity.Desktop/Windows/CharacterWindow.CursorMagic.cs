using System.Diagnostics;
using System.IO;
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
        if (!ScreenTools.TryMoveTarget(arguments, out var target))
            return UiText.L("Denied: the target is unavailable or the window under it has changed.", "Denied: целевая точка недоступна или окно под ней изменилось.");
        if (_cursorSpell is not null) return "Denied: Rarity is already moving the cursor.";
        token.ThrowIfCancellationRequested();

        using var spell = CancellationTokenSource.CreateLinkedTokenSource(token);
        _cursorSpell = spell;
        CursorMagicWindow? effect = null;
        try
        {
            if (_scene is { IsStudioCharacter: true } scene)
            {
                if (scene.HasStudioCursorMagic)
                    effect = new CursorMagicWindow((canvas, time, strength) => _scene?.DrawStudioCursorMagic(canvas, 54, 54, time, strength));
            }
            else
            {
                try { _magicArtwork ??= new MagicArtwork(CharacterRoot); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
                if (_magicArtwork is not null) effect = new CursorMagicWindow(_magicArtwork);
            }
            effect?.Show();
            // Tool calls may follow a click in chat. Wait briefly for the button to come up.
            for (var i = 0; i < 10 && ScreenTools.MouseButtonHeld; i++)
                await Task.Delay(25, spell.Token);
            if (ScreenTools.MouseButtonHeld || !ScreenTools.TryGetPosition(out var origin))
                return UiText.L("Denied: the cursor is unavailable or a mouse button is still down.", "Denied: курсор недоступен или кнопка мыши ещё зажата.");

            if (origin.X == target.X && origin.Y == target.Y)
                return UiText.L("The cursor is already at the target.", "Курсор уже у цели.");

            var time = Stopwatch.StartNew();
            var dx = (double)target.X - origin.X;
            var dy = (double)target.Y - origin.Y;
            const double windup = .24;
            const double release = .24;
            var travel = Math.Clamp(.62 + Math.Sqrt(dx * dx + dy * dy) / 1030, .78, 2.65);
            var last = origin;
            var reached = false;
            while (true)
            {
                spell.Token.ThrowIfCancellationRequested();
                if (!ScreenTools.TryGetPosition(out var pointer))
                    return UiText.L("Denied: could not read the cursor position.", "Denied: не удалось прочитать положение курсора.");
                if (ScreenTools.MouseButtonHeld || Math.Abs(pointer.X - last.X) > 8 || Math.Abs(pointer.Y - last.Y) > 8)
                {
                    if (reached) break;
                    return UiText.L("Denied: movement canceled because you took control of the cursor.", "Denied: перемещение отменено, ты взял управление курсором.");
                }

                var elapsed = time.Elapsed.TotalSeconds;
                var phase = Math.Clamp((elapsed - windup) / travel, 0, 1);
                var eased = phase * phase * (3 - 2 * phase);
                var next = new ScreenTools.NativePoint
                {
                    X = origin.X + (int)Math.Round(dx * eased),
                    Y = origin.Y + (int)Math.Round(dy * eased)
                };
                last = pointer;
                if (!reached && (next.X != pointer.X || next.Y != pointer.Y))
                {
                    if (!ScreenTools.SetPosition(next) || !ScreenTools.TryGetPosition(out last))
                        return UiText.L("Denied: Windows could not move the cursor.", "Denied: Windows не смогла переместить курсор.");
                }
                reached = phase >= 1 && last.X == target.X && last.Y == target.Y;
                var intensity = (float)Math.Clamp(Math.Min(elapsed / windup, (windup + travel + release - elapsed) / release), 0, 1);
                effect?.Follow(last, elapsed, intensity);
                _scene?.SetHornMagic(_magicArtwork, elapsed, intensity);
                if (elapsed >= windup + travel + release) break;
                await Task.Delay(16, spell.Token);
            }
            if (!ScreenTools.TryMoveTarget(arguments, out var currentTarget) || currentTarget.X != target.X || currentTarget.Y != target.Y)
                return UiText.L("Denied: the window under the target changed while the cursor was moving.", "Denied: окно под целью изменилось во время движения курсора.");
            if (!ScreenTools.TryGetPosition(out var finalPosition))
                return UiText.L("Denied: could not verify the final cursor position.", "Denied: не удалось проверить итоговое положение курсора.");
            if (!reached || finalPosition.X != target.X || finalPosition.Y != target.Y)
                return UiText.L("Denied: the cursor did not stay at the target.", "Denied: курсор не остался у цели.");
            var label = AiToolRegistry.TryReadArgs(arguments, out var args) ? AiToolRegistry.ReadTargetLabel(args) : null;
            return label switch
            {
                null => UiText.L("Cursor moved.", "Курсор перемещён."),
                "центр экрана" => UiText.L("Moved the cursor to the center of the screen.", "Курсор перемещён в центр экрана."),
                _ => UiText.F($"Курсор наведён на «{label}».", "Moved the cursor over “{0}.”"),
            };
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
