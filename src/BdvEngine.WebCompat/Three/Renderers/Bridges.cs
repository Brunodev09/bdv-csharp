using System.Numerics;
using Silk.NET.OpenGL;
using EMaterial = BdvEngine.Material;
using EMesh = BdvEngine.Mesh;
using ETexture = BdvEngine.Texture;

namespace BdvEngine.Three.Renderers;

/// <summary>three <see cref="Texture"/> → engine texture. Pixel changes (<c>needsUpdate</c> → <c>version</c>) re-upload in place
/// (<see cref="ETexture.Update(ReadOnlySpan{byte})"/>, or only the changed rows of an <see cref="IPartialTextureImage"/> through
/// <see cref="ETexture.UpdateFrom(int, int, int, int, ReadOnlySpan{byte}, int, bool)"/>); sampling changes only re-apply the
/// sampler state. flipY images are stored bottom-row-first so three's UV convention (v = 0 at the bottom) holds; float /
/// half-float DataTextures become engine float textures (<see cref="ETexture.CreateData(string, int, int, ReadOnlySpan{float}, TextureFormat, bool, TextureOptions?, bool)"/>).</summary>
internal static class TextureBridge
{
    private sealed class Entry
    {
        public ETexture? Tex; public int Version = -1, SpecKey, SamplerKey, W, H; public bool Float; public TextureFormat FloatFormat;
        public byte[]? Staging;   // GL-row-order copy for partial updates
    }
    private static readonly Dictionary<Texture, Entry> _map = new();
    private static int _seq;

    private static TextureOptions Options(Texture t, bool isFloat)
    {
        static TextureWrap Wrap(int w) => w switch
        {
            THREE.RepeatWrapping => TextureWrap.Repeat,
            THREE.MirroredRepeatWrapping => TextureWrap.Mirror,
            _ => TextureWrap.Clamp
        };
        static TextureFilter Filter(int f) => f switch
        {
            THREE.NearestFilter => TextureFilter.Nearest,
            THREE.LinearFilter => TextureFilter.Linear,
            THREE.NearestMipmapNearestFilter => TextureFilter.NearestMipmapNearest,
            THREE.NearestMipmapLinearFilter => TextureFilter.NearestMipmapLinear,
            THREE.LinearMipmapNearestFilter => TextureFilter.LinearMipmapNearest,
            _ => TextureFilter.LinearMipmapLinear,
        };
        return new TextureOptions
        {
            Srgb = !isFloat && t.colorSpace == THREE.SRGBColorSpace,
            Wrap = Wrap(t.wrapS),
            WrapT = Wrap(t.wrapT),
            Smooth = t.magFilter != THREE.NearestFilter,
            Mipmaps = t.generateMipmaps && t.minFilter is not (THREE.NearestFilter or THREE.LinearFilter),
            MinFilter = Filter(t.minFilter),
            MagFilter = t.magFilter == THREE.NearestFilter ? TextureFilter.Nearest : TextureFilter.Linear,
            Anisotropy = Math.Max(1, t.anisotropy),
        };
    }

    /// <summary>Engine sampling options for a three texture's fields (8-bit colour / data).</summary>
    internal static TextureOptions OptionsFor(Texture t) => Options(t, false);

    public static ETexture? Get(Texture t)
    {
        if (t is RenderTargetTexture rtt)
            return RenderTargetBridge.ColorTexture(rtt);          // render-to-texture
        if (t is DepthTexture dtx && dtx._renderTarget != null)
            return RenderTargetBridge.DepthTexture(dtx);
        if (t.image is IEngineTextureSource es)
            return es.EngineTexture;
        if (t is DataArrayTexture dat)
            return GetArray(dat);
        if (t is Data3DTexture d3)
            return d3._renderTarget != null ? RenderTargetBridge.VolumeTexture(d3) : Get3D(d3);
        if (!_map.TryGetValue(t, out var e))
            _map[t] = e = new Entry();
        int spec = HashCode.Combine(t.colorSpace, t.flipY, t.premultiplyAlpha, t.type, t.format);
        int samp = HashCode.Combine(t.wrapS, t.wrapT, t.magFilter, t.minFilter, t.anisotropy, t.generateMipmaps);
        if (e.Tex != null && e.Version == t.version && e.SpecKey == spec)
        {
            // sampler state only (wrap / filter / anisotropy / mipmaps) — no re-upload
            if (e.SamplerKey != samp)
            {
                e.Tex.ApplySampling(Options(t, e.Float));
                e.SamplerKey = samp;
            }
            return e.Tex;
        }

        // float / half-float data → an engine float texture
        if (t.image is DataImage fd && FloatData(t, fd, out var floats, out var ffmt, out bool half))
        {
            var fo = Options(t, true);
            if (e.Tex != null && e.Float && e.W == fd.width && e.H == fd.height && e.FloatFormat == ffmt && e.SpecKey == spec)
            {
                // texture.addUpdateRange: only the rows the ranges touch (three uploads the ranges themselves)
                if (t.updateRanges.Count > 0 && !t.flipY)
                foreach (var (r0, rows) in RangeRows(t, fd.width, fd.height))
                    e.Tex.UpdateFrom(0, r0, fd.width, rows, floats, fd.width);
                else
                    e.Tex.Update(floats);
                t.updateRanges.Clear();
                if (e.SamplerKey != samp)
                    e.Tex.ApplySampling(fo);
            }
            else
            {
                e.Tex?.Dispose();
                e.Tex = ETexture.CreateData("three_tex_" + (_seq++), fd.width, fd.height, floats, ffmt, half, fo, register: false);
            }
            t.updateRanges.Clear();
            e.Float = true;
            e.FloatFormat = ffmt;
            e.W = fd.width;
            e.H = fd.height;
            e.Version = t.version;
            e.SpecKey = spec;
            e.SamplerKey = samp;
            t.onUpdate?.Invoke(t);
            return e.Tex;
        }

        bool sameSpec = e.Tex != null && !e.Float && e.SpecKey == spec;
        if (sameSpec && e.SamplerKey != samp)
        {
            e.Tex!.ApplySampling(Options(t, false));
            e.SamplerKey = samp;
        }
        // partial upload: only the rows an IPartialTextureImage reports as changed (e.g. a repainted canvas region)
        if (sameSpec && t.image is IPartialTextureImage pi && !t.premultiplyAlpha && pi.width == e.W && pi.height == e.H && e.Staging != null)
        {
            var (top, bottom) = pi.TakeDirtyRows();
            if (bottom > top)
            {
                pi.CopyRows(e.Staging, top, bottom, t.flipY);
                int glTop = t.flipY ? e.H - bottom : top;
                e.Tex!.UpdateFrom(0, glTop, e.W, bottom - top, e.Staging, e.W);
            }
            e.Version = t.version;
            t.onUpdate?.Invoke(t);
            return e.Tex;
        }

        if (t.isDataTexture && ManualMips(t) is { Count: > 0 } mips)
        {
            // three: a DataTexture with user mipmaps uploads them level by level (level 0 = mipmaps[0], not image) and
            // generates nothing; the sampler reads levels 0 … n − 1
            var o = Options(t, false);
            o.Mipmaps = false;
            o.ManualMipmaps = true;
            o.MaxLevel = mips.Count - 1;
            var l0 = mips[0];
            if (e.Tex == null || e.Float || e.W != l0.w || e.H != l0.h || e.SpecKey != spec)
            {
                e.Tex?.Dispose();
                e.Tex = ETexture.Create("three_tex_" + (_seq++), l0.w, l0.h, l0.rgba, o, register: false);
            }
            else
                e.Tex.Upload(l0.w, l0.h, l0.rgba, o);
            for (int i = 1; i < mips.Count; i++)
                e.Tex.UploadLevel(i, mips[i].w, mips[i].h, mips[i].rgba);
            e.Tex.ApplySampling(o);
            t.updateRanges.Clear();
            e.Float = false;
            e.W = l0.w;
            e.H = l0.h;
            e.Staging = null;
            e.Version = t.version;
            e.SpecKey = spec;
            e.SamplerKey = samp;
            t.onUpdate?.Invoke(t);
            return e.Tex;
        }
        if (t.image is IPartialTextureImage pf)
            pf.TakeDirtyRows();   // everything is about to be uploaded
        var pix = Pixels(t, out int w, out int h);
        if (pix == null)
            return e.Tex;
        var opt = Options(t, false);
        if (sameSpec && w == e.W && h == e.H)
        {
            // same size and format: TexSubImage2D in place (only the rows of texture.addUpdateRange ranges when given)
            if (t.updateRanges.Count > 0 && !t.flipY && t.image is DataImage)
            foreach (var (r0, rows) in RangeRows(t, w, h))
                e.Tex!.UpdateFrom(0, r0, w, rows, pix, w);
            else
                e.Tex!.Update(pix);
        }
        else if (e.Tex == null || e.Float)
        {
            e.Tex?.Dispose();
            e.Tex = ETexture.Create("three_tex_" + (_seq++), w, h, pix, opt, register: false);
        }
        else
            e.Tex.Upload(w, h, pix, opt);                                  // new size / colour space: re-specify
        t.updateRanges.Clear();
        e.Float = false;
        e.W = w;
        e.H = h;
        e.Staging = t.image is IPartialTextureImage ? pix : null;
        e.Version = t.version;
        e.SpecKey = spec;
        e.SamplerKey = samp;
        t.onUpdate?.Invoke(t);
        return e.Tex;
    }

