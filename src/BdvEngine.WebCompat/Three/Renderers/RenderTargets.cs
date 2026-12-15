using BdvEngine.Three.Renderers;

namespace BdvEngine.Three;

// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────
// Render-to-texture and interleaved / instanced geometry — three.js r186's classes, fields and semantics (the features
// Delvehold's pixel pipeline, VFX and thumbnails use). GPU side: RenderTargetGpu.cs (targets), WebGLRenderer.RenderImmediate
// (renders into a target / an own canvas), GeometryBridge (interleaved + instanced attributes).
// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>three.js <c>WebGLRenderTarget(width, height, options)</c>. Options as an anonymous object:
/// <c>new { type = HalfFloatType, minFilter = NearestFilter, magFilter = NearestFilter, depthBuffer = true,
/// format, generateMipmaps, colorSpace, wrapS, wrapT, samples, stencilBuffer, depthTexture, count }</c>.
/// [mrt] <c>count</c> &gt; 1 is three's multiple render targets: <see cref="textures"/> holds one colour texture per
/// attachment (each with the target's type / format / filters; each may be changed on its own before the first render, as in
/// three), and a fragment shader's <c>layout(location = i) out</c> output writes <c>textures[i]</c>.</summary>
public class WebGLRenderTarget : EventDispatcher
{
    public int width, height, depth = 1;
    public Vector4 scissor, viewport;
    public bool scissorTest;
    public bool depthBuffer = true, stencilBuffer, resolveDepthBuffer = true, resolveStencilBuffer = true, resolveColorBuffer = true;
    public int samples;
    /// <summary>The colour attachments (three: <c>rt.textures</c>; <c>count</c> of them, each a <see cref="RenderTargetTexture"/>).</summary>
    public readonly List<Texture> textures = new();
    /// <summary>The colour attachment (sample it in later passes): <see cref="textures"/>[0], as three's getter / setter.</summary>
    public Texture texture
    {
        get => textures[0];
        set
        {
            if (textures.Count == 0)
                textures.Add(value);
            else
                textures[0] = value;
        }
    }
    private DepthTexture? _depthTexture;
    /// <summary>A sampleable depth attachment (three: <c>rt.depthTexture = new DepthTexture(w, h)</c>); <c>.x</c> of a sample
    /// is the window depth 0..1, as in WebGL.</summary>
    public DepthTexture? depthTexture
    {
        get => _depthTexture;
        set
        {
            if (_depthTexture != null && !ReferenceEquals(_depthTexture, value))
                _depthTexture._renderTarget = null;
            _depthTexture = value;
            if (value != null)
            {
                value.image = new DataImage { width = width, height = height };
                value.isRenderTargetTexture = true;
                value._renderTarget = this;
            }
        }
    }
    /// <summary>True: render targets work (renders into them, depth textures, readRenderTargetPixels). Kept for code that
    /// probed for the stubs (Delvehold's viewer falls back to direct rendering when false).</summary>
    public static bool Implemented = true;
    public virtual bool isRenderTarget => true;
    public virtual bool isWebGLRenderTarget => true;

