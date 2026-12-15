using System.Numerics;

namespace BdvEngine;

/// <summary>
/// [webgpu] Rasteriser tie-breaking as on GL for the 2D lane. WebGPU renders the engine's GL-oriented images through a y
/// flip (docs/WEBGPU.md §2), which mirrors two tie rules in y: a triangle edge lying exactly on a row of pixel centres (GL
/// leaves out the row under a bottom edge and keeps the row under a top edge — WebGPU the opposite) and a 1-px line lying
/// exactly between two rows (GL draws the row above in the image, WebGPU the row below). 2D content hits these ties all the
/// time — outlines at integer coordinates, rects at .5 under a fractional UI scale — and they showed as 1-px lines moved by a
/// row, or dividers present on one backend only. The 2D vertex stages therefore move a vertex that sits exactly on such a tie
/// up by <see cref="Pixels"/> physical px on WebGPU (enough to land past the sub-pixel snapping grid), and leave every other
/// vertex where it is: ties resolve as on GL, nothing else changes. All values are 0 on GL (the shaders skip the test).
/// Used where the move changes nothing but coverage: solid colours (<see cref="Draw"/>, solid <see cref="SpriteBatcher"/>
/// batches) and <c>Gui.UiDraw</c>, whose vertex stage re-evaluates every varying at the moved corner.
/// </summary>
internal static class RasterNudge
{
    /// <summary>How far a tie vertex moves toward the image top on WebGPU, in physical pixels (1/64 was not enough on Apple
    /// GPUs: sub-pixel snapping).</summary>
    public const float Pixels = 1f / 32f;

    /// <summary>Window y fraction of a triangle edge tie (through pixel centres) and of a line tie (between rows).</summary>
    public const float EdgeTie = 0.5f, LineTie = 0f;

    /// <summary>Height in pixels of the current viewport on WebGPU, 0 on GL.</summary>
    private static int ViewportHeight()
    {
        var rhi = Gfx.Rhi;
        if (rhi == null)
            return 0;
        int h = rhi.CurrentViewport.h;
        return h > 0 ? h : Gfx.FramebufferHeight;
    }

    /// <summary>For a clip-space vertex stage: (clip-space y move, viewport height px, tie fraction) — the shader moves a
    /// vertex whose window y has that fraction by <c>x * w</c>. Zero on GL.</summary>
    public static Vector3 Clip(float tie)
    {
        int h = ViewportHeight();
        return h > 0 ? new Vector3(2f * Pixels / h, h, tie) : Vector3.Zero;
    }

    /// <summary>For a vertex stage in logical units (y down) that map <paramref name="logicalHeight"/> units onto the
    /// viewport's height: (move in logical units, physical px per logical unit). Zero on GL.</summary>
    public static Vector2 Logical(float logicalHeight)
    {
        int h = ViewportHeight();
        return h > 0 && logicalHeight > 0 ? new Vector2(Pixels * logicalHeight / h, h / logicalHeight) : Vector2.Zero;
    }

    /// <summary>GLSL for clip-space stages: <c>bdvNudge(gl_Position)</c> after gl_Position is written.</summary>
    public const string ClipGlsl = @"
uniform vec3 u_nudge;   // [webgpu] RasterNudge.Clip (0 on GL)
vec4 bdvNudge(vec4 p) {
    if (u_nudge.x == 0.0 || p.w <= 0.0) return p;
    float yw = (p.y / p.w * 0.5 + 0.5) * u_nudge.y;
    float d = fract(yw - u_nudge.z + 0.5) - 0.5;   // px from the tie
    if (abs(d) < 1.0 / 256.0) p.y += u_nudge.x * p.w;
    return p;
}";
}
