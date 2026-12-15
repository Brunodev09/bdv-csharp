using System.Runtime.InteropServices;
using BdvEngine.Js;
using BdvEngine.Three;
using BdvEngine.Wasm;

namespace BdvEngine.Npm;

/// <summary>
/// The npm package <c>meshoptimizer</c> (1.1.1) for compiled TypeScript: <c>import { MeshoptSimplifier } from 'meshoptimizer'</c>
/// binds to <see cref="MeshoptSimplifier"/>. It runs the package's own WebAssembly module (the bytes its
/// <c>meshopt_simplifier.js</c> embeds, <see cref="MeshoptSimplifierWasm"/>) on the engine's WebAssembly runtime
/// (<see cref="BdvEngine.Wasm"/>), behind a port of that file's wrapper — so its simplifications are the ones a browser computes.
/// </summary>
public static class Meshoptimizer
{
    /// <summary>The package's <c>MeshoptSimplifier</c> object.</summary>
    public static readonly MeshoptSimplifierApi MeshoptSimplifier = new();
}

/// <summary>
/// meshoptimizer's <c>MeshoptSimplifier</c> (meshopt_simplifier.js, ported line by line): the same assertions (an
/// <c>Error('Assertion failed')</c>), allocations through the module's <c>sbrk</c>, copies in and out of its memory, flag names →
/// option bits, and results (<c>[indices, error]</c> as a 2-element JS array). One module instance per thread
/// (per thread: worker threads may call it concurrently).
/// </summary>
public sealed class MeshoptSimplifierApi
{
    /// <summary>WebAssembly is available (always, with the engine's runtime).</summary>
    public readonly bool supported = true;
    /// <summary>Resolves once the module is instantiated and its constructors ran. The module is compiled and instantiated
    /// synchronously when this object is created, so the promise is already fulfilled when anyone can read it: awaiting it
    /// continues in a microtask of the awaiting thread's own event loop (worker threads included). Rejected when the module
    /// cannot run here (e.g. no dynamic code generation).</summary>
    public readonly JsPromise<object?> ready;

    private readonly WasmModule? _module;
    private readonly Exception? _failure;
    /// <summary>One instance (memory, sbrk heap) per thread: several worker threads simplify concurrently.</summary>
    private readonly ThreadLocal<WasmInstance?> _instances;

    internal MeshoptSimplifierApi()
    {
        ready = new JsPromise<object?>();
        try
        {
            _module = WasmModule.Compile(Unpack(MeshoptSimplifierWasm.Packed));
            NewInstance();   // instantiate once now: link / start errors surface here
        }
        catch (Exception e) { _failure = e; }
        _instances = new ThreadLocal<WasmInstance?>(() => _module == null ? null : NewInstance());
        if (_failure == null)
            ready.Resolve(null);
        else
        {
            ready.Reject(new JsError("meshoptimizer: " + _failure.Message));
            supported = false;
        }
    }

    private WasmInstance NewInstance()
    {
        var inst = new WasmInstance(_module!);
        inst.Invoke("__wasm_call_ctors");
        return inst;
    }

    // ── the wrapper's helpers ───────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The wrapper's <c>unpack(data)</c>: the packed string → the module's bytes.</summary>
    internal static byte[] Unpack(string data)
    {
        var result = new byte[data.Length];
        for (int i = 0; i < data.Length; ++i)
        {
            int ch = data[i];
            result[i] = (byte)(ch > 96 ? ch - 97 : ch > 64 ? ch - 39 : ch + 4);
        }
        int write = 0;
        for (int i = 0; i < data.Length; ++i)
            result[write++] = result[i] < 60 ? MeshoptSimplifierWasm.PackTable[result[i]] : (byte)((result[i] - 60) * 64 + result[++i]);
        return result.AsSpan(0, write).ToArray();
    }

    private static void Assert(bool cond)
    {
        if (!cond)
            throw new JsError("Assertion failed");
    }

