using System.Numerics;
using Silk.NET.Input;

namespace BdvEngine.Dev;

// The overlay console's share of the input. Every device event passes through FilterInput before the page / game sees it
// (InputManager.Raw); injected input does not, except F12 (InputManager.InjectRaw: `--input "30:key F12"`).
//   hidden  → only its toggle keys: F12 down / up, and the backquote's down / up / character unless the page uses it.
//   shown   → also the mouse over its window (a button pressed there keeps its release; releases of buttons pressed in the
//             game pass), and the keyboard while its filter field has focus (the key ups of keys it took).
//   docked editor open → nothing (the overlay isn't drawn; the editor's Console has the entries).
public static partial class DevConsole
{
    private static readonly HashSet<MouseButton> _heldButtons = new();   // pressed over the console: their releases are its too
    private static readonly HashSet<Key> _heldKeys = new();              // key downs it took: their key ups are its too
    private static bool _eatGraveChar;                                    // the backquote's character, after the key toggled
    // what the last frame drew (window coordinates = ImGui's display coordinates)
    private static Vector2 _winMin, _winMax;
    private static bool _popupOpen, _textFocus;

    /// <summary>The docked editor is open: the overlay isn't drawn and takes no input.</summary>
    private static bool UnderEditor => EditorHooks.EditorOpen?.Invoke() ?? false;

    /// <summary>A device event before the page / game sees it: true = the console takes it.</summary>
    private static bool _shift;
    internal static bool FilterInput(RawInputEvent e)
    {
        // the other half of what it took
        if (e.Kind == RawInputKind.KeyUp && _heldKeys.Remove(e.Key))
            return true;
        if (e.Kind == RawInputKind.MouseUp && _heldButtons.Remove(e.Button))
            return true;
        if (UnderEditor || _failed)
            return false;

        // (a page that uses F12 itself — MALLEUS's photo key — keeps it: Shift+F12 toggles the console there)
        if (e.Kind is RawInputKind.KeyDown or RawInputKind.KeyUp && e.Key is Key.ShiftLeft or Key.ShiftRight)
            _shift = e.Kind == RawInputKind.KeyDown;
        bool toggleKey = e.Key == Key.F12 && (!PageUsesF12 || _shift || _heldKeys.Contains(Key.F12)) || e.Key == Key.GraveAccent && !PageUsesBackquote;
        switch (e.Kind)
        {
            case RawInputKind.KeyDown when toggleKey:
                if (!e.Repeat)
                    Toggle();
                _heldKeys.Add(e.Key);
                _eatGraveChar = e.Key == Key.GraveAccent;
                return true;
            case RawInputKind.KeyUp when toggleKey:
                return true;   // its down came before the console was enabled
            case RawInputKind.Char when _eatGraveChar && (e.Char == '`' || e.Char == '~'):
                _eatGraveChar = false;
                return true;
            case RawInputKind.KeyDown:
                _eatGraveChar = false;
                break;
        }
        if (!_visible)
            return false;

        switch (e.Kind)
        {
            case RawInputKind.KeyDown:
                if (!_textFocus)
                    return false;
                _heldKeys.Add(e.Key);
                return true;
            case RawInputKind.Char:
                return _textFocus;
            case RawInputKind.MouseDown:
                if (!Over(e.X, e.Y))
                    return false;
                _heldButtons.Add(e.Button);
                return true;
            case RawInputKind.MouseMove:
                return _heldButtons.Count > 0 || Over(e.X, e.Y);
            case RawInputKind.Wheel:
                return Over(e.X, e.Y);
        }
        return false;
    }

    /// <summary>The pointer is over the console (or one of its menus is open). Never while the pointer is locked: the page
    /// reads relative motion then and the cursor's position means nothing.</summary>
    private static bool Over(float x, float y)
        => !InputManager.CursorLocked && (_popupOpen || x >= _winMin.X && x < _winMax.X && y >= _winMin.Y && y < _winMax.Y);
}
