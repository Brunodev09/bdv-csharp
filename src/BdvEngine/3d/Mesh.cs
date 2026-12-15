using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine;

public sealed class Mesh : IDisposable
{
    /// <summary>Static vertex layout: pos(3) + normal(3) + uv(2).</summary>
    public const int FloatsPerVertex = 8;

    /// <summary>Skinned vertex layout: the static 8 + joints(4) + weights(4). Joint indices ride
    /// as floats — exact for any joint count we'd ever hit, and it keeps one interleaved buffer
    /// instead of a second VBO just for two attributes.</summary>
    public const int SkinnedFloatsPerVertex = 16;

    /// <summary>Floats added to a vertex by an optional per-vertex RGBA colour (COLOR_0). The
    /// colour is always the LAST four floats of a vertex, after uv (static) or weights (skinned).</summary>
    public const int ColorFloats = 4;

    /// <summary>Vertex attribute location of the per-vertex colour. Every built-in mesh shader
    /// declares <c>layout(location = 12) in vec4 a_color</c>; meshes without colours leave the
    /// attribute disabled and the shader reads the generic default, white — so colours multiply
    /// in when present and cost nothing when absent.</summary>
    public const uint ColorAttribLocation = 12;

    /// <summary>True when this mesh carries JOINTS_0/WEIGHTS_0 and must be drawn by a skinning
    /// shader with a joint-matrix palette (see <see cref="Skin"/>).</summary>
    public bool IsSkinned
    {
        get;
    }

    /// <summary>True when every vertex carries an RGBA colour (multiplied into the material's base
    /// colour by the lit, PBR and unlit shaders) — e.g. baked ambient occlusion or tints.</summary>
    public bool HasColors
    {
        get;
    }

    /// <summary>Floats per vertex in THIS mesh — 8 static, 16 skinned, +4 each with colours.</summary>
    public int Stride
    {
        get;
    }

    /// <summary>Float offset of the colour within a vertex, or -1 when the mesh has none.</summary>
    public int ColorOffset => HasColors ? Stride - ColorFloats : -1;

    /// <summary>Number of vertices.</summary>
    public int VertexCount => _vertexCount;

    // ── draw range (three.js geometry.setDrawRange) ──
    /// <summary>Number of indices (0 for a non-indexed mesh).</summary>
    public int IndexCount => _indexCount;
    /// <summary>First index (indexed mesh) or vertex (non-indexed) drawn. Default 0.</summary>
    public int DrawStart
    {
        get; private set;
    }
    /// <summary>How many indices / vertices are drawn; -1 (default) = everything from <see cref="DrawStart"/> on.</summary>
    public int DrawCount { get; private set; } = -1;
    /// <summary>Draw only <paramref name="count"/> indices (or vertices, when the mesh has no index buffer) starting at
    /// <paramref name="start"/> — three.js <c>geometry.setDrawRange(start, count)</c>: grow a trail, reveal a
    /// construction, draw part of a preallocated buffer. <c>count</c> -1 = to the end. Clamped to the mesh;
    /// bounds/culling still use the whole mesh. Applies to every draw of this mesh (instanced, shadows included).</summary>
    public void SetDrawRange(int start, int count = -1)
    {
        DrawStart = Math.Max(0, start);
        DrawCount = count;
    }
    /// <summary>[batching] The drawn range (first index / vertex, count) after <see cref="SetDrawRange"/> clamping.</summary>
    internal (int first, int count) DrawnRange
    {
        get
        {
            int total = Indexed ? _indexCount : _vertexCount;
            int first = Math.Min(DrawStart, total);
            int n = total - first;
            if (DrawCount >= 0 && DrawCount < n)
                n = DrawCount;
            return (first, n);
        }
    }
    /// <summary>[batching] Index <paramref name="i"/> of the index buffer (16- or 32-bit).</summary>
    internal uint IndexAt(int i)
    {
        EnsureCpuIndices();
        return _indexData != null ? _indexData[i] : _indexData32![i];
    }   // [malleus-perf] (a released copy is read back once)
    /// <summary>[batching] The interleaved vertex floats (CPU copy). [malleus-perf] Read back from the GPU first when the copy
    /// was released (<see cref="CpuCopy"/>).</summary>
    internal float[] VertexArray => Verts();
    /// <summary>[batching] True when the mesh has an index buffer.</summary>
    internal bool Indexed => _hasIdx16 || _hasIdx32;   // [malleus-perf] (known without the CPU copy)
    /// <summary>[batching] Bumped by every vertex-data update (<see cref="UpdateVertexData"/>).</summary>
    internal int DataVersion
    {
        get; private set;
    }
    private (int first, int count) Range()
    {
        int total = _ibo != 0 ? _indexCount : _vertexCount;
        int first = Math.Min(DrawStart, total);
        int n = total - first;
        if (DrawCount >= 0 && DrawCount < n)
            n = DrawCount;
        return (first, n);
    }

    /// <summary>Raw interleaved vertex data, laid out <see cref="Stride"/> floats per vertex.
    /// Read-only, for tools that need to inspect or rebuild geometry — an auto-rigger reading
    /// positions, a mesh analyser, an exporter.</summary>
    public ReadOnlySpan<float> VertexData => Verts();   // [malleus-perf] (a released copy is read back once)

    /// <summary>16-bit indices, or empty when this mesh uses the 32-bit path.</summary>
    public ReadOnlySpan<ushort> Indices16
    {
        get
        {
            EnsureCpuIndices();
            return _indexData ?? ReadOnlySpan<ushort>.Empty;
        }
    }

    /// <summary>32-bit indices, or empty when this mesh uses the 16-bit path.</summary>
    public ReadOnlySpan<uint> Indices32
    {
        get
        {
            EnsureCpuIndices();
            return _indexData32 ?? ReadOnlySpan<uint>.Empty;
        }
    }

    /// <summary>Local-space axis-aligned bounds (from the vertex positions) — used by ray picking.</summary>
    public Vector3 BoundsMin
    {
        get; private set;
    }
    public Vector3 BoundsMax
    {
        get; private set;
    }

    /// <summary>Draw primitive — Triangles by default; Lines for helpers like a ground grid.</summary>
    public PrimitiveType Primitive { get; set; } = PrimitiveType.Triangles;

    /// <summary>The mesh is a triangle list (<see cref="Primitive"/> = triangles: not lines, points or strips).</summary>
    public bool IsTriangles => Primitive == PrimitiveType.Triangles;

    /// <summary>How this mesh was built, as a serialisable spec — e.g. <c>"cube"</c>,
    /// <c>"sphere:24,16"</c>, <c>"plane:20"</c>. Set by the primitive factories below (so a game
    /// calling <c>Mesh.Cube()</c> directly is serialisable too); null for meshes assembled by hand
    /// from vertices or imported from a model (those serialise via the owner's model path instead). <see cref="SceneSerializer"/> uses it to write a mesh back out and to share one
    /// GPU buffer across every node with the same spec.</summary>
    public string? Source
    {
        get; set;
    }

    /// <summary>[wyrdmark-assets] Morph targets of this mesh (glTF <c>targets</c>), or null. Instances blend them through a
    /// <see cref="MorphTargets"/> component on their own copy (<see cref="CloneForMorphs"/>).</summary>
    public MeshMorphs? Morphs
    {
        get; set;
    }

