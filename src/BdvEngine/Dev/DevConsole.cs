using BdvEngine.Js;

namespace BdvEngine.Dev;

/// <summary>
/// The in-game overlay console (DevTools style) for runs without the editor — a plain <c>tsnet run</c> or game window:
/// the run-time console of <see cref="JsDiag"/> (graceful gap sites with hit counts, uncaught errors, console.error /
/// warn) with filters, counts and copy-to-clipboard. <b>F12</b> toggles it, and the backquote key too unless the page's
/// code uses that key (<see cref="PageUsesBackquote"/>, set by the compiled program). Hidden, it draws nothing and takes no
/// input; shown, it takes the mouse over its window and the keyboard while its filter field has focus.
/// The engine calls <see cref="DrawOverlay"/> in its ImGui pass (not while the docked editor is open: its Console has the
/// same entries, category Gaps) and <see cref="FilterInput"/> for every raw input event.
/// <para>Open at start (screenshots, tests): <c>BDV_CONSOLE=1</c> in the environment, or <c>--console</c> on the command
/// line. Scripted input toggles it too (<c>--input "30:key F12"</c>): F12 is the only injected key it takes.</para>
/// </summary>
public static partial class DevConsole
{
    /// <summary>On for web pages (WebApp) and TS script projects: the toggle keys work.</summary>
    public static bool Enabled;
    /// <summary>The page's code handles the backquote key itself: only F12 toggles.</summary>
    public static bool PageUsesBackquote;
    /// <summary>The page's code handles F12 itself: Shift+F12 toggles (and the backquote, unless the page uses it too).</summary>
    public static bool PageUsesF12;

    private static bool _visible;
    /// <summary>Shown. Opening it releases pointer lock, as opening DevTools does (the page gets <c>pointerlockchange</c>).</summary>
    public static bool Visible
    {
        get => _visible;
        set
        {
            if (value == _visible)
                return;
            _visible = value;
            if (value)
                Opened();
            else
                Closed();
        }
    }

    /// <summary>Show / hide (what F12 does).</summary>
    public static void Toggle() => Visible = !Visible;
}