    private WasmInstance Inst => _instances.Value ?? throw new JsError(_failure != null ? "meshoptimizer: " + _failure.Message : "Cannot read properties of undefined (reading 'exports')");

    private int Sbrk(double n) => (int)Inst.Invoke("sbrk", ToI32(n))!;
    private static int ToI32(double d) => JsMath.toInt32(d);
    private static float ToF32(double d) => (float)d;

    /// <summary><c>heap.set(bytes(view), at)</c>: a typed array's bytes into the module memory.</summary>
    private void SetBytes(TypedArray? a, int at)
    {
        if (a == null)
            return;
        var mem = Inst.Memory!.Buffer;
        switch (a)
        {
            case Float32Array f when !f.IsStorageView:
                MemoryMarshal.AsBytes(f.array.AsSpan()).CopyTo(mem.AsSpan(at));
                return;
            case Uint32Array u when !u.IsStorageView:
                MemoryMarshal.AsBytes(u.array.AsSpan()).CopyTo(mem.AsSpan(at));
                return;
            case Int32Array s when !s.IsStorageView:
                MemoryMarshal.AsBytes(s.array.AsSpan()).CopyTo(mem.AsSpan(at));
                return;
            case Uint8Array b when !b.IsStorageView:
                b.array.AsSpan().CopyTo(mem.AsSpan(at));
                return;
        }
        int n = a.length, bpe = a.BYTES_PER_ELEMENT;
        if (at < 0 || at + (long)n * bpe > mem.Length)
            throw new JsError("RangeError: offset is out of bounds");
        var span = mem.AsSpan(at);
        for (int i = 0; i < n; i++)
        {
            double v = a[i];
            switch (a)
            {
                case Float32Array:
                    MemoryMarshal.Write(span[(i * 4)..], (float)v);
                    break;
                case Float64Array:
                    MemoryMarshal.Write(span[(i * 8)..], v);
                    break;
                default:
                    if (bpe == 4)
                        MemoryMarshal.Write(span[(i * 4)..], (uint)(long)v);
                    else if (bpe == 2)
                        MemoryMarshal.Write(span[(i * 2)..], (ushort)(long)v);
                    else
                        span[i] = (byte)(long)v;
                    break;
            }
        }
    }

    private Uint32Array ReadU32(int at, int count)
    {
        var r = new Uint32Array(count);
        Inst.Memory!.Buffer.AsSpan(at, count * 4).CopyTo(MemoryMarshal.AsBytes(r.array.AsSpan()));
        return r;
    }
    private float ReadF32(int at) => MemoryMarshal.Read<float>(Inst.Memory!.Buffer.AsSpan(at, 4));

    /// <summary><c>bytes(dst).set(heap.subarray(at, at + n))</c> for a Uint32Array / Float32Array destination.</summary>
    private void CopyOut(TypedArray dst, int at, int byteCount)
    {
        var src = Inst.Memory!.Buffer.AsSpan(at, byteCount);
        switch (dst)
        {
            case Float32Array f when !f.IsStorageView:
                src.CopyTo(MemoryMarshal.AsBytes(f.array.AsSpan()));
                return;
            case Uint32Array u when !u.IsStorageView:
                src.CopyTo(MemoryMarshal.AsBytes(u.array.AsSpan()));
                return;
        }
        int bpe = dst.BYTES_PER_ELEMENT;
        for (int i = 0; i < byteCount / bpe; i++)
            dst[i] = dst is Float32Array ? MemoryMarshal.Read<float>(src[(i * 4)..]) : bpe == 4 ? MemoryMarshal.Read<uint>(src[(i * 4)..]) : bpe == 2 ? MemoryMarshal.Read<ushort>(src[(i * 2)..]) : src[i];
    }