    /// <summary>[wyrdmark-assets] A copy with its own vertex data (same indices, the same custom attributes and morphs): the mesh a
    /// <see cref="MorphTargets"/> component re-blends for one instance.</summary>
    public Mesh CloneForMorphs()
    {
        var v = Verts().ToArray();
        Mesh m;
        if (Indexed && Indices32.Length > 0)
            m = new Mesh(v, Indices32.ToArray(), IsSkinned, HasColors);
        else
            m = new Mesh(v, Indexed ? Indices16.ToArray() : null, IsSkinned, HasColors);
        m.Primitive = Primitive;
        m.Morphs = Morphs;
        m.CpuCopy = MeshCpuCopy.Keep;
        m.FrustumCulled = FrustumCulled;
        // own attribute objects over the same arrays: a mesh's Dispose deletes its attributes' GPU buffers
        foreach (var a in CustomAttributes)
        {
            if (a.Buffer != null)
            {
                m.SetAttribute(a);
                continue;
            }
            var c = m.SetAttribute(a.Name, a.Data, a.ItemSize, a.PerInstance);
            c.SourceComponent = a.SourceComponent;
            c.SourceNormalized = a.SourceNormalized;
            c.SourceName = a.SourceName;
        }
        return m;
    }

    private readonly GfxContext _gl = Gfx.Ctx;
    // [malleus-perf] the CPU copies are dropped after the upload under CpuCopy.Release (null then; read back on demand).
    // An index view holds none of the source's vertices (it reads them through _viewOf).
    private float[]? _vertexData;
    private ushort[]? _indexData;
    private uint[]? _indexData32;   // 32-bit index path for meshes with > 65 535 vertices (glTF)
    private readonly bool _hasIdx16, _hasIdx32;   // [malleus-perf] which index path (the arrays may be released)
    private readonly int _vertexCount;
    private readonly int _indexCount;

    private uint _vao;
    private uint _vbo;
    private uint _ibo;
    private bool _initialized;
    private uint _instanceVbo;      // 0 until this mesh is first drawn instanced

    /// <summary>Floats of per-instance data: a 4x4 model matrix plus a 3x3 normal matrix.
    /// The normal matrix is uploaded rather than derived in the shader because inverting a mat3
    /// per VERTEX is a real cost on dense meshes, and non-uniform scale makes the cheap
    /// approximation wrong.</summary>
    public const int FloatsPerInstance = 16 + 9;

    /// <param name="vertices">Interleaved floats: pos(3) normal(3) uv(2) [joints(4) weights(4)] [rgba(4)].</param>
    /// <param name="colors">True when each vertex ends with an RGBA colour (see <see cref="HasColors"/>).</param>
    public Mesh(float[] vertices, ushort[]? indices = null, bool skinned = false, bool colors = false)
    {
        Engine.NoDrawing("a mesh");
        IsSkinned = skinned;
        HasColors = colors;
        Stride = (skinned ? SkinnedFloatsPerVertex : FloatsPerVertex) + (colors ? ColorFloats : 0);
        _vertexData = vertices;
        _vertexCount = vertices.Length / Stride;
        _indexData = indices;
        _indexCount = indices?.Length ?? 0;
        _hasIdx16 = indices != null;
        ComputeBounds();
        CountCpu();   // [malleus-perf]
        MeshMemory.Register(this);   // [malleus-perf2] (BDV_MESH_TRACK=1 only)
    }

    /// <summary>32-bit indexed mesh — for imported models (glTF) whose primitives exceed the
    /// 65 535-vertex limit of the ushort path.</summary>
    public Mesh(float[] vertices, uint[] indices32, bool skinned = false, bool colors = false)
    {
        Engine.NoDrawing("a mesh");
        IsSkinned = skinned;
        HasColors = colors;
        Stride = (skinned ? SkinnedFloatsPerVertex : FloatsPerVertex) + (colors ? ColorFloats : 0);
        _vertexData = vertices;
        _vertexCount = vertices.Length / Stride;
        _indexData32 = indices32;
        _indexCount = indices32.Length;
        _hasIdx32 = true;
        ComputeBounds();
        CountCpu();   // [malleus-perf]
        MeshMemory.Register(this);   // [malleus-perf2] (BDV_MESH_TRACK=1 only)
    }

    // ── [malleus-people] index views ──
    /// <summary>[malleus-people] The mesh whose vertex buffer (and custom attributes) this INDEX VIEW draws, or null.</summary>
    public Mesh? ViewOf => _viewOf;
    private readonly Mesh? _viewOf;

    /// <summary>[malleus-people] An index view: draws its own triangle list over <paramref name="source"/>'s vertex buffer and
    /// custom attributes, sharing the GPU vertex data (three.js geometries sharing one BufferAttribute set: index-only LODs,
    /// several sub-meshes or combinations of parts of one vertex pool). Costs only its index buffer. Bounds are the source's.
    /// The view never uploads or deletes the shared vertex data; edit vertices through the source.</summary>
    public Mesh(Mesh source, uint[] indices32)
    {
        Engine.NoDrawing("a mesh");
        _viewOf = source._viewOf ?? source;
        IsSkinned = _viewOf.IsSkinned;
        HasColors = _viewOf.HasColors;
        Stride = _viewOf.Stride;
        _vertexCount = _viewOf._vertexCount;   // [malleus-perf] the vertices stay the source's (no reference kept here)
        _indexData32 = indices32;
        _indexCount = indices32.Length;
        _hasIdx32 = true;
        _customAttributes = _viewOf._customAttributes;
        BoundsMin = _viewOf.BoundsMin;
        BoundsMax = _viewOf.BoundsMax;
        CpuCopy = _viewOf.CpuCopy;
        CountCpu();   // [malleus-perf]
        MeshMemory.Register(this);   // [malleus-perf2] (BDV_MESH_TRACK=1 only)
    }

    private void ComputeBounds()
    {
        if (_vertexCount == 0 || _vertexData == null)
            return;
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        for (int i = 0; i < _vertexCount; i++)
        {
            int o = i * Stride;
            var p = new Vector3(_vertexData[o], _vertexData[o + 1], _vertexData[o + 2]);
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        BoundsMin = min;
        BoundsMax = max;
    }

    private static bool _colorDefaultSet;

    /// <summary>The generic value of the colour attribute is context state, read by any VAO that
    /// leaves it disabled. White makes "no vertex colours" a no-op multiply.</summary>
    internal static void EnsureColorDefault(GfxContext gl)
    {
        if (_colorDefaultSet)
            return;
        _colorDefaultSet = true;
        gl.VertexAttrib4(ColorAttribLocation, 1f, 1f, 1f, 1f);
        gl.VertexAttrib4(InstanceColorAttribLocation, 1f, 1f, 1f, 1f);   // [attributes] i_color reads white when unbound
    }

    private unsafe void EnsureGl()
    {
        if (_initialized)
            return;
        _initialized = true;
        EnsureColorDefault(_gl);

        if (_viewOf != null)
            _viewOf.EnsureGl();   // [malleus-people] an index view draws the source's vertex buffer
        _vao = _gl.GenVertexArray();
        _vbo = _viewOf != null ? _viewOf._vbo : _gl.GenBuffer();
        _gl.BindVertexArray(_vao);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        if (_viewOf == null)
            UploadVertices();   // [malleus-perf] float32 or a compact layout (GpuFormat)
        PointAttributes((_viewOf ?? this)._layout);

        if (_indexData != null)
        {
            _ibo = _gl.GenBuffer();
            _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, _ibo);
            fixed (ushort* p = _indexData)
                _gl.BufferData(BufferTargetARB.ElementArrayBuffer, (nuint)(_indexData.Length * sizeof(ushort)), p, BufferUsageARB.StaticDraw);
            CountGpu(_indexData.Length * 2L);   // [malleus-perf]
        }
        else if (_indexData32 != null)
        {
            _ibo = _gl.GenBuffer();
            _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, _ibo);
            fixed (uint* p = _indexData32)
                _gl.BufferData(BufferTargetARB.ElementArrayBuffer, (nuint)(_indexData32.Length * sizeof(uint)), p, BufferUsageARB.StaticDraw);
            CountGpu(_indexData32.Length * 4L);   // [malleus-perf]
        }