    public WebGLRenderTarget(double width = 1, double height = 1, object? options = null)
    {
        this.width = (int)width;
        this.height = (int)height;
        scissor = new Vector4(0, 0, width, height);
        viewport = new Vector4(0, 0, width, height);
        var texture = new RenderTargetTexture(this, 0) { generateMipmaps = false, minFilter = THREE.LinearFilter, magFilter = THREE.LinearFilter };
        int count = 1;
        if (options != null)
            foreach (var (name, v) in OptionBag.Pairs(options))
            {
                if (v == null)
                    continue;
                switch (name)
                {
                    case "type":
                        texture.type = Convert.ToInt32(v);
                        break;
                    case "format":
                        texture.format = Convert.ToInt32(v);
                        break;
                    case "minFilter":
                        texture.minFilter = Convert.ToInt32(v);
                        break;
                    case "magFilter":
                        texture.magFilter = Convert.ToInt32(v);
                        break;
                    case "wrapS":
                        texture.wrapS = Convert.ToInt32(v);
                        break;
                    case "wrapT":
                        texture.wrapT = Convert.ToInt32(v);
                        break;
                    case "generateMipmaps":
                        texture.generateMipmaps = Convert.ToBoolean(v);
                        break;
                    case "colorSpace":
                        texture.colorSpace = Convert.ToString(v) ?? THREE.NoColorSpace;
                        break;
                    case "anisotropy":
                        texture.anisotropy = Convert.ToInt32(v);
                        break;
                    case "internalFormat":
                        texture.internalFormat = v as string;
                        break;
                    case "depthBuffer":
                        depthBuffer = Convert.ToBoolean(v);
                        break;
                    case "stencilBuffer":
                        stencilBuffer = Convert.ToBoolean(v);
                        break;
                    case "samples":
                        samples = Convert.ToInt32(v);
                        break;
                    case "depthTexture":
                        depthTexture = v as DepthTexture;
                        break;
                    case "resolveDepthBuffer":
                        resolveDepthBuffer = Convert.ToBoolean(v);
                        break;
                    case "resolveStencilBuffer":
                        resolveStencilBuffer = Convert.ToBoolean(v);
                        break;
                    case "resolveColorBuffer":
                        resolveColorBuffer = Convert.ToBoolean(v);
                        break;
                    case "count":
                        count = Math.Max(1, Convert.ToInt32(v));
                        break;   // [mrt]
                }
            }
        texture.isRenderTargetTexture = true;
        textures.Add(texture);
        // [mrt] three: every attachment is a clone of the same texture (own image object)
        for (int i = 1; i < count; i++)
            textures.Add(AttachmentClone(texture, i));
    }

    private RenderTargetTexture AttachmentClone(Texture source, int index)
    {
        var t = new RenderTargetTexture(this, index);
        t.copy(source);
        t.image = new DataImage { width = width, height = height };
        t.flipY = false;
        t.isRenderTargetTexture = true;
        return t;
    }

    public virtual void setSize(double width, double height, double depth = 1)
    {
        if (this.width == (int)width && this.height == (int)height && this.depth == (int)depth)
            return;
        this.width = (int)width;
        this.height = (int)height;
        this.depth = (int)depth;
        foreach (var t in textures)
        if (t.image is DataImage di)
        {
            di.width = this.width;
            di.height = this.height;
        }
        if (_depthTexture != null)
            _depthTexture.image = new DataImage { width = this.width, height = this.height };
        viewport.set(0, 0, width, height);
        scissor.set(0, 0, width, height);
        RenderTargetBridge.Resize(this);
    }
    public virtual WebGLRenderTarget clone() => new WebGLRenderTarget(width, height).copy(this);
    public virtual WebGLRenderTarget copy(WebGLRenderTarget s)
    {
        width = s.width;
        height = s.height;
        depth = s.depth;
        scissor.copy(s.scissor);
        scissorTest = s.scissorTest;
        viewport.copy(s.viewport);
        // three: one cloned texture per source attachment (own image objects)
        textures.Clear();
        for (int i = 0; i < s.textures.Count; i++)
            textures.Add(AttachmentClone(s.textures[i], i));
        depthBuffer = s.depthBuffer;
        stencilBuffer = s.stencilBuffer;
        samples = s.samples;
        resolveDepthBuffer = s.resolveDepthBuffer;
        resolveStencilBuffer = s.resolveStencilBuffer;
        resolveColorBuffer = s.resolveColorBuffer;
        if (s.depthTexture != null)
            depthTexture = (DepthTexture)s.depthTexture.clone();
        return this;
    }
    public void dispose()
    {
        dispatchEvent(new Event("dispose"));
        RenderTargetBridge.Dispose(this);
    }
}