    private static bool IsIndexArray(TypedArray? a) => a is Uint32Array or Int32Array or Uint16Array or Int16Array;
    private static Uint32Array Indices32(TypedArray indices) => indices as Uint32Array ?? Copy(new Uint32Array(indices.length), indices);
    /// <summary><c>new indices.constructor(data)</c>.</summary>
    private static TypedArray SameType(TypedArray like, Uint32Array data) => like switch
    {
        Uint32Array => data,
        Int32Array => Copy(new Int32Array(data.length), data),
        Uint16Array => Copy(new Uint16Array(data.length), data),
        Int16Array => Copy(new Int16Array(data.length), data),
        _ => data,
    };
    private static T Copy<T>(T dst, TypedArray src) where T : TypedArray
    {
        for (int i = 0; i < src.length; i++)
            dst[i] = src[i];
        return dst;
    }
    private static bool IsInt(double d) => d == Math.Floor(d) && !double.IsInfinity(d);

    private static readonly Dictionary<string, int> simplifyOptions = new()
    {
        ["LockBorder"] = 1,
        ["Sparse"] = 2,
        ["ErrorAbsolute"] = 4,
        ["Prune"] = 8,
        ["Regularize"] = 16,
        ["Permissive"] = 32,
        ["_InternalDebug"] = 1 << 30,
    };
    private static int Options(JsArray<string>? flags)
    {
        int options = 0;
        for (int i = 0; i < (flags != null ? flags.length : 0); ++i)
        {
            Assert(flags![i] != null && simplifyOptions.ContainsKey(flags[i]));
            options |= simplifyOptions[flags[i]];
        }
        return options;
    }

    private static int Len(TypedArray a) => a.length;

    // ── wrapper internals (genremap, reorder, simplify, simplifyAttr, simplifyUpdate, simplifyScale, simplifyPoints,
    //    simplifySloppy, simplifyPrune) ────────────────────────────────────────────────────────────────────────────────

    private Uint32Array GenRemap(string fun, Float32Array positions, int vertices, int stride)
    {
        int rp = Sbrk(vertices * 4);
        int sp = Sbrk(vertices * stride * 4);
        SetBytes(positions, sp);
        Inst.Invoke(fun, rp, sp, vertices, stride * 4);
        var remap = ReadU32(rp, vertices);
        Sbrk(rp - Sbrk(0));
        return remap;
    }

    private JsArray<object?> Reorder(string fun, Uint32Array indices, int vertices)
    {
        int ip = Sbrk(Len(indices) * 4);
        int rp = Sbrk(vertices * 4);
        SetBytes(indices, ip);
        int unique = (int)Inst.Invoke(fun, rp, ip, Len(indices), vertices)!;
        var remap = ReadU32(rp, vertices);
        Sbrk(ip - Sbrk(0));
        for (int i = 0; i < Len(indices); ++i)
            indices[i] = remap[(int)indices[i]];
        return JsArray<object?>.Of(remap, (double)unique);
    }

    private static double MaxIndex(TypedArray source)
    {
        double result = 0;
        for (int i = 0; i < source.length; ++i)
        {
            double index = source[i];
            result = result < index ? index : result;
        }
        return result;
    }

    private JsArray<object?> SimplifyCore(Uint32Array indices, int indexCount, Float32Array positions, int vertexCount, int strideBytes, double target, double error, int options)
    {
        int te = Sbrk(4);
        int ti = Sbrk(indexCount * 4);
        int sp = Sbrk(vertexCount * strideBytes);
        int si = Sbrk(indexCount * 4);
        SetBytes(positions, sp);
        SetBytes(indices, si);
        int result = (int)Inst.Invoke("meshopt_simplify", ti, si, indexCount, sp, vertexCount, strideBytes, ToI32(target), ToF32(error), options, te)!;
        var outIdx = ReadU32(ti, result);
        float err = ReadF32(te);
        Sbrk(te - Sbrk(0));
        return JsArray<object?>.Of(outIdx, (double)err);
    }

