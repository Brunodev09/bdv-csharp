using System.Text;
using System.Text.RegularExpressions;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// A named float vertex attribute beyond the built-in pos/normal/uv/colour/joints/weights — three.js's
/// <c>geometry.setAttribute("aOffset", new BufferAttribute(arr, 1))</c>. 1–4 floats per item. Per-vertex by default;
/// <see cref="PerInstance"/> makes it advance once per instance in instanced draws (three's
/// <c>InstancedBufferAttribute</c>). Edit <see cref="Data"/> in place and call <see cref="MarkDirty"/> to re-upload.
///
/// <para>Shaders read it under its <see cref="Name"/>: declare <c>in float aOffset;</c> in a
/// <see cref="Materials.Shader"/> vertex stage, or list it in <see cref="SurfaceHook.Attributes"/>. The engine assigns
/// locations per program and re-points the mesh's VAO when a program with a different layout draws it.</para>
/// </summary>
public sealed class MeshAttribute
{
    public string Name
    {
        get;
    }
    public int ItemSize
    {
        get;
    }
    /// <summary>This attribute's own floats (<see cref="ItemSize"/> per item), or — for an attribute over a shared
    /// <see cref="MeshAttributeBuffer"/> — the buffer's interleaved floats.</summary>
    public float[] Data
    {
        get => Buffer?.Data ?? _data; private set => _data = value;
    }
    private float[] _data;
    /// <summary>Advances once per instance in instanced draws (= <see cref="Divisor"/> 1).</summary>
    public bool PerInstance
    {
        get => Divisor > 0; set => Divisor = value ? 1 : 0;
    }
    /// <summary>GL attribute divisor: 0 per vertex, N = advances once every N instances (three's
    /// <c>meshPerAttribute</c>).</summary>
    public int Divisor
    {
        get; set;
    }
    /// <summary>Shared interleaved storage (three's <c>InterleavedBuffer</c>), or null for an attribute with its own VBO.</summary>
    public MeshAttributeBuffer? Buffer
    {
        get;
    }
    /// <summary>Float offset of this attribute inside each <see cref="Buffer"/> element (0 without a buffer).</summary>
    public int Offset
    {
        get;
    }
    /// <summary>Bumped by <see cref="MarkDirty"/>; the GPU copy is refreshed when it moves.</summary>
    public int Version
    {
        get; private set;
    }
    public void MarkDirty()
    {
        if (Buffer != null)
            Buffer.MarkDirty();
        else
        {
            Version++;
            _ranges?.Clear();
            _wholeDirty = true;
        }
    }
    /// <summary>[perf] Re-upload only floats [<paramref name="start"/>, start + count) next time (own storage; a shared
    /// buffer uploads its own update ranges). Several ranges accumulate until the upload.</summary>
    public void MarkDirtyRange(int start, int count)
    {
        if (Buffer != null)
        {
            Buffer.AddUpdateRange(start, count);
            Buffer.MarkDirty();
            return;
        }
        if (!_wholeDirty)
        {
            (_ranges ??= new()).Add((start, count));
        }
        Version++;
    }
    private List<(int start, int count)>? _ranges;
    private bool _wholeDirty = true;
    /// <summary>Replace the storage (length must be a multiple of <see cref="ItemSize"/>).</summary>
    public void SetData(float[] data)
    {
        if (Buffer != null)
            throw new InvalidOperationException($"MeshAttribute '{Name}': set the shared buffer's data instead");
        Data = data;
        Version++;
        _wholeDirty = true;
        _released = false;
    }

    /// <summary>[malleus-perf2] Static per-vertex data no one reads back (a tree's wind / bark / leaf streams): drop the own
    /// <see cref="Data"/> once it is on the GPU (then empty; <see cref="SetData"/> gives it new contents). Default off.</summary>
    public bool ReleaseCpuAfterUpload
    {
        get; set;
    }
    private bool _released;
    /// <summary>[malleus-perf2] The data is on the GPU only (released after its upload: own storage or the shared buffer's).</summary>
    public bool CpuReleased => Buffer != null ? Buffer.CpuReleased : _released;

    internal uint Vbo;
    internal int UploadedVersion = -1;
    private int _uploadedLength = -1;
    /// <summary>Bytes between consecutive items in the bound VBO.</summary>
    internal uint StrideBytes => (uint)((Buffer?.Stride ?? ItemSize) * sizeof(float));
    internal int OffsetBytes => Offset * sizeof(float);