    /// <summary>A DataTexture's <c>mipmaps</c> (<c>{ data, width, height }</c> entries, byte RGBA data) as RGBA8 levels in GL
    /// row order (three uploads them as given: no flip); null when there are none.</summary>
    private static List<(int w, int h, byte[] rgba)>? ManualMips(Texture t)
    {
        if (t.mipmaps is not System.Collections.IEnumerable list || t.mipmaps is string)
            return null;
        List<(int w, int h, byte[] rgba)>? r = null;
        foreach (var m in list)
        {
            if (m == null)
                continue;
            int w = (int)TypedArray.ToNumber(OptionBag.Get(m, "width")), h = (int)TypedArray.ToNumber(OptionBag.Get(m, "height"));
            if (OptionBag.Get(m, "data") is not TypedArray data || w <= 0 || h <= 0)
                continue;
            // the level's texels through the texture's own format conversion (its image swapped for the level: no new
            // Texture, which would draw a uuid)
            var px = new byte[w * h * 4];
            var (img, flip) = (t.image, t.flipY);
            try
            {
                t.image = new DataImage { data = data, width = w, height = h };
                t.flipY = false;
                if (Pixels(t, out _, out _) is { } pix)
                    System.Buffer.BlockCopy(pix, 0, px, 0, Math.Min(pix.Length, px.Length));
            }
            finally { t.image = img; t.flipY = flip; }
            (r ??= new()).Add((w, h, px));
        }
        return r;
    }

    /// <summary>Row spans (first row, row count) covering <c>texture.updateRanges</c> (element offsets, 4 components per
    /// texel like three), merged.</summary>
    private static List<(int r0, int rows)> RangeRows(Texture t, int w, int h)
    {
        var spans = new List<(int a, int b)>();
        foreach (var r in t.updateRanges)
        {
            if (r.count <= 0)
                continue;
            int p0 = Math.Max(0, r.start / 4), p1 = (int)Math.Ceiling((r.start + r.count) / 4.0) - 1;
            int a = Math.Clamp(p0 / Math.Max(1, w), 0, h - 1), b = Math.Clamp(p1 / Math.Max(1, w), 0, h - 1);
            spans.Add((a, b));
        }
        spans.Sort();
        var merged = new List<(int r0, int rows)>();
        foreach (var (a, b) in spans)
        {
            if (merged.Count > 0 && a <= merged[^1].r0 + merged[^1].rows)
            {
                var m = merged[^1];
                merged[^1] = (m.r0, Math.Max(m.rows, b - m.r0 + 1));
            }
            else
                merged.Add((a, b - a + 1));
        }
        return merged;
    }

    // ── DataArrayTexture (sampler2DArray): an engine texture array, RGBA8 layers ──
    private sealed class ArrayEntry
    {
        public ETexture? Tex; public int Version = -1, W, H, D, SamplerKey; public bool Srgb;
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DataArrayTexture, ArrayEntry> _arrays = new();
    private static ETexture? GetArray(DataArrayTexture t)
    {
        var e = _arrays.GetValue(t, _ => new ArrayEntry());
        var img = t.image as DataImage;
        if (img == null)
            return e.Tex;
        int w = img.width, h = img.height, d = Math.Max(1, img.depth);
        bool srgb = t.colorSpace == THREE.SRGBColorSpace;
        int samp = HashCode.Combine(t.wrapS, t.wrapT, t.magFilter, t.minFilter, t.anisotropy, t.generateMipmaps);
        if (e.Tex != null && e.Version == t.version)
        {
            if (e.SamplerKey != samp)
            {
                e.Tex.ApplySampling(Options(t, false));
                e.SamplerKey = samp;
            }
            return e.Tex;
        }
        bool fresh = e.Tex == null || e.W != w || e.H != h || e.D != d || e.Srgb != srgb;
        if (fresh)
        {
            e.Tex?.Dispose();
            var o = Options(t, false);
            o.Srgb = srgb;
            e.Tex = ETexture.CreateArray("three_array_" + (_seq++), w, h, d, o, register: false);
            e.W = w;
            e.H = h;
            e.D = d;
            e.Srgb = srgb;
            e.SamplerKey = samp;
        }
        if (img.data != null)
        {
            // three re-uploads only the layers in layerUpdates when there are any (and the texture exists)
            IEnumerable<int> layers = !fresh && t.layerUpdates.Count > 0 ? t.layerUpdates.Where(l => l >= 0 && l < d).ToList() : Enumerable.Range(0, d);
            int texels = w * h;
            var buf = new byte[texels * 4];
            foreach (int layer in layers)
            {
                LayerRgba(t, img.data, layer * texels, texels, buf);
                e.Tex!.SetLayer(layer, buf, regenerateMipmaps: false);
            }
            if (t.generateMipmaps && t.minFilter is not (THREE.NearestFilter or THREE.LinearFilter))
                e.Tex!.GenerateMipmaps();
        }
        t.layerUpdates.Clear();
        e.Version = t.version;
        t.onUpdate?.Invoke(t);
        return e.Tex;
    }

    // ── Data3DTexture (sampler3D): an engine 3D texture ──
    private sealed class VolumeEntry
    {
        public ETexture? Tex; public int Version = -1, W, H, D, SamplerKey, Spec;
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Data3DTexture, VolumeEntry> _volumes = new();
    private static unsafe ETexture? Get3D(Data3DTexture t)
    {
        var e = _volumes.GetValue(t, _ => new VolumeEntry());
        if (t.image is not DataImage img)
            return e.Tex;
        int w = Math.Max(1, img.width), h = Math.Max(1, img.height), d = Math.Max(1, img.depth);
        int samp = HashCode.Combine(t.wrapS, t.wrapT, t.wrapR, t.magFilter, t.minFilter);
        TextureOptions Sampling()
        {
            var o = Options(t, false);
            o.Mipmaps = false;
            o.Anisotropy = 1;
            o.WrapR = t.wrapR switch
            {
                THREE.RepeatWrapping => TextureWrap.Repeat,
                THREE.MirroredRepeatWrapping => TextureWrap.Mirror,
                _ => TextureWrap.Clamp
            };
            return o;
        }
        if (e.Tex != null && e.Version == t.version)
        {
            if (e.SamplerKey != samp)
            {
                e.Tex.ApplySampling(Sampling());
                e.SamplerKey = samp;
            }
            return e.Tex;
        }
        var fmt = t.format switch
        {
            THREE.RedFormat => TextureFormat.R,
            THREE.RGFormat => TextureFormat.RG,
            _ => TextureFormat.RGBA
        };
        int comps = fmt switch
        {
            TextureFormat.R => 1,
            TextureFormat.RG => 2,
            _ => 4
        };
        bool isFloat = img.data is Float32Array or Float64Array || (t.type == THREE.HalfFloatType && img.data is Uint16Array);
        var type = !isFloat ? TexelType.UnsignedByte : t.type == THREE.HalfFloatType ? TexelType.HalfFloat : TexelType.Float;
        int spec = HashCode.Combine(w, h, d, (int)fmt, (int)type);
        int n = w * h * d * comps;
        byte[]? bytes = null;
        float[]? floats = null;
        if (img.data != null)
        {
            if (!isFloat)
            {
                bytes = img.data switch
                {
                    Uint8Array u8 when u8.array.Length >= n => u8.array,
                    Uint8ClampedArray c8 when c8.array.Length >= n => c8.array,
                    _ => null
                };
                if (bytes == null)
                {
                    bytes = new byte[n];
                    for (int i = 0; i < n && i < img.data.length; i++)
                        bytes[i] = (byte)Math.Clamp(img.data[i], 0, 255);
                }
            }
            else
            {
                floats = img.data is Float32Array fa && fa.array.Length >= n ? fa.array : new float[n];
                if (!ReferenceEquals(floats, (img.data as Float32Array)?.array))
                    for (int i = 0; i < n && i < img.data.length; i++)
                        floats[i] = img.data is Uint16Array ? (float)DataUtils.fromHalfFloat(img.data[i]) : (float)img.data[i];
            }
        }
        if (e.Tex == null || e.Spec != spec)
        {
            e.Tex?.Dispose();
            fixed (byte* pb = bytes)
            fixed (float* pf = floats)
                e.Tex = ETexture.Create3D("three_vol_" + (_seq++), w, h, d, fmt, type, bytes != null ? pb : floats != null ? pf : null, Sampling(), register: false);
            e.SamplerKey = samp;
            e.Spec = spec;
        }
        else
        {
            fixed (byte* pb = bytes)
            fixed (float* pf = floats)
                if (bytes != null || floats != null)
                    e.Tex.Update3D(bytes != null ? pb : pf);
            if (e.SamplerKey != samp)
            {
                e.Tex.ApplySampling(Sampling());
                e.SamplerKey = samp;
            }
        }
        e.W = w;
        e.H = h;
        e.D = d;
        e.Version = t.version;
        t.onUpdate?.Invoke(t);
        return e.Tex;
    }