    private JsArray<object?> SimplifyAttr(Uint32Array indices, int indexCount, Float32Array positions, int vertexCount, int strideBytes, Float32Array attributes,
                                          int attrStrideBytes, Float32Array weights, Uint8Array? vertexLock, double target, double error, int options)
    {
        int te = Sbrk(4);
        int ti = Sbrk(indexCount * 4);
        int sp = Sbrk(vertexCount * strideBytes);
        int sa = Sbrk(vertexCount * attrStrideBytes);
        int sw = Sbrk(Len(weights) * 4);
        int si = Sbrk(indexCount * 4);
        int vl = vertexLock != null ? Sbrk(vertexCount) : 0;
        SetBytes(positions, sp);
        SetBytes(attributes, sa);
        SetBytes(weights, sw);
        SetBytes(indices, si);
        if (vertexLock != null)
            SetBytes(vertexLock, vl);
        int result = (int)Inst.Invoke("meshopt_simplifyWithAttributes", ti, si, indexCount, sp, vertexCount, strideBytes, sa, attrStrideBytes, sw, Len(weights), vl,
                                      ToI32(target), ToF32(error), options, te)!;
        var outIdx = ReadU32(ti, result);
        float err = ReadF32(te);
        Sbrk(te - Sbrk(0));
        return JsArray<object?>.Of(outIdx, (double)err);
    }

    private JsArray<object?> SimplifyUpdate(Uint32Array indices, int indexCount, Float32Array positions, int vertexCount, int strideBytes, Float32Array attributes,
                                            int attrStrideBytes, Float32Array weights, Uint8Array? vertexLock, double target, double error, int options)
    {
        int te = Sbrk(4);
        int sp = Sbrk(vertexCount * strideBytes);
        int sa = Sbrk(vertexCount * attrStrideBytes);
        int sw = Sbrk(Len(weights) * 4);
        int si = Sbrk(indexCount * 4);
        int vl = vertexLock != null ? Sbrk(vertexCount) : 0;
        SetBytes(positions, sp);
        SetBytes(attributes, sa);
        SetBytes(weights, sw);
        SetBytes(indices, si);
        if (vertexLock != null)
            SetBytes(vertexLock, vl);
        int result = (int)Inst.Invoke("meshopt_simplifyWithUpdate", si, indexCount, sp, vertexCount, strideBytes, sa, attrStrideBytes, sw, Len(weights), vl,
                                      ToI32(target), ToF32(error), options, te)!;
        CopyOut(indices, si, (int)((uint)result * 4L));
        CopyOut(positions, sp, vertexCount * strideBytes);
        CopyOut(attributes, sa, vertexCount * attrStrideBytes);
        float err = ReadF32(te);
        Sbrk(te - Sbrk(0));
        return JsArray<object?>.Of((double)result, (double)err);
    }

    private double SimplifyScale(Float32Array positions, int vertexCount, int strideBytes)
    {
        int sp = Sbrk(vertexCount * strideBytes);
        SetBytes(positions, sp);
        float result = (float)Inst.Invoke("meshopt_simplifyScale", sp, vertexCount, strideBytes)!;
        Sbrk(sp - Sbrk(0));
        return result;
    }

    private Uint32Array SimplifyPointsCore(Float32Array positions, int vertexCount, int strideBytes, Float32Array? colors, int colorsStrideBytes, double colorWeight, double target)
    {
        int ti = Sbrk(ToI32(target) * 4);
        int sp = Sbrk(vertexCount * strideBytes);
        int sc = colors != null ? Sbrk(vertexCount * colorsStrideBytes) : 0;
        SetBytes(positions, sp);
        if (colors != null)
            SetBytes(colors, sc);
        int result = (int)Inst.Invoke("meshopt_simplifyPoints", ti, sp, vertexCount, strideBytes, sc, colorsStrideBytes, ToF32(colorWeight), ToI32(target))!;
        var outIdx = ReadU32(ti, result);
        Sbrk(ti - Sbrk(0));
        return outIdx;
    }

