using BdvEngine;
using BdvEngine.Gui;

namespace HexStrategyGameApp;

/// <summary>
/// Re-paints a <see cref="Panel"/>'s <see cref="Panel.Background"/> from a
/// callback every frame. Useful for "live" swatches whose color tracks
/// external state — e.g., a sidebar realm row whose color must follow the
/// civ's evolving Color array (corruption darkens it, alignment shifts hue).
/// </summary>
public sealed class LiveBackgroundBehavior : IElementBehavior
{
    private readonly System.Func<Color?> _getter;
    public LiveBackgroundBehavior(System.Func<Color?> getter) { _getter = getter; }
    public void Update(Context ctx, Element owner)
    {
        if (owner is Panel p) p.Background = _getter();
    }
}