    /// <summary>[wyrdmark-assets] The element storage this stream had in its file (a GLB's <c>_ATINT</c>: UInt8; joints: UInt16).
    /// The GPU reads floats; <see cref="SourceBytes"/> reproduces the file's exact typed array.</summary>
    public AttributeComponent SourceComponent
    {
        get; set;
    }
    /// <summary>[wyrdmark-assets] The file's integers were normalised (0..1 / −1..1 in <see cref="Data"/>).</summary>
    public bool SourceNormalized
    {
        get; set;
    }
    /// <summary>[wyrdmark-assets] The file's name of this stream (glTF <c>_AMAT</c> for an attribute the engine calls <c>aMat</c>), or null.</summary>
    public string? SourceName
    {
        get; set;
    }
    /// <summary>[wyrdmark-assets] <see cref="Data"/> converted back to the file's element type: the exact typed bytes (a CPU copy).</summary>
    public byte[] SourceBytes() => GlbLoader.ToComponentBytes(Buffer != null ? Gather() : Data, SourceComponent, SourceNormalized);
    private float[] Gather()
    {
        var b = Buffer!;
        int n = b.Count;
        var r = new float[n * ItemSize];
        for (int i = 0; i < n; i++)
        for (int k = 0; k < ItemSize; k++)
            r[i * ItemSize + k] = b.Data[i * b.Stride + Offset + k];
        return r;
    }

    public MeshAttribute(string name, float[] data, int itemSize, bool perInstance = false)
    {
        if (itemSize < 1 || itemSize > 4)
            throw new ArgumentOutOfRangeException(nameof(itemSize), "Mesh attributes carry 1-4 floats per item.");
        Name = name;
        _data = data;
        ItemSize = itemSize;
        PerInstance = perInstance;
    }

    /// <summary>An attribute reading <paramref name="itemSize"/> floats at <paramref name="offset"/> of every element of a
    /// shared interleaved <paramref name="buffer"/> (three's <c>InterleavedBufferAttribute</c>); <paramref name="divisor"/>
    /// &gt; 0 makes it per instance.</summary>
    public MeshAttribute(string name, MeshAttributeBuffer buffer, int itemSize, int offset, int divisor = 0)
    {
        if (itemSize < 1 || itemSize > 4)
            throw new ArgumentOutOfRangeException(nameof(itemSize), "Mesh attributes carry 1-4 floats per item.");
        if (offset < 0 || offset + itemSize > buffer.Stride)
            throw new ArgumentOutOfRangeException(nameof(offset), $"MeshAttribute '{name}': offset {offset} + {itemSize} exceeds the buffer stride {buffer.Stride}.");
        Name = name;
        Buffer = buffer;
        _data = Array.Empty<float>();
        ItemSize = itemSize;
        Offset = offset;
        Divisor = divisor;
    }

    /// <summary>Upload if stale; returns the VBO.</summary>
    internal unsafe uint Ensure(GfxContext gl)
    {
        if (Buffer != null)
            return Buffer.Ensure(gl);
        if (Vbo == 0)
            Vbo = gl.GenBuffer();
        if (UploadedVersion != Version && !_released)
        {
            gl.BindBuffer(BufferTargetARB.ArrayBuffer, Vbo);
            fixed (float* p = Data)
            {
                if (UploadedVersion < 0 || _wholeDirty || _ranges == null || _ranges.Count == 0 || _uploadedLength != Data.Length)
                {
                    gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(Data.Length * sizeof(float)), p, BufferUsageARB.DynamicDraw);
                    RenderStats.Upload(Data.Length * 4L);
                }
                else
                    foreach (var (start, count) in _ranges)
                    {
                        int s = Math.Clamp(start, 0, Data.Length), e = Math.Clamp(start + count, s, Data.Length);
                        if (e > s)
                        {
                            gl.BufferSubData(BufferTargetARB.ArrayBuffer, (nint)(s * sizeof(float)), (nuint)((e - s) * sizeof(float)), p + s);
                            RenderStats.Upload((e - s) * 4L);
                        }
                    }
            }
            _ranges?.Clear();
            _wholeDirty = false;
            _uploadedLength = Data.Length;
            UploadedVersion = Version;
            if (ReleaseCpuAfterUpload && _data.Length > 0)
            {
                _released = true;
                _data = Array.Empty<float>();
            }   // [malleus-perf2]
        }
        return Vbo;
    }

    internal void Delete(GfxContext gl)
    {
        Buffer?.Delete(gl);
        if (Vbo != 0)
            gl.DeleteBuffer(Vbo);
        Vbo = 0;
        UploadedVersion = -1;
        _wholeDirty = true;
    }
}

