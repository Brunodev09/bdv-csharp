using StbImageWriteSharp;

namespace BdvEngine;

/// <summary>
/// Lightweight PNG export. Sister to <see cref="StbImageSharp"/>'s read path —
/// uses the same author's write library so encoding parity is guaranteed.
/// Used by tools (the spritesheet editor) and games that need to dump screenshots
/// or generated atlases at runtime.
/// </summary>
public static class PngWriter
{
    /// <summary>Write an RGBA byte buffer (4 bytes/pixel, row-major) as a PNG file.</summary>
    public static void SavePng(string path, int width, int height, byte[] rgba)
    {
        if (rgba.Length < width * height * 4)
            throw new ArgumentException($"PngWriter.SavePng: expected {width * height * 4} bytes, got {rgba.Length}");

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var stream = File.Create(path);
        var writer = new ImageWriter();
        writer.WritePng(rgba, width, height, ColorComponents.RedGreenBlueAlpha, stream);
    }

    // [malleus-environment] window captures are opaque: the window surface is composited opaque (WebGPU alpha mode Auto =
    // Opaque on Metal, GL default framebuffer without a transparent-framebuffer hint), so what a scene leaves in the alpha
    // channel (a sky dome writing alpha 0 as the god-ray mask, cut-out edges …) is not part of the picture. Without this a
    // --shot PNG showed those pixels as transparent (white / checkerboard in viewers) while the screen showed them.
    /// <summary>Set every pixel's alpha to 255 (RGBA, 4 bytes/pixel) — a window capture as the screen shows it.</summary>
    public static byte[] Opaque(byte[] rgba)
    {
        for (int i = 3; i < rgba.Length; i += 4)
            rgba[i] = 255;
        return rgba;
    }
}
