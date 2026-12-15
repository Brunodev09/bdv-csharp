namespace BdvEngine;

/// <summary>
/// An image <see cref="Canvas2D.drawImage(object, double, double)"/> takes besides a <see cref="Canvas2D"/>,
/// <see cref="RgbaImage"/> or <see cref="ImageData"/>: the web plugin's <c>HTMLCanvasElement</c> and
/// <c>HTMLImageElement</c>, and three.js's <c>CanvasTexture</c>. Each hands over the pixels it shows now.
/// </summary>
internal interface ICanvasImageSource
{
    /// <summary>The size drawImage scales from (0 × 0: not loaded yet, nothing is drawn).</summary>
    (int width, int height) ImageSize
    {
        get;
    }

    /// <summary>The pixels now (a canvas, or null for an image that has not loaded).</summary>
    Canvas2D? CurrentPixels();

    /// <summary>
    /// The canvas the GPU path samples when drawing into <paramref name="target"/>, or null to take the CPU path
    /// (a WebGL surface, an image that has not loaded, or a source that is the target itself).
    /// </summary>
    Canvas2D? GpuSource(Canvas2D target);

    /// <summary>The 2D canvas of an HTML canvas element (drawing an accelerated one accelerates the target); else
    /// null.</summary>
    Canvas2D? ElementCanvas => null;
}