    /// <summary>One layer as RGBA8 (byte RGBA / RG / Red data, or float data clamped to 0..1).</summary>
    private static void LayerRgba(Texture t, TypedArray data, int texelOffset, int texels, byte[] dst)
    {
        int comps = t.format switch
        {
            THREE.RedFormat => 1,
            THREE.RGFormat => 2,
            THREE.RGBFormat => 3,
            _ => 4
        };
        bool bytes = data is Uint8Array or Uint8ClampedArray;
        byte[]? raw = data switch
        {
            Uint8Array u8 => u8.array,
            Uint8ClampedArray u8c => u8c.array,
            _ => null
        };
        if (raw != null && comps == 4 && raw.Length >= (texelOffset + texels) * 4)
        {
            System.Buffer.BlockCopy(raw, texelOffset * 4, dst, 0, texels * 4);
            return;
        }
        for (int i = 0; i < texels; i++)
        {
            int si = (texelOffset + i) * comps;
            for (int c = 0; c < 4; c++)
            {
                double v = c < comps ? (si + c < data.length ? data[si + c] : 0) : c == 3 ? (bytes ? 255 : 1) : 0;
                if (comps == 1 && c > 0 && c < 3)
                    v = 0;
                dst[i * 4 + c] = bytes ? (byte)Math.Clamp(v, 0, 255) : (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);
            }
        }
    }

    /// <summary>The engine texture for <paramref name="t"/> (uploaded / updated first) — what <c>CanvasTexture.ToTexture()</c> hands out.</summary>
    public static ETexture? EngineTexture(Texture t) => Get(t);

    /// <summary>Float32 / Float64 / half-float (Uint16 + HalfFloatType) DataTexture data as engine float texels.</summary>
    private static bool FloatData(Texture t, DataImage d, out float[] data, out TextureFormat fmt, out bool half)
    {
        data = Array.Empty<float>();
        fmt = TextureFormat.RGBA;
        half = false;
        if (d.data == null)
            return false;
        bool f32 = d.data is Float32Array or Float64Array, f16 = t.type == THREE.HalfFloatType && d.data is Uint16Array;
        if (!f32 && !f16)
            return false;
        half = f16 || t.type == THREE.HalfFloatType;
        int comps;
        (fmt, comps) = t.format switch
        {
            THREE.RedFormat => (TextureFormat.R, 1),
            THREE.RGFormat => (TextureFormat.RG, 2),
            THREE.RGBFormat => (TextureFormat.RGB, 3),
            THREE.AlphaFormat => (TextureFormat.RGBA, 1),
            _ => (TextureFormat.RGBA, 4),
        };
        int w = d.width, h = d.height, outC = t.format == THREE.AlphaFormat ? 4 : comps;
        // fast path: Float32 data already in texel order (no flip) is uploaded straight from its backing array
        if (d.data is Float32Array fa && !t.flipY && t.format != THREE.AlphaFormat && fa.array.Length >= w * h * comps)
        {
            data = fa.array.Length == w * h * comps ? fa.array : fa.array[..(w * h * comps)];
            return true;
        }
        data = new float[w * h * outC];
        if (d.data is Float32Array fr && t.format != THREE.AlphaFormat && fr.array.Length >= w * h * comps)
        {
            int row = w * comps;
            for (int y = 0; y < h; y++)
                Array.Copy(fr.array, y * row, data, (t.flipY ? h - 1 - y : y) * row, row);
            return true;
        }
        for (int y = 0; y < h; y++)
        {
            int row = t.flipY ? h - 1 - y : y;
            for (int x = 0; x < w; x++)
            {
                int si = (y * w + x) * comps, di = (row * w + x) * outC;
                for (int c = 0; c < comps; c++)
                {
                    double v = d.data[si + c];
                    float f = f16 ? (float)DataUtils.fromHalfFloat(v) : (float)v;
                    if (t.format == THREE.AlphaFormat)
                        data[di + 3] = f;
                    else
                        data[di + c] = f;
                }
            }
        }
        return true;
    }

    /// <summary>RGBA8 pixels in GL row order (row 0 = v 0).</summary>
    private static byte[]? Pixels(Texture t, out int w, out int h)
    {
        w = h = 0;
        switch (t.image)
        {
            case ITextureImage img:
                {
                    w = img.width;
                    h = img.height;
                    var src = img.GetRgba();
                    if (w <= 0 || h <= 0 || src.Length < w * h * 4)
                        return null;
                    var dst = new byte[w * h * 4];
                    int row = w * 4;
                    if (t.flipY)
                    for (int y = 0; y < h; y++)
                        src.Slice(y * row, row).CopyTo(dst.AsSpan((h - 1 - y) * row, row));
                    else
                        src[..dst.Length].CopyTo(dst);
                    if (t.premultiplyAlpha)
                        Premultiply(dst);
                    return dst;
                }
            case DataImage d when d.data != null:
                {
                    w = d.width;
                    h = d.height;
                    // fast paths for byte data (Uint8Array / Uint8ClampedArray): RGBA = the backing array itself (uploads copy it)
                    // or row copies, Red = one byte per texel
                    byte[]? raw = d.data switch
                    {
                        Uint8Array u8 => u8.array,
                        Uint8ClampedArray u8c => u8c.array,
                        _ => null
                    };
                    if (raw != null && t.format == THREE.RGBAFormat && raw.Length == w * h * 4 && !t.flipY && !t.premultiplyAlpha)
                        return raw;
                    var dst = new byte[w * h * 4];
                    if (raw != null && t.format == THREE.RGBAFormat && raw.Length >= w * h * 4)
                    {
                        int row = w * 4;
                        if (!t.flipY)
                            System.Buffer.BlockCopy(raw, 0, dst, 0, w * h * 4);
                        else
                        for (int y = 0; y < h; y++)
                            System.Buffer.BlockCopy(raw, y * row, dst, (h - 1 - y) * row, row);
                        if (t.premultiplyAlpha)
                            Premultiply(dst);
                        return dst;
                    }
                    if (raw != null && t.format == THREE.RedFormat && raw.Length >= w * h)
                    {
                        for (int y = 0; y < h; y++)
                        {
                            int src = y * w, o = (t.flipY ? h - 1 - y : y) * w * 4;
                            for (int x = 0; x < w; x++, o += 4)
                            {
                                dst[o] = raw[src + x];
                                dst[o + 3] = 255;
                            }
                        }
                        return dst;
                    }
                    int comps = t.format switch
                    {
                        THREE.RedFormat or THREE.AlphaFormat => 1,
                        THREE.RGFormat => 2,
                        THREE.RGBFormat => 3,
                        _ => 4
                    };
                    bool isFloat = d.data is Float32Array or Float64Array;   // (float data normally goes through FloatData)
                    for (int i = 0; i < w * h; i++)
                    {
                        for (int c = 0; c < 4; c++)
                        {
                            double v;
                            if (c < comps)
                                v = d.data[i * comps + c];
                            else
                                v = c == 3 ? (isFloat ? 1 : 255) : 0;
                            if (t.format == THREE.AlphaFormat)
                            {
                                v = c == 3 ? d.data[i] : 0;
                            }
                            byte b = isFloat ? (byte)Math.Clamp(Math.Round(v * 255.0), 0, 255) : (byte)Math.Clamp(v, 0, 255);
                            int y = i / w, x = i % w;
                            int row = t.flipY ? (h - 1 - y) : y;
                            dst[(row * w + x) * 4 + c] = b;
                        }
                    }
                    if (t.premultiplyAlpha)
                        Premultiply(dst);
                    return dst;
                }
            default:
                return null;
        }
    }

    private static void Premultiply(byte[] p)
    {
        for (int i = 0; i < p.Length; i += 4)
        {
            int a = p[i + 3];
            p[i] = (byte)(p[i] * a / 255);
            p[i + 1] = (byte)(p[i + 1] * a / 255);
            p[i + 2] = (byte)(p[i + 2] * a / 255);
        }
    }

