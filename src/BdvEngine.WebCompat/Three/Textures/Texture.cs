using System.Dynamic;

namespace BdvEngine.Three;

/// <summary>
/// Pixel source of a <see cref="Texture"/>. Implement it to feed any image into the three layer — the canvas
/// agent's <c>Canvas2D</c> does, so <c>new CanvasTexture(canvas)</c> just works. Pixels are RGBA8, row 0 = TOP of the
/// image (as files and canvases store them); the renderer re-reads them whenever the texture's
/// <c>needsUpdate = true</c> bumps its <c>version</c>.
/// </summary>
public interface ITextureImage
{
    int width
    {
        get;
    }
    int height
    {
        get;
    }
    /// <summary>RGBA8, <c>width * height * 4</c> bytes, row 0 = top.</summary>
    ReadOnlySpan<byte> GetRgba();
}

/// <summary>An <see cref="ITextureImage"/> that knows which rows changed since it was last uploaded — a repaint then
/// re-uploads only those rows (Texture.UpdateFrom). <see cref="Canvas2D"/> images (CanvasTexture) implement it.</summary>
public interface IPartialTextureImage : ITextureImage
{
    /// <summary>Rows [top, bottom) changed since the previous call (row 0 = top); top == bottom = nothing.</summary>
    (int top, int bottom) TakeDirtyRows();
    /// <summary>Copy straight-alpha RGBA8 rows [top, bottom) into <paramref name="dst"/>, a full-size image buffer
    /// (<paramref name="flipRows"/>: row y lands at row height − 1 − y).</summary>
    void CopyRows(byte[] dst, int top, int bottom, bool flipRows);
}

/// <summary>A source that already owns a GPU texture (no CPU pixels): the renderer binds it directly.</summary>
public interface IEngineTextureSource
{
    BdvEngine.Texture? EngineTexture
    {
        get;
    }
}

/// <summary>Decoded RGBA8 image (what <see cref="TextureLoader"/> produces; row 0 = top).</summary>
public sealed class TextureImage : ITextureImage
{
    public int width
    {
        get;
    }
    public int height
    {
        get;
    }
    public byte[] data;
    public TextureImage(int width, int height, byte[] data)
    {
        this.width = width;
        this.height = height;
        this.data = data;
    }
    public ReadOnlySpan<byte> GetRgba() => data;
}

/// <summary>three's <c>{ data, width, height }</c> image of a <see cref="DataTexture"/>.</summary>
public sealed class DataImage
{
    public TypedArray? data;
    public int width, height, depth = 1;
}

/// <summary>
/// three.js <c>Texture</c>. Sampling state (wrapS/T, filters, anisotropy, mipmaps, <see cref="colorSpace"/>,
/// <see cref="flipY"/>) and the UV transform (<see cref="offset"/>, <see cref="repeat"/>, <see cref="center"/>,
/// <see cref="rotation"/>) behave like three; set <c>needsUpdate = true</c> after changing pixels or sampling.
/// <c>colorSpace = SRGBColorSpace</c> for colour maps (three's rule), leave it for data maps.
/// </summary>
public class Texture : EventDispatcher
{
    public static object? DEFAULT_IMAGE = null;
    public static int DEFAULT_MAPPING = THREE.UVMapping;
    public static int DEFAULT_ANISOTROPY = 1;
    private static int _textureId;

    public readonly int id = _textureId++;
    public string uuid = MathUtils.generateUUID();
    public string name = "";
    /// <summary>The pixel source: an <see cref="ITextureImage"/>, an <see cref="IEngineTextureSource"/> or a
    /// <see cref="DataImage"/>.</summary>
    public object? image;
    public int mapping, channel, wrapS, wrapT, magFilter, minFilter, anisotropy, format, type;
    public string? internalFormat;
    public Vector2 offset = new(0, 0), repeat = new(1, 1), center = new(0, 0);
    public double rotation;
    public bool matrixAutoUpdate = true;
    public Matrix3 matrix = new();
    public bool generateMipmaps = true, premultiplyAlpha, flipY = true;
    /// <summary>three's <c>texture.mipmaps</c>: user mip levels. For a DataTexture an array of <c>{ data, width, height }</c>
    /// (level 0 first) uploaded as the texture's mip chain instead of <see cref="image"/> (no generated mipmaps).</summary>
    public dynamic mipmaps = new BdvEngine.Js.JsArray<object?>();
    public int unpackAlignment = 4;
    public string colorSpace;
    public dynamic userData = new ExpandoObject();
    public int version;
    public Action<Texture>? onUpdate;
    public bool isRenderTargetTexture;
    public virtual bool isTexture => true;
    public virtual bool isDataTexture => false;
    public virtual bool isCanvasTexture => false;