/// <summary>
/// Interleaved float storage shared by several <see cref="MeshAttribute"/>s (three.js <c>InterleavedBuffer</c> /
/// <c>InstancedInterleavedBuffer</c>): <see cref="Stride"/> floats per element, one VBO. Edit <see cref="Data"/> in place,
/// optionally <see cref="AddUpdateRange"/> (floats) to upload only the touched spans, then <see cref="MarkDirty"/>.
/// </summary>
public sealed class MeshAttributeBuffer
{
    public float[] Data
    {
        get; private set;
    }
    public int Stride
    {
        get;
    }
    public int Version
    {
        get; private set;
    }
    private readonly List<(int start, int count)> _ranges = new();
    internal uint Vbo;
    private int _uploadedVersion = -1, _uploadedLength = -1;

    public MeshAttributeBuffer(float[] data, int stride)
    {
        if (stride < 1)
            throw new ArgumentOutOfRangeException(nameof(stride));
        Data = data;
        Stride = stride;
    }
    /// <summary>[malleus-vfx] A GPU-WRITTEN buffer of <paramref name="floats"/> floats (a <see cref="ComputeKernel"/> output that
    /// instanced draws read): allocated on the GPU once, never uploaded from the CPU (<see cref="Data"/> stays empty).</summary>
    public MeshAttributeBuffer(int floats, int stride, bool gpuWritten)
    {
        if (stride < 1)
            throw new ArgumentOutOfRangeException(nameof(stride));
        Data = Array.Empty<float>();
        Stride = stride;
        GpuWritten = gpuWritten;
        _gpuFloats = floats;
        if (!gpuWritten)
            Data = new float[floats];
    }
    /// <summary>[malleus-vfx] Written on the GPU (see the constructor): no CPU copy, no uploads.</summary>
    public bool GpuWritten
    {
        get;
    }
    private readonly int _gpuFloats;
    /// <summary>Elements in the buffer (<c>Data.Length / Stride</c>; the allocated size for a GPU-written buffer).</summary>
    public int Count => (GpuWritten ? _gpuFloats : _released ? _uploadedLength : Data.Length) / Stride;

    /// <summary>[malleus-perf2] Drop <see cref="Data"/> once it is on the GPU (static per-vertex data no one reads back: a
    /// people body's part / shape / morph-range stream). After the upload <see cref="Data"/> is empty; <see cref="SetData"/>
    /// gives the buffer new contents (uploaded in full, kept again unless this stays on). Default off.</summary>
    public bool ReleaseCpuAfterUpload
    {
        get; set;
    }
    private bool _released;
    /// <summary>[malleus-perf2] True once <see cref="Data"/> was dropped after its upload.</summary>
    public bool CpuReleased => _released;
    public void MarkDirty() => Version++;
    /// <summary>Replace the storage (same stride); uploads in full next time.</summary>
    public void SetData(float[] data)
    {
        Data = data;
        Version++;
        _released = false;
    }
    /// <summary>Upload only [start, start + count) floats on the next refresh (three's <c>addUpdateRange</c>). Without
    /// ranges the whole buffer is uploaded.</summary>
    public void AddUpdateRange(int start, int count)
    {
        if (count > 0)
            _ranges.Add((start, count));
    }
    public void ClearUpdateRanges() => _ranges.Clear();