    public static void Dispose(Texture t)
    {
        if (_map.Remove(t, out var e) && e.Tex != null)
            e.Tex.Dispose();
        if (t is DataArrayTexture dat && _arrays.TryGetValue(dat, out var ae))
        {
            ae.Tex?.Dispose();
            _arrays.Remove(dat);
        }
        if (t is Data3DTexture d3 && d3._renderTarget == null && _volumes.TryGetValue(d3, out var ve))
        {
            ve.Tex?.Dispose();
            _volumes.Remove(d3);
        }
    }
}

/// <summary>How a geometry is drawn by the engine.</summary>
internal enum GeoPrim
{
    Triangles, Points, Lines, LineStrip, LineLoop, Wireframe
}

/// <summary>three <see cref="BufferGeometry"/> → engine meshes (per primitive / colour / skinning / sub-range). Attribute
/// edits re-upload in place (no new GPU objects): built-ins refill the interleaved buffer, custom ones their own VBO.</summary>
internal sealed class GeometryBridge
{
    private static readonly Dictionary<BufferGeometry, GeometryBridge> _map = new();
    public static GeometryBridge For(BufferGeometry g)
    {
        if (g._engineBridge is GeometryBridge cached)
            return cached;
        if (!_map.TryGetValue(g, out var b))
            _map[g] = b = new GeometryBridge(g);
        g._engineBridge = b;
        return b;
    }
    public static void Dispose(BufferGeometry g)
    {
        g._engineBridge = null;
        if (_map.Remove(g, out var b))
        foreach (var m in b._meshes.Values)
            m.Mesh.Dispose();
    }

    // ── [perf] per-render structure cache: the built-in attributes, the custom ones, the program-relevant facts ──
    private int _cacheFrame = int.MinValue;
    private static int[] _idxScratch = new int[256];
    private BufferAttribute? _aPos, _aNrm, _aUv, _aCol, _aSkI, _aSkW;
    private GeometryInfo _info;
    private readonly List<(string name, BufferAttribute attr)> _customAttrs = new();
    private static bool IsBuiltin(string name) => name is "position" or "normal" or "uv" or "color" or "skinIndex" or "skinWeight";

    /// <summary>Refresh the structure cache once per render (<paramref name="frame"/>): the attribute set can't change
    /// inside one render.</summary>
    private void CacheStructure(int frame)
    {
        if (_cacheFrame == frame)
            return;
        _cacheFrame = frame;
        // one pass over the attributes (no hashed lookups): the structure stamp, the built-ins, the custom ones
        long ss = _g._structVersion * 977L + (_g.index?.id ?? -1) * 31L + (_g.index?.count ?? 0) + _g.groups.Count * 7919L;
        _aPos = _aNrm = _aUv = _aCol = _aSkI = _aSkW = null;
        bool tangent = false;
        _customAttrs.Clear();
        foreach (var (name, a) in _g.attributes)
        {
            ss = ss * 1_000_003L + StableNameHash(name) * 17L + a.id * 131L + a.count * 3L + a.itemSize;
            switch (name)
            {
                case "position":
                    _aPos = a;
                    break;
                case "normal":
                    _aNrm = a;
                    break;
                case "uv":
                    _aUv = a;
                    break;
                case "color":
                    _aCol = a;
                    break;
                case "skinIndex":
                    _aSkI = a;
                    break;
                case "skinWeight":
                    _aSkW = a;
                    break;
                default:
                    if (name == "tangent")
                        tangent = true;
                    _customAttrs.Add((name, a));
                    break;
            }
        }
        if (ss != _structStamp)
        {
            _structStamp = ss;
            foreach (var e in _meshes.Values)
                e.Mesh.Dispose();
            _meshes.Clear();
        }
        _info = new GeometryInfo(_aNrm != null, _aUv != null, tangent, _aCol?.itemSize ?? 0);
    }

    /// <summary>A cheap, run-stable hash of an attribute name (string.GetHashCode is the randomized Marvin hash: slow).</summary>
    private static int StableNameHash(string s)
    {
        unchecked
        {
            int h = s.Length * 31;
            for (int i = 0; i < s.Length; i++)
                h = h * 31 + s[i];
            return h;
        }
    }

    /// <summary>What the program builder needs to know about the geometry (GeometryInfo.Of), cached per render.</summary>
    public GeometryInfo Info(int frame)
    {
        CacheStructure(frame);
        return _info;
    }

    private readonly BufferGeometry _g;
    private long _structStamp = long.MinValue;
    private readonly Dictionary<(GeoPrim prim, bool colors, bool skinned, int start, int count, bool culled), Entry> _meshes = new();
    private sealed class Entry
    {
        public EMesh Mesh = null!; public float[] Verts = null!; public int VertexVersion; public Dictionary<string, int> CustomVersions = new();
        // [perf] per-attribute versions this entry consumed (update ranges are valid only for the next version) and the
        // index range it was built from (index content updates)
        public readonly Dictionary<BufferAttribute, int> Seen = new(ReferenceEqualityComparer.Instance);
        public GeoPrim Prim; public int Start, Count, IndexVersion = int.MinValue;
    }

    /// <summary>[perf] three's updateRanges, consumed once per attribute version (three uploads them, then clears them):
    /// the version they belong to and the ranges (element offsets, counts).</summary>
    private readonly Dictionary<BufferAttribute, (int version, List<(int start, int count)> ranges)> _ranges = new(ReferenceEqualityComparer.Instance);

    /// <summary>The update ranges of <paramref name="a"/>'s current version (three clears the attribute's own list after the
    /// upload; every engine mesh of this geometry reads the copy), or null for "everything" — no ranges, or an entry that
    /// missed a version.</summary>
    private List<(int start, int count)>? RangesFor(Entry e, BufferAttribute a)
    {
        if (!_ranges.TryGetValue(a, out var r) || r.version != a.version)
        {
            var list = r.ranges ?? new List<(int, int)>();
            list.Clear();
            foreach (var u in a.updateRanges)
                list.Add((u.start, u.count));
            a.updateRanges.Clear();
            _ranges[a] = r = (a.version, list);
        }
        bool consecutive = e.Seen.TryGetValue(a, out int seen) && seen == a.version - 1;
        e.Seen[a] = a.version;
        return consecutive && r.ranges.Count > 0 ? r.ranges : null;
    }

    private GeometryBridge(BufferGeometry g) => _g = g;
    private static readonly bool UploadDebug = Environment.GetEnvironmentVariable("BDV_UPLOAD_DEBUG") == "1";
    private int _debugCount;

    /// <summary>Structure signature: attribute set, counts, index identity, groups.</summary>

    private int BuiltinVersion()
    {
        if (_cacheFrame == int.MinValue)
        {
            int v0 = 0;
            foreach (var n in BuiltinNames)
            {
                var a = _g.getAttribute(n);
                if (a != null)
                    v0 = v0 * 31 + (a is InterleavedBufferAttribute ia ? ia.data.version : a.version) + a.id * 7;
            }
            return v0;
        }
        // (the cached attributes, in BuiltinNames order: the same value as the lookups)
        int v = 0;
        V(ref v, _aPos);
        V(ref v, _aNrm);
        V(ref v, _aUv);
        V(ref v, _aCol);
        V(ref v, _aSkI);
        V(ref v, _aSkW);
        return v;
        static void V(ref int v, BufferAttribute? a)
        {
            if (a != null)
                v = v * 31 + (a is InterleavedBufferAttribute ia ? ia.data.version : a.version) + a.id * 7;
        }
    }

    // ── interleaved buffers: one engine buffer (one VBO) per three InterleavedBuffer, shared by all its attributes and
    //    every engine mesh of every geometry using it; a Float32Array is used in place (no copy) ──
    private sealed class SharedBuffer
    {
        public MeshAttributeBuffer Buf = null!; public int Version = int.MinValue; public TypedArray Array = null!;
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<InterleavedBuffer, SharedBuffer> _shared = new();

    private static SharedBuffer Shared(InterleavedBuffer ib)
    {
        if (!_shared.TryGetValue(ib, out var sb))
        {
            sb = new SharedBuffer { Array = ib.array, Buf = new MeshAttributeBuffer(Floats(ib.array), Math.Max(1, ib.stride)) };
            sb.Version = ib.version;
            ib.updateRanges.Clear();
            _shared.Add(ib, sb);
        }
        return sb;
    }
    private static float[] Floats(TypedArray a)
    {
        if (a is Float32Array { IsStorageView: false } f)
            return f.array;
        var r = new float[a.length];
        for (int i = 0; i < r.Length; i++)
            r[i] = (float)a[i];
        return r;
    }

    /// <summary>three's WebGLAttributes.updateBuffer for an interleaved buffer: upload the update ranges (or everything),
    /// then clear the ranges.</summary>
    private static void SyncShared(InterleavedBuffer ib)
    {
        var sb = Shared(ib);
        if (!ReferenceEquals(sb.Array, ib.array))
        {
            sb.Array = ib.array;
            sb.Buf.SetData(Floats(ib.array));
            sb.Version = ib.version;
            ib.updateRanges.Clear();
            return;
        }
        if (sb.Version == ib.version)
            return;
        sb.Version = ib.version;
        if (ib.array is not Float32Array)
        {
            var d = sb.Buf.Data;
            for (int i = 0; i < d.Length; i++)
                d[i] = (float)ib.array[i];
        }
        sb.Buf.ClearUpdateRanges();
        foreach (var r in ib.updateRanges)
            sb.Buf.AddUpdateRange(r.start, r.count);
        ib.updateRanges.Clear();
        sb.Buf.MarkDirty();
    }