/// <summary>A colour texture of a <see cref="WebGLRenderTarget"/> (image = the target's size; the renderer binds its GPU
/// texture). [mrt] <see cref="attachment"/> is its colour attachment (its index in <c>renderTarget.textures</c>).</summary>
/// <summary>three.js <c>Data3DTexture(data, width, height, depth)</c>: a volume of <c>depth</c> slices, sampled in GLSL as
/// <c>sampler3D</c> with <c>texture(tex, vec3(u, v, w))</c> (8-bit data as RGBA8 / RG8 / R8, float / half data as float
/// textures). Nearest, clamp (incl. <see cref="wrapR"/>), no mipmaps by default. A <see cref="WebGL3DRenderTarget"/>'s
/// <c>texture</c> is one too (rendered slice by slice).</summary>
public class Data3DTexture : Texture
{
    public virtual bool isData3DTexture => true;
    public int wrapR = THREE.ClampToEdgeWrapping;
    /// <summary>The 3D target this texture is the colour of (null for a data texture).</summary>
    internal WebGL3DRenderTarget? _renderTarget;
    public Data3DTexture(TypedArray? data = null, double width = 1, double height = 1, double depth = 1) : base(null)
    {
        image = new DataImage { data = data, width = (int)width, height = (int)height, depth = (int)depth };
        magFilter = THREE.NearestFilter;
        minFilter = THREE.NearestFilter;
        wrapR = THREE.ClampToEdgeWrapping;
        generateMipmaps = false;
        flipY = false;
        unpackAlignment = 1;
    }
    public override Texture clone()
    {
        var t = new Data3DTexture();
        t.copy(this);
        t.wrapR = wrapR;
        return t;
    }
}

/// <summary>three.js <c>WebGL3DRenderTarget(width, height, depth, options)</c>: render into one slice at a time
/// (<c>renderer.setRenderTarget(rt, layer)</c>), sample the whole volume through <see cref="WebGLRenderTarget.texture"/>
/// (a <see cref="Data3DTexture"/>) as a <c>sampler3D</c>. Each render goes to a 2D attachment of the slice size, copied into
/// the slice afterwards (both backends).</summary>
public class WebGL3DRenderTarget : WebGLRenderTarget
{
    public bool isWebGL3DRenderTarget => true;
    public WebGL3DRenderTarget(double width = 1, double height = 1, double depth = 1, object? options = null) : base(width, height, options)
    {
        this.depth = (int)depth;
        var src = textures[0];
        // three: texture = new Data3DTexture(null, w, h, d) + _setTextureOptions(options) (the options' type / format / filters)
        var t = new Data3DTexture(null, width, height, depth)
        {
            type = src.type,
            format = src.format,
            minFilter = src.minFilter,
            magFilter = src.magFilter,
            wrapS = src.wrapS,
            wrapT = src.wrapT,
            generateMipmaps = src.generateMipmaps,
            colorSpace = src.colorSpace,
            anisotropy = src.anisotropy,
            internalFormat = src.internalFormat,
            isRenderTargetTexture = true,
            _renderTarget = this,
        };
        textures[0] = t;
    }
    public override void setSize(double width, double height, double depth = 1)
    {
        base.setSize(width, height, depth);
        if (textures[0].image is DataImage di)
            di.depth = this.depth;
    }
}

public class RenderTargetTexture : Texture
{
    public readonly WebGLRenderTarget renderTarget;
    /// <summary>[mrt] The colour attachment this texture is (0 for single-target render targets).</summary>
    public readonly int attachment;
    public RenderTargetTexture(WebGLRenderTarget rt) : this(rt, 0) { }
    public RenderTargetTexture(WebGLRenderTarget rt, int attachment)
    {
        renderTarget = rt;
        this.attachment = attachment;
        image = new DataImage { width = rt.width, height = rt.height };
        flipY = false;
    }
    public override Texture clone() => new RenderTargetTexture(renderTarget, attachment).copy(this);
}

