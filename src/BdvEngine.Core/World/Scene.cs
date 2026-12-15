namespace BdvEngine;

public sealed class Scene
{
    public SimObject Root
    {
        get;
    }

    /// <summary>
    /// Camera-space layer (the first-person "viewmodel" pattern). Children of this node are
    /// positioned relative to the camera (camera looks down -Z, +X right, +Y up), drawn after the
    /// world with the depth buffer cleared and their own field of view
    /// (<see cref="Camera.OverlayFov"/>) — so held weapons and arms never clip into walls and don't
    /// distort with the world FOV. They are lit by the same scene lights at their real position.
    /// </summary>
    public SimObject Overlay
    {
        get;
    }
    public bool IsLoaded => Root.IsLoaded;

    /// <summary>Godot's SceneTree for this graph: pause, groups, deferred calls, physics step, input events,
    /// scene changes (AGENTS.md "Making a game").</summary>
    public SceneTree Tree
    {
        get;
    }

    /// <summary>The world this scene belongs to (set by <see cref="BdvEngine.World"/>); null for a bare Scene.</summary>
    public World? World
    {
        get; internal set;
    }

    public Scene()
    {
        Root = new SimObject(0, "__root__", this);
        Overlay = new SimObject(-1, "__overlay__", this);
        Tree = new SceneTree(this);
        Root.MarkTreeRoot(this);
        Overlay.MarkTreeRoot(this);
    }

    /// <summary>Add an object to the camera-space overlay layer (see <see cref="Overlay"/>).</summary>
    public void AddOverlay(SimObject obj) => Overlay.AddChild(obj);

    public void AddObject(SimObject obj) => Root.AddChild(obj);
    public void RemoveObject(SimObject obj) => Root.RemoveChild(obj);
    public SimObject? GetObjectByName(string name) => Root.GetObjectByName(name);
    public void Load()
    {
        Root.Load();
        Overlay.Load();
    }

    /// <summary>One frame of the tree: input events, fixed physics ticks, the update walk (components, behaviors,
    /// scripts' Process — honouring pause and process modes), timers, deferred calls, queued frees.</summary>
    public void Update(double deltaTime)
    {
        Tree.BeginFrame(deltaTime);
        Tree.PhysicsTicks(deltaTime);
        Tree.BeforeProcess(deltaTime);
        bool paused = Tree.Paused;
        Root.UpdateWalk(deltaTime, paused, ProcessMode.Pausable);
        Overlay.UpdateWalk(deltaTime, paused, ProcessMode.Pausable);
        Tree.EndFrame(deltaTime);
    }

    public void RebakeMatrices()
    {
        Root.RebakeMatrices();
        Overlay.RebakeMatrices();
        // A camera node follows its target with this frame's final transforms (BdvEngine's Camera3D hooks this).
        EngineHooks.AfterRebake?.Invoke(this);
    }
}