    private static int DivisorOf(BufferAttribute a) => a switch
    {
        InterleavedBufferAttribute ia => ia.data is InstancedInterleavedBuffer iib ? Math.Max(1, iib.meshPerAttribute) : 0,
        InstancedBufferAttribute iba => Math.Max(1, iba.meshPerAttribute),
        _ => 0,
    };

    /// <summary>[webgpu] WebGPU steps an instance attribute once per instance (no divisor &gt; 1): on the RHI an attribute
    /// with meshPerAttribute &gt; 1 is uploaded with each element repeated that many times, at divisor 1 (same values per
    /// instance as GL's divisor).</summary>
    private static bool ExpandDivisor(BufferAttribute a) => Gfx.IsRhi && DivisorOf(a) > 1;

    private static float[] ExpandedFloats(BufferAttribute a)
    {
        int d = DivisorOf(a), isz = Math.Clamp(a.itemSize, 1, 4), n = a.count;
        var f = new float[n * d * isz];
        for (int i = 0; i < n; i++)
            for (int c = 0; c < isz; c++)
            {
                float v = (float)a.getComponent(i, c);
                for (int k = 0; k < d; k++)
                    f[(i * d + k) * isz + c] = v;
            }
        return f;
    }

    private static void AddCustom(EMesh mesh, string name, BufferAttribute a)
    {
        if (ExpandDivisor(a))
        {
            var em = mesh.SetAttribute(name, ExpandedFloats(a), Math.Clamp(a.itemSize, 1, 4), true);
            em.Divisor = 1;
            return;
        }
        if (a is InterleavedBufferAttribute ia)
        {
            var sb = Shared(ia.data);
            mesh.SetAttribute(new MeshAttribute(name, sb.Buf, Math.Clamp(a.itemSize, 1, 4), ia.offset, DivisorOf(a)));
        }
        else
        {
            var ma = mesh.SetAttribute(name, ToFloats(a), Math.Clamp(a.itemSize, 1, 4), a is InstancedBufferAttribute);
            ma.Divisor = DivisorOf(a);
        }
    }

    /// <summary>InstancedBufferGeometry: draw min(instanceCount, what the instanced attributes hold) instances.</summary>
    private void ApplyInstancing(EMesh mesh)
    {
        if (_g is not InstancedBufferGeometry ig)
            return;
        mesh.InstanceCount = Math.Max(0, Math.Min(ig.instanceCount, ig.MaxInstanceCount));
    }
    private static readonly string[] BuiltinNames = { "position", "normal", "uv", "color", "skinIndex", "skinWeight" };

    /// <summary>The engine mesh for (primitive, colours, skinning, index range). <paramref name="count"/> &lt; 0 = whole.</summary>
    public EMesh Get(GeoPrim prim, bool colors, bool skinned, int start, int count, bool frustumCulled, int frame)
    {
        CacheStructure(frame);
        var key = (prim, colors, skinned, start, count, frustumCulled);
        if (!_meshes.TryGetValue(key, out var entry))
        {
            entry = Build(prim, colors, skinned, start, count);
            entry.Mesh.FrustumCulled = frustumCulled;
            _meshes[key] = entry;
        }
        else
            Refresh(entry, colors, skinned);
        ApplyInstancing(entry.Mesh);
        return entry.Mesh;
    }

    private Entry Build(GeoPrim prim, bool colors, bool skinned, int start, int count)
    {
        var verts = Interleave(colors, skinned);
        var e = new Entry { Verts = verts, VertexVersion = BuiltinVersion(), Prim = prim, Start = start, Count = count, IndexVersion = _g.index?.version ?? int.MinValue };
        foreach (var n in BuiltinNames)
        if (_g.getAttribute(n) is { } ba && ba is not InterleavedBufferAttribute)
        {
            e.Seen[ba] = ba.version;
            ba.updateRanges.Clear();
        }
        if (_g.index is { } bix)
        {
            e.Seen[bix] = bix.version;
            bix.updateRanges.Clear();
        }
        var pos = _g.getAttribute("position");
        int vcount = pos?.count ?? 0;
        var idx = BuildIndices(prim, start, count, vcount);
        EMesh mesh = idx == null ? new EMesh(verts, (ushort[]?)null, skinned, colors)
            : vcount <= 65535 ? new EMesh(verts, Array.ConvertAll(idx, i => (ushort)i), skinned, colors)
            : new EMesh(verts, Array.ConvertAll(idx, i => (uint)i), skinned, colors);
        mesh.Primitive = prim switch
        {
            GeoPrim.Points => PrimitiveType.Points,
            GeoPrim.Lines or GeoPrim.Wireframe => PrimitiveType.Lines,
            GeoPrim.LineStrip => PrimitiveType.LineStrip,
            GeoPrim.LineLoop => LoopAsStrip ? PrimitiveType.LineStrip : PrimitiveType.LineLoop,
            _ => PrimitiveType.Triangles,
        };
        foreach (var (name, a) in _g.attributes)
        {
            if (IsBuiltin(name))
                continue;
            if (a is InterleavedBufferAttribute ia)
                SyncShared(ia.data);
            AddCustom(mesh, name, a);
            e.CustomVersions[name] = a.version;
        }
        // three culls instanced geometry by its (often user-set) bounding sphere
        if (_g is InstancedBufferGeometry && _g.boundingSphere is { } bs && bs.radius >= 0)
        {
            var c = bs.center.ToNumerics();
            float r = (float)bs.radius;
            mesh.SetBounds(c - new System.Numerics.Vector3(r), c + new System.Numerics.Vector3(r));
        }
        e.Mesh = mesh;
        return e;
    }

