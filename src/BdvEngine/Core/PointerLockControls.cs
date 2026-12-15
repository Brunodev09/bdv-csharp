using System;
using System.Numerics;

namespace BdvEngine;

/// <summary>
/// Three.js-style first-person look: click to lock the cursor, move the mouse to look, Escape to
/// release. The controls own the view direction (<see cref="Yaw"/>/<see cref="Pitch"/>) and put the
/// camera at <see cref="Position"/>; the game owns movement and collision.
///
/// <code>
/// var look = new PointerLockControls(eye: new Vector3(0, 1.7f, 5));
/// w.Camera.AddControls(look);
/// // update — move with the flat basis, then hand the controls the new eye position:
/// var wish = look.FlatForward * fwd + look.FlatRight * strafe;
/// cc.Move(wish * 4.5f, dt);
/// look.Position = player.Transform.Position + new Vector3(0, 1.65f, 0);
/// </code>
///
/// <para>Controls run after the game update, so the camera shows this frame's position. When the
/// cursor can't be locked (some remote/embedded displays), <see cref="DragToLook"/> keeps the
/// sketch usable by looking while the right mouse button is held.</para>
/// </summary>
public sealed class PointerLockControls : ICameraController
{
    /// <summary>Eye position the camera is placed at each frame.</summary>
    public Vector3 Position;
    /// <summary>Radians; 0 looks down -Z, positive turns left (counter-clockwise from above).</summary>
    public float Yaw;
    /// <summary>Radians; positive looks up. Clamped to <see cref="MinPitch"/>..<see cref="MaxPitch"/>.</summary>
    public float Pitch;
    /// <summary>Radians per pixel of mouse motion.</summary>
    public float Sensitivity = 0.0022f;
    public float MinPitch = -1.5f, MaxPitch = 1.5f;
    /// <summary>Left click locks the cursor when it isn't locked (and no UI owns the mouse).</summary>
    public bool ClickToLock = true;
    /// <summary>Escape releases the cursor.</summary>
    public bool EscapeUnlocks = true;
    /// <summary>Look while the right button is held even when the cursor isn't locked.</summary>
    public bool DragToLook = true;
    /// <summary>Arrow keys turn the view (radians per second); 0 disables.</summary>
    public float KeyTurnSpeed = 1.8f;
    /// <summary>Set false to freeze look input (menus, cutscenes) without detaching the controls.</summary>
    public bool Enabled = true;

    /// <summary>Fires when the lock state changes (true = locked). Pause menus listen to this.</summary>
    public event Action<bool>? LockChanged;

    public PointerLockControls(Vector3? eye = null, float yaw = 0f, float pitch = 0f)
    {
        Position = eye ?? new Vector3(0, 1.7f, 0);
        Yaw = yaw;
        Pitch = pitch;
    }

    public bool IsLocked => InputManager.CursorLocked;
    public void Lock()
    {
        if (!InputManager.CursorLocked)
        {
            InputManager.CursorLocked = true;
            LockChanged?.Invoke(true);
        }
    }
    public void Unlock()
    {
        if (InputManager.CursorLocked)
        {
            InputManager.CursorLocked = false;
            LockChanged?.Invoke(false);
        }
    }

    /// <summary>Full look direction (unit).</summary>
    public Vector3 Forward
    {
        get
        {
            float cp = MathF.Cos(Pitch);
            return new Vector3(-MathF.Sin(Yaw) * cp, MathF.Sin(Pitch), -MathF.Cos(Yaw) * cp);
        }
    }
    /// <summary>Look direction flattened onto the ground plane (unit) — for walking.</summary>
    public Vector3 FlatForward => new(-MathF.Sin(Yaw), 0f, -MathF.Cos(Yaw));
    /// <summary>Right of <see cref="FlatForward"/> on the ground plane (unit) — for strafing.</summary>
    public Vector3 FlatRight => new(MathF.Cos(Yaw), 0f, -MathF.Sin(Yaw));

    /// <summary>three.js <c>moveForward</c>/<c>moveRight</c>: move <see cref="Position"/> along the
    /// flat basis, no collision. For noclip/fly sketches.</summary>
    public void MoveForward(float distance) => Position += FlatForward * distance;
    public void MoveRight(float distance) => Position += FlatRight * distance;

    public void Update(Camera camera, double dt)
    {
        if (Enabled)
        {
            bool ui = InputManager.UiWantsMouse;
            if (!IsLocked && ClickToLock && !ui && InputManager.WasLeftClicked)
                Lock();
            else if (IsLocked && EscapeUnlocks && InputManager.WasKeyPressed(Key.Escape))
                Unlock();

            var d = InputManager.MouseDelta;
            if (IsLocked || (DragToLook && InputManager.IsRightDown && !ui))
            {
                Yaw -= d.X * Sensitivity;
                Pitch -= d.Y * Sensitivity;
            }
            if (KeyTurnSpeed > 0f && !InputManager.UiWantsKeyboard)
            {
                float k = (float)dt * KeyTurnSpeed;
                if (InputManager.IsKeyDown(Key.Left))
                    Yaw += k;
                if (InputManager.IsKeyDown(Key.Right))
                    Yaw -= k;
                if (InputManager.IsKeyDown(Key.Up))
                    Pitch += k;
                if (InputManager.IsKeyDown(Key.Down))
                    Pitch -= k;
            }
            Pitch = Math.Clamp(Pitch, MinPitch, MaxPitch);
        }
        Apply(camera);
    }

    /// <summary>Place the camera at <see cref="Position"/> looking along <see cref="Forward"/> now
    /// (the engine also does this every frame).</summary>
    public void Apply(Camera camera)
    {
        camera.Position = Position;
        camera.Target = Position + Forward;
        camera.Up = Vector3.UnitY;
    }
}
