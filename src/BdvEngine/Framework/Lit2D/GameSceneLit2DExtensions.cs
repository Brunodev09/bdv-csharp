using BdvEngine.Lit2D;

namespace BdvEngine;

/// <summary>
/// Lit2D in a <see cref="GameScene"/>: <c>UseLit2D</c> gives the scene a <see cref="Lit2DWorld"/> that draws in the
/// scene's world pass with <c>Cameras.Main</c> as its camera, holds still while the scene is paused and frees its GPU
/// memory when the scene stops.
/// <code>
/// public override void Create()
/// {
///     _lit = this.UseLit2D(atlas, terrain, occluders, draw: DrawCrowd);
///     Cameras.Main.Use2D(zoom: 1.2f);
///     var hero = Add.LitSprite(_lit, "villager").At(1200, 840).WithComponent(new LitLightComponent(_lit, 160f,
///         Color.Orange));
///     Cameras.Main.Follow(hero, lerp: 8f);
/// }
///
/// // right before each render, paused frames too: a big crowd goes straight to the world, nothing allocated
/// private void DrawCrowd(Lit2DWorld lit)
/// {
///     foreach (var npc in _sim.Villagers)
///         lit.Draw(Sprite2D.Standing(npc.Frame, npc.X, npc.Y));
/// }
/// </code>
/// What a frame draws (<see cref="Lit2DWorld.Draw"/>, lights, discs) is gone after its render. Draw it in
/// <c>draw</c> or from a component, not in Update: a paused scene's Update does not run, and its crowd would vanish.
/// Positions are Lit2D's: x right, y down (floor pixels), z up. The camera's (X, Y) is the screen-world point at the
/// view's centre (a floor point minus its height). Sprite-batch drawing of the same frame (an <c>Add.Sprite</c>,
/// <c>Draw.*</c> in <see cref="GameScene.Render2D"/>) lands on top of the lit world, as an overlay.
/// </summary>
public static class GameSceneLit2DExtensions
{
    /// <summary>A lit world for this scene, drawn every frame the scene is drawn. <paramref name="draw"/> runs right
    /// before each render, paused frames too: the frame's own sprites, lights and discs. <paramref name="ownsAssets"/>:
    /// the scene's stop also disposes the atlas, terrain and occluders (false when another scene goes on using them).
    /// </summary>
    public static Lit2DWorld UseLit2D(this GameScene scene, SpriteAtlas2D atlas, Terrain2D terrain,
        Occluders2D occluders, Action<Lit2DWorld>? draw = null, bool ownsAssets = true, int particleCapacity = 16384)
    {
        var world = new Lit2DWorld(atlas, terrain, occluders, particleCapacity);
        scene.AddWorldLayer(() => RenderLayer(scene, world, draw));
        scene.AddCleanup(() =>
        {
            world.Dispose();
            if (!ownsAssets)
                return;
            occluders.Dispose();
            terrain.Dispose();
            atlas.Dispose();
        });
        return world;
    }

    /// <summary>Copies <c>Cameras.Main</c> (centre, zoom and this frame's shake) into
    /// <see cref="Lit2DWorld.Camera"/>, the zoom in framebuffer pixels as Lit2D counts them. The world layer does this
    /// before each render; call it yourself to pick (<see cref="Lit2DWorld.ScreenToFloor"/>) in Update.</summary>
    public static void SyncCamera(this Lit2DWorld world, GameScene scene)
    {
        var camera = scene.Cameras.Main.Camera;
        int viewWidth = scene.ViewportWidth;
        bool sized = Gfx.FramebufferWidth > 0 && viewWidth > 0;
        float framebufferScale = sized ? Gfx.FramebufferWidth / (float)viewWidth : 1f;
        world.Camera = new Camera2D(camera.X, camera.Y, camera.Zoom * framebufferScale);
    }

    // A paused scene renders with a zero step: particles and weather hold still, the picture stays.
    private static void RenderLayer(GameScene scene, Lit2DWorld world, Action<Lit2DWorld>? draw)
    {
        if (!Gfx.HasGpu)
            return;
        draw?.Invoke(world);
        world.SyncCamera(scene);
        float dt = scene.State == SceneState.Active ? (float)Time.Delta : 0f;
        world.Render(dt);
    }
}