    internal unsafe uint Ensure(GfxContext gl)
    {
        if (Vbo == 0)
            Vbo = gl.GenBuffer();
        if (GpuWritten)
        {
            // [malleus-vfx] storage only: allocated once (zeroed by the RHI), then written by compute kernels
            if (_uploadedLength == _gpuFloats)
                return Vbo;
            gl.BindBuffer(BufferTargetARB.ArrayBuffer, Vbo);
            gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(_gpuFloats * sizeof(float)), null, BufferUsageARB.DynamicDraw);
            gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
            _uploadedLength = _gpuFloats;
            _uploadedVersion = Version;
            return Vbo;
        }
        if (_released || (_uploadedVersion == Version && _uploadedLength == Data.Length))
            return Vbo;
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, Vbo);
        fixed (float* p = Data)
        {
            if (_uploadedLength != Data.Length)
            {
                gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(Data.Length * sizeof(float)), p, BufferUsageARB.DynamicDraw);
                RenderStats.Upload(Data.Length * 4L);
            }
            else if (_ranges.Count == 0)
            {
                gl.BufferSubData(BufferTargetARB.ArrayBuffer, 0, (nuint)(Data.Length * sizeof(float)), p);
                RenderStats.Upload(Data.Length * 4L);
            }
            else
                foreach (var (start, count) in _ranges)
                {
                    int s = Math.Clamp(start, 0, Data.Length), e = Math.Clamp(start + count, s, Data.Length);
                    if (e > s)
                    {
                        gl.BufferSubData(BufferTargetARB.ArrayBuffer, (nint)(s * sizeof(float)), (nuint)((e - s) * sizeof(float)), p + s);
                        RenderStats.Upload((e - s) * 4L);
                    }
                }
        }
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
        _ranges.Clear();
        _uploadedVersion = Version;
        _uploadedLength = Data.Length;
        if (ReleaseCpuAfterUpload && Data.Length > 0)
        {
            _released = true;
            Data = Array.Empty<float>();
        }   // [malleus-perf2]
        return Vbo;
    }

    internal void Delete(GfxContext gl)
    {
        if (Vbo != 0)
            gl.DeleteBuffer(Vbo);
        Vbo = 0;
        _uploadedVersion = -1;
        if (!_released)
            _uploadedLength = -1;
    }
}

/// <summary>Per-instance attributes supplied for one instanced draw (looked up by name before the mesh's own) —
/// implemented by <see cref="InstancedMeshComponent"/>.</summary>
public interface IInstanceAttributeSource
{
    MeshAttribute? FindInstanceAttribute(string name);
}

/// <summary>
/// The custom-attribute layout of one shader program: which name sits at which vertex location. Locations come from
/// a fixed pool per lane (GL 4.1 has 16 attribute slots and the engine uses 0–2, 3–4 skinning, 5–11 instance
/// matrices, 12 colour, 13 instance colour): static and instanced programs use 14, 15, 3, 4 (static also 13);
/// skinned ones 14, 15, 13, 5–11. So at most <b>4 custom attributes</b> on instanced meshes, 5 on static, 10 skinned.
/// </summary>
public sealed class AttributeLayout
{
    public readonly struct Entry
    {
        public readonly string Name; public readonly int Location; public readonly string GlslType;
        public Entry(string n, int l, string t)
        {
            Name = n;
            Location = l;
            GlslType = t;
        }
    }

    internal static readonly int[] PoolStatic = { 14, 15, 3, 4, 13 };
    /// <summary>Static programs that never draw automatic instance batches (three.js ShaderMaterials): the instance
    /// matrix slots 5–11 are free too, so up to 12 custom attributes (e.g. 9 vec4 particle lanes).</summary>
    internal static readonly int[] PoolStaticWide = { 14, 15, 3, 4, 13, 5, 6, 7, 8, 9, 10, 11 };
    internal static readonly int[] PoolInstanced = { 14, 15, 3, 4 };
    /// <summary>three.js instanced programs (instanceMatrix at 5–8, instanceColor at 13, no normal matrix): 9–11 are free.</summary>
    internal static readonly int[] PoolInstancedThree = { 14, 15, 3, 4, 9, 10, 11 };
    /// <summary><see cref="PoolInstancedThree"/> for programs without vertex colours: 12 is free too.</summary>
    internal static readonly int[] PoolInstancedThreeNoColor = { 14, 15, 3, 4, 9, 10, 11, 12 };
    internal static readonly int[] PoolSkinned = { 14, 15, 13, 5, 6, 7, 8, 9, 10, 11 };
    /// <summary>[batching] Automatic-batch programs: 14 is the item index, instance data comes from the item buffer, so
    /// the instance slots are free.</summary>
    internal static readonly int[] PoolBatched = { 15, 3, 4, 13, 5, 6, 7, 8, 9, 10, 11 };

    public readonly Entry[] Entries;
    private AttributeLayout(Entry[] e) => Entries = e;

    /// <summary>Lane of a program: 0 static, 1 instanced, 2 skinned (same numbering as the engine's variants).</summary>
    public static AttributeLayout? Assign(IReadOnlyList<(string Type, string Name)> decls, int lane) => Assign(decls, lane, wideStatic: false);