    private void Refresh(Entry e, bool colors, bool skinned)
    {
        int bv = BuiltinVersion();
        if (bv != e.VertexVersion)
        {
            e.VertexVersion = bv;
            // [perf] re-interleave in place, only the vertices the changed attributes' update ranges cover (three uploads
            // just those ranges too); a full update when any changed attribute has no ranges
            int n = _g.getAttribute("position")?.count ?? 0;
            int stride = (skinned ? EMesh.SkinnedFloatsPerVertex : EMesh.FloatsPerVertex) + (colors ? EMesh.ColorFloats : 0);
            if (n * stride == e.Verts.Length)
            {
                int lo = int.MaxValue, hi = 0;
                bool all = false;
                for (int bi = 0; bi < 6; bi++)
                {
                    var a = bi switch
                    {
                        0 => _aPos,
                        1 => _aNrm,
                        2 => _aUv,
                        3 => _aCol,
                        4 => _aSkI,
                        _ => _aSkW
                    };
                    if (a == null || a is InterleavedBufferAttribute)
                    {
                        if (a != null)
                            all = true;
                        continue;
                    }
                    if (e.Seen.TryGetValue(a, out int seen) && seen == a.version)
                        continue;
                    var rr = RangesFor(e, a);
                    if (rr == null)
                    {
                        all = true;
                        continue;
                    }
                    int isz = Math.Max(1, a.itemSize);
                    foreach (var (st, cn) in rr)
                    {
                        lo = Math.Min(lo, Math.Max(0, st / isz));
                        hi = Math.Max(hi, Math.Min(n, (st + cn + isz - 1) / isz));
                    }
                }
                if (all || lo >= hi)
                {
                    lo = 0;
                    hi = n;
                }
                if (UploadDebug && _debugCount++ < 3)
                    System.Console.WriteLine($"[geom] re-interleave '{_g.name}' {_g.type} verts={n} range={lo}..{hi} attrs={string.Join(",", _g.attributes.Keys)}");
                InterleaveInto(e.Verts, colors, skinned, lo, hi);
                e.Mesh.VertexRangeChanged(lo, hi - lo);
            }
            else
            {
                var v = Interleave(colors, skinned);
                if (v.Length == e.Verts.Length)
                    e.Mesh.UpdateVertexData(v);
            }
        }
        // [parity] index content updates (index.needsUpdate): rebuild the entry's indices (three uploads the index buffer)
        if (_g.index is { } ix && ix.version != e.IndexVersion && e.Mesh.Indexed)
        {
            e.IndexVersion = ix.version;
            var rr = e.Prim != GeoPrim.Wireframe ? RangesFor(e, ix) : null;
            if (rr != null)
            {
                // [perf] only the update ranges (three uploads just those): engine index p = geometry index − group start
                int gs = Math.Max(0, e.Start), ge = e.Count < 0 ? ix.count : Math.Min(ix.count, e.Start + e.Count);
                foreach (var (st, cn) in rr)
                {
                    int a0 = Math.Max(st, gs), a1 = Math.Min(st + cn, ge);
                    if (a1 <= a0)
                        continue;
                    if (_idxScratch.Length < a1 - a0)
                        _idxScratch = new int[Math.Max(a1 - a0, _idxScratch.Length * 2)];
                    for (int i = a0; i < a1; i++)
                        _idxScratch[i - a0] = (int)ix.getX(i);
                    e.Mesh.UpdateIndexRange(a0 - gs, _idxScratch.AsSpan(0, a1 - a0));
                }
            }
            else
            {
                if (e.Prim == GeoPrim.Wireframe)
                    RangesFor(e, ix);   // (consume the ranges: three clears them on upload)
                var idx = BuildIndices(e.Prim, e.Start, e.Count, _g.getAttribute("position")?.count ?? 0);
                if (idx != null)
                    e.Mesh.UpdateIndexData(idx);
            }
        }
        foreach (var (name, a) in _customAttrs)
        {
            if (a is InterleavedBufferAttribute ia0 && ExpandDivisor(a))
            {
                // [webgpu] an expanded copy (ExpandDivisor): rebuilt when the interleaved buffer changes
                if (e.CustomVersions.TryGetValue(name, out int iv) && iv == ia0.data.version && e.Mesh.GetAttribute(name) != null)
                    continue;
                e.CustomVersions[name] = ia0.data.version;
                AddCustom(e.Mesh, name, a);
                e.Mesh.GetAttribute(name)?.MarkDirty();
                continue;
            }
            if (a is InterleavedBufferAttribute ia)
            {
                SyncShared(ia.data);   // once per buffer change, whichever attribute / mesh sees it first
                var cur = e.Mesh.GetAttribute(name);
                if (cur == null || !ReferenceEquals(cur.Buffer, Shared(ia.data).Buf) || cur.Offset != ia.offset)
                    AddCustom(e.Mesh, name, a);
                else
                    cur.Divisor = DivisorOf(a);
                continue;
            }
            if (e.CustomVersions.TryGetValue(name, out int ver) && ver == a.version)
                continue;
            e.CustomVersions[name] = a.version;
            var ma = e.Mesh.GetAttribute(name);
            var rr = RangesFor(e, a);
            if (ma != null && ma.Buffer == null && ma.Data.Length == a.count * Math.Clamp(a.itemSize, 1, 4) && a.itemSize <= 4)
            {
                // [perf] only the update ranges (floats), else everything
                if (rr != null)
                {
                    foreach (var (st, cn) in rr)
                    {
                        CopyFloats(a, ma.Data, st, cn);
                        ma.MarkDirtyRange(st, cn);
                    }
                }
                else
                {
                    CopyFloats(a, ma.Data);
                    ma.MarkDirty();
                }
                continue;
            }
            AddCustom(e.Mesh, name, a);
            ma = e.Mesh.GetAttribute(name);
            ma?.MarkDirty();
        }
    }

    private static float[] ToFloats(BufferAttribute a)
    {
        var f = new float[a.count * a.itemSize];
        CopyFloats(a, f);
        return f;
    }
    /// <summary>[perf] Floats [<paramref name="start"/>, start + count) of the attribute's array (three's element offsets).</summary>
    private static void CopyFloats(BufferAttribute a, float[] dst, int start, int count)
    {
        int s = Math.Max(0, start), e = Math.Min(dst.Length, start + count);
        if (e <= s)
            return;
        if (a.FloatArray != null && !a.normalized)
        {
            Array.Copy(a.FloatArray, s, dst, s, Math.Min(e, a.FloatArray.Length) - s);
            return;
        }
        int sz = Math.Max(1, a.itemSize);
        for (int k = s; k < e; k++)
            dst[k] = (float)a.getComponent(k / sz, k % sz);
    }
    private static void CopyFloats(BufferAttribute a, float[] dst)
    {
        if (a.FloatArray != null && !a.normalized)
        {
            Array.Copy(a.FloatArray, dst, Math.Min(dst.Length, a.FloatArray.Length));
            return;
        }
        int n = a.count, s = a.itemSize;
        for (int i = 0; i < n; i++)
            for (int c = 0; c < s && c < 4; c++)
                dst[i * s + c] = (float)a.getComponent(i, c);
    }

    /// <summary>[perf] Interleave vertices [<paramref name="lo"/>, <paramref name="hi"/>) into <paramref name="v"/> in place.</summary>
    private void InterleaveInto(float[] v, bool colors, bool skinned, int lo, int hi) => Interleave(colors, skinned, v, lo, hi);

    private float[] Interleave(bool colors, bool skinned) => Interleave(colors, skinned, null, 0, int.MaxValue);

    private float[] Interleave(bool colors, bool skinned, float[]? into, int lo, int hi)
    {
        var pos = _g.getAttribute("position");
        int n = pos?.count ?? 0;
        var nrm = _g.getAttribute("normal");
        var uv = _g.getAttribute("uv");
        var col = colors ? _g.getAttribute("color") : null;
        var si = skinned ? _g.getAttribute("skinIndex") : null;
        var sw = skinned ? _g.getAttribute("skinWeight") : null;
        int stride = (skinned ? EMesh.SkinnedFloatsPerVertex : EMesh.FloatsPerVertex) + (colors ? EMesh.ColorFloats : 0);
        var v = into ?? new float[n * stride];
        int i0 = Math.Max(0, lo), i1 = Math.Min(n, hi);
        var pf = pos?.FloatArray;
        bool pfast = pf != null && pos!.itemSize == 3 && !pos.normalized;
        var nf = nrm?.FloatArray;
        bool nfast = nf != null && nrm!.itemSize == 3 && !nrm.normalized;
        var uf = uv?.FloatArray;
        bool ufast = uf != null && uv!.itemSize == 2 && !uv.normalized;
        for (int i = i0; i < i1; i++)
        {
            int o = i * stride;
            if (pfast)
            {
                v[o] = pf![i * 3];
                v[o + 1] = pf[i * 3 + 1];
                v[o + 2] = pf[i * 3 + 2];
            }
            else
            {
                v[o] = (float)pos!.getX(i);
                v[o + 1] = pos.itemSize > 1 ? (float)pos.getY(i) : 0;
                v[o + 2] = pos.itemSize > 2 ? (float)pos.getZ(i) : 0;
            }
            if (nrm != null)
            {
                if (nfast)
                {
                    v[o + 3] = nf![i * 3];
                    v[o + 4] = nf[i * 3 + 1];
                    v[o + 5] = nf[i * 3 + 2];
                }
                else
                {
                    v[o + 3] = (float)nrm.getX(i);
                    v[o + 4] = (float)nrm.getY(i);
                    v[o + 5] = (float)nrm.getZ(i);
                }
            }
            if (uv != null)
            {
                if (ufast)
                {
                    v[o + 6] = uf![i * 2];
                    v[o + 7] = uf[i * 2 + 1];
                }
                else
                {
                    v[o + 6] = (float)uv.getX(i);
                    v[o + 7] = (float)uv.getY(i);
                }
            }
            int k = o + 8;
            if (skinned)
            {
                if (si != null)
                {
                    v[k] = (float)si.getX(i);
                    v[k + 1] = (float)si.getY(i);
                    v[k + 2] = (float)si.getZ(i);
                    v[k + 3] = (float)si.getW(i);
                }
                if (sw != null)
                {
                    v[k + 4] = (float)sw.getX(i);
                    v[k + 5] = (float)sw.getY(i);
                    v[k + 6] = (float)sw.getZ(i);
                    v[k + 7] = (float)sw.getW(i);
                }
                k += 8;
            }
            if (colors)
            {
                if (col != null)
                {
                    v[k] = (float)col.getX(i);
                    v[k + 1] = (float)col.getY(i);
                    v[k + 2] = (float)col.getZ(i);
                    v[k + 3] = col.itemSize >= 4 ? (float)col.getW(i) : 1f;
                }
                else
                {
                    v[k] = v[k + 1] = v[k + 2] = v[k + 3] = 1f;
                }
            }
        }
        return v;
    }

    /// <summary>Index list for a primitive over [start, start+count) of the draw order (null = draw arrays).
    /// Material groups keep their own (static) index range — several groups of one geometry draw at once, and an engine
    /// mesh has one draw range; geometry.drawRange is applied on top with Mesh.SetDrawRange (no new meshes).</summary>
    /// <summary>[webgpu] WebGPU has no line loops: on the RHI a LineLoop is drawn as an indexed line strip closed by
    /// repeating its first vertex (GL keeps GL_LINE_LOOP). A partial draw range of a loop then covers its first count
    /// indices, without the closing segment.</summary>
    internal static bool LoopAsStrip => Gfx.IsRhi;