    public Texture(object? image = null, int? mapping = null, int wrapS = THREE.ClampToEdgeWrapping, int wrapT = THREE.ClampToEdgeWrapping,
                   int magFilter = THREE.LinearFilter, int minFilter = THREE.LinearMipmapLinearFilter, int format = THREE.RGBAFormat,
                   int type = THREE.UnsignedByteType, int? anisotropy = null, string colorSpace = THREE.NoColorSpace)
    {
        this.image = image ?? DEFAULT_IMAGE;
        this.mapping = mapping ?? DEFAULT_MAPPING;
        this.wrapS = wrapS;
        this.wrapT = wrapT;
        this.magFilter = magFilter;
        this.minFilter = minFilter;
        this.format = format;
        this.type = type;
        this.anisotropy = anisotropy ?? DEFAULT_ANISOTROPY;
        this.colorSpace = colorSpace;
    }

    public int width => image switch { ITextureImage i => i.width, DataImage d => d.width, IEngineTextureSource e => e.EngineTexture?.Width ?? 0, _ => 0 };
    public int height => image switch { ITextureImage i => i.height, DataImage d => d.height, IEngineTextureSource e => e.EngineTexture?.Height ?? 0, _ => 0 };
    public bool needsUpdate
    {
        set
        {
            if (value)
                version++;
        }
    }
    /// <summary>Bumped by <see cref="needsPMREMUpdate"/>: a render-target texture used as an environment is re-filtered
    /// (PMREM) when it changes.</summary>
    public int pmremVersion;
    public bool needsPMREMUpdate
    {
        set
        {
            if (value)
                pmremVersion++;
        }
    }
    /// <summary>three's <c>texture.updateRanges</c> (<c>{ start, count }</c> in elements of a DataTexture's data): the
    /// next upload re-sends only the rows those ranges touch. Cleared after the upload.</summary>
    public readonly List<UpdateRange> updateRanges = new();
    public void addUpdateRange(double start, double count) => updateRanges.Add(new UpdateRange { start = (int)start, count = (int)count });
    public void clearUpdateRanges() => updateRanges.Clear();

    public void updateMatrix() => matrix.setUvTransform(offset.x, offset.y, repeat.x, repeat.y, rotation, center.x, center.y);

    public virtual Texture clone() => new Texture().copy(this);
    public Texture copy(Texture s)
    {
        name = s.name;
        image = s.image;
        mipmaps = s.mipmaps is BdvEngine.Js.JsArray<object?> mm ? mm.slice() : s.mipmaps;
        mapping = s.mapping;
        channel = s.channel;
        wrapS = s.wrapS;
        wrapT = s.wrapT;
        magFilter = s.magFilter;
        minFilter = s.minFilter;
        anisotropy = s.anisotropy;
        format = s.format;
        internalFormat = s.internalFormat;
        type = s.type;
        offset.copy(s.offset);
        repeat.copy(s.repeat);
        center.copy(s.center);
        rotation = s.rotation;
        matrixAutoUpdate = s.matrixAutoUpdate;
        matrix.copy(s.matrix);
        generateMipmaps = s.generateMipmaps;
        premultiplyAlpha = s.premultiplyAlpha;
        flipY = s.flipY;
        unpackAlignment = s.unpackAlignment;
        colorSpace = s.colorSpace;
        needsUpdate = true;
        return this;
    }
    public void dispose()
    {
        dispatchEvent(new Event("dispose"));
        Renderers.TextureBridge.Dispose(this);
    }
    public override string ToString() => $"Texture('{name}', {width}x{height})";
}