    private JsArray<object?> SimplifySloppyCore(Uint32Array indices, int indexCount, Float32Array positions, int vertexCount, int strideBytes, Uint8Array? vertexLock, double target, double error)
    {
        int te = Sbrk(4);
        int ti = Sbrk(indexCount * 4);
        int sp = Sbrk(vertexCount * strideBytes);
        int si = Sbrk(indexCount * 4);
        int vl = vertexLock != null ? Sbrk(vertexCount) : 0;
        SetBytes(positions, sp);
        SetBytes(indices, si);
        if (vertexLock != null)
            SetBytes(vertexLock, vl);
        int result = (int)Inst.Invoke("meshopt_simplifySloppy", ti, si, indexCount, sp, vertexCount, strideBytes, vl, ToI32(target), ToF32(error), te)!;
        var outIdx = ReadU32(ti, result);
        float err = ReadF32(te);
        Sbrk(te - Sbrk(0));
        return JsArray<object?>.Of(outIdx, (double)err);
    }

    private Uint32Array SimplifyPruneCore(Uint32Array indices, int indexCount, Float32Array positions, int vertexCount, int strideBytes, double error)
    {
        int ti = Sbrk(indexCount * 4);
        int sp = Sbrk(vertexCount * strideBytes);
        int si = Sbrk(indexCount * 4);
        SetBytes(positions, sp);
        SetBytes(indices, si);
        int result = (int)Inst.Invoke("meshopt_simplifyPrune", ti, si, indexCount, sp, vertexCount, strideBytes, ToF32(error))!;
        var outIdx = ReadU32(ti, result);
        Sbrk(ti - Sbrk(0));
        return outIdx;
    }

    // ── the API ─────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary><c>compactMesh(indices)</c> → <c>[remap: Uint32Array, unique: number]</c>; rewrites <paramref name="indices"/>.</summary>
    public JsArray<object?> compactMesh(TypedArray indices)
    {
        {
            Assert(IsIndexArray(indices));
            Assert(indices.length % 3 == 0);
            var indices32 = Indices32(indices);
            var result = Reorder("meshopt_optimizeVertexFetchRemap", indices32, (int)MaxIndex(indices) + 1);
            if (!ReferenceEquals(indices, indices32))
            for (int i = 0; i < indices32.length; ++i)
                indices[i] = indices32[i];
            return result;
        }
    }

    /// <summary><c>generatePositionRemap(vertex_positions, vertex_positions_stride)</c>.</summary>
    public Uint32Array generatePositionRemap(Float32Array vertex_positions, double vertex_positions_stride)
    {
        {
            Assert(vertex_positions != null);
            Assert(vertex_positions!.length % vertex_positions_stride == 0);
            Assert(vertex_positions_stride >= 3);
            return GenRemap("meshopt_generatePositionRemap", vertex_positions, (int)(vertex_positions.length / vertex_positions_stride), (int)vertex_positions_stride);
        }
    }

    /// <summary><c>simplify(indices, vertex_positions, vertex_positions_stride, target_index_count, target_error, flags?)</c> →
    /// <c>[indices, error]</c>.</summary>
    public JsArray<object?> simplify(TypedArray indices, Float32Array vertex_positions, double vertex_positions_stride, double target_index_count, double target_error, JsArray<string>? flags = null)
    {
        {
            Assert(IsIndexArray(indices));
            Assert(indices.length % 3 == 0);
            Assert(vertex_positions != null);
            Assert(vertex_positions!.length % vertex_positions_stride == 0);
            Assert(vertex_positions_stride >= 3);
            Assert(target_index_count >= 0 && target_index_count <= indices.length);
            Assert(target_index_count % 3 == 0);
            Assert(target_error >= 0);
            int options = Options(flags);
            var indices32 = Indices32(indices);
            var result = SimplifyCore(indices32, indices.length, vertex_positions, (int)(vertex_positions.length / vertex_positions_stride), (int)(vertex_positions_stride * 4),
                                      target_index_count, target_error, options);
            result[0] = SameType(indices, (Uint32Array)result[0]!);
            return result;
        }
    }

