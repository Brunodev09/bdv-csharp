namespace BdvEngine.Gui;

/// <summary>
/// Per-frame context passed down the UI tree. Holds the rendering surface (camera +
/// viewport for screen-space conversion), the default font, and aggregated input
/// state (mouse position + edge-detected click/release flags). Widgets read from
/// this; <see cref="Root"/> populates it once per Update/Render call.
/// </summary>
public sealed class Context
{
    public Camera Camera = null!;
    public int ViewportW;
    public int ViewportH;
    public Font? DefaultFont;
    public float DefaultTextScale = 0.4f;

    public float MouseX;
    public float MouseY;
    public bool MouseDown;
    /// <summary>True the single frame the mouse went from up to down.</summary>
    public bool MouseClicked;
    /// <summary>True the single frame the mouse went from down to up.</summary>
    public bool MouseReleased;

    /// <summary>Topmost pickable element under the cursor this frame, or null.</summary>
    public Element? Hovered;
    /// <summary>Element that has captured input (e.g., a slider being dragged).</summary>
    public Element? Capturing;

    /// <summary>UI canvas scale (set by Root). Multiplies logical coords to actual pixels.</summary>
    public float UIScale = 1f;

    // ── styled-toolkit additions ──
    /// <summary>The root driving this frame.</summary>
    public Root Root = null!;
    /// <summary>Monotonic frame counter of <see cref="Root"/> (hover/press/layout stamps compare to it).</summary>
    public int Frame;
    /// <summary>Seconds since the previous UI update.</summary>
    public float Dt;
    /// <summary>Seconds of UI time (sum of <see cref="Dt"/>) — overlay scrollbar fades, timers.</summary>
    public float Time;
    /// <summary>Bumped by every update AND every <see cref="Root.Layout()"/> so per-pass caches (style,
    /// measure) recompute, while hover/press stamps keep comparing to <see cref="Frame"/>.</summary>
    public int LayoutPass;
    /// <summary>[wyrdmark-integ-ui] &gt; 0 while a shrink-to-fit box measures its content (UiStyleSheet.CssShrinkPercent): percentage widths
    /// count as auto there.</summary>
    public int ShrinkPercent;
    /// <summary>The 3D/2D world camera (for anchoring UI to world positions). In screen-space HUD
    /// mode <see cref="Camera"/> is a private screen camera; this is the real one.</summary>
    public Camera? WorldCamera;
    /// <summary>Viewport in logical UI pixels (viewport / UIScale).</summary>
    public float LogicalW, LogicalH;
    public bool RightDown, RightClicked, RightReleased;
    public bool Shift, Ctrl, Alt;
    /// <summary>Navigation keys pressed this frame.</summary>
    public UiKeys KeysPressed;
    /// <summary>Wheel delta routed to the UI this frame (positive = scroll up).</summary>
    public float Wheel;
    public UiStyleSheet? Styles;

    /// <summary>Project a world point into logical UI pixels; false when behind the camera.</summary>
    public bool WorldToUi(System.Numerics.Vector3 world, out System.Numerics.Vector2 ui)
    {
        var cam = WorldCamera ?? Camera;
        if (cam == null || ViewportW <= 0)
        {
            ui = default;
            return false;
        }
        var s = cam.WorldToScreen(world, ViewportW, ViewportH, out bool front);
        ui = s / (UIScale <= 0 ? 1f : UIScale);
        return front;
    }

    /// <summary>1 logical UI pixel = WorldScale world units. Accounts for camera zoom + canvas scale.</summary>
    public float WorldScale => UIScale / Camera.Zoom;

    /// <summary>Convert a logical-UI-pixel position to a world-space position.</summary>
    public System.Numerics.Vector2 ToWorld(float screenX, float screenY)
        => Camera.ScreenToWorld(screenX * UIScale, screenY * UIScale, ViewportW, ViewportH);
}
