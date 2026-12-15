namespace BdvEngine;

/// <summary>The parts of the canvas API that hand out DOM objects (core's <see cref="Canvas2D"/> has no DOM).</summary>
public static class Canvas2DWebExtensions
{
    /// <summary>JS <c>canvas.toBlob(cb)</c>: PNG bytes (encoded now), delivered on the next DOM tick.</summary>
    public static void toBlob(
        this Canvas2D canvas, Action<Dom.Blob?> callback, string type = "image/png", double quality = 0.92)
    {
        using var png = new MemoryStream();
        new StbImageWriteSharp.ImageWriter().WritePng(
            canvas.GetPixels(),
            Math.Max(1, canvas.Width),
            Math.Max(1, canvas.Height),
            StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha,
            png);
        var bytes = png.ToArray();
        Dom.DOM.queueMicrotask(() => callback(new Dom.Blob(bytes, "image/png")));
    }
}
