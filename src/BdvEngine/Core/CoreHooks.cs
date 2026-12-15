using System.Runtime.CompilerServices;

namespace BdvEngine;

/// <summary>2026-11-17: BdvEngine's half of the scene graph. The graph itself is BdvEngine.Core (no renderer); when this assembly
/// loads it hooks the renderer's parts in — the editor's creation sites, the Camera3D node, the action map's event matcher —
/// and the legacy 2D draw walk is an extension (<c>scene.Render(shader)</c> reads as before).</summary>
public static class CoreHooks
{
    /// <summary>[editor-save] A component or material was constructed: the editor records the line of code that made it
    /// (the BdvEngine.Editor plugin installs this; null = nothing tracks creation sites).</summary>
    public static Action<object>? TrackObject;

    [ModuleInitializer]
    internal static void Install()
    {
        EngineHooks.BehaviorDetached = behavior => (behavior as BaseBehavior)?.NotifyDetached();
        EngineHooks.AfterRebake = scene =>
        {
            if (scene.World != null && Camera3D.CurrentCamera is { } cam && cam.IsAttached && cam.Node.IsInsideTree && ReferenceEquals(cam.Node.Scene, scene))
                cam.ApplyTo(scene.World.Camera);
        };
        InputEvent.Matcher = Input.EventMatches;
        EngineHooks.TreeFrame = () => { Resources.PollChanges(); Input.Refresh(); };
        EngineHooks.DrainInput = Input.DrainEvents;
        EngineHooks.UiTakes = e => e is InputEventMouseButton or InputEventMouseMotion or InputEventScroll
            ? InputManager.UiWantsMouse
            : e is InputEventKey or InputEventText && InputManager.UiWantsKeyboard;
        EngineHooks.InstantiateScene = path => PackedScene.Load(path).Instantiate();
        // the opt-in plugins this game ships (BdvEngine.WebCompat, BdvEngine.Editor) put their hooks in last
        EnginePlugins.LoadInstalled();
    }

    /// <summary>The legacy 2D draw walk (sprites): every component and behaviour that draws itself, then the children.</summary>
    public static void Render(this SimObject o, Shader shader)
    {
        var cs = o.Components;
        for (int i = 0; i < cs.Count; i++)
        if (cs[i] is IRenderComponent r)
            r.Render(shader);
        var bs = o.Behaviors;
        for (int i = 0; i < bs.Count; i++)
        if (bs[i] is IRenderComponent r)
            r.Render(shader);
        var ch = o.Children;
        for (int i = 0; i < ch.Count; i++)
            ch[i].Render(shader);
    }

    public static void Render(this Scene scene, Shader shader) => scene.Root.Render(shader);
}
