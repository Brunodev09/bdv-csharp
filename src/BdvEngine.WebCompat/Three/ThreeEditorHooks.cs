namespace BdvEngine.Three;

/// <summary>
/// [editor] What the docked editor's three.js bridge (Editor/Web/ThreeBridge.cs) sees of a page's rendering: every
/// <see cref="WebGLRenderer.render"/> call of the latest frame that rendered — the scene, the camera, the renderer and where
/// it drew (the window / its own canvas, or a render target). Off unless the bridge is open: then the only cost is one
/// static bool test per render call. The Scene panel lists these scenes; picks and gizmos go through these cameras.
/// </summary>
public static class ThreeEditorHooks
{
    /// <summary>Record render calls (set by the editor bridge while a web page runs in the editor).</summary>
    public static bool Enabled;

    /// <summary>One <c>renderer.render(scene, camera)</c>.</summary>
    /// <param name="Target">The render target it drew into (null: the renderer's drawing buffer — the window or its canvas).</param>
    public readonly record struct RenderCall(WebGLRenderer Renderer, Object3D Scene, Camera Camera, WebGLRenderTarget? Target, int Frame);

    private static readonly List<RenderCall> _calls = new();
    private static int _frame = int.MinValue;

    /// <summary>The render calls of the latest frame that rendered anything (kept while the page is paused).</summary>
    public static IReadOnlyList<RenderCall> Calls => _calls;
    /// <summary>The engine frame those calls belong to.</summary>
    public static int Frame => _frame;

    internal static void OnRender(WebGLRenderer r, Object3D scene, Camera camera, WebGLRenderTarget? target)
    {
        int f = Engine.FramesRendered;
        if (f != _frame)
        {
            _frame = f;
            _calls.Clear();
        }
        if (_calls.Count < 256)
            _calls.Add(new RenderCall(r, scene, camera, target, f));
    }

    /// <summary>Forget everything (the bridge closed, a run ended).</summary>
    public static void Clear()
    {
        _calls.Clear();
        _frame = int.MinValue;
    }
}