    /// <summary><see cref="Assign(IReadOnlyList{ValueTuple{string, string}}, int)"/>; <paramref name="wideStatic"/>: a static
    /// program that is never used for automatic instance batches may also use the instance-matrix slots 5–11.</summary>
    public static AttributeLayout? Assign(IReadOnlyList<(string Type, string Name)> decls, int lane, bool wideStatic)
    {
        if (decls.Count == 0)
            return null;
        var pool = lane switch
        {
            1 => PoolInstanced,
            2 => PoolSkinned,
            _ => wideStatic ? PoolStaticWide : PoolStatic
        };
        if (decls.Count > pool.Length)
            throw new InvalidOperationException($"Too many custom vertex attributes ({decls.Count}) for the {(lane == 1 ? "instanced" : lane == 2 ? "skinned" : "static")} lane: at most {pool.Length} (GL 4.1 has 16 attribute slots). Pack them into vec4s.");
        var e = new Entry[decls.Count];
        for (int i = 0; i < e.Length; i++)
            e[i] = new Entry(decls[i].Name, pool[i], decls[i].Type);
        return new AttributeLayout(e);
    }

    /// <summary>[batching] Assign from an explicit location pool.</summary>
    internal static AttributeLayout? AssignPool(IReadOnlyList<(string Type, string Name)> decls, int[] pool)
    {
        if (decls.Count == 0)
            return null;
        if (decls.Count > pool.Length)
            throw new NotSupportedException($"too many custom vertex attributes ({decls.Count}) for this lane: at most {pool.Length}");
        var e = new Entry[decls.Count];
        for (int i = 0; i < e.Length; i++)
            e[i] = new Entry(decls[i].Name, pool[i], decls[i].Type);
        return new AttributeLayout(e);
    }

    /// <summary>[wyrdmark-gpuinst] This layout without <paramref name="names"/> (attributes a GPU-instance twin fetches from its
    /// pool's records instead of vertex inputs); the others keep their locations. Null when nothing is left.</summary>
    internal AttributeLayout? Without(ICollection<string> names)
    {
        int keep = 0;
        foreach (var e in Entries)
        if (!names.Contains(e.Name))
            keep++;
        if (keep == Entries.Length)
            return this;
        if (keep == 0)
            return null;
        var r = new Entry[keep];
        int k = 0;
        foreach (var e in Entries)
        if (!names.Contains(e.Name))
            r[k++] = e;
        return new AttributeLayout(r);
    }

    /// <summary>GLSL declarations: <c>layout(location = 14) in float aOffset;</c> ...</summary>
    public string Declarations()
    {
        var sb = new StringBuilder();
        foreach (var e in Entries)
            sb.Append("layout(location = ").Append(e.Location).Append(") in ").Append(e.GlslType).Append(' ').Append(e.Name).Append(";\n");
        return sb.ToString();
    }

    // a declaration starts a line or follows another statement on it (`in vec3 position; in float aFade;`)
    private static readonly Regex _decl = new(@"(?<=^|[;{}])[ \t]*(?:attribute|in)[ \t]+(?:(?:highp|mediump|lowp)[ \t]+)?(float|vec2|vec3|vec4)[ \t]+(\w+)[ \t]*;", RegexOptions.Multiline | RegexOptions.Compiled);

    /// <summary>Find top-level <c>in/attribute float|vecN name;</c> declarations in vertex source (skipping
    /// <paramref name="builtins"/>), remove them, and return the cleaned source with the declarations in order.</summary>
    public static (string Source, List<(string Type, string Name)> Decls) Extract(string vertexSource, ICollection<string>? builtins = null)
    {
        var decls = new List<(string, string)>();
        string cleaned = _decl.Replace(vertexSource, m =>
        {
            string name = m.Groups[2].Value;
            if (builtins != null && builtins.Contains(name))
                return m.Value;
            if (!decls.Exists(d => d.Item2 == name))
                decls.Add((m.Groups[1].Value, name));
            return " /* custom attribute " + name + " declared by the engine */";
        });
        return (cleaned, decls);
    }

    /// <summary>Parse a <see cref="SurfaceHook.Attributes"/> list: <c>"float aPhase; vec4 aSeed;"</c>.</summary>
    public static List<(string Type, string Name)> ParseList(string? list)
    {
        var r = new List<(string, string)>();
        if (string.IsNullOrWhiteSpace(list))
            return r;
        foreach (var raw in list.Split(';'))
        {
            var parts = raw.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                continue;
            if (parts.Length != 2 || parts[0] is not ("float" or "vec2" or "vec3" or "vec4"))
                throw new ArgumentException($"SurfaceHook.Attributes: expected \"float|vec2|vec3|vec4 name;\", got \"{raw.Trim()}\"");
            r.Add((parts[0], parts[1]));
        }
        return r;
    }
}
