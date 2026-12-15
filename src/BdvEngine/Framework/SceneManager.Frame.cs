namespace BdvEngine;

// The frame: the engine's game callbacks (Framework/BdvGame.cs, SceneHostGame) arrive here and go to the running
// scenes in order — input and UI top to bottom, updates and drawing bottom to top.
public sealed partial class SceneManager
{
    internal void SetViewport(int width, int height)
    {
        ViewportWidth = width;
        ViewportHeight = height;
    }

    /// <summary>One frame: removals the event listeners left over, input and UI top to bottom (a scene that takes the
    /// input, or whose UI is under the pointer, keeps it from the scenes below), then each active scene's timers,
    /// tweens, <see cref="GameScene.Update"/> and camera, bottom to top.</summary>
    public void Update(float dt)
    {
        SceneEvents.RemoveFinishedListeners();
        _callbackDepth++;
        try
        {
            RouteInputAndUi(dt);
            for (int i = 0; i < _running.Count; i++)
                UpdateScene(_running[i], dt);
        }
        finally
        {
            _callbackDepth--;
        }
        RunQueued();
    }

    /// <summary>One fixed physics tick for every active scene, bottom to top.</summary>
    public void FixedUpdate(float fixedDt)
    {
        _callbackDepth++;
        try
        {
            for (int i = 0; i < _running.Count; i++)
            {
                var scene = _running[i];
                if (scene.State != SceneState.Active)
                    continue;
                var previous = EnterCallback(scene);
                try
                {
                    scene.FixedUpdate(fixedDt);
                }
                finally
                {
                    ExitCallback(previous);
                }
            }
        }
        finally
        {
            _callbackDepth--;
        }
        RunQueued();
    }

    private void RouteInputAndUi(float dt)
    {
        bool keyboardTaken = false;
        bool pointerTaken = false;
        for (int i = _running.Count - 1; i >= 0; i--)
        {
            var scene = _running[i];
            bool receivesInput = scene.State == SceneState.Active;
            scene.Input.SetBlocked(keyboard: keyboardTaken || !receivesInput, pointer: pointerTaken || !receivesInput);
            if (!receivesInput)
                continue;
            // a button's click handler runs in here: a Scenes.Start it calls comes from this scene
            var previous = EnterCallback(scene);
            try
            {
                scene.Ui.Update(dt, keyboardBlocked: keyboardTaken, pointerBlocked: pointerTaken);
            }
            finally
            {
                ExitCallback(previous);
            }
            if (scene.Ui.WantsPointer)
                pointerTaken = true;
            if (scene.CapturesInput)
            {
                keyboardTaken = true;
                pointerTaken = true;
            }
        }
    }

    private void UpdateScene(GameScene scene, float dt)
    {
        if (scene.State != SceneState.Active)
            return;
        var previous = EnterCallback(scene);
        try
        {
            scene.Cameras.BeginFrame();
            scene.Timers.Advance(dt);
            scene.Tweens.Advance(dt);
            scene.Update(dt);
            scene.Cameras.EndFrame(dt);
        }
        finally
        {
            ExitCallback(previous);
        }
    }

    /// <summary>The camera-projection pass, bottom to top: in a 2D (orthographic) camera each drawn scene's sprites
    /// (its objects' <see cref="IRenderComponent"/>s), then its world layers (<see cref="GameScene.AddWorldLayer"/>),
    /// then its <see cref="GameScene.Render2D"/>.</summary>
    internal void Render2D(Shader shader)
    {
        bool spriteCamera = _world.Camera.Mode == ProjectionMode.Orthographic;
        for (int i = 0; i < _running.Count; i++)
        {
            var scene = _running[i];
            if (!IsDrawn(scene))
                continue;
            if (spriteCamera)
                scene.Root.Render(shader);
            scene.DrawWorldLayers();
            scene.Render2D();
        }
    }

    /// <summary>The screen pass, bottom to top: each drawn scene's UI, its <see cref="GameScene.RenderHud"/>, then its
    /// camera fade over all of that.</summary>
    internal void RenderHud()
    {
        for (int i = 0; i < _running.Count; i++)
        {
            var scene = _running[i];
            if (!IsDrawn(scene))
                continue;
            scene.Ui.Render();
            scene.RenderHud();
            scene.DrawHudLayers();
            scene.Cameras.DrawFade(ViewportWidth, ViewportHeight);
        }
    }

    internal void Resize(int width, int height)
    {
        SetViewport(width, height);
        for (int i = 0; i < _running.Count; i++)
        {
            var scene = _running[i];
            RunCallback(scene, () => scene.OnResize(width, height));
        }
        RunQueued();
    }

    private static bool IsDrawn(GameScene scene) => scene.State is SceneState.Active or SceneState.Paused;
}