/// <summary>three.js <c>DataTexture(data, width, height, format = RGBA, type = UnsignedByte)</c>: raw pixels, row 0 =
/// v = 0 (no flipY), nearest filtering by default. Float32 / half-float (Uint16Array + HalfFloatType) data become float
/// textures (no 8-bit quantisation); byte RGBA / Red data upload straight from the typed array.</summary>
public class DataTexture : Texture
{
    public override bool isDataTexture => true;
    public DataTexture(TypedArray? data = null, int width = 1, int height = 1, int format = THREE.RGBAFormat, int type = THREE.UnsignedByteType,
                       int? mapping = null, int wrapS = THREE.ClampToEdgeWrapping, int wrapT = THREE.ClampToEdgeWrapping,
                       int magFilter = THREE.NearestFilter, int minFilter = THREE.NearestFilter, int? anisotropy = null, string colorSpace = THREE.NoColorSpace)
        : base(null, mapping, wrapS, wrapT, magFilter, minFilter, format, type, anisotropy, colorSpace)
    {
        image = new DataImage { data = data, width = width, height = height };
        generateMipmaps = false;
        flipY = false;
        unpackAlignment = 1;
    }
    public override Texture clone() => new DataTexture().copy(this);
}

/// <summary>three.js <c>TextureLoader</c>: decodes PNG/JPG/BMP/TGA from disk (synchronously; callbacks fire before
/// <see cref="load"/> returns). Colour maps still need <c>texture.colorSpace = SRGBColorSpace</c>, as in three.</summary>
public class TextureLoader
{
    public string path = "";
    public TextureLoader setPath(string p)
    {
        path = p;
        return this;
    }
    public Texture load(string url, Action<Texture>? onLoad = null, Action<object>? onProgress = null, Action<Exception>? onError = null)
    {
        var tex = new Texture();
        try
        {
            tex.image = LoadImage(System.IO.Path.Combine(path, url));
            tex.name = url;
            tex.needsUpdate = true;
            onLoad?.Invoke(tex);
        }
        catch (Exception e)
        {
            if (onError != null)
                onError(e);
            else
                System.Console.Error.WriteLine($"THREE.TextureLoader: could not load '{url}': {e.Message}");
        }
        return tex;
    }
    public Task<Texture> loadAsync(string url) => Task.FromResult(load(url));

    /// <summary>Decode an image file to RGBA8 (row 0 = top).</summary>
    public static TextureImage LoadImage(string file)
    {
        if (!System.IO.File.Exists(file))
        {
            if (BdvEngine.Dom.DOM.urlResolver is { } resolve && System.IO.File.Exists(resolve(file)))
                file = resolve(file);   // [web] page URLs
            else
            {
                var alt = System.IO.Path.Combine(AppContext.BaseDirectory, file);
                if (System.IO.File.Exists(alt))
                    file = alt;
            }
        }
        using var fs = System.IO.File.OpenRead(file);
        var img = StbImageSharp.ImageResult.FromStream(fs, StbImageSharp.ColorComponents.RedGreenBlueAlpha);
        return new TextureImage(img.Width, img.Height, img.Data);
    }
}

/// <summary>
/// three.js <c>DataArrayTexture(data, width, height, depth)</c>: <paramref name="depth"/> layers of one size in one
/// texture, sampled in GLSL as <c>sampler2DArray</c> with <c>texture(tex, vec3(uv, layer))</c> (terrain splat layers).
/// Layer data is RGBA8 on the GPU (byte data as is, float data clamped to 0..1); <see cref="addLayerUpdate"/> re-uploads
/// only the listed layers on the next <c>needsUpdate</c>.
/// </summary>
public class DataArrayTexture : Texture
{
    public virtual bool isDataArrayTexture => true;
    public int wrapR = THREE.ClampToEdgeWrapping;
    /// <summary>three's <c>layerUpdates</c> (a Set of layer indices).</summary>
    public readonly HashSet<int> layerUpdates = new();
    public DataArrayTexture(TypedArray? data = null, double width = 1, double height = 1, double depth = 1) : base(null)
    {
        image = new DataImage { data = data, width = (int)width, height = (int)height, depth = (int)depth };
        magFilter = THREE.NearestFilter;
        minFilter = THREE.NearestFilter;
        generateMipmaps = false;
        flipY = false;
        unpackAlignment = 1;
    }
    public void addLayerUpdate(double layerIndex) => layerUpdates.Add((int)layerIndex);
    public void clearLayerUpdates() => layerUpdates.Clear();
    public override Texture clone() => new DataArrayTexture().copy(this);
}