    private int[]? BuildIndices(GeoPrim prim, int start, int count, int vcount)
    {
        var index = _g.index;
        int total = index?.count ?? vcount;
        int s = Math.Max(0, start), e = count < 0 ? total : Math.Min(total, start + count);
        if (prim == GeoPrim.Wireframe)
        {
            var l = new List<int>((e - s) * 2);
            for (int i = s; i + 2 < e; i += 3)
            {
                int a = I(i), b = I(i + 1), c = I(i + 2);
                l.Add(a);
                l.Add(b);
                l.Add(b);
                l.Add(c);
                l.Add(c);
                l.Add(a);
            }
            return l.ToArray();
        }
        if (prim == GeoPrim.LineLoop && LoopAsStrip)
        {
            // [webgpu] no line loops: an indexed strip through the vertices and back to the first
            if (e - s < 2)
                return null;
            var lp = new int[e - s + 1];
            for (int i = s; i < e; i++)
                lp[i - s] = I(i);
            lp[e - s] = I(s);
            return lp;
        }
        if (index == null && s == 0 && e == total)
            return null;
        var r = new int[Math.Max(0, e - s)];
        for (int i = s; i < e; i++)
            r[i - s] = I(i);
        return r;

        int I(int i) => index != null ? (int)index.getX(i) : i;
    }
}

/// <summary>three material → engine material(s) + program. One engine material per (program, castShadow, receiveShadow,
/// renderOrder, sprite center) because those are per-object in three but per-material in the engine.</summary>
internal sealed class MaterialBridge
{
    private static readonly Dictionary<Material, MaterialBridge> _map = new();
    private static readonly Dictionary<EMaterial, EngineMatInfo> _info = new();
    private static int _seq;

    public static MaterialBridge For(Material m)
    {
        if (m._bridge != null)
            return m._bridge;
        var b = new MaterialBridge(m);
        m._bridge = b;
        _map[m] = b;
        return b;
    }
    public static EngineMatInfo? Info(EMaterial em) => _info.TryGetValue(em, out var i) ? i : null;
    public static void Dispose(Material m)
    {
        if (!_map.Remove(m, out var b))
            return;
        foreach (var (_, em) in b._engine)
        {
            _info.Remove(em);
            em.Persistent = false;
            em.Dispose();
        }
        b._engine.Clear();
        m._bridge = null;
    }

    public readonly Material Material;
    /// <summary>ShaderMaterial uniforms, or (built-in materials) the clone of the ShaderLib entry's uniforms the program was made
    /// with — the object onBeforeCompile receives (custom uniforms land there).</summary>
    public Uniforms? CustomUniforms;
    /// <summary>The ShaderLib entry <see cref="CustomUniforms"/> was cloned from (built-in materials): its r186 names are the
    /// material's own (filled from the material), the rest are uploaded from <see cref="CustomUniforms"/>.</summary>
    public ShaderLibShader? LibEntry;
    private Uniforms? _uploadSrc;
    private int _uploadVersion = -1;
    private readonly List<KeyValuePair<string, Uniform>> _upload = new();
    /// <summary>The uniforms of <see cref="CustomUniforms"/> the binder uploads (all of a ShaderMaterial's; a built-in material's
    /// except the ones its ShaderLib entry defines in r186).</summary>
    internal List<KeyValuePair<string, Uniform>> UploadList()
    {
        var cu = CustomUniforms;
        if (cu == null)
        {
            _upload.Clear();
            _uploadSrc = null;
            return _upload;
        }
        if (ReferenceEquals(cu, _uploadSrc) && _uploadVersion == cu._structVersion && !_uploadDirty(cu))
            return _upload;
        _upload.Clear();
        var builtin = LibEntry?.BuiltinNames;
        foreach (var kv in cu.Map)
        if (builtin == null || !builtin.Contains(kv.Key))
            _upload.Add(kv);
        _uploadSrc = cu;
        _uploadVersion = cu._structVersion;
        return _upload;
    }
    // (a Uniform object replaced under the same name keeps _structVersion: compare the cached entries' objects)
    private bool _uploadDirty(Uniforms cu)
    {
        foreach (var kv in _upload)
        if (!cu.Map.TryGetValue(kv.Key, out var u) || !ReferenceEquals(u, kv.Value))
            return true;
        return false;
    }
    private readonly Dictionary<long, (ProgramParams p, ProgramSet set)> _programs = new();
    private int _programsVersion = int.MinValue;
    private readonly Dictionary<(ProgramSet set, bool cast, bool receive, int order, double cx, double cy), EMaterial> _engine = new();
    /// <summary>[batching] One batch key per colour-pass-identical engine material set (they differ only in castShadow).</summary>
    private readonly Dictionary<(ProgramSet set, bool receive, int order, double cx, double cy), object> _batchKeys = new();

    private MaterialBridge(Material m)
    {
        Material = m;
        if (m is ShaderMaterial sm)
            CustomUniforms = sm.UniformsObject;
    }

    /// <summary>Cheap per-frame signature of everything the program depends on (no allocation).</summary>
    private long Stamp(DrawKind kind, in GeometryInfo gi, ThreeFrame f)
    {
        var m = Material;
        long bits = 0;
        int b = 0;
        void Bit(bool v)
        {
            if (v)
                bits |= 1L << b;
            b++;
        }
        Bit(m.map != null);
        Bit(m.alphaMap != null);
        Bit(m.aoMap != null);
        Bit(m.lightMap != null);
        Bit(m.bumpMap != null);
        Bit(m.normalMap != null);
        Bit(m.normalMapType == THREE.ObjectSpaceNormalMap);
        Bit(m.displacementMap != null);
        Bit(m.emissiveMap != null);
        Bit(m.metalnessMap != null);
        Bit(m.roughnessMap != null);
        Bit(m.specularMap != null);
        Bit(m.gradientMap != null);
        Bit(m.matcap != null);
        Bit(m.alphaTest > 0);
        Bit(m.vertexColors);
        Bit(m.flatShading);
        Bit(m.wireframe);
        Bit(m.fog);
        Bit(m.transparent);
        Bit(m.toneMapped);
        Bit(m.dithering);
        Bit(m.premultipliedAlpha);
        Bit(m.alphaHash);
        Bit(m.alphaToCoverage);
        Bit(gi.HasNormals);
        Bit(gi.HasUvs);
        Bit(gi.HasTangents);
        Bit(m.map?.channel == 1);
        Bit(m.aoMap?.channel == 1);
        Bit(m.lightMap?.channel == 1);
        long h = bits;
        h = h * 31 + m.side;
        h = h * 31 + m.blending;
        h = h * 31 + (int)kind;
        h = h * 31 + gi.ColorItemSize + (gi.BatchingColor ? 16 : 0);
        h = h * 31 + (m.clippingPlanes?.Count ?? 0) + (m.clipIntersection ? 100 : 0);
        h = h * 1_000_003 + f.ProgramStateVersion;
        if (m.envMap != null)
            h = h * 8191 + (EnvMaps.Get(m.envMap)?.height ?? 0) * 8 + (m.envMap.mapping & 7) + m.combine * 4096;
        else if (f.Environment != null)
            h = h * 7 + 1 + m.combine;
        if (m is MeshPhysicalMaterial ph)
        {
            h = h * 31 + (ph.clearcoat > 0 ? 1 : 0) + (ph.sheen > 0 ? 2 : 0) + (ph.iridescence > 0 ? 4 : 0) + (ph.clearcoatMap != null ? 8 : 0)
                + (ph.clearcoatNormalMap != null ? 16 : 0) + (ph.clearcoatRoughnessMap != null ? 32 : 0) + (ph.sheenColorMap != null ? 64 : 0)
                + (ph.sheenRoughnessMap != null ? 128 : 0) + (ph.specularColorMap != null ? 256 : 0) + (ph.specularIntensityMap != null ? 512 : 0)
                + (ph.iridescenceMap != null ? 1024 : 0) + (ph.iridescenceThicknessMap != null ? 2048 : 0);
        }
        if (m is MeshDepthMaterial md)
            h = h * 31 + md.depthPacking;
        if (m is PointsMaterial pm)
            h = h * 31 + (pm.sizeAttenuation ? 1 : 0);
        if (m is SpriteMaterial sp)
            h = h * 31 + (sp.sizeAttenuation ? 1 : 0);
        if (m is ShaderMaterial sm)
            h = h * 31 + sm.vertexShader.Length * 7 + sm.fragmentShader.Length + (sm.lights ? 3 : 0) + (sm.defines?.Count ?? 0) * 13;
        return h;
    }

