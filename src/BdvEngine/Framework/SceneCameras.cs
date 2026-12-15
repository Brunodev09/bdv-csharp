using System.Numerics;

namespace BdvEngine;

/// <summary>A scene's <c>Cameras</c>: <see cref="Main"/>, the world's camera.</summary>
public sealed class SceneCameras
{
    internal SceneCameras(Camera camera) => Main = new SceneCamera(camera);

    /// <summary>The world's camera, with follow, shake, zoom and fade.</summary>
    public SceneCamera Main
    {
        get;
    }

    internal void BeginFrame() => Main.RemoveShake();

    internal void EndFrame(float dt) => Main.Advance(dt);

    internal void DrawFade(int viewportWidth, int viewportHeight) => Main.DrawFade(viewportWidth, viewportHeight);

    internal void Release() => Main.Release();
}

/// <summary>
/// The world's <see cref="BdvEngine.Camera"/> as a scene drives it:
/// <code>
/// Cameras.Main.LookAt(pos: (2, 4, 8), target: (0, 2, -12));   // 3D
/// Cameras.Main.Use2D(zoom: 2f);                                 // 2D: world (0, 0) at the screen centre
/// Cameras.Main.Follow(hero, lerp: 8f);
/// Cameras.Main.Shake(duration: 0.25f, intensity: 0.3f);
/// Cameras.Main.FadeOut(0.5f, Color.Black, () => Scenes.Start&lt;NextScene&gt;());
/// </code>
/// Every scene's <c>Cameras.Main</c> drives the same camera; what one scene started (a follow, a shake, a fade) ends
/// when that scene stops. Distances are world units (metres in 3D, pixels at zoom 1 in 2D).
/// </summary>
public sealed class SceneCamera
{
    private readonly Random _shakeRandom = new(7);
    private SimObject? _followTarget;
    private float _followLerp;
    private float _shakeTimeLeft;
    private float _shakeDuration;
    private float _shakeIntensity;
    private Vector3 _appliedShake;
    private float _zoomFrom;
    private float _zoomTo;
    private float _zoomTime;
    private float _zoomDuration;
    private float _fieldOfViewAtZoom1;
    private Color _fadeColor = Color.Black;
    private float _fadeAlpha;
    private float _fadeFrom;
    private float _fadeTo;
    private float _fadeTime;
    private float _fadeDuration;
    private Action? _fadeDone;

    internal SceneCamera(Camera camera) => Camera = camera;

    /// <summary>The engine camera itself (projection, layers, controls).</summary>
    public Camera Camera
    {
        get;
    }

    /// <summary>Place a 3D camera at <paramref name="pos"/> looking at <paramref name="target"/>.</summary>
    public SceneCamera LookAt((float X, float Y, float Z) pos, (float X, float Y, float Z) target)
        => LookAt(new Vector3(pos.X, pos.Y, pos.Z), new Vector3(target.X, target.Y, target.Z));

    /// <summary>Place a 3D camera at <paramref name="pos"/> looking at <paramref name="target"/>.</summary>
    public SceneCamera LookAt(Vector3 pos, Vector3 target)
    {
        Camera.Position = pos;
        Camera.Target = target;
        return this;
    }

    /// <summary>A perspective (3D) camera with a vertical field of view of <paramref name="fovDegrees"/>.</summary>
    public SceneCamera Use3D(float fovDegrees = 60f, float near = 0.3f, float far = 500f)
    {
        Camera.Perspective(fovDegrees, near, far);
        return this;
    }

    /// <summary>A 2D (orthographic) camera: <paramref name="zoom"/> screen pixels per world unit, centred on
    /// <see cref="CenterOn"/>'s point (world 0, 0 until then).</summary>
    public SceneCamera Use2D(float zoom = 1f)
    {
        Camera.Orthographic();
        Camera.Zoom = zoom;
        return this;
    }

    /// <summary>Centre a 2D camera on a world point.</summary>
    public SceneCamera CenterOn(float x, float y)
    {
        Camera.X = x;
        Camera.Y = y;
        return this;
    }

    /// <summary>Keep <paramref name="target"/> in view: a 2D camera centres on it, a 3D camera moves keeping its offset
    /// to its target. <paramref name="lerp"/> 0 snaps; higher values ease (about 1/lerp seconds to catch up).</summary>
    public SceneCamera Follow(SimObject target, float lerp = 0f)
    {
        _followTarget = target;
        _followLerp = lerp;
        return this;
    }

    public SceneCamera StopFollow()
    {
        _followTarget = null;
        return this;
    }

    /// <summary>Shake for <paramref name="duration"/> seconds by up to <paramref name="intensity"/> world units, fading
    /// out.</summary>
    public SceneCamera Shake(float duration, float intensity)
    {
        _shakeDuration = MathF.Max(0.0001f, duration);
        _shakeTimeLeft = _shakeDuration;
        _shakeIntensity = intensity;
        return this;
    }

    /// <summary>Zoom to <paramref name="zoom"/> over <paramref name="duration"/> seconds: a 2D camera's
    /// <see cref="Camera.Zoom"/>; a 3D camera narrows its field of view by that factor.</summary>
    public SceneCamera ZoomTo(float zoom, float duration = 0.3f)
    {
        bool perspective = Camera.Mode == ProjectionMode.Perspective;
        if (perspective && _zoomDuration == 0)
            _fieldOfViewAtZoom1 = Camera.FieldOfView * CurrentZoom();
        _zoomFrom = CurrentZoom();
        _zoomTo = MathF.Max(0.0001f, zoom);
        _zoomTime = 0;
        _zoomDuration = MathF.Max(0.0001f, duration);
        return this;
    }

