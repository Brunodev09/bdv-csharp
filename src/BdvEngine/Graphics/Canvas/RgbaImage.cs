using StbImageSharp;

namespace BdvEngine;

/// <summary>
/// A straight-alpha RGBA8 image (sRGB, row 0 = top) — what a canvas exports and what <c>drawImage</c> /
/// <c>createPattern</c> accept besides another <see cref="Canvas2D"/>. Same shape as the example games' RgbaImage.
/// </summary>
public sealed class RgbaImage
{
    public int Width, Height;
    /// <summary>Row-major RGBA8, straight (non-premultiplied) alpha.</summary>
    public byte[] Pixels = Array.Empty<byte>();

    public RgbaImage()
    {
    }
    public RgbaImage(int width, int height)
    {
        Width = width;
        Height = height;
        Pixels = new byte[width * height * 4];
    }
    public RgbaImage(int width, int height, byte[] rgba)
    {
        if (rgba.Length < width * height * 4)
            throw new ArgumentException($"RgbaImage: expected {width * height * 4} bytes, got {rgba.Length}");
        Width = width;
        Height = height;
        Pixels = rgba;
    }

    /// <summary>Decode a PNG/JPEG/BMP/TGA file (JS <c>new Image(); img.src = path</c>).</summary>
    public static RgbaImage Load(string path)
    {
        using var fs = File.OpenRead(path);
        var img = ImageResult.FromStream(fs, ColorComponents.RedGreenBlueAlpha);
        return new RgbaImage(img.Width, img.Height, img.Data);
    }

    /// <summary><see cref="Load"/> on a worker thread: start many decodes at once and await them (TypeScript scripts see
    /// a Promise). PNG/JPG decoding is the slow part of loading baked textures (~30–80 ms per megapixel); in parallel a
    /// scene's whole set costs about one image.</summary>
    public static Task<RgbaImage> LoadAsync(string path) => Task.Run(() => Load(path));

    /// <summary>Decode many files in parallel on worker threads; one task for the whole set (a missing or unreadable file
    /// gives null at its index). TypeScript scripts await it as one Promise.</summary>
    public static Task<RgbaImage?[]> LoadAllAsync(string[] paths) => Task.Run(() =>
    {
        var result = new RgbaImage?[paths.Length];
        Parallel.For(0, paths.Length, i => { try { result[i] = File.Exists(paths[i]) ? Load(paths[i]) : null; } catch { result[i] = null; } });
        return result;
    });

    public static RgbaImage FromBytes(byte[] encoded)
    {
        var img = ImageResult.FromMemory(encoded, ColorComponents.RedGreenBlueAlpha);
        return new RgbaImage(img.Width, img.Height, img.Data);
    }

    public void SavePng(string path) => PngWriter.SavePng(path, Width, Height, Pixels);

    /// <summary>Upload as a texture (sRGB colour by default; repeat, mipmaps).</summary>
    public Texture ToTexture(string name, bool srgb = true, TextureWrap wrap = TextureWrap.Repeat, bool mipmaps = true)
        => Texture.Create(name, Width, Height, Pixels, new TextureOptions { Srgb = srgb, Wrap = wrap, Mipmaps = mipmaps });

    /// <summary>Upload with explicit sampling options (anisotropy, filters, wrap, colour space).</summary>
    public Texture ToTexture(string name, TextureOptions options) => Texture.Create(name, Width, Height, Pixels, options);
}
