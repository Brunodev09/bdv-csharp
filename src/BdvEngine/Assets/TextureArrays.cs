// [wyrdmark-assets] Texture arrays (and plain textures) from exported texel data, exact: a raw layer-major RGBA8 file, one
// image with the layers stacked, or one image per layer; three.js sampler descriptions mapped to engine options; uploads
// immediate or through GpuUploads' per-frame budget. Doc: docs/native/assets.md §4.
using System.Text.Json;
using StbImageSharp;

namespace BdvEngine;

/// <summary>[wyrdmark-assets] Makes texture arrays from exported texels (texel-exact: no resampling, no colour conversion).</summary>
public static class TextureArrays
{
    /// <summary>Decode a PNG / JPEG to RGBA8, rows as stored (row 0 = the file's first row). Any thread.</summary>
    public static (int Width, int Height, byte[] Rgba) Decode(string path)
    {
        var img = ImageResult.FromMemory(File.ReadAllBytes(path), ColorComponents.RedGreenBlueAlpha);
        return (img.Width, img.Height, img.Data);
    }

    /// <summary>Reverse the row order of a tightly packed RGBA8 image in place (an image texture three uploads with
    /// <c>flipY = true</c>: its first GPU row is the image's bottom row).</summary>
    public static void FlipRows(byte[] rgba, int width, int height)
    {
        int row = width * 4;
        var tmp = new byte[row];
        for (int y = 0; y < height / 2; y++)
        {
            var a = rgba.AsSpan(y * row, row);
            var b = rgba.AsSpan((height - 1 - y) * row, row);
            a.CopyTo(tmp);
            b.CopyTo(a);
            tmp.CopyTo(b);
        }
    }

    /// <summary>Engine sampling options from a three.js-style texture / sampler description: <c>magFilter</c> /
    /// <c>minFilter</c> (three constants 1003–1008 or words like <c>nearest</c>, <c>linear-mipmap-linear</c>), <c>wrapS</c> /
    /// <c>wrapT</c> / <c>wrap</c> (1000 repeat, 1001 clamp, 1002 mirror, or words), <c>colorSpace</c> (<c>srgb</c>),
    /// <c>anisotropy</c>, <c>generateMipmaps</c> / <c>mipmaps</c>.</summary>
    public static TextureOptions Options(JsonElement d)
    {
        var o = new TextureOptions { Srgb = false, Anisotropy = 1, Mipmaps = false, Wrap = TextureWrap.Repeat };
        if (d.ValueKind != JsonValueKind.Object)
            return o;
        if (d.TryGetProperty("colorSpace", out var cs) && cs.GetString() is { } c)
            o.Srgb = c.Contains("srgb", StringComparison.OrdinalIgnoreCase);
        if (d.TryGetProperty("anisotropy", out var an) && an.ValueKind == JsonValueKind.Number)
            o.Anisotropy = an.GetSingle();
        var min = Filter(d, "minFilter");
        var mag = Filter(d, "magFilter");
        bool mipFilter = min is TextureFilter.LinearMipmapLinear or TextureFilter.LinearMipmapNearest or TextureFilter.NearestMipmapLinear or TextureFilter.NearestMipmapNearest;
        bool gen = d.TryGetProperty("generateMipmaps", out var gm) ? gm.ValueKind == JsonValueKind.True
                 : d.TryGetProperty("mipmaps", out var mm) ? mm.ValueKind is JsonValueKind.True or JsonValueKind.String : mipFilter;
        o.Mipmaps = gen && mipFilter;
        if (min != null)
            o.MinFilter = min;
        if (mag != null)
            o.MagFilter = mag;
        o.Smooth = (min ?? TextureFilter.Linear) is TextureFilter.Linear or TextureFilter.LinearMipmapLinear or TextureFilter.LinearMipmapNearest;
        var ws = Wrap(d, "wrapS") ?? Wrap(d, "wrap");
        var wt = Wrap(d, "wrapT");
        if (ws != null)
            o.Wrap = ws.Value;
        if (wt != null && wt != o.Wrap)
            o.WrapT = wt;
        return o;
    }

    private static TextureFilter? Filter(JsonElement d, string k)
    {
        if (!d.TryGetProperty(k, out var v))
            return null;
        if (v.ValueKind == JsonValueKind.Number)
            return v.GetInt32() switch
            {
                1003 => TextureFilter.Nearest,
                1004 => TextureFilter.NearestMipmapNearest,
                1005 => TextureFilter.NearestMipmapLinear,
                1006 => TextureFilter.Linear,
                1007 => TextureFilter.LinearMipmapNearest,
                1008 => TextureFilter.LinearMipmapLinear,
                _ => null,
            };
        return v.GetString()?.ToLowerInvariant().Replace('_', '-') switch
        {
            "nearest" => TextureFilter.Nearest,
            "linear" => TextureFilter.Linear,
            "nearest-mipmap-nearest" => TextureFilter.NearestMipmapNearest,
            "nearest-mipmap-linear" => TextureFilter.NearestMipmapLinear,
            "linear-mipmap-nearest" => TextureFilter.LinearMipmapNearest,
            "linear-mipmap-linear" => TextureFilter.LinearMipmapLinear,
            _ => null,
        };
    }