/// <summary>three.js <c>DepthTexture(width, height, type = UnsignedIntType, …)</c>: attach to
/// <see cref="WebGLRenderTarget.depthTexture"/>; sample <c>.x</c> = window depth 0..1.</summary>
public class DepthTexture : Texture
{
    public int? compareFunction;
    /// <summary>The target this texture is the depth attachment of (set by <see cref="WebGLRenderTarget.depthTexture"/>).</summary>
    internal WebGLRenderTarget? _renderTarget;
    public virtual bool isDepthTexture => true;
    public DepthTexture(double width = 1, double height = 1, int type = THREE.UnsignedIntType, int? mapping = null, int wrapS = THREE.ClampToEdgeWrapping,
                        int wrapT = THREE.ClampToEdgeWrapping, int magFilter = THREE.NearestFilter, int minFilter = THREE.NearestFilter,
                        int? anisotropy = null, int format = THREE.DepthFormat)
        : base(null, mapping, wrapS, wrapT, magFilter, minFilter, format, type, anisotropy)
    {
        image = new DataImage { width = (int)width, height = (int)height };
        flipY = false;
        generateMipmaps = false;
    }
    public override Texture clone() => new DepthTexture().copy(this);
}

/// <summary>three.js <c>InstancedBufferGeometry</c>: a geometry drawn <see cref="instanceCount"/> times; per-instance
/// data in <see cref="InstancedBufferAttribute"/>s / <see cref="InstancedInterleavedBuffer"/>s.</summary>
public class InstancedBufferGeometry : BufferGeometry
{
    /// <summary>Instances drawn (clamped to what the instanced attributes hold, like three's <c>_maxInstanceCount</c>);
    /// 0 draws nothing. Default: all of them.</summary>
    public int instanceCount = int.MaxValue;
    public virtual bool isInstancedBufferGeometry => true;
    public InstancedBufferGeometry()
    {
        type = "InstancedBufferGeometry";
    }
    public InstancedBufferGeometry copy(InstancedBufferGeometry source)
    {
        base.copy(source);
        instanceCount = source.instanceCount;
        return this;
    }

    /// <summary>three's <c>geometry._maxInstanceCount</c>: the fewest instances any instanced attribute can feed
    /// (<c>meshPerAttribute × count</c>); int.MaxValue without instanced attributes.</summary>
    internal int MaxInstanceCount
    {
        get
        {
            long max = int.MaxValue;
            foreach (var (_, a) in attributes)
            {
                if (a is InterleavedBufferAttribute ia && ia.data is InstancedInterleavedBuffer ib)
                    max = Math.Min(max, (long)ib.meshPerAttribute * ib.count);
                else if (a is InstancedBufferAttribute iba)
                    max = Math.Min(max, (long)iba.meshPerAttribute * iba.count);
            }
            return (int)max;
        }
    }
}

/// <summary>three.js <c>InterleavedBuffer(array, stride)</c>: one typed array holding several attributes per vertex.</summary>
public class InterleavedBuffer : EventDispatcher
{
    private TypedArray _array;
    /// <summary>The interleaved storage (<see cref="stride"/> numbers per element).</summary>
    public TypedArray array
    {
        get => _array; set
        {
            _array = value;
            count = value.length / Math.Max(1, stride);
        }
    }
    public int stride, count;
    public int usage = THREE.StaticDrawUsage;
    public readonly List<UpdateRange> updateRanges = new();
    public int version;
    public string uuid = MathUtils.generateUUID();
    public virtual bool isInterleavedBuffer => true;
    public InterleavedBuffer(TypedArray array, int stride)
    {
        this.stride = stride;
        _array = array;
        count = array.length / stride;
    }
    public InterleavedBuffer(float[] array, int stride) : this(new Float32Array(array), stride) { }
    public bool needsUpdate
    {
        set
        {
            if (value)
                version++;
        }
    }
    public InterleavedBuffer setUsage(int value)
    {
        usage = value;
        return this;
    }
    public void addUpdateRange(int start, int count) => updateRanges.Add(new UpdateRange { start = start, count = count });
    public void clearUpdateRanges() => updateRanges.Clear();
    public InterleavedBuffer set(double[] value, int offset = 0)
    {
        for (int i = 0; i < value.Length; i++)
            array[offset + i] = value[i];
        return this;
    }
    public InterleavedBuffer set(TypedArray value, int offset = 0)
    {
        array.set(value, offset);
        return this;
    }
    public InterleavedBuffer copyAt(int index1, InterleavedBuffer attribute, int index2)
    {
        index1 *= stride;
        index2 *= attribute.stride;
        for (int i = 0; i < stride; i++)
            array[index1 + i] = attribute.array[index2 + i];
        return this;
    }
    public void dispose() => dispatchEvent(new Event("dispose"));
}

