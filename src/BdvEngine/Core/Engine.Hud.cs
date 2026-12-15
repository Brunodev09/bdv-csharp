// [wyrdmark-ui] Engine.Hud: a screen-space pass for code that is not the Game class. A game's modules (a HUD, the menus, a
// minimap) draw their Gui Roots here every frame without the Game subclass calling them — the drawing twin of
// Engine.FrameBegin / FrameEnd (their update hooks). Raised right after Game.OnHud, in the same screen projection, on
// both backends, in the window and in offscreen / --shot runs. Handlers must not throw.
namespace BdvEngine;

public sealed partial class Engine
{
    /// <summary>[wyrdmark-ui] Raised every rendered frame right after <see cref="Game.OnHud"/> (screen-space overlay, display
    /// space, never post-processed): draw module UIs here (<c>root.Render(world)</c>). Subscribers run in subscription order.</summary>
    public static event Action? Hud { add { if (value != null) _hud.Add(value); } remove { if (value != null) _hud.Remove(value); } }
    private static readonly List<Action> _hud = new();

    private static void RaiseHud()
    {
        for (int i = 0; i < _hud.Count; i++)
        {
            try
            {
                _hud[i]();
            }
            catch (Exception e) { Console.Error.WriteLine("[engine] Hud handler: " + e.Message); }
        }
    }
}
