using BdvEngine.Gui;

namespace BdvEngine;

/// <summary>
/// A scene's <c>Ui</c>: its own screen UI, a <see cref="Gui.Root"/> made on first use (with the default font). Scenes
/// draw their UI bottom to top; the pointer reaches the topmost UI under it first. Stopping the scene clears it.
/// <code>
/// var panel = Ui.Add(new Panel(16, 16, 280, 120).WithBackground(new Color(18, 22, 32, 230)));
/// panel.Add(new Label(14, 10, "THE FLAME 88 / 100").WithScale(0.4f));
/// Ui.Css(".hud-bar { color: #ffd27a; }");
/// </code>
/// </summary>
public sealed class SceneUi
{
    private readonly World _world;
    private Root? _root;

    internal SceneUi(World world) => _world = world;

    /// <summary>The scene's UI root (made now if it was not).</summary>
    public Root Root => _root ??= MakeRoot();

    /// <summary>Has the scene made any UI?</summary>
    public bool HasRoot => _root != null;

    /// <summary>Add <paramref name="element"/> to the UI on <paramref name="layer"/> (HUD by default).</summary>
    public T Add<T>(T element, UiLayer layer = UiLayer.HUD)
        where T : Element
        => Root.Add(element, layer);

    /// <summary>Take <paramref name="element"/> out of the UI.</summary>
    public void Remove(Element element) => Root.Remove(element);

    /// <summary>Add CSS rules for the styled widgets of this UI.</summary>
    public SceneUi Css(string css)
    {
        Root.Css(css);
        return this;
    }

    /// <summary>Is the pointer over this UI (or is it dragging)?</summary>
    internal bool WantsPointer => _root?.WantsPointer ?? false;

    internal void Update(float dt, bool keyboardBlocked, bool pointerBlocked)
    {
        if (_root == null)
            return;
        _root.KeysBlocked = keyboardBlocked;
        _root.PointerBlocked = pointerBlocked;
        _root.Update(_world, dt);
    }

    internal void Render() => _root?.Render(_world);

    /// <summary>The scene stopped: its UI goes (the next use makes a fresh root).</summary>
    internal void Clear() => _root = null;

    private static Root MakeRoot()
    {
        var font = FontManager.TryGet("default", out var loaded) ? loaded : Font.LoadDefault();
        return new Root().WithFont(font);
    }
}