/// <summary>three.js <c>InstancedInterleavedBuffer(array, stride, meshPerAttribute = 1)</c>.</summary>
public class InstancedInterleavedBuffer : InterleavedBuffer
{
    public int meshPerAttribute;
    public virtual bool isInstancedInterleavedBuffer => true;
    public InstancedInterleavedBuffer(TypedArray array, int stride, int meshPerAttribute = 1) : base(array, stride) => this.meshPerAttribute = meshPerAttribute;
    public InstancedInterleavedBuffer(float[] array, int stride, int meshPerAttribute = 1) : base(array, stride) => this.meshPerAttribute = meshPerAttribute;
}

/// <summary>three.js <c>InterleavedBufferAttribute(interleavedBuffer, itemSize, offset, normalized)</c>: a view into an
/// <see cref="InterleavedBuffer"/> (element i component c = data.array[i * data.stride + offset + c]).</summary>
public class InterleavedBufferAttribute : BufferAttribute
{
    public InterleavedBuffer data;
    public int offset;
    public virtual bool isInterleavedBufferAttribute => true;
    public override bool isInstancedBufferAttribute => data is InstancedInterleavedBuffer;
    public InterleavedBufferAttribute(InterleavedBuffer interleavedBuffer, int itemSize, int offset, bool normalized = false)
        : base(interleavedBuffer.array, itemSize, normalized)
    {
        data = interleavedBuffer;
        this.offset = offset;
        count = interleavedBuffer.count;
        _f32 = null;   // the raw array is interleaved: never the contiguous fast path
    }
    /// <summary>three: <c>needsUpdate</c> on an interleaved attribute flags its buffer.</summary>
    public new bool needsUpdate
    {
        set => data.needsUpdate = value;
    }
    private int Ix(int i, int c) => i * data.stride + offset + c;
    public override double getComponent(int index, int component)
    {
        double v = data.array[Ix(index, component)];
        return normalized ? MathUtils.denormalize(v, data.array) : v;
    }
    public override BufferAttribute setComponent(int index, int component, double value)
    {
        data.array[Ix(index, component)] = normalized ? MathUtils.normalize(value, data.array) : value;
        return this;
    }
    public override double getX(int i)
    {
        double v = data.array[Ix(i, 0)];
        return normalized ? MathUtils.denormalize(v, data.array) : v;
    }
    public override double getY(int i)
    {
        double v = data.array[Ix(i, 1)];
        return normalized ? MathUtils.denormalize(v, data.array) : v;
    }
    public override double getZ(int i)
    {
        double v = data.array[Ix(i, 2)];
        return normalized ? MathUtils.denormalize(v, data.array) : v;
    }
    public override double getW(int i)
    {
        double v = data.array[Ix(i, 3)];
        return normalized ? MathUtils.denormalize(v, data.array) : v;
    }
    public override BufferAttribute setX(int i, double x)
    {
        data.array[Ix(i, 0)] = normalized ? MathUtils.normalize(x, data.array) : x;
        return this;
    }
    public override BufferAttribute setY(int i, double y)
    {
        data.array[Ix(i, 1)] = normalized ? MathUtils.normalize(y, data.array) : y;
        return this;
    }
    public override BufferAttribute setZ(int i, double z)
    {
        data.array[Ix(i, 2)] = normalized ? MathUtils.normalize(z, data.array) : z;
        return this;
    }
    public override BufferAttribute setW(int i, double w)
    {
        data.array[Ix(i, 3)] = normalized ? MathUtils.normalize(w, data.array) : w;
        return this;
    }
    public override BufferAttribute setXY(int i, double x, double y)
    {
        setX(i, x);
        setY(i, y);
        return this;
    }
    public override BufferAttribute setXYZ(int i, double x, double y, double z)
    {
        setX(i, x);
        setY(i, y);
        setZ(i, z);
        return this;
    }
    public override BufferAttribute setXYZW(int i, double x, double y, double z, double w)
    {
        setX(i, x);
        setY(i, y);
        setZ(i, z);
        setW(i, w);
        return this;
    }
}