        _gl.BindVertexArray(0);
        if (CpuCopy == MeshCpuCopy.Release)
            ReleaseCpuNow();   // [malleus-perf]
    }

    // ── [malleus-perf] mesh memory: GPU vertex format, CPU-copy release, readback (docs/native/perf.md "Mesh memory") ──

    /// <summary>[malleus-perf] Default <see cref="CpuCopy"/> of new meshes (<c>BDV_MESH_CPU=keep|release</c> overrides it).
    /// Games whose meshes are static set it to <see cref="MeshCpuCopy.Release"/> at boot.</summary>
    public static MeshCpuCopy DefaultCpuCopy
    {
        get => EnvCpu ?? _defaultCpu;
        set => _defaultCpu = value;
    }
    private static MeshCpuCopy _defaultCpu = MeshCpuCopy.Keep;
    private static readonly MeshCpuCopy? EnvCpu = Environment.GetEnvironmentVariable("BDV_MESH_CPU") switch { "keep" => MeshCpuCopy.Keep, "release" => MeshCpuCopy.Release, _ => null };

    /// <summary>[malleus-perf] Default <see cref="GpuFormat"/> of new meshes (<c>BDV_MESH_FORMAT=float32|compact|compact8</c>
    /// overrides it).</summary>
    public static MeshGpuFormat DefaultGpuFormat
    {
        get => EnvFormat ?? _defaultFormat;
        set => _defaultFormat = value;
    }
    private static MeshGpuFormat _defaultFormat = MeshGpuFormat.Float32;
    private static readonly MeshGpuFormat? EnvFormat = Environment.GetEnvironmentVariable("BDV_MESH_FORMAT") switch { "float32" => MeshGpuFormat.Float32, "compact" => MeshGpuFormat.Compact, "compact8" => MeshGpuFormat.Compact8, _ => null };

    /// <summary>[malleus-perf] What this mesh keeps on the CPU after its upload (set before its first draw; default
    /// <see cref="DefaultCpuCopy"/>). A mesh updated after the upload (<see cref="UpdateVertexData"/>) keeps its copy.</summary>
    public MeshCpuCopy CpuCopy { get; set; } = DefaultCpuCopy;

    /// <summary>[malleus-perf] How this mesh's vertices are laid out on the GPU (set before its first draw; default
    /// <see cref="DefaultGpuFormat"/>). A compact mesh updated after the upload goes back to float32.</summary>
    public MeshGpuFormat GpuFormat { get; set; } = DefaultGpuFormat;

    /// <summary>[malleus-perf] True when the CPU copy is gone (the next read copies it back from the GPU).</summary>
    public bool CpuReleased => (_viewOf ?? this)._vertexData == null && _initialized;

    /// <summary>[malleus-perf] Bytes of the vertex buffer on the GPU (0 before the first draw).</summary>
    public int GpuVertexBytes => _initialized && _viewOf == null ? _vertexCount * _layout.Stride : 0;

    private PackedLayout _layout;
    private bool _packed;   // the GPU layout is not the float32 one
    private long _cpuCounted, _gpuCounted, _gpuSavedCounted;
    private bool _released;

    /// <summary>[malleus-perf2] Diagnostics (MeshMemory.Track): where this mesh was made, its CPU bytes, why they are kept.</summary>
    internal string? Creator;
    internal long CpuBytesNow => _cpuCounted;
    internal string CpuState => _viewOf != null ? "view" : !_initialized ? "not uploaded" : CpuCopy == MeshCpuCopy.Keep ? (_released ? "read back / edited" : "keep") : "release pending";

    private void CountCpu()
    {
        long b = (_vertexData?.LongLength ?? 0) * 4 + (_indexData?.LongLength ?? 0) * 2 + (_indexData32?.LongLength ?? 0) * 4;
        long d = b - _cpuCounted;
        _cpuCounted = b;
        if (d != 0)
            Interlocked.Add(ref MeshMemory._cpu, d);
        if (!_counted)
        {
            _counted = true;
            Interlocked.Increment(ref MeshMemory._meshes);
        }
    }
    private bool _counted;
    private void CountGpu(long bytes)
    {
        _gpuCounted += bytes;
        Interlocked.Add(ref MeshMemory._gpu, bytes);
    }

    /// <summary>Upload the vertices into the bound ARRAY_BUFFER in this mesh's GPU format; sets <see cref="_layout"/>.</summary>
    private unsafe void UploadVertices()
    {
        var v = _vertexData!;
        var f32 = MeshPacker.Float32(Stride, IsSkinned, HasColors);
        if (GpuFormat == MeshGpuFormat.Float32 || _vertexCount == 0 || Primitive != PrimitiveType.Triangles)
        {
            _layout = f32;
            _packed = false;
            fixed (float* p = v)
                _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(v.Length * sizeof(float)), p, BufferUsageARB.StaticDraw);
            CountGpu(v.Length * 4L);
            return;
        }
        _layout = MeshPacker.Choose(v, Stride, _vertexCount, IsSkinned, HasColors, GpuFormat == MeshGpuFormat.Compact8);
        _packed = true;
        int bytes = _vertexCount * _layout.Stride;
        var buf = System.Buffers.ArrayPool<byte>.Shared.Rent(bytes);
        try
        {
            MeshPacker.Pack(v, Stride, _vertexCount, _layout, buf.AsSpan(0, bytes), ColorOffset);
            fixed (byte* p = buf)
                _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)bytes, p, BufferUsageARB.StaticDraw);
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buf); }
        CountGpu(bytes);
        long saved = (long)v.Length * 4 - bytes;
        _gpuSavedCounted += saved;
        Interlocked.Add(ref MeshMemory._gpuSaved, saved);
        Interlocked.Increment(ref MeshMemory._compact);
    }

    /// <summary>Point attributes 0–4 and the colour (12) of the bound VAO at the bound ARRAY_BUFFER in layout <paramref name="L"/>.</summary>
    private unsafe void PointAttributes(in PackedLayout L)
    {
        uint stride = (uint)L.Stride;
        void Ptr(uint loc, in PackedAttr a)
        {
            _gl.EnableVertexAttribArray(loc);
            int size = a.Type == PackedType.F32 ? a.Size : a.Size;
            _gl.VertexAttribPointer(loc, size, a.GlType, a.Normalized, stride, (void*)a.Offset);
        }
        Ptr(0, L.Pos);
        Ptr(1, L.Nrm);
        Ptr(2, L.Uv);
        if (IsSkinned)
        {
            Ptr(3, L.Joints);    // joint indices (as floats / exact half floats)
            Ptr(4, L.Weights);   // joint weights
        }
        if (HasColors)
            Ptr(ColorAttribLocation, L.Color);
    }

    /// <summary>[malleus-perf] Drop the CPU copy now (it must be on the GPU: call after the first draw, or let
    /// <see cref="CpuCopy"/> = Release do it at the upload). A later read copies it back from the GPU.</summary>
    public void ReleaseCpu()
    {
        if (_initialized)
            ReleaseCpuNow();
        else
            CpuCopy = MeshCpuCopy.Release;
    }

    private void ReleaseCpuNow()
    {
        if (_viewOf == null)
            _vertexData = null;
        _indexData = null;
        _indexData32 = null;
        CountCpu();
        if (!_released)
        {
            _released = true;
            Interlocked.Increment(ref MeshMemory._released);
        }
    }

    private float[] Verts()
    {
        var m = _viewOf ?? this;
        if (m._vertexData == null)
            m.ReadBackVertices();
        return m._vertexData ?? Array.Empty<float>();
    }

    /// <summary>The vertices back from the GPU (blocking, main thread), into float32 interleaved; the copy is then kept.</summary>
    private unsafe void ReadBackVertices()
    {
        if (_vertexData != null || !_initialized || _vbo == 0)
            return;
        int bytes = _vertexCount * _layout.Stride;
        var raw = new byte[bytes];
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        fixed (byte* p = raw)
            _gl.GetBufferSubData(BufferTargetARB.ArrayBuffer, 0, (nuint)bytes, p);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
        var v = new float[_vertexCount * Stride];
        if (!_packed)
            System.Buffer.BlockCopy(raw, 0, v, 0, bytes);
        else
            MeshPacker.Unpack(raw, _vertexCount, _layout, v, Stride, ColorOffset);
        _vertexData = v;
        CpuCopy = MeshCpuCopy.Keep;
        CountCpu();
        Interlocked.Increment(ref MeshMemory._readbacks);
    }

    private void EnsureCpuIndices()
    {
        if (!_initialized || _ibo == 0)
            return;
        if ((_hasIdx16 && _indexData != null) || (_hasIdx32 && _indexData32 != null))
            return;
        ReadBackIndices();
    }

    private unsafe void ReadBackIndices()
    {
        int bytes = _indexCount * (_hasIdx16 ? 2 : 4);
        _gl.BindVertexArray(_vao);   // the element buffer binding is VAO state
        _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, _ibo);
        if (_hasIdx16)
        {
            var a = new ushort[_indexCount];
            fixed (ushort* p = a)
                _gl.GetBufferSubData(BufferTargetARB.ElementArrayBuffer, 0, (nuint)bytes, p);
            _indexData = a;
        }
        else
        {
            var a = new uint[_indexCount];
            fixed (uint* p = a)
                _gl.GetBufferSubData(BufferTargetARB.ElementArrayBuffer, 0, (nuint)bytes, p);
            _indexData32 = a;
        }
        _gl.BindVertexArray(0);
        CpuCopy = MeshCpuCopy.Keep;
        CountCpu();
        Interlocked.Increment(ref MeshMemory._readbacks);
    }

    /// <summary>A mesh edited after its upload: CPU copy back (kept from now on), float32 on the GPU (a compact layout was
    /// chosen for the old data).</summary>
    private unsafe void MakeDynamic()
    {
        Verts();
        CpuCopy = MeshCpuCopy.Keep;
        if (!_initialized || _viewOf != null || !_packed)
        {
            GpuFormat = MeshGpuFormat.Float32;
            return;
        }
        GpuFormat = MeshGpuFormat.Float32;
        long old = _vertexCount * (long)_layout.Stride;
        _gl.BindVertexArray(_vao);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        _gpuCounted -= old;
        Interlocked.Add(ref MeshMemory._gpu, -old);
        Interlocked.Add(ref MeshMemory._gpuSaved, -_gpuSavedCounted);
        _gpuSavedCounted = 0;
        UploadVertices();
        PointAttributes(_layout);
        _gl.BindVertexArray(0);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
    }

    /// <summary>Attach a per-instance attribute layout to this mesh's VAO, reading from
    /// <paramref name="instanceVbo"/>: model matrix at locations 5-8, normal matrix at 9-11, all
    /// with divisor 1 so they advance once per instance instead of per vertex.
    ///
    /// <para>Set up once per mesh. The VAO remembers the binding, so later frames only have to
    /// refill the buffer.</para></summary>
    internal unsafe void BindInstanceBuffer(uint instanceVbo, uint colorVbo = 0, int colorStride = 4)
    {
        BindInstanceColor(colorVbo, colorStride);   // [attributes] instance colour at 13 (none for auto-batches)
        if (_instanceVbo == instanceVbo)
            return;
        _instanceVbo = instanceVbo;
        for (int l = 5; l <= 11; l++)
            _locOwner[l] = null;     // [attributes] the matrices own 5-11 again

        EnsureGl();
        _gl.BindVertexArray(_vao);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, instanceVbo);

        uint stride = FloatsPerInstance * sizeof(float);
        // mat4 model: four consecutive vec4 attributes — GL has no mat4 vertex attribute.
        for (uint i = 0; i < 4; i++)
        {
            uint loc = 5 + i;
            _gl.EnableVertexAttribArray(loc);
            _gl.VertexAttribPointer(loc, 4, VertexAttribPointerType.Float, false, stride,
                                    (void*)(i * 4 * sizeof(float)));
            _gl.VertexAttribDivisor(loc, 1);
        }
        // mat3 normal matrix: three vec3s after the model matrix.
        for (uint i = 0; i < 3; i++)
        {
            uint loc = 9 + i;
            _gl.EnableVertexAttribArray(loc);
            _gl.VertexAttribPointer(loc, 3, VertexAttribPointerType.Float, false, stride,
                                    (void*)((16 + i * 3) * sizeof(float)));
            _gl.VertexAttribDivisor(loc, 1);
        }

        _gl.BindVertexArray(0);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
    }

    /// <summary>Draw <paramref name="count"/> copies in one call, each reading its transform from
    /// the instance buffer bound by <see cref="BindInstanceBuffer"/>.</summary>
    public unsafe void DrawInstanced(int count)
    {
        if (count <= 0)
            return;
        EnsureGl();
        var (first, n) = Range();
        _gl.BindVertexArray(_vao);
        RenderStats.Vao();
        if (_customAttributes != null || ActiveLayout != null)
            ApplyCustomLayout();   // [attributes]
        if (_ibo != 0)
        {
            bool i32 = _hasIdx32;   // [malleus-perf] (the array may be released)
            var type = i32 ? DrawElementsType.UnsignedInt : DrawElementsType.UnsignedShort;
            long dt0 = RenderStats.DrawT0();
            _gl.DrawElementsInstanced(Primitive, (uint)n, type, (void*)(first * (i32 ? 4 : 2)), (uint)count);
            RenderStats.DrawT1(dt0);
            GLStats.IncDrawCalls(n * count, count);
        }
        else
        {
            long dt0 = RenderStats.DrawT0();
            _gl.DrawArraysInstanced(Primitive, first, (uint)n, (uint)count);
            RenderStats.DrawT1(dt0);
            GLStats.IncDrawCalls(n * count, count);
        }
        _gl.BindVertexArray(0);
    }

    public unsafe void Draw()
    {
        if (InstanceCount >= 0)
        {
            DrawInstanced(InstanceCount);
            return;
        }   // [three] InstancedBufferGeometry.instanceCount
        EnsureGl();
        var (first, n) = Range();
        _gl.BindVertexArray(_vao);
        RenderStats.Vao();
        if (_customAttributes != null || ActiveLayout != null)
            ApplyCustomLayout();   // [attributes]
        if (_ibo != 0)
        {
            bool i32 = _hasIdx32;   // [malleus-perf] (the array may be released)
            var type = i32 ? DrawElementsType.UnsignedInt : DrawElementsType.UnsignedShort;
            long dt0 = RenderStats.DrawT0();
            _gl.DrawElements(Primitive, (uint)n, type, (void*)(first * (i32 ? 4 : 2)));
            RenderStats.DrawT1(dt0);
            GLStats.IncDrawCalls(n);
        }
        else
        {
            long dt0 = RenderStats.DrawT0();
            _gl.DrawArrays(Primitive, first, (uint)n);
            RenderStats.DrawT1(dt0);
            GLStats.IncDrawCalls(n);
        }
        _gl.BindVertexArray(0);
    }

    // ── [wave 3 perf] the GPU scene (WebGPU: MeshRenderer.GpuScene / Rhi.RhiGpuScene) ──

    /// <summary>The index range a draw of this mesh uses (after its GL upload); false for non-indexed meshes.</summary>
    internal bool IndirectRange(out int firstIndex, out int indexCount, out bool index32)
    {
        EnsureGl();
        index32 = _hasIdx32;   // [malleus-perf]
        var (f, n) = Range();
        firstIndex = f;
        indexCount = n;
        return _ibo != 0;
    }

    /// <summary>One indexed draw whose arguments a compute pass wrote into <paramref name="args"/> (WebGPU only):
    /// instances read the instance buffer bound by <see cref="BindInstanceBuffer"/>, from the arguments' firstInstance.
    /// <see cref="GLStats"/> counts <paramref name="maxInstances"/> instances (the CPU doesn't know how many the GPU kept).</summary>
    internal void DrawIndirectGpu(Rhi.GpuBuffer args, ulong offset, int maxInstances)
    {
        if (Gfx.Rhi is not { } rhi)
            return;
        EnsureGl();
        _gl.BindVertexArray(_vao);
        RenderStats.Vao();
        if (_customAttributes != null || ActiveLayout != null)
            ApplyCustomLayout();   // [attributes]
        long dt0 = RenderStats.DrawT0();
        rhi.DrawElementsIndirect(Primitive, _hasIdx32 ? DrawElementsType.UnsignedInt : DrawElementsType.UnsignedShort, args, offset);
        RenderStats.DrawT1(dt0);
        GLStats.IncDrawCalls(Range().count * maxInstances, maxInstances);
        _gl.BindVertexArray(0);
    }

    // ── [wyrdmark-streaming] explicit uploads (GpuUploads: streamed meshes upload within a per-frame budget) ──

    /// <summary>[wyrdmark-streaming] Make this mesh's GPU buffers now — vertices, indices, custom attributes — instead of at its
    /// first draw (main thread; a no-op once uploaded or after <see cref="Dispose"/>). <see cref="GpuUploads.Mesh"/> calls it
    /// within its per-frame budget. The constructors never touch the GPU: a mesh can be built on a worker thread and uploaded here.</summary>
    public void Upload()
    {
        if (_disposed)
            return;
        EnsureGl();
        if (_customAttributes != null && _viewOf == null)
        foreach (var a in _customAttributes)
            a.Ensure(_gl);
    }
    /// <summary>[wyrdmark-streaming] The vertex array this mesh was made with was rewritten in place (same layout and count) —
    /// a pooled mesh refilled on a worker for another streamed chunk: recompute the bounds and re-upload the vertices into the
    /// existing GPU buffer (main thread; before the first upload only the bounds). No allocation, no new GPU objects. Needs the
    /// CPU copy (<see cref="CpuCopy"/> = Keep). <see cref="GpuUploads.MeshVertices"/> calls it within the upload budget.</summary>
    public unsafe void VerticesChanged()
    {
        if (_viewOf != null)
            throw new InvalidOperationException("VerticesChanged on an index view: change the source mesh.");
        var v = _vertexData ?? throw new InvalidOperationException("VerticesChanged: the CPU copy was released (CpuCopy = Release); pooled meshes keep it");
        DataVersion++;
        ComputeBounds();
        if (!_initialized || _disposed)
            return;
        if (_packed)
        {
            MakeDynamic();
            return;
        }
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        fixed (float* p = v)
            _gl.BufferSubData(BufferTargetARB.ArrayBuffer, 0, (nuint)(v.Length * sizeof(float)), p);
        RenderStats.Upload(v.Length * 4L);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
    }

    /// <summary>[wyrdmark-streaming] The GPU buffers exist (uploaded by <see cref="Upload"/> or a draw).</summary>
    public bool IsUploaded => _initialized;
    /// <summary>[wyrdmark-streaming] <see cref="Dispose"/> was called.</summary>
    public bool IsDisposed => _disposed;
    private bool _disposed;
    /// <summary>[wyrdmark-streaming] Bytes the upload sends (vertices as float32, indices, custom attributes): the budget unit.</summary>
    public long UploadBytes
    {
        get
        {
            long b = _viewOf == null ? (long)_vertexCount * Stride * 4 : 0;
            b += (long)_indexCount * (_hasIdx16 ? 2 : 4);
            if (_customAttributes != null && _viewOf == null)
            foreach (var a in _customAttributes)
                b += a.Data.Length * 4L;
            return b;
        }
    }
    // ── [wyrdmark-gpuinst] GPU-driven instance pools (InstancePool, MeshRenderer.GpuInst.cs) ──
    private uint _giEntries; private long _giEntriesOffset = -1;

    /// <summary>[wyrdmark-gpuinst] Point vertex location 5 (a uint per instance: the pool's compacted entry) at
    /// <paramref name="entriesVbo"/> from byte <paramref name="byteOffset"/> (GL 4.1 has no base instance: its draws re-point
    /// the stream per range; WebGPU binds 0 and draws with firstInstance).</summary>
    internal unsafe void BindInstanceEntries(uint entriesVbo, long byteOffset)
    {
        EnsureGl();
        if (_giEntries == entriesVbo && _giEntriesOffset == byteOffset)
            return;
        _gl.BindVertexArray(_vao);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, entriesVbo);
        _gl.EnableVertexAttribArray(GpuInstGlsl.EntryLocation);
        _gl.VertexAttribIPointer(GpuInstGlsl.EntryLocation, 1, VertexAttribIType.UnsignedInt, 4, (void*)byteOffset);
        _gl.VertexAttribDivisor(GpuInstGlsl.EntryLocation, 1);
        _gl.BindVertexArray(0);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
        _giEntries = entriesVbo;
        _giEntriesOffset = byteOffset;
        _instanceVbo = 0;
        _locOwner[5] = null;
    }

    /// <summary>[wyrdmark-gpuinst] <paramref name="count"/> indexed draws whose arguments (DrawIndexedIndirect, 20 bytes each) a
    /// compute pass wrote into <paramref name="args"/> from <paramref name="offset"/>: ONE MultiDrawIndexedIndirect (WebGPU only).
    /// <see cref="GLStats"/> counts one draw and <paramref name="statInstances"/> instances.</summary>
    internal void DrawIndirectMultiGpu(Rhi.GpuBuffer args, ulong offset, int count, int statInstances)
    {
        if (Gfx.Rhi is not { } rhi || count <= 0)
            return;
        EnsureGl();
        _gl.BindVertexArray(_vao);
        RenderStats.Vao();
        if (_customAttributes != null || ActiveLayout != null)
            ApplyCustomLayout();
        long dt0 = RenderStats.DrawT0();
        rhi.MultiDrawElementsIndirect(Primitive, _hasIdx32 ? DrawElementsType.UnsignedInt : DrawElementsType.UnsignedShort, args, offset, count);
        RenderStats.DrawT1(dt0);
        GLStats.IncDrawCalls(0, statInstances);
        _gl.BindVertexArray(0);
    }

    /// <summary>[wyrdmark-gpuinst] Indices [<paramref name="firstIndex"/>, + <paramref name="indexCount"/>) drawn
    /// <paramref name="instances"/> times, instances from <paramref name="baseInstance"/> (WebGPU: firstInstance; GL: 0 — the
    /// caller re-pointed the per-instance stream instead).</summary>
    internal unsafe void DrawRangeInstanced(int firstIndex, int indexCount, int instances, int baseInstance)
    {
        if (instances <= 0 || indexCount <= 0 || _ibo == 0 && !EnsureIbo())
            return;
        _gl.BindVertexArray(_vao);
        RenderStats.Vao();
        if (_customAttributes != null || ActiveLayout != null)
            ApplyCustomLayout();
        bool i32 = _hasIdx32;
        var type = i32 ? DrawElementsType.UnsignedInt : DrawElementsType.UnsignedShort;
        long dt0 = RenderStats.DrawT0();
        if (baseInstance != 0 && _gl.SupportsBaseInstance)
            _gl.DrawElementsInstancedBaseVertexBaseInstance(Primitive, (uint)indexCount, type, (void*)(firstIndex * (i32 ? 4 : 2)), (uint)instances, 0, (uint)baseInstance);
        else
            _gl.DrawElementsInstanced(Primitive, (uint)indexCount, type, (void*)(firstIndex * (i32 ? 4 : 2)), (uint)instances);
        RenderStats.DrawT1(dt0);
        GLStats.IncDrawCalls(indexCount * instances, instances);
        _gl.BindVertexArray(0);
    }
    private bool EnsureIbo()
    {
        EnsureGl();
        return _ibo != 0;
    }

    public void Dispose()
    {
        _disposed = true;   // [wyrdmark-streaming] a queued upload of a disposed mesh is skipped
        // [malleus-perf] memory counters
        if (_cpuCounted != 0)
        {
            Interlocked.Add(ref MeshMemory._cpu, -_cpuCounted);
            _cpuCounted = 0;
        }
        if (_gpuCounted != 0)
        {
            Interlocked.Add(ref MeshMemory._gpu, -_gpuCounted);
            _gpuCounted = 0;
        }
        if (_gpuSavedCounted != 0)
        {
            Interlocked.Add(ref MeshMemory._gpuSaved, -_gpuSavedCounted);
            _gpuSavedCounted = 0;
        }
        if (_counted)
        {
            _counted = false;
            Interlocked.Decrement(ref MeshMemory._meshes);
        }
        if (_viewOf != null)
        {   // [malleus-people] an index view owns only its index buffer and VAO
            if (_ibo != 0)
                _gl.DeleteBuffer(_ibo);
            if (_vao != 0)
                _gl.DeleteVertexArray(_vao);
            _ibo = 0;
            _vao = 0;
            return;
        }
        if (_customAttributes != null)
        foreach (var a in _customAttributes)
            a.Delete(_gl);   // [attributes]
        if (_vbo != 0)
            _gl.DeleteBuffer(_vbo);
        if (_ibo != 0)
            _gl.DeleteBuffer(_ibo);
        if (_vao != 0)
            _gl.DeleteVertexArray(_vao);
    }

    // ── [attributes] custom vertex attributes + per-instance attributes ─────────────────────────────────────────
    // Owned by the three agent (BdvEngine.Three). Additive: meshes without custom attributes drawn by programs without
    // custom attributes never enter ApplyCustomLayout's work (two null checks per draw).

    /// <summary>Vertex location of the per-instance colour (<c>i_color</c>) in instanced programs.</summary>
    public const uint InstanceColorAttribLocation = 13;

    /// <summary>The custom-attribute layout of the program bound last (set by <see cref="Shader.Use"/>).</summary>
    internal static AttributeLayout? ActiveLayout;
    /// <summary>Per-instance attributes for the instanced draw being issued (set by the renderer around it).</summary>
    internal static IInstanceAttributeSource? ActiveInstanceSource;

    private List<MeshAttribute>? _customAttributes;
    private readonly object?[] _locOwner = new object?[16];
    private readonly int[] _locDivisor = new int[16];
    private uint _instanceColorVbo;

    /// <summary>three.js <c>InstancedBufferGeometry.instanceCount</c>: when ≥ 0, every <see cref="Draw"/> of this mesh is ONE
    /// instanced draw of that many instances (0 = nothing drawn), per-instance data coming from the mesh's
    /// <see cref="MeshAttribute.PerInstance"/> attributes. -1 (default) = an ordinary mesh. Such meshes never join the
    /// renderer's automatic instance batches.</summary>
    public int InstanceCount { get; set; } = -1;

    /// <summary>Add or replace (by name) a prebuilt attribute — e.g. one over a shared <see cref="MeshAttributeBuffer"/>.</summary>
    public MeshAttribute SetAttribute(MeshAttribute attribute)
    {
        _customAttributes ??= new();
        int i = _customAttributes.FindIndex(a => a.Name == attribute.Name);
        if (i >= 0)
        {
            var old = _customAttributes[i];
            if (ReferenceEquals(old, attribute))
                return attribute;
            if (old.Buffer == null || !ReferenceEquals(old.Buffer, attribute.Buffer))
                old.Delete(_gl);
            _customAttributes.RemoveAt(i);
            Unbind(old);
        }
        _customAttributes.Add(attribute);
        return attribute;
    }

    /// <summary>Custom attributes of this mesh (empty when none).</summary>
    public IReadOnlyList<MeshAttribute> CustomAttributes => (IReadOnlyList<MeshAttribute>?)_customAttributes ?? Array.Empty<MeshAttribute>();

    /// <summary>Add or replace a named float attribute (1–4 floats per vertex — or per instance with
    /// <paramref name="perInstance"/>). Shaders declare it by name (see <see cref="MeshAttribute"/>).</summary>
    public MeshAttribute SetAttribute(string name, float[] data, int itemSize, bool perInstance = false)
    {
        _customAttributes ??= new();
        int i = _customAttributes.FindIndex(a => a.Name == name);
        if (i >= 0)
        {
            var old = _customAttributes[i];
            if (old.ItemSize == itemSize && old.Buffer == null)
            {
                old.SetData(data);
                old.PerInstance = perInstance;
                return old;
            }
            old.Delete(_gl);
            _customAttributes.RemoveAt(i);
            Unbind(old);
        }
        var a = new MeshAttribute(name, data, itemSize, perInstance);
        _customAttributes.Add(a);
        return a;
    }

    /// <summary>The custom attribute called <paramref name="name"/>, or null.</summary>
    public MeshAttribute? GetAttribute(string name)
    {
        var l = _customAttributes;   // (a loop: Find with a lambda allocated a closure on every call — every draw)
        if (l == null)
            return null;
        for (int i = 0; i < l.Count; i++)
        if (l[i].Name == name)
            return l[i];
        return null;
    }

    /// <summary>Remove a custom attribute (and its GPU buffer).</summary>
    public bool RemoveAttribute(string name)
    {
        var a = GetAttribute(name);
        if (a == null)
            return false;
        _customAttributes!.Remove(a);
        a.Delete(_gl);
        Unbind(a);
        return true;
    }

    /// <summary>False: never frustum-culled (three's <c>frustumCulled = false</c>, for shaders that move vertices
    /// beyond the mesh bounds). Default true.</summary>
    public bool FrustumCulled { get; set; } = true;

    /// <summary>Re-upload new vertex data with the SAME layout and vertex count (animated geometry: waves, morphs done
    /// on the CPU, a three.js <c>position.needsUpdate = true</c>). Copies into the mesh's array, refreshes bounds.</summary>
    public unsafe void UpdateVertexData(ReadOnlySpan<float> data)
    {
        if (_viewOf != null)
            throw new InvalidOperationException("UpdateVertexData on an index view: update the source mesh (its views follow).");   // [malleus-people]
        if (data.Length != _vertexCount * Stride)
            throw new ArgumentException($"UpdateVertexData: expected {_vertexCount * Stride} floats (same layout and vertex count), got {data.Length}.");
        // [malleus-perf] an edited mesh keeps its CPU copy and float32 vertices (a released copy is not read back: replaced)
        if (_vertexData == null)
        {
            _vertexData = new float[_vertexCount * Stride];
            CountCpu();
        }
        CpuCopy = MeshCpuCopy.Keep;
        if (_initialized && _packed)
        {
            data.CopyTo(_vertexData);
            MakeDynamic();
            DataVersion++;
            ComputeBounds();
            return;
        }
        data.CopyTo(_vertexData);
        DataVersion++;
        ComputeBounds();
        if (!_initialized)
            return;
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        fixed (float* p = _vertexData)
            _gl.BufferSubData(BufferTargetARB.ArrayBuffer, 0, (nuint)(_vertexData.Length * sizeof(float)), p);
        RenderStats.Upload(_vertexData.Length * 4L);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
    }

    /// <summary>[perf] The caller rewrote vertices [<paramref name="first"/>, first + count) of <see cref="VertexArray"/> in
    /// place (same layout): upload just that range (three's attribute update ranges). Bounds grow to cover the range (a full
    /// range recomputes them).</summary>
    internal unsafe void VertexRangeChanged(int first, int count)
    {
        first = Math.Clamp(first, 0, _vertexCount);
        count = Math.Clamp(count, 0, _vertexCount - first);
        if (count == 0)
            return;
        if (_vertexData == null || (_initialized && _packed))
        {
            MakeDynamic();
            first = 0;
            count = _vertexCount;
        }   // [malleus-perf]
        DataVersion++;
        if (first == 0 && count == _vertexCount)
            ComputeBounds();
        else
        {
            var min = BoundsMin;
            var max = BoundsMax;
            for (int i = first; i < first + count; i++)
            {
                int o = i * Stride;
                var p = new Vector3(_vertexData[o], _vertexData[o + 1], _vertexData[o + 2]);
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
            BoundsMin = min;
            BoundsMax = max;
        }
        if (!_initialized)
            return;
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        fixed (float* p = &_vertexData[first * Stride])
            _gl.BufferSubData(BufferTargetARB.ArrayBuffer, (nint)(first * Stride * sizeof(float)), (nuint)(count * Stride * sizeof(float)), p);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
        RenderStats.Upload((long)count * Stride * 4);
    }

    /// <summary>[perf] Replace indices [<paramref name="first"/>, first + values.Length) and upload just that range (an index
    /// attribute's update range).</summary>
    internal unsafe void UpdateIndexRange(int first, ReadOnlySpan<int> values)
    {
        EnsureCpuIndices();
        CpuCopy = MeshCpuCopy.Keep;   // [malleus-perf]
        first = Math.Clamp(first, 0, _indexCount);
        int count = Math.Clamp(values.Length, 0, _indexCount - first);
        if (count == 0)
            return;
        if (_indexData != null)
        for (int i = 0; i < count; i++)
            _indexData[first + i] = (ushort)values[i];
        else if (_indexData32 != null)
        for (int i = 0; i < count; i++)
            _indexData32[first + i] = (uint)values[i];
        else
            return;
        DataVersion++;
        if (!_initialized || _ibo == 0)
            return;
        _gl.BindVertexArray(_vao);
        _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, _ibo);
        if (_indexData != null)
        fixed (ushort* p = &_indexData[first])
            _gl.BufferSubData(BufferTargetARB.ElementArrayBuffer, (nint)(first * sizeof(ushort)), (nuint)(count * sizeof(ushort)), p);
        else
        fixed (uint* p = &_indexData32![first])
            _gl.BufferSubData(BufferTargetARB.ElementArrayBuffer, (nint)(first * sizeof(uint)), (nuint)(count * sizeof(uint)), p);
        _gl.BindVertexArray(0);
        RenderStats.Upload((long)count * (_indexData != null ? 2 : 4));
    }

    /// <summary>[parity] Replace the index data with <paramref name="indices"/> (same count): three's
    /// <c>index.needsUpdate</c>.</summary>
    internal unsafe void UpdateIndexData(int[] indices)
    {
        EnsureCpuIndices();
        CpuCopy = MeshCpuCopy.Keep;   // [malleus-perf]
        if (indices.Length != _indexCount)
            return;
        if (_indexData != null)
        for (int i = 0; i < indices.Length; i++)
            _indexData[i] = (ushort)indices[i];
        else if (_indexData32 != null)
        for (int i = 0; i < indices.Length; i++)
            _indexData32[i] = (uint)indices[i];
        else
            return;
        DataVersion++;
        if (!_initialized || _ibo == 0)
            return;
        _gl.BindVertexArray(_vao);   // the element buffer binding is VAO state: update it through this mesh's own VAO
        _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, _ibo);
        if (_indexData != null)
        fixed (ushort* p = _indexData)
            _gl.BufferSubData(BufferTargetARB.ElementArrayBuffer, 0, (nuint)(_indexData.Length * sizeof(ushort)), p);
        else
        fixed (uint* p = _indexData32)
            _gl.BufferSubData(BufferTargetARB.ElementArrayBuffer, 0, (nuint)(_indexData32!.Length * sizeof(uint)), p);
        _gl.BindVertexArray(0);
        RenderStats.Upload((long)_indexCount * (_indexData != null ? 2 : 4));
    }

    /// <summary>Override the culling/picking bounds (e.g. after displacing vertices in a shader).</summary>
    public void SetBounds(System.Numerics.Vector3 min, System.Numerics.Vector3 max)
    {
        BoundsMin = min;
        BoundsMax = max;
    }

    private void Unbind(object owner)
    {
        for (int l = 0; l < 16; l++)
            if (ReferenceEquals(_locOwner[l], owner) && _initialized)
            {
                _gl.BindVertexArray(_vao);
                _gl.DisableVertexAttribArray((uint)l);
                _gl.VertexAttribDivisor((uint)l, 0);
                _locOwner[l] = null;
            }
    }

    /// <summary>Forget which instance streams this mesh's VAO points at (their buffers were deleted: a new buffer may get the
    /// same GL name, which must not pass for the old binding). The next instanced draw re-points them.</summary>
    internal void ForgetInstanceStreams(IEnumerable<MeshAttribute>? attributes = null)
    {
        _instanceVbo = 0;
        _instanceColorVbo = 0;
        if (_locOwner[13] is InstanceColorTag)
            _locOwner[13] = null;
        if (attributes != null)
            foreach (var a in attributes)
                for (int l = 0; l < 16; l++)
                if (ReferenceEquals(_locOwner[l], a))
                    _locOwner[l] = null;
    }

    /// <summary>Point location 13 at an instance-colour buffer (<paramref name="vbo"/> 0 = none: the shader reads white).
    /// <paramref name="stride"/> = floats per instance (3 or 4).</summary>
    internal unsafe void BindInstanceColor(uint vbo, int stride)
    {
        if (vbo == 0)
        {
            if (_locOwner[13] == null)
                return;
            EnsureGl();
            _gl.BindVertexArray(_vao);
            _gl.DisableVertexAttribArray(InstanceColorAttribLocation);
            _gl.VertexAttribDivisor(InstanceColorAttribLocation, 0);
            _locOwner[13] = null;
            _instanceColorVbo = 0;
            return;
        }
        if (_locOwner[13] is InstanceColorTag && _instanceColorVbo == vbo && _instanceColorStride == stride)
            return;
        EnsureGl();
        _gl.BindVertexArray(_vao);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, vbo);
        _gl.EnableVertexAttribArray(InstanceColorAttribLocation);
        _gl.VertexAttribPointer(InstanceColorAttribLocation, stride, VertexAttribPointerType.Float, false, (uint)(stride * sizeof(float)), (void*)0);
        _gl.VertexAttribDivisor(InstanceColorAttribLocation, 1);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
        _locOwner[13] = InstanceColorTag.Instance;
        _instanceColorVbo = vbo;
        _instanceColorStride = stride;
    }
    private int _instanceColorStride;
    private sealed class InstanceColorTag
    {
        public static readonly InstanceColorTag Instance = new();
    }

    /// <summary>Make the VAO match the bound program's custom attributes (called with the VAO bound). Built-in programs
    /// (no layout) read no custom location, so the VAO is left alone for them.</summary>
    private unsafe void ApplyCustomLayout()
    {
        var layout = ActiveLayout;
        if (layout == null)
            return;
        foreach (var e in layout.Entries)
        {
            int loc = e.Location;
            MeshAttribute? src = ActiveInstanceSource?.FindInstanceAttribute(e.Name) ?? GetAttribute(e.Name);
            if (src == null)
            {
                if (_locOwner[loc] == null)
                    continue;
                _gl.DisableVertexAttribArray((uint)loc);      // the shader reads the generic default (0,0,0,1)
                _gl.VertexAttribDivisor((uint)loc, 0);
                _locOwner[loc] = null;
                if (loc == 13)
                    _instanceColorVbo = 0;
                if (loc >= 5 && loc <= 11)
                    _instanceVbo = 0;
                continue;
            }
            uint vbo = src.Ensure(_gl);
            if (ReferenceEquals(_locOwner[loc], src) && _locDivisor[loc] == src.Divisor)
                continue;
            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, vbo);
            _gl.EnableVertexAttribArray((uint)loc);
            _gl.VertexAttribPointer((uint)loc, src.ItemSize, VertexAttribPointerType.Float, false, src.StrideBytes, (void*)src.OffsetBytes);
            _gl.VertexAttribDivisor((uint)loc, (uint)Math.Max(0, src.Divisor));
            _locDivisor[loc] = src.Divisor;
            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
            _locOwner[loc] = src;
            if (loc >= 5 && loc <= 11)
                _instanceVbo = 0;   // the instance matrices re-point before the next instanced draw
            if (loc == 13)
                _instanceColorVbo = 0;
        }
    }

    public static Mesh Cube()
    {
        var v = new List<float>();
        var idx = new List<ushort>();

        void Face(float[] p0, float[] p1, float[] p2, float[] p3, float[] n)
        {
            ushort baseIdx = (ushort)(v.Count / FloatsPerVertex);
            void Push(float[] p, float u, float vv)
            {
                v.Add(p[0]);
                v.Add(p[1]);
                v.Add(p[2]);
                v.Add(n[0]);
                v.Add(n[1]);
                v.Add(n[2]);
                v.Add(u);
                v.Add(vv);
            }
            Push(p0, 0, 0);
            Push(p1, 1, 0);
            Push(p2, 1, 1);
            Push(p3, 0, 1);
            idx.Add(baseIdx);
            idx.Add((ushort)(baseIdx + 1));
            idx.Add((ushort)(baseIdx + 2));
            idx.Add(baseIdx);
            idx.Add((ushort)(baseIdx + 2));
            idx.Add((ushort)(baseIdx + 3));
        }

        Face(new[] { -0.5f, -0.5f, 0.5f }, new[] { 0.5f, -0.5f, 0.5f }, new[] { 0.5f, 0.5f, 0.5f }, new[] { -0.5f, 0.5f, 0.5f }, new[] { 0f, 0f, 1f });
        Face(new[] { 0.5f, -0.5f, -0.5f }, new[] { -0.5f, -0.5f, -0.5f }, new[] { -0.5f, 0.5f, -0.5f }, new[] { 0.5f, 0.5f, -0.5f }, new[] { 0f, 0f, -1f });
        Face(new[] { -0.5f, 0.5f, 0.5f }, new[] { 0.5f, 0.5f, 0.5f }, new[] { 0.5f, 0.5f, -0.5f }, new[] { -0.5f, 0.5f, -0.5f }, new[] { 0f, 1f, 0f });
        Face(new[] { -0.5f, -0.5f, -0.5f }, new[] { 0.5f, -0.5f, -0.5f }, new[] { 0.5f, -0.5f, 0.5f }, new[] { -0.5f, -0.5f, 0.5f }, new[] { 0f, -1f, 0f });
        Face(new[] { 0.5f, -0.5f, 0.5f }, new[] { 0.5f, -0.5f, -0.5f }, new[] { 0.5f, 0.5f, -0.5f }, new[] { 0.5f, 0.5f, 0.5f }, new[] { 1f, 0f, 0f });
        Face(new[] { -0.5f, -0.5f, -0.5f }, new[] { -0.5f, -0.5f, 0.5f }, new[] { -0.5f, 0.5f, 0.5f }, new[] { -0.5f, 0.5f, -0.5f }, new[] { -1f, 0f, 0f });

        return new Mesh(v.ToArray(), idx.ToArray()) { Source = "cube" };
    }

    public static Mesh Plane(float size = 1f)
    {
        float h = size / 2f;
        var v = new float[]
        {
            -h, 0, -h,  0, 1, 0,  0, 0,
             h, 0, -h,  0, 1, 0,  1, 0,
             h, 0,  h,  0, 1, 0,  1, 1,
            -h, 0,  h,  0, 1, 0,  0, 1,
            -h, 0,  h,  0, -1, 0,  0, 0,
             h, 0,  h,  0, -1, 0,  1, 0,
             h, 0, -h,  0, -1, 0,  1, 1,
            -h, 0, -h,  0, -1, 0,  0, 1,
        };
        // Winding must agree with the vertex normals: every one of these four triangles used to
        // wind the opposite way from the normal it carries, so the face you see from above carried
        // a DOWNWARD normal and got zero contribution from an overhead sun. Every ground plane in
        // the engine rendered ambient-only.
        var idx = new ushort[] { 0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6 };
        return new Mesh(v, idx) { Source = $"plane:{size.ToString(System.Globalization.CultureInfo.InvariantCulture)}" };
    }

    public static Mesh Sphere(int segments = 16, int rings = 12)
    {
        var v = new List<float>();
        var idx = new List<ushort>();

        for (int r = 0; r <= rings; r++)
        {
            float phi = r / (float)rings * MathF.PI;
            float sp = MathF.Sin(phi), cp = MathF.Cos(phi);
            for (int s = 0; s <= segments; s++)
            {
                float theta = s / (float)segments * MathF.Tau;
                float st = MathF.Sin(theta), ct = MathF.Cos(theta);
                float x = ct * sp, y = cp, z = st * sp;
                float u = s / (float)segments, vv = r / (float)rings;
                v.Add(x * 0.5f);
                v.Add(y * 0.5f);
                v.Add(z * 0.5f);
                v.Add(x);
                v.Add(y);
                v.Add(z);
                v.Add(u);
                v.Add(vv);
            }
        }

        for (int r = 0; r < rings; r++)
            for (int s = 0; s < segments; s++)
            {
                ushort a = (ushort)(r * (segments + 1) + s);
                ushort b = (ushort)(a + segments + 1);
                // Counter-clockwise seen from outside (theta runs toward -x at the front), so back-face
                // culling keeps the near hemisphere — the reverse order showed the far inside half.
                idx.Add(a);
                idx.Add((ushort)(a + 1));
                idx.Add(b);
                idx.Add((ushort)(a + 1));
                idx.Add((ushort)(b + 1));
                idx.Add(b);
            }

        return new Mesh(v.ToArray(), idx.ToArray()) { Source = $"sphere:{segments},{rings}" };
    }
}