    /// <summary><c>simplifyWithAttributes(indices, vertex_positions, vertex_positions_stride, vertex_attributes,
    /// vertex_attributes_stride, attribute_weights, vertex_lock, target_index_count, target_error, flags?)</c> → <c>[indices, error]</c>.</summary>
    public JsArray<object?> simplifyWithAttributes(TypedArray indices, Float32Array vertex_positions, double vertex_positions_stride, Float32Array vertex_attributes,
                                                   double vertex_attributes_stride, JsArray<double> attribute_weights, Uint8Array? vertex_lock, double target_index_count,
                                                   double target_error, JsArray<string>? flags = null)
    {
        {
            CheckAttr(indices, vertex_positions, vertex_positions_stride, vertex_attributes, vertex_attributes_stride, attribute_weights, vertex_lock, target_index_count, target_error);
            int options = Options(flags);
            var indices32 = Indices32(indices);
            var result = SimplifyAttr(indices32, indices.length, vertex_positions, (int)(vertex_positions.length / vertex_positions_stride), (int)(vertex_positions_stride * 4),
                                      vertex_attributes, (int)(vertex_attributes_stride * 4), new Float32Array(attribute_weights.ToArray()), vertex_lock, target_index_count, target_error, options);
            result[0] = SameType(indices, (Uint32Array)result[0]!);
            return result;
        }
    }

    /// <summary><c>simplifyWithUpdate(…)</c> (same arguments as <see cref="simplifyWithAttributes"/>) → <c>[index_count, error]</c>;
    /// rewrites <paramref name="indices"/>, <paramref name="vertex_positions"/> and <paramref name="vertex_attributes"/> in place.</summary>
    public JsArray<object?> simplifyWithUpdate(TypedArray indices, Float32Array vertex_positions, double vertex_positions_stride, Float32Array vertex_attributes,
                                               double vertex_attributes_stride, JsArray<double> attribute_weights, Uint8Array? vertex_lock, double target_index_count,
                                               double target_error, JsArray<string>? flags = null)
    {
        {
            CheckAttr(indices, vertex_positions, vertex_positions_stride, vertex_attributes, vertex_attributes_stride, attribute_weights, vertex_lock, target_index_count, target_error);
            int options = Options(flags);
            var indices32 = Indices32(indices);
            var result = SimplifyUpdate(indices32, indices.length, vertex_positions, (int)(vertex_positions.length / vertex_positions_stride), (int)(vertex_positions_stride * 4),
                                        vertex_attributes, (int)(vertex_attributes_stride * 4), new Float32Array(attribute_weights.ToArray()), vertex_lock, target_index_count, target_error, options);
            if (!ReferenceEquals(indices, indices32))
            for (int i = 0; i < (double)result[0]!; ++i)
                indices[i] = indices32[i];
            return result;
        }
    }

    private static void CheckAttr(TypedArray indices, Float32Array vertex_positions, double vertex_positions_stride, Float32Array vertex_attributes, double vertex_attributes_stride,
                                  JsArray<double> attribute_weights, Uint8Array? vertex_lock, double target_index_count, double target_error)
    {
        Assert(IsIndexArray(indices));
        Assert(indices.length % 3 == 0);
        Assert(vertex_positions != null);
        Assert(vertex_positions!.length % vertex_positions_stride == 0);
        Assert(vertex_positions_stride >= 3);
        Assert(vertex_attributes != null);
        Assert(vertex_attributes!.length == vertex_attributes_stride * (vertex_positions.length / vertex_positions_stride));
        Assert(vertex_attributes_stride >= 0);
        Assert(vertex_lock == null || vertex_lock.length == vertex_positions.length / vertex_positions_stride);
        Assert(target_index_count >= 0 && target_index_count <= indices.length);
        Assert(target_index_count % 3 == 0);
        Assert(target_error >= 0);
        Assert(attribute_weights != null);
        Assert(vertex_attributes_stride >= attribute_weights!.length);
        Assert(attribute_weights.length <= 32);
        for (int i = 0; i < attribute_weights.length; ++i)
            Assert(attribute_weights[i] >= 0);
    }

