namespace BdvEngine;

/// <summary>2026-11-17 (BdvEngine.Core): what runs without a renderer, a window or a sound device — and whether this program is
/// a dedicated server. <see cref="DedicatedServer.Run"/> sets it; BdvEngine's <c>Engine.NoDrawing</c> then refuses meshes,
/// materials and textures (code that would make one does not belong on a server).</summary>
public static class EngineMode
{
    public static bool IsDedicatedServer
    {
        get; internal set;
    }
}

/// <summary>2026-11-17 (BdvEngine.Core): the renderer half's hooks into the scene graph. BdvEngine installs them when it loads
/// (its module initializer, Core/CoreHooks.cs); without BdvEngine (a dedicated server) they stay null and cost nothing.</summary>
internal static class EngineHooks
{
    /// <summary>A node was constructed (the editor records where).</summary>
    internal static Action<SimObject>? NodeCreated;
    /// <summary>A scene rebaked its matrices (the current Camera3D node drives the world's camera).</summary>
    internal static Action<Scene>? AfterRebake;
    /// <summary>The scene tree's frame starts (resource hot-reload polling, the input devices' refresh).</summary>
    internal static Action? TreeFrame;
    /// <summary>The input events since the last frame (the devices are BdvEngine's).</summary>
    internal static Func<List<InputEvent>>? DrainInput;
    /// <summary>The game UI or the editor wants this event (gameplay does not see it).</summary>
    internal static Func<InputEvent, bool>? UiTakes;
    /// <summary>Instance a scene file (scene files carry meshes and materials).</summary>
    internal static Func<string, SimObject>? InstantiateScene;
    /// <summary>[editor-save] a component was swapped in (its saved values come back) / a subtree entered the tree.</summary>
    internal static Action<SimObject>? ComponentAdded, SubtreeEntered;

    /// <summary>A behaviour left its object: removed, or the object unloaded (BdvEngine's <c>BaseBehavior.OnDestroy</c>).</summary>
    internal static Action<IBehavior>? BehaviorDetached;
}

/// <summary>2026-11-17 (BdvEngine.Core): the engine frame's hooks — code that runs once per frame around the game's tick(s),
/// whatever the game does (NetSession.AttachToEngine: receive before the tick, send after it). A window's engine raises them
/// (BdvEngine's <c>Engine.FrameBegin</c> / <c>FrameEnd</c> are these); a dedicated server raises them around its tick.</summary>
public static class EngineFrame
{
    public static event Action? Begin;
    public static event Action? End;
    internal static void RaiseBegin() => Begin?.Invoke();
    internal static void RaiseEnd() => End?.Invoke();
}