    /// <summary>The program for drawing this material on <paramref name="kind"/> with geometry <paramref name="gi"/>.</summary>
    public ProgramSet Program(DrawKind kind, in GeometryInfo gi, ThreeFrame f)
    {
        // material.needsUpdate (version bump) re-derives the program, like three — the cache of this material's
        // programs is dropped instead of keyed by version, so per-frame needsUpdate (e.g. animated materials) stays bounded
        if (_programsVersion != Material.version)
        {
            _programs.Clear();
            _programsVersion = Material.version;
        }
        long stamp = Stamp(kind, gi, f);
        if (_programs.TryGetValue(stamp, out var hit))
            return hit.set;
        var p = ProgramBuilder.GetParameters(Material, kind, gi, f);
        string vs, fs;
        bool userGlsl = false;
        if (Material is ShaderMaterial sm)
        {
            vs = sm.vertexShader;
            fs = sm.fragmentShader;
            userGlsl = true;
        }
        else
        {
            // three: the program of a built-in material comes from its ShaderLib entry (sources and a clone of its uniforms —
            // uniforms a game added to the entry are uploaded like the material's own)
            var lib = THREE.ShaderLib.TryGetValue(ShaderLibrary.KeyFor(Material)!, out var entry) ? entry : null;
            if (lib != null)
            {
                vs = lib.vertexShader;
                fs = lib.fragmentShader;
                if (CustomUniforms == null)
                {
                    CustomUniforms = lib.uniforms.clone();
                    LibEntry = lib;
                }
            }
            else
            {
                var src = ShaderChunkSource.Lib[p.ShaderID!];
                vs = src.Vertex;
                fs = src.Fragment;
            }
        }
        if (Material.onBeforeCompile != null)
        {
            CustomUniforms ??= new Uniforms();
            var shader = new ShaderObject(CustomUniforms, vs, fs, Material.defines ?? new Dictionary<string, object?>()) { shaderName = Material.type };
            Material.onBeforeCompile(shader, WebGLRenderer.Current);
            vs = shader.vertexShader;
            fs = shader.fragmentShader;
            if (shader.uniforms is Uniforms u)
                CustomUniforms = u;
            if (shader.defines != null && shader.defines.Count > 0)
                p.Defines = shader.defines;
            userGlsl = true;
        }
        string key = p.ComputeKey(vs, fs) + (userGlsl ? "|U" + vs.GetHashCode() + "/" + fs.GetHashCode() : "");
        var set = ProgramSet.Get(key, p, vs, fs, userGlsl, (Material.name.Length > 0 ? Sanitize(Material.name) : Material.type) + "_" + (ProgramSet.Count));
        _programs[stamp] = (p, set);
        return set;
    }

    private static string Sanitize(string s) => new(s.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    /// <summary>The engine material for one draw. Render state is re-synced every call (plain assignments).
    /// TODO(render): per-object MeshComponent.CastShadows / ReceiveShadows (+ Material.ReceiveShadows) instead of one engine
    /// material per (program, castShadow, receiveShadow, renderOrder, sprite centre).</summary>
    public EMaterial Engine(ProgramSet set, bool castShadow, bool receiveShadow, int renderOrder, Vector2? spriteCenter)
    {
        var key = (set, castShadow, receiveShadow, renderOrder, spriteCenter?.x ?? 0.5, spriteCenter?.y ?? 0.5);
        if (!_engine.TryGetValue(key, out var em))
        {
            em = new EMaterial($"three_mat_{Material.id}_{_seq++}", "", BdvEngine.Color.White, set.Static) { Persistent = true, ShadowUsesShader = false, SortId = Material.id };
            _engine[key] = em;
            var bk = (set, receiveShadow, renderOrder, key.Item5, key.Item6);
            if (!_batchKeys.TryGetValue(bk, out var batchKey))
                _batchKeys[bk] = batchKey = new object();
            em.DrawBatchKey = batchKey;
            _info[em] = new EngineMatInfo { Bridge = this, ReceiveShadow = receiveShadow, SpriteCenter = spriteCenter?.clone() };
        }
        SyncState(em, castShadow, receiveShadow, renderOrder);
        return em;
    }

    private void SyncState(EMaterial em, bool castShadow, bool receiveShadow, int renderOrder)
    {
        var m = Material;
        // three blends whenever blending != NoBlending; `transparent` only moves the object to the sorted list. The
        // engine sorts every blended material, so: transparent or a non-normal blending → a blended engine material.
        bool blended = m.blending != THREE.NoBlending && (m.transparent || m.blending is THREE.AdditiveBlending or THREE.SubtractiveBlending
                                                                         or THREE.MultiplyBlending or THREE.CustomBlending);
        BlendMode blend = blended ? (m.blending == THREE.AdditiveBlending && !m.premultipliedAlpha ? BlendMode.Additive : BlendMode.Alpha)
                                  : m.alphaTest > 0 ? BlendMode.Cutout : BlendMode.Opaque;
        em.Blend = blend;
        em.CustomBlend = blended ? BlendFor(m) : null;   // Normal/Additive (straight alpha) = the engine's own + ThreeAlpha
        em.AlphaCutoff = (float)Math.Max(m.alphaTest, 0.0001);
        em.DepthWrite = m.depthWrite;
        em.DepthTest = m.depthTest;
        em.DepthFunc = (DepthCompare)Math.Clamp(m.depthFunc, 0, 7);   // three's NeverDepth … NotEqualDepth order
        em.ColorWrite = m.colorWrite;
        em.AlphaToCoverage = m.alphaToCoverage;
        em.PolygonOffset = m.polygonOffset ? new System.Numerics.Vector2((float)m.polygonOffsetFactor, (float)m.polygonOffsetUnits) : null;
        // side: Back culls front faces, Double on a transparent material = three's two passes (back faces, then front)
        em.Side = m.side switch
        {
            THREE.BackSide => MaterialSide.Back,
            THREE.DoubleSide => MaterialSide.Double,
            _ => MaterialSide.Front
        };
        em.ForceSinglePass = m.forceSinglePass;
        em.ShadowSide = m.shadowSide switch
        {
            THREE.FrontSide => MaterialSide.Front,
            THREE.BackSide => MaterialSide.Back,
            THREE.DoubleSide => MaterialSide.Double,
            _ => null
        };
        em.CastShadows = castShadow;
        em.ReceiveShadows = receiveShadow;
        em.RenderOrder = renderOrder;
        var c = m.color;
        em.ColorLinear = new System.Numerics.Vector4((float)c.r, (float)c.g, (float)c.b, (float)m.opacity);
        em.AlphaMap = m.alphaMap != null ? TextureBridge.Get(m.alphaMap) : null;
        // shadow cut-outs: the engine depth pass alpha-tests the diffuse texture of Cutout materials (base map alpha;
        // three also applies alphaMap there — the engine's shadow pass cuts by the base map only)
        if (blend == BlendMode.Cutout && castShadow && m.map != null)
        {
            var et = TextureBridge.Get(m.map);
            if (et != null && !ReferenceEquals(em.DiffuseTexture, et))
                em.SetDiffuseTexture(et);
            em.UvScale = new System.Numerics.Vector2((float)m.map.repeat.x, (float)m.map.repeat.y);
            em.UvOffset = new System.Numerics.Vector2((float)m.map.offset.x, (float)m.map.offset.y);
        }
    }

    /// <summary>three's WebGLState.setBlending as an engine <see cref="BlendState"/> (null = the engine's own function).</summary>
    private static BlendState? BlendFor(Material m)
    {
        static BlendFactor F(int f) => (BlendFactor)Math.Clamp(f - THREE.ZeroFactor, 0, 14);
        static BlendEquation E(int e) => (BlendEquation)Math.Clamp(e - THREE.AddEquation, 0, 4);
        if (m.blending == THREE.CustomBlending)
            return new BlendState(F(m.blendSrc), F(m.blendDst), F(m.blendSrcAlpha ?? m.blendSrc), F(m.blendDstAlpha ?? m.blendDst),
                                  E(m.blendEquation), E(m.blendEquationAlpha ?? m.blendEquation));
        if (m.premultipliedAlpha)
            return m.blending switch
            {
                THREE.AdditiveBlending => new BlendState(BlendFactor.One, BlendFactor.One),
                THREE.SubtractiveBlending => new BlendState(BlendFactor.Zero, BlendFactor.OneMinusSrcColor, BlendFactor.Zero, BlendFactor.One),
                THREE.MultiplyBlending => new BlendState(BlendFactor.DstColor, BlendFactor.OneMinusSrcAlpha, BlendFactor.Zero, BlendFactor.One),
                _ => new BlendState(BlendFactor.One, BlendFactor.OneMinusSrcAlpha, BlendFactor.One, BlendFactor.OneMinusSrcAlpha),
            };
        // straight alpha: three only supports Normal / Additive here (Subtractive / Multiply log an error and keep the
        // previous function) — use the premultiplied factors, the only meaningful ones
        return m.blending switch
        {
            THREE.SubtractiveBlending => new BlendState(BlendFactor.Zero, BlendFactor.OneMinusSrcColor, BlendFactor.Zero, BlendFactor.One),
            THREE.MultiplyBlending => new BlendState(BlendFactor.DstColor, BlendFactor.OneMinusSrcAlpha, BlendFactor.Zero, BlendFactor.One),
            _ => null,
        };
    }
}