    /// <summary><c>getScale(vertex_positions, vertex_positions_stride)</c>.</summary>
    public double getScale(Float32Array vertex_positions, double vertex_positions_stride)
    {
        {
            Assert(vertex_positions != null);
            Assert(vertex_positions!.length % vertex_positions_stride == 0);
            Assert(vertex_positions_stride >= 3);
            return SimplifyScale(vertex_positions, (int)(vertex_positions.length / vertex_positions_stride), (int)(vertex_positions_stride * 4));
        }
    }

    /// <summary><c>simplifyPoints(vertex_positions, vertex_positions_stride, target_vertex_count, vertex_colors?,
    /// vertex_colors_stride?, color_weight?)</c>.</summary>
    public Uint32Array simplifyPoints(Float32Array vertex_positions, double vertex_positions_stride, double target_vertex_count, Float32Array? vertex_colors = null,
                                      double vertex_colors_stride = double.NaN, double color_weight = double.NaN)
    {
        {
            Assert(vertex_positions != null);
            Assert(vertex_positions!.length % vertex_positions_stride == 0);
            Assert(vertex_positions_stride >= 3);
            Assert(target_vertex_count >= 0 && target_vertex_count <= vertex_positions.length / vertex_positions_stride);
            if (vertex_colors != null)
            {
                Assert(vertex_colors.length % vertex_colors_stride == 0);
                Assert(vertex_colors_stride >= 3);
                Assert(vertex_positions.length / vertex_positions_stride == vertex_colors.length / vertex_colors_stride);
                return SimplifyPointsCore(vertex_positions, (int)(vertex_positions.length / vertex_positions_stride), (int)(vertex_positions_stride * 4), vertex_colors,
                                          (int)(vertex_colors_stride * 4), double.IsNaN(color_weight) || color_weight == 0 ? 0 : color_weight, target_vertex_count);
            }
            return SimplifyPointsCore(vertex_positions, (int)(vertex_positions.length / vertex_positions_stride), (int)(vertex_positions_stride * 4), null, 0, 0, target_vertex_count);
        }
    }

    /// <summary><c>simplifySloppy(indices, vertex_positions, vertex_positions_stride, vertex_lock, target_index_count,
    /// target_error)</c> → <c>[indices, error]</c>.</summary>
    public JsArray<object?> simplifySloppy(TypedArray indices, Float32Array vertex_positions, double vertex_positions_stride, Uint8Array? vertex_lock, double target_index_count, double target_error)
    {
        {
            Assert(IsIndexArray(indices));
            Assert(indices.length % 3 == 0);
            Assert(vertex_positions != null);
            Assert(vertex_positions!.length % vertex_positions_stride == 0);
            Assert(vertex_positions_stride >= 3);
            Assert(vertex_lock == null || vertex_lock.length == vertex_positions.length / vertex_positions_stride);
            Assert(target_index_count >= 0 && target_index_count <= indices.length);
            Assert(target_index_count % 3 == 0);
            Assert(target_error >= 0);
            var indices32 = Indices32(indices);
            var result = SimplifySloppyCore(indices32, indices.length, vertex_positions, (int)(vertex_positions.length / vertex_positions_stride), (int)(vertex_positions_stride * 4),
                                            vertex_lock, target_index_count, target_error);
            result[0] = SameType(indices, (Uint32Array)result[0]!);
            return result;
        }
    }

    /// <summary><c>simplifyPrune(indices, vertex_positions, vertex_positions_stride, target_error)</c>.</summary>
    public TypedArray simplifyPrune(TypedArray indices, Float32Array vertex_positions, double vertex_positions_stride, double target_error)
    {
        {
            Assert(IsIndexArray(indices));
            Assert(indices.length % 3 == 0);
            Assert(vertex_positions != null);
            Assert(vertex_positions!.length % vertex_positions_stride == 0);
            Assert(vertex_positions_stride >= 3);
            Assert(target_error >= 0);
            var indices32 = Indices32(indices);
            var result = SimplifyPruneCore(indices32, indices.length, vertex_positions, (int)(vertex_positions.length / vertex_positions_stride), (int)(vertex_positions_stride * 4), target_error);
            return SameType(indices, result);
        }
    }
}
