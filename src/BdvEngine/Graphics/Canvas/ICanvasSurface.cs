namespace BdvEngine;

// 2026-12-14 (engine refactor): implemented by the engine's GPU canvas (Graphics/Canvas/Gpu/CanvasGpu.cs) and by
// BdvEngine.WebCompat's WebGL surfaces, painted by its DOM — so the contract lives in the engine.

/// <summary>[web] A GPU drawing surface shown by an HTML canvas element (BdvEngine.WebCompat's <c>HTMLCanvasElement</c>: a
/// WebGL renderer's window canvas, a GPU-mode <see cref="Canvas2D"/>).</summary>
internal interface ICanvasSurface
{
    /// <summary>The texture holding the drawing buffer (GL row order: v = 0 at the bottom) and the uv extents of the part
    /// the canvas shows, from (0, 0) to (<paramref name="u1"/>, <paramref name="v1"/>); null before anything was drawn.</summary>
    Texture? SurfaceTexture(int canvasWidth, int canvasHeight, out float u1, out float v1);
    /// <summary>The drawing buffer's current pixels as a canvas (read back from the GPU), or null.</summary>
    Canvas2D? Snapshot(int canvasWidth, int canvasHeight);
    /// <summary>[dom-gpu] Row 0 of <see cref="SurfaceTexture"/> is the top of the picture (image / canvas textures); false = the
    /// bottom (GL drawing buffers, render textures).</summary>
    bool TopDown => false;
    /// <summary>[dom-gpu] The canvas is opaque (WebGL <c>alpha: false</c>): what is under it never shows.</summary>
    bool Opaque => false;
    /// <summary>[dom-gpu] Every DOM frame, before paint, while the element is painted (content stamps, conversions).</summary>
    void BeforePaint()
    {
    }
    /// <summary>[dom-gpu] The canvas' width / height (the drawing-buffer size) changed.</summary>
    void Resized(int width, int height)
    {
    }
}