/// <summary>three.js <c>AxesHelper(size)</c>: the X (red), Y (green) and Z (blue) axes as line segments from the origin
/// (vertex colours, not tone mapped). The native engine's scene helper is the static <c>BdvEngine.AxesHelper</c>.</summary>
public class AxesHelper : LineSegments
{
    public AxesHelper(double size = 1)
        : base(Build(size), new LineBasicMaterial { vertexColors = true, toneMapped = false }) { type = "AxesHelper"; }
    private static BufferGeometry Build(double s)
    {
        var g = new BufferGeometry();
        g.setAttribute("position", new Float32BufferAttribute(new double[] { 0, 0, 0, s, 0, 0, 0, 0, 0, 0, s, 0, 0, 0, 0, 0, 0, s }, 3));
        g.setAttribute("color", new Float32BufferAttribute(new double[] { 1, 0, 0, 1, 0.6, 0, 0, 1, 0, 0.6, 1, 0, 0, 0, 1, 0, 0.6, 1 }, 3));
        return g;
    }
    /// <summary>three.js <c>setColors(xAxisColor, yAxisColor, zAxisColor)</c>.</summary>
    public AxesHelper setColors(Color xAxisColor, Color yAxisColor, Color zAxisColor)
    {
        var a = geometry.getAttribute("color");
        var c = new[] { xAxisColor, yAxisColor, zAxisColor };
        for (int i = 0; i < 3; i++)
        {
            a.setXYZ(i * 2, c[i].r, c[i].g, c[i].b);
            a.setXYZ(i * 2 + 1, c[i].r, c[i].g, c[i].b);
        }
        a.needsUpdate = true;
        return this;
    }
    public void dispose()
    {
        geometry.dispose();
        material.dispose();
    }
}

/// <summary>three.js <c>GridHelper(size, divisions, color1, color2)</c>.</summary>
public class GridHelper : LineSegments
{
    public GridHelper(double size = 10, int divisions = 10, int color1 = 0x444444, int color2 = 0x888888)
        : base(Build(size, divisions, color1, color2), new LineBasicMaterial { vertexColors = true, toneMapped = false }) { type = "GridHelper"; }
    private static BufferGeometry Build(double size, int divisions, int c1, int c2)
    {
        var color1 = new Color(c1);
        var color2 = new Color(c2);
        int center = divisions / 2;
        double step = size / divisions, halfSize = size / 2;
        var vertices = new List<double>();
        var colors = new double[(divisions + 1) * 12];
        double k = -halfSize;
        int j = 0;
        for (int i = 0; i <= divisions; i++, k += step)
        {
            vertices.AddRange(new[] { -halfSize, 0, k, halfSize, 0, k, k, 0, -halfSize, k, 0, halfSize });
            var color = i == center ? color1 : color2;
            for (int n = 0; n < 4; n++)
            {
                colors[j++] = color.r;
                colors[j++] = color.g;
                colors[j++] = color.b;
            }
        }
        var g = new BufferGeometry();
        g.setAttribute("position", new Float32BufferAttribute(vertices.ToArray(), 3));
        g.setAttribute("color", new Float32BufferAttribute(colors, 3));
        return g;
    }
}
