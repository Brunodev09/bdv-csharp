using System.Numerics;
using System.Text.Json.Nodes;

namespace BdvEngine.Dev;

/// <summary>
/// [rewind] What Rewind does for a game that has no <see cref="IRewindGame"/> of its own: any BdvEngine game records
/// and comments with no code of its own (2026-12-11). Freeze: the engine's game clock (<see cref="Time.Paused"/>: no
/// game ticks, no page frames) with the cursor given back. Picking, in front-to-back order: the page's UI element under
/// the cursor (a web game's DOM), the three.js scenes the frame rendered (both through the web plugin: <see
/// cref="IRewindWeb"/>), the native world (<see cref="WorldRendering"/> mesh bounds); a click on none of them is still
/// a comment at that point of the screen. No game state: "Open in game" (restore / replay) needs the game's own hook.
/// </summary>
internal sealed class GenericRewindGame : IRewindGame
{
    public string Name => Rewind.GameName.Length > 0 ? Rewind.GameName : Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "game");
    public bool Ready => Engine.FramesRendered > 30;
    public JsonNode? Snapshot() => null;
    public void Restore(string json, Action? done) => throw new NotSupportedException("this game has no Rewind state hook (IRewindGame)");

    private bool _frozen, _wasPaused, _wasLocked;

    public void Freeze(bool on)
    {
        if (on == _frozen)
            return;
        _frozen = on;
        if (on)
        {
            _wasPaused = Time.Paused;
            _wasLocked = InputManager.CursorLocked;
            Time.Paused = true;
            if (_wasLocked)
                InputManager.CursorLocked = false;   // (a free cursor to click the world with)
        }
        else
        {
            Time.Paused = _wasPaused;
            if (_wasLocked)
                InputManager.CursorLocked = true;
        }
    }


    // ── the view: the main three.js render of the frame, else the native world's camera ──

    private static World? NativeWorld()
    {
        var w = Engine.Current?.World;
        return w != null && w.Scene.Root.Children.Count > 0 ? w : null;
    }

    public bool ViewProj(out Matrix4x4 vp, out Vector3 camPos, out Vector3 camFwd)
    {
        vp = default;
        camPos = camFwd = default;
        if (WebHooks.Rewind is { } web && web.ThreeViewProj(out vp, out camPos, out camFwd))
            return true;
        if (NativeWorld() is { } w)
        {
            var c = w.Camera;
            vp = c.ViewMatrix * c.ProjectionMatrix((int)Math.Max(1, Rewind.WindowW), (int)Math.Max(1, Rewind.WindowH));
            camPos = c.Position;
            var f = c.Target - c.Position;
            camFwd = f.LengthSquared() > 0 ? Vector3.Normalize(f) : Vector3.UnitZ;
            return true;
        }
        return false;
    }

    // ── picking ──

    /// <summary>The native world along a ray (the game hook's form; the generic path picks through <see cref="PickScreen"/>).</summary>
    public RewindPick Pick(Vector3 o, Vector3 d) => PickWorld(o, d) ?? new RewindPick();

    /// <summary>What is under window point (<paramref name="x"/>, <paramref name="y"/>) of a <paramref name="w"/>×<paramref name="h"/> window (points).</summary>
    public RewindPick PickScreen(float x, float y, float w, float h)
    {
        var web = WebHooks.Rewind;
        RewindPick? page = null;
        bool pageIsCanvas = false;
        if (web != null)
            page = web.PickPage(x, y, out pageIsCanvas);
        if (page != null && !pageIsCanvas)
            return page;
        if (web?.PickThree(x / w * 2 - 1, 1 - y / h * 2) is { } three)
            return three;
        if (NativeWorld() is { } world)
        {
            var ray = world.Camera.ScreenRay(x, y, (int)w, (int)h);
            if (PickWorld(ray.Origin, ray.Direction) is { } p)
                return p;
        }
        // the game's canvas counts only when nothing drawn on it was hit
        if (page != null)
            return page;
        return new RewindPick { What = "screen" };
    }

    private static RewindPick? PickWorld(Vector3 o, Vector3 d)
    {
        if (NativeWorld() is not { } w)
            return null;
        var hit = w.Pick(new Ray(o, Vector3.Normalize(d)), out float t);
        if (hit == null)
            return null;
        var r = new RewindPick { Point = o + Vector3.Normalize(d) * t, Distance = t, What = hit.Name, Id = $"#{hit.Id}" };
        r.Extra["view"] = "world";
        var path = new List<string>();
        for (var p = hit; p != null && path.Count < 8; p = p.Parent)
            path.Insert(0, string.IsNullOrEmpty(p.Name) ? $"#{p.Id}" : p.Name);
        r.Extra["path"] = string.Join("/", path);
        return r;
    }

    // ── facts ──

    public JsonObject Describe()
    {
        var o = new JsonObject
        {
            ["game"] = Name,
            ["hook"] = "none (generic: no state, so no Open in game)",
            ["args"] = new JsonArray(Environment.GetCommandLineArgs().Skip(1).Select(a => (JsonNode?)a).ToArray()),
            ["engineFrame"] = Engine.FramesRendered,
            ["gameTime"] = Math.Round(Time.Total, 2),
            ["timeScale"] = Time.Scale,
            ["cursorLocked"] = _frozen ? _wasLocked : InputManager.CursorLocked,
        };
        var views = WebHooks.Rewind?.ThreeViews();
        if (views is { Count: > 0 })
            o["three"] = views;
        if (NativeWorld() is { } w)
        {
            int n = 0;
            void Walk(SimObject s)
            {
                foreach (var ch in s.Children)
                {
                    if (++n > 200000)
                        return;
                    Walk(ch);
                }
            }
            Walk(w.Scene.Root);
            o["world"] = new JsonObject { ["objects"] = n, ["camera"] = Rewind.V(w.Camera.Position), ["target"] = Rewind.V(w.Camera.Target) };
        }
        if (WebHooks.Rewind?.Page() is { } page)
            o["page"] = page;
        bool threeShown = views is { Count: > 0 };
        o["view"] = threeShown ? "three" : o["world"] != null ? "world" : o["page"] != null ? "page" : "screen";
        return o;
    }
}

/// <summary>
/// [rewind] The generic picker's page and three.js half, which the web plugin provides (WebCompat: Dev/RewindWeb.cs,
/// set as <see cref="WebHooks.Rewind"/>). Without the plugin only the native world is picked.
/// </summary>
internal interface IRewindWeb
{
    /// <summary>Rewind turned on: capture the frame's three.js renders from now on.</summary>
    void Start();

    /// <summary>The camera of the frame's main three.js render (false: none rendered lately).</summary>
    bool ThreeViewProj(out Matrix4x4 vp, out Vector3 camPos, out Vector3 camFwd);

    /// <summary>
    /// The page's UI element at a window point (null: none, or the page itself). <paramref name="backdrop"/>: it is the
    /// game's canvas, which counts only when nothing drawn on it is under the cursor.
    /// </summary>
    RewindPick? PickPage(float x, float y, out bool backdrop);

    /// <summary>The three.js scenes along the ray through normalised device point (nx, ny), the front scene
    /// first.</summary>
    RewindPick? PickThree(float nx, float ny);

    /// <summary>The frame's three.js views (Describe's "three").</summary>
    JsonArray ThreeViews();

    /// <summary>The page's title and focused element (null: no page).</summary>
    JsonObject? Page();
}
