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
        if (!ScreenTools.TryMoveTarget(arguments, out var target)) return "Denied: x and y must be integers between 0 and 1000.";
        if (_cursorSpell is not null) return "Denied: Rarity is already moving the cursor.";
        if (ScreenTools.MouseButtonHeld || !ScreenTools.TryGetPosition(out var origin))
            return "Denied: the pointer is unavailable or the user is holding a mouse button.";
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

            var time = Stopwatch.StartNew();
            var dx = (double)target.X - origin.X;
            var dy = (double)target.Y - origin.Y;
            const double windup = .24;
            const double release = .24;
            var travel = Math.Clamp(.27 + Math.Sqrt(dx * dx + dy * dy) / 2800, .30, .74);
            var last = origin;
            while (true)
            {
                spell.Token.ThrowIfCancellationRequested();
                if (ScreenTools.MouseButtonHeld ||
                    !ScreenTools.TryGetPosition(out var pointer) ||
                    Math.Abs(pointer.X - last.X) > 5 || Math.Abs(pointer.Y - last.Y) > 5)
                    return "Denied: перемещение отменено, пользователь взял управление курсором.";

                var elapsed = time.Elapsed.TotalSeconds;
                var phase = Math.Clamp((elapsed - windup) / travel, 0, 1);
                var eased = phase * phase * (3 - 2 * phase);
                var next = new ScreenTools.NativePoint
                {
                    X = origin.X + (int)Math.Round(dx * eased),
                    Y = origin.Y + (int)Math.Round(dy * eased)
                };
                if ((next.X != last.X || next.Y != last.Y) && !ScreenTools.SetPosition(next))
                    return "Denied: Windows could not move the cursor.";
                last = next;
                var intensity = (float)Math.Clamp(Math.Min(elapsed / windup, (windup + travel + release - elapsed) / release), 0, 1);
                effect?.Follow(next, elapsed, intensity);
                _scene?.SetHornMagic(_magicArtwork, elapsed, intensity);
                if (elapsed >= windup + travel + release) break;
                await Task.Delay(16, spell.Token);
            }
            return $"Курсор перемещён в ({target.X}, {target.Y}).";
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