    /// <summary>Fade the scene in from <paramref name="color"/> (default black) over <paramref name="duration"/>
    /// seconds; <paramref name="done"/> runs at the end.</summary>
    public SceneCamera FadeIn(float duration = 0.5f, Color? color = null, Action? done = null)
        => StartFade(1f, 0f, duration, color, done);

    /// <summary>Fade the scene out to <paramref name="color"/> (default black) over <paramref name="duration"/>
    /// seconds; <paramref name="done"/> runs at the end (a good moment to switch scenes).</summary>
    public SceneCamera FadeOut(float duration = 0.5f, Color? color = null, Action? done = null)
        => StartFade(0f, 1f, duration, color, done);

    /// <summary>A flash: the screen goes <paramref name="color"/> (default white) at once and clears over
    /// <paramref name="duration"/> seconds (a hit, a lightning strike).</summary>
    public SceneCamera Flash(float duration = 0.15f, Color? color = null)
        => StartFade(1f, 0f, duration, color ?? Color.White, done: null);

    /// <summary>Is a shake running?</summary>
    public bool IsShaking => _shakeTimeLeft > 0;

    private SceneCamera StartFade(float from, float to, float duration, Color? color, Action? done)
    {
        _fadeColor = color ?? Color.Black;
        _fadeFrom = from;
        _fadeTo = to;
        _fadeAlpha = from;
        _fadeTime = 0;
        _fadeDuration = MathF.Max(0.0001f, duration);
        _fadeDone = done;
        return this;
    }

    private float CurrentZoom()
    {
        if (Camera.Mode != ProjectionMode.Perspective)
            return Camera.Zoom;
        bool zoomedBefore = _fieldOfViewAtZoom1 > 0;
        return zoomedBefore ? _fieldOfViewAtZoom1 / Camera.FieldOfView : 1f;
    }

    // ── per frame (SceneManager) ──

    /// <summary>Take last frame's shake offset back out, so the game's own camera code sees the real camera.</summary>
    internal void RemoveShake()
    {
        if (_appliedShake == Vector3.Zero)
            return;
        Offset(-_appliedShake);
        _appliedShake = Vector3.Zero;
    }

    internal void Advance(float dt)
    {
        AdvanceFollow(dt);
        AdvanceZoom(dt);
        AdvanceFade(dt);
        AdvanceShake(dt);
    }

    private void AdvanceFollow(float dt)
    {
        if (_followTarget == null)
            return;
        if (_followTarget.IsFreed)
        {
            _followTarget = null;
            return;
        }
        var goal = _followTarget.WorldMatrix.Translation;
        float blend = _followLerp <= 0 ? 1f : 1f - MathF.Exp(-_followLerp * dt);
        if (Camera.Mode == ProjectionMode.Orthographic)
        {
            Camera.X += (goal.X - Camera.X) * blend;
            Camera.Y += (goal.Y - Camera.Y) * blend;
            return;
        }
        var offset = Camera.Position - Camera.Target;
        Camera.Target += (goal - Camera.Target) * blend;
        Camera.Position = Camera.Target + offset;
    }

    private void AdvanceZoom(float dt)
    {
        if (_zoomDuration == 0)
            return;
        _zoomTime += dt;
        float progress = MathF.Min(1f, _zoomTime / _zoomDuration);
        float zoom = _zoomFrom + (_zoomTo - _zoomFrom) * Gui.Easing.Apply(Gui.Ease.InOutQuad, progress);
        if (Camera.Mode == ProjectionMode.Perspective)
            Camera.FieldOfView = _fieldOfViewAtZoom1 / zoom;
        else
            Camera.Zoom = zoom;
        if (progress >= 1f)
            _zoomDuration = 0;
    }

    private void AdvanceFade(float dt)
    {
        if (_fadeDuration == 0)
            return;
        _fadeTime += dt;
        float progress = MathF.Min(1f, _fadeTime / _fadeDuration);
        _fadeAlpha = _fadeFrom + (_fadeTo - _fadeFrom) * progress;
        if (progress < 1f)
            return;
        _fadeDuration = 0;
        var done = _fadeDone;
        _fadeDone = null;
        done?.Invoke();
    }

    private void AdvanceShake(float dt)
    {
        if (_shakeTimeLeft <= 0)
            return;
        _shakeTimeLeft = MathF.Max(0, _shakeTimeLeft - dt);
        float strength = _shakeIntensity * (_shakeTimeLeft / _shakeDuration);
        var shake = new Vector3(NextSigned(), NextSigned(), NextSigned()) * strength;
        if (Camera.Mode == ProjectionMode.Orthographic)
            shake.Z = 0;
        Offset(shake);
        _appliedShake = shake;
    }

    private float NextSigned() => (float)(_shakeRandom.NextDouble() * 2 - 1);

    private void Offset(Vector3 offset)
    {
        if (Camera.Mode == ProjectionMode.Orthographic)
        {
            Camera.X += offset.X;
            Camera.Y += offset.Y;
            return;
        }
        Camera.Position += offset;
        Camera.Target += offset;
    }

    internal void DrawFade(int viewportWidth, int viewportHeight)
    {
        if (_fadeAlpha <= 0)
            return;
        byte alpha = (byte)Math.Clamp(_fadeAlpha * _fadeColor.A, 0, 255);
        var color = new Color(_fadeColor.R, _fadeColor.G, _fadeColor.B, alpha);
        Draw.Rect(0, 0, viewportWidth, viewportHeight, color);
    }

    /// <summary>The scene stopped: its follow, shake, zoom and fade end (the camera keeps where it is, without the
    /// shake offset).</summary>
    internal void Release()
    {
        RemoveShake();
        _shakeTimeLeft = 0;
        _followTarget = null;
        _zoomDuration = 0;
        _fadeDuration = 0;
        _fadeAlpha = 0;
        _fadeDone = null;
    }
}