    private static TextureWrap? Wrap(JsonElement d, string k)
    {
        if (!d.TryGetProperty(k, out var v))
            return null;
        if (v.ValueKind == JsonValueKind.Number)
            return v.GetInt32() switch
            {
                1000 => TextureWrap.Repeat,
                1001 => TextureWrap.Clamp,
                1002 => TextureWrap.Mirror,
                _ => null
            };
        return v.GetString()?.ToLowerInvariant() switch
        {
            "repeat" => TextureWrap.Repeat,
            "clamp" or "clamp-to-edge" => TextureWrap.Clamp,
            "mirror" or "mirrored-repeat" => TextureWrap.Mirror,
            _ => null
        };
    }

    /// <summary>A texture array of <paramref name="layers"/> × <paramref name="width"/>² RGBA8 layers from layer-major texels (row 0
    /// of each layer = v 0, as three's <c>DataArrayTexture</c>). <paramref name="budgeted"/>: the layers stream in through
    /// <see cref="GpuUploads"/> (<paramref name="fence"/> tells when); else uploaded now (bounded staging either way). Main thread.</summary>
    public static Texture FromRaw(string name, byte[] layerMajorRgba, int width, int height, int layers, TextureOptions options, bool budgeted, out GpuFence fence)
    {
        long need = (long)width * height * 4 * layers;
        if (layerMajorRgba.Length < need)
            throw new ArgumentException($"TextureArrays.FromRaw '{name}': {layerMajorRgba.Length} bytes for {layers} × {width}×{height} RGBA8 ({need})");
        var t = Texture.CreateArray(name, width, height, layers, options, register: false);
        if (budgeted)
            fence = GpuUploads.TextureLayers(t, 0, layers, layerMajorRgba, options.Mipmaps);
        else
        {
            t.SetLayers(0, layers, layerMajorRgba, options.Mipmaps);
            fence = GpuFence.Done;
        }
        return t;
    }

    /// <summary><see cref="FromRaw(string, byte[], int, int, int, TextureOptions, bool, out GpuFence)"/> uploaded now.</summary>
    public static Texture FromRaw(string name, byte[] layerMajorRgba, int width, int height, int layers, TextureOptions options)
        => FromRaw(name, layerMajorRgba, width, height, layers, options, false, out _);

    /// <summary>A texture array from one image holding <paramref name="layers"/> layers stacked top to bottom (each
    /// width × height / layers), rows as stored. Main thread.</summary>
    public static Texture FromStacked(string name, string imagePath, int layers, TextureOptions options)
    {
        var (w, h, px) = Decode(imagePath);
        if (layers < 1 || h % layers != 0)
            throw new ArgumentException($"TextureArrays.FromStacked '{name}': {h} rows do not split into {layers} layers");
        return FromRaw(name, px, w, h / layers, layers, options);
    }

    /// <summary>A texture array with one image per layer (all the same size), rows as stored. Decodes on the calling thread.</summary>
    public static Texture FromLayers(string name, IReadOnlyList<string> imagePaths, TextureOptions options)
    {
        if (imagePaths.Count == 0)
            throw new ArgumentException("TextureArrays.FromLayers: no images");
        var first = Decode(imagePaths[0]);
        var all = new byte[(long)first.Width * first.Height * 4 * imagePaths.Count];
        first.Rgba.CopyTo(all, 0);
        Parallel.For(1, imagePaths.Count, i =>
        {
            var d = Decode(imagePaths[i]);
            if (d.Width != first.Width || d.Height != first.Height)
                throw new InvalidDataException($"TextureArrays.FromLayers: {imagePaths[i]} is {d.Width}×{d.Height}, layer 0 is {first.Width}×{first.Height}");
            d.Rgba.CopyTo(all, (long)first.Width * first.Height * 4 * i);
        });
        return FromRaw(name, all, first.Width, first.Height, imagePaths.Count, options);
    }

    /// <summary>A plain 2D texture from a PNG / JPEG. <paramref name="flipY"/>: three's image convention (first GPU row = the
    /// image's bottom row). Main thread.</summary>
    public static Texture Image(string name, string path, TextureOptions options, bool flipY = false)
    {
        var (w, h, px) = Decode(path);
        if (flipY)
            FlipRows(px, w, h);
        return BdvEngine.Texture.Create(name, w, h, px, options, register: false);
    }
}
