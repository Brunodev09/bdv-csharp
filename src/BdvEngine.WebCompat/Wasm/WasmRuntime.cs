using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace BdvEngine.Wasm;

/// <summary>A WebAssembly trap (unreachable, out-of-bounds memory access, integer divide by zero / overflow, invalid
/// conversion, indirect call mismatch): JS sees a <c>WebAssembly.RuntimeError</c>.</summary>
public sealed class WasmTrap : Exception
{
    public WasmTrap(string message) : base("RuntimeError: " + message) { }
}

/// <summary>A linear memory (64 KiB pages). <see cref="Buffer"/> is replaced when it grows: read it again after a call
/// (like a JS <c>new Uint8Array(memory.buffer)</c> after one).</summary>
public sealed class WasmMemory
{
    public const int PageSize = 65536;
    public byte[] Buffer = Array.Empty<byte>();
    public int Pages;
    public int MaxPages = 65536;
    public WasmMemory(int pages, int? max)
    {
        MaxPages = Math.Min(max ?? 65536, 65536);
        Pages = pages;
        Buffer = new byte[(long)pages * PageSize];
    }
    /// <summary><c>memory.grow(delta)</c>: the old size in pages, or −1.</summary>
    public int Grow(int delta)
    {
        int old = Pages;
        if (delta < 0 || (long)old + delta > MaxPages || ((long)old + delta) * PageSize > Array.MaxLength)
            return -1;
        if (delta == 0)
            return old;
        var b = new byte[((long)old + delta) * PageSize];
        System.Buffer.BlockCopy(Buffer, 0, b, 0, Buffer.Length);
        Buffer = b;
        Pages = old + delta;
        return old;
    }
}

/// <summary>A global's cell.</summary>
public sealed class WasmGlobal
{
    public int I32; public long I64; public float F32; public double F64; public object? Ref; public WasmType Type; public bool Mutable;
}

/// <summary>A funcref table: function indices of the instance (−1 = null).</summary>
public sealed class WasmTable
{
    public int[] Elems;
    public uint? Max;
    public WasmTable(int size, uint? max)
    {
        Elems = new int[size];
        Array.Fill(Elems, -1);
        Max = max;
    }
}

/// <summary>
/// An instance of a <see cref="WasmModule"/> (<c>WebAssembly.Instance</c>): its memory, globals, tables, data / element
/// segments; the module's functions run as compiled .NET methods taking the instance. One instance must be used by one
/// thread at a time. Imported functions are .NET delegates (<see cref="WasmImports"/>).
/// </summary>
public sealed class WasmInstance
{
    public readonly WasmModule Module;
    public WasmMemory? Memory;
    public readonly WasmGlobal[] Globals;
    public readonly WasmTable[] Tables;
    internal readonly byte[]?[] DataSegs;
    internal readonly int[]?[] ElemSegs;
    internal readonly Delegate?[] ImportFuncs;
    private readonly Dictionary<string, WasmExport> _exports = new();

    public WasmInstance(WasmModule module, WasmImports? imports = null)
    {
        Module = module;
        var c = module.Compiled ?? throw new InvalidOperationException("WasmInstance: the module was parsed but not compiled (WasmModule.Compile)");
        ImportFuncs = new Delegate?[module.ImportedFuncs];
        Globals = new WasmGlobal[module.ImportedGlobals + module.Globals.Count];
        Tables = new WasmTable[module.Tables.Count];
        int fi = 0, gi = 0, ti = 0;
        foreach (var im in module.Imports)
        {
            object? v = imports?.Get(im.Module, im.Name);
            switch (im.Kind)
            {
                case 0:
                    ImportFuncs[fi++] = v as Delegate ?? throw new WasmLinkError($"function import {im.Module}.{im.Name} missing");
                    break;
                case 1:
                    Tables[ti] = v as WasmTable ?? new WasmTable((int)im.Limits!.Value.Min, im.Limits.Value.Max);
                    ti++;
                    break;
                case 2:
                    Memory = v as WasmMemory ?? throw new WasmLinkError($"memory import {im.Module}.{im.Name} missing");
                    break;
                case 3:
                    var g = v as WasmGlobal ?? new WasmGlobal { Type = im.GlobalType };
                    if (v is double d)
                    {
                        g.I32 = (int)d;
                        g.I64 = (long)d;
                        g.F32 = (float)d;
                        g.F64 = d;
                    }
                    Globals[gi++] = g;
                    break;
            }
        }
        for (int k = ti; k < module.Tables.Count; k++)
            Tables[k] = new WasmTable((int)module.Tables[k].Min, module.Tables[k].Max);
        if (Memory == null && module.Memories.Count > 0)
            Memory = new WasmMemory((int)module.Memories[0].Min, module.Memories[0].Max is uint mx ? (int)mx : null);
        for (int k = 0; k < module.Globals.Count; k++)
        {
            var def = module.Globals[k];
            var g = new WasmGlobal { Type = def.Type, Mutable = def.Mutable };
            EvalConst(def.Init, g);
            Globals[gi++] = g;
        }
        foreach (var e in module.Exports)
            _exports[e.Name] = e;
        DataSegs = new byte[]?[module.Data.Count];
        ElemSegs = new int[]?[module.Elements.Count];
        for (int k = 0; k < module.Elements.Count; k++)
        {
            var e = module.Elements[k];
            int[] items = e.Items.Length > 0 ? e.Items.Select(x => { var g = new WasmGlobal { Type = WasmType.FuncRef }; if (x != null) EvalConst(x, g); return g.I32; }).ToArray() : e.FuncIndices;
            if (e.Mode == 0)
            {
                var g = new WasmGlobal { Type = WasmType.I32 };
                EvalConst(e.Offset!, g);
                var t = Tables[e.Table];
                if ((long)(uint)g.I32 + items.Length > t.Elems.Length)
                    throw new WasmTrap("table index out of bounds (element segment)");
                Array.Copy(items, 0, t.Elems, g.I32, items.Length);
            }
            else if (e.Mode == 1)
                ElemSegs[k] = items;
        }
        for (int k = 0; k < module.Data.Count; k++)
        {
            var d = module.Data[k];
            if (d.Passive)
            {
                DataSegs[k] = d.Bytes;
                continue;
            }
            var g = new WasmGlobal { Type = WasmType.I32 };
            EvalConst(d.Offset!, g);
            if (Memory == null || (long)(uint)g.I32 + d.Bytes.Length > Memory.Buffer.Length)
                throw new WasmTrap("data segment does not fit");
            System.Buffer.BlockCopy(d.Bytes, 0, Memory.Buffer, g.I32, d.Bytes.Length);
        }
        if (module.Start >= 0)
            c.Funcs[module.Start].Invoke(null, new object[] { this });
    }

    /// <summary>Evaluate a constant expression into <paramref name="g"/>.</summary>
    private void EvalConst(WasmConstExpr e, WasmGlobal g)
    {
        var r = new WasmReader(e.Code, 0, e.Code.Length);
        var st = new Stack<(long i, double f, object? o)>();
        while (!r.End)
        {
            byte op = r.Byte();
            switch (op)
            {
                case 0x41:
                    st.Push((r.S32(), 0, null));
                    break;
                case 0x42:
                    st.Push((r.S64(), 0, null));
                    break;
                case 0x43:
                    {
                        float f = BitConverter.Int32BitsToSingle((int)r.U32Fixed());
                        st.Push((BitConverter.SingleToInt32Bits(f), f, null));
                        break;
                    }
                case 0x44:
                    {
                        double f = BitConverter.Int64BitsToDouble((long)r.U64Fixed());
                        st.Push((BitConverter.DoubleToInt64Bits(f), f, null));
                        break;
                    }
                case 0x23:
                    {
                        var s = Globals[r.U32()];
                        st.Push((s.Type == WasmType.I64 ? s.I64 : s.I32, s.Type == WasmType.F32 ? s.F32 : s.F64, s.Ref));
                        break;
                    }
                case 0xD0:
                    r.Byte();
                    st.Push((-1, 0, null));
                    break;
                case 0xD2:
                    st.Push((r.U32(), 0, null));
                    break;
                case 0x6A:
                    {
                        var b = st.Pop();
                        var a = st.Pop();
                        st.Push(((int)a.i + (int)b.i, 0, null));
                        break;
                    }
                case 0x6B:
                    {
                        var b = st.Pop();
                        var a = st.Pop();
                        st.Push(((int)a.i - (int)b.i, 0, null));
                        break;
                    }
                case 0x6C:
                    {
                        var b = st.Pop();
                        var a = st.Pop();
                        st.Push(((int)a.i * (int)b.i, 0, null));
                        break;
                    }
                case 0x7C:
                    {
                        var b = st.Pop();
                        var a = st.Pop();
                        st.Push((a.i + b.i, 0, null));
                        break;
                    }
                case 0x7D:
                    {
                        var b = st.Pop();
                        var a = st.Pop();
                        st.Push((a.i - b.i, 0, null));
                        break;
                    }
                case 0x7E:
                    {
                        var b = st.Pop();
                        var a = st.Pop();
                        st.Push((a.i * b.i, 0, null));
                        break;
                    }
                case 0x0B:
                    break;
            }
        }
        var v = st.Count > 0 ? st.Pop() : (0, 0, null);
        g.I32 = (int)v.i;
        g.I64 = v.i;
        g.Ref = v.o;
        g.F32 = g.Type == WasmType.F32 ? BitConverter.Int32BitsToSingle((int)v.i) : (float)v.f;
        g.F64 = g.Type == WasmType.F64 ? BitConverter.Int64BitsToDouble(v.i) : v.f;
    }

    /// <summary>Call an exported function: arguments as int / long / float / double (or JS numbers as double, converted
    /// like the JS API: ToInt32 / ToBigInt-less truncation / fround); returns its result boxed (null for none).</summary>
    public object? Invoke(string export, params object[] args)
    {
        if (!_exports.TryGetValue(export, out var e) || e.Kind != 0)
            throw new WasmLinkError("no exported function " + export);
        return InvokeFunc(e.Index, args);
    }

    internal object? InvokeFunc(int func, object[] args)
    {
        var mi = Module.Compiled!.Funcs[func];
        var ft = Module.Types[Module.FuncTypes[func]];
        var a = new object[ft.Params.Length + 1];
        a[0] = this;
        for (int i = 0; i < ft.Params.Length; i++)
        {
            object v = i < args.Length ? args[i] : 0;
            a[i + 1] = ft.Params[i] switch
            {
                WasmType.I32 => v is int x ? x : v is double dd ? BdvEngine.Three.JsMath.toInt32(dd) : Convert.ToInt32(v),
                WasmType.I64 => v is long l ? l : Convert.ToInt64(v),
                WasmType.F32 => v is float f ? f : (float)Convert.ToDouble(v),
                WasmType.F64 => Convert.ToDouble(v),
                WasmType.FuncRef => v is int fi ? fi : -1,
                _ => v,
            };
        }
        try
        {
            return mi.Invoke(null, a);
        }
        catch (TargetInvocationException tie) when (tie.InnerException is IndexOutOfRangeException)
        {
            // compiled memory accesses bounds-check through the array access itself (WasmCompiler.MemOp)
            throw new WasmTrap("memory access out of bounds");
        }
        catch (TargetInvocationException tie) when (tie.InnerException != null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(tie.InnerException).Throw(); throw; }
    }

    /// <summary>The names of the exports.</summary>
    public IEnumerable<string> ExportNames => _exports.Keys;

    /// <summary>Called by compiled code for an imported function.</summary>
    public object? CallImport(int index, object?[] args) => ImportFuncs[index]!.DynamicInvoke(args);
}

/// <summary>An unresolvable import (<c>WebAssembly.LinkError</c>).</summary>
public sealed class WasmLinkError : Exception
{
    public WasmLinkError(string message) : base("WebAssembly.Instance(): " + message) { }
}

/// <summary>The import object: module name → field name → a .NET delegate (functions), <see cref="WasmMemory"/>,
/// <see cref="WasmTable"/>, <see cref="WasmGlobal"/> or a number.</summary>
public sealed class WasmImports
{
    private readonly Dictionary<(string, string), object> _map = new();
    public WasmImports Add(string module, string name, object value)
    {
        _map[(module, name)] = value;
        return this;
    }
    public object? Get(string module, string name) => _map.TryGetValue((module, name), out var v) ? v : null;
}

/// <summary>Runtime helpers called by compiled WebAssembly code (exact wasm semantics; traps as <see cref="WasmTrap"/>).</summary>
public static class WasmOps
{
    [MethodImpl(MethodImplOptions.NoInlining)] public static void Trap(string what) => throw new WasmTrap(what);
    [MethodImpl(MethodImplOptions.NoInlining)] private static void Oob() => throw new WasmTrap("memory access out of bounds");

    // ── memory ──
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Ea(byte[] m, int addr, uint offset, int size)
    {
        ulong ea = (ulong)(uint)addr + offset;
        if (ea + (ulong)size > (ulong)m.Length)
            Oob();
        return (int)ea;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int LdI32(byte[] m, int a, uint o) => Unsafe.ReadUnaligned<int>(ref m[Ea(m, a, o, 4)]);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static long LdI64(byte[] m, int a, uint o) => Unsafe.ReadUnaligned<long>(ref m[Ea(m, a, o, 8)]);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float LdF32(byte[] m, int a, uint o) => Unsafe.ReadUnaligned<float>(ref m[Ea(m, a, o, 4)]);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double LdF64(byte[] m, int a, uint o) => Unsafe.ReadUnaligned<double>(ref m[Ea(m, a, o, 8)]);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int LdI8S(byte[] m, int a, uint o) => (sbyte)m[Ea(m, a, o, 1)];
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int LdI8U(byte[] m, int a, uint o) => m[Ea(m, a, o, 1)];
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int LdI16S(byte[] m, int a, uint o) => Unsafe.ReadUnaligned<short>(ref m[Ea(m, a, o, 2)]);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int LdI16U(byte[] m, int a, uint o) => Unsafe.ReadUnaligned<ushort>(ref m[Ea(m, a, o, 2)]);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static long LdI32U(byte[] m, int a, uint o) => Unsafe.ReadUnaligned<uint>(ref m[Ea(m, a, o, 4)]);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void StI32(byte[] m, int a, uint o, int v) => Unsafe.WriteUnaligned(ref m[Ea(m, a, o, 4)], v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void StI64(byte[] m, int a, uint o, long v) => Unsafe.WriteUnaligned(ref m[Ea(m, a, o, 8)], v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void StF32(byte[] m, int a, uint o, float v) => Unsafe.WriteUnaligned(ref m[Ea(m, a, o, 4)], v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void StF64(byte[] m, int a, uint o, double v) => Unsafe.WriteUnaligned(ref m[Ea(m, a, o, 8)], v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void StI8(byte[] m, int a, uint o, int v) => m[Ea(m, a, o, 1)] = (byte)v;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void StI16(byte[] m, int a, uint o, int v) => Unsafe.WriteUnaligned(ref m[Ea(m, a, o, 2)], (short)v);

    public static byte[] MemBuf(WasmInstance i) => i.Memory?.Buffer ?? Array.Empty<byte>();
    public static int MemSize(WasmInstance i) => i.Memory?.Pages ?? 0;
    public static int MemGrow(WasmInstance i, int delta) => i.Memory?.Grow(delta) ?? -1;
    public static void MemCopy(WasmInstance i, int dst, int src, int n)
    {
        var m = MemBuf(i);
        if ((ulong)(uint)src + (uint)n > (ulong)m.Length || (ulong)(uint)dst + (uint)n > (ulong)m.Length)
            Oob();
        m.AsSpan(src, n).CopyTo(m.AsSpan(dst, n));
    }
    public static void MemFill(WasmInstance i, int dst, int val, int n)
    {
        var m = MemBuf(i);
        if ((ulong)(uint)dst + (uint)n > (ulong)m.Length)
            Oob();
        m.AsSpan(dst, n).Fill((byte)val);
    }
    public static void MemInit(WasmInstance i, int seg, int dst, int src, int n)
    {
        var m = MemBuf(i);
        var d = i.DataSegs[seg] ?? Array.Empty<byte>();
        if ((ulong)(uint)src + (uint)n > (ulong)d.Length || (ulong)(uint)dst + (uint)n > (ulong)m.Length)
            Oob();
        d.AsSpan(src, n).CopyTo(m.AsSpan(dst, n));
    }
    public static void DataDrop(WasmInstance i, int seg) => i.DataSegs[seg] = null;

    // ── tables ──
    public static IntPtr IndirectPtr(WasmInstance inst, int table, int index, int typeId)
    {
        var t = inst.Tables[table].Elems;
        if ((uint)index >= (uint)t.Length)
            Trap("table index is out of bounds");
        int f = t[index];
        if (f < 0)
            Trap("null function or function signature mismatch");
        var c = inst.Module.Compiled!;
        if (c.FuncTypeIds[f] != typeId)
            Trap("null function or function signature mismatch");
        return c.FuncPtrs[f];
    }
    public static int TableGet(WasmInstance i, int t, int idx)
    {
        var e = i.Tables[t].Elems;
        if ((uint)idx >= (uint)e.Length)
            Trap("table index is out of bounds");
        return e[idx];
    }
    public static void TableSet(WasmInstance i, int t, int idx, int v)
    {
        var e = i.Tables[t].Elems;
        if ((uint)idx >= (uint)e.Length)
            Trap("table index is out of bounds");
        e[idx] = v;
    }
    public static int TableSize(WasmInstance i, int t) => i.Tables[t].Elems.Length;
    public static int TableGrow(WasmInstance i, int t, int init, int n)
    {
        var tb = i.Tables[t];
        int old = tb.Elems.Length;
        if (n < 0 || (long)old + n > (tb.Max ?? 10_000_000))
            return -1;
        var e = new int[old + n];
        Array.Copy(tb.Elems, e, old);
        Array.Fill(e, init, old, n);
        tb.Elems = e;
        return old;
    }
    public static void TableFill(WasmInstance i, int t, int dst, int v, int n)
    {
        var e = i.Tables[t].Elems;
        if ((ulong)(uint)dst + (uint)n > (ulong)e.Length)
            Trap("table index is out of bounds");
        Array.Fill(e, v, dst, n);
    }
    public static void TableCopy(WasmInstance i, int td, int ts, int dst, int src, int n)
    {
        var d = i.Tables[td].Elems;
        var s = i.Tables[ts].Elems;
        if ((ulong)(uint)src + (uint)n > (ulong)s.Length || (ulong)(uint)dst + (uint)n > (ulong)d.Length)
            Trap("table index is out of bounds");
        Array.Copy(s, src, d, dst, n);
    }
    public static void TableInit(WasmInstance i, int t, int seg, int dst, int src, int n)
    {
        var d = i.Tables[t].Elems;
        var s = i.ElemSegs[seg] ?? Array.Empty<int>();
        if ((ulong)(uint)src + (uint)n > (ulong)s.Length || (ulong)(uint)dst + (uint)n > (ulong)d.Length)
            Trap("table index is out of bounds");
        Array.Copy(s, src, d, dst, n);
    }
    public static void ElemDrop(WasmInstance i, int seg) => i.ElemSegs[seg] = null;

    // ── integers ──
    public static int DivS32(int a, int b)
    {
        if (b == 0)
            Trap("divide by zero");
        if (a == int.MinValue && b == -1)
            Trap("divide result unrepresentable");
        return a / b;
    }
    public static int DivU32(int a, int b)
    {
        if (b == 0)
            Trap("divide by zero");
        return (int)((uint)a / (uint)b);
    }
    public static int RemS32(int a, int b)
    {
        if (b == 0)
            Trap("remainder by zero");
        return b == -1 ? 0 : a % b;
    }
    public static int RemU32(int a, int b)
    {
        if (b == 0)
            Trap("remainder by zero");
        return (int)((uint)a % (uint)b);
    }
    public static long DivS64(long a, long b)
    {
        if (b == 0)
            Trap("divide by zero");
        if (a == long.MinValue && b == -1)
            Trap("divide result unrepresentable");
        return a / b;
    }
    public static long DivU64(long a, long b)
    {
        if (b == 0)
            Trap("divide by zero");
        return (long)((ulong)a / (ulong)b);
    }
    public static long RemS64(long a, long b)
    {
        if (b == 0)
            Trap("remainder by zero");
        return b == -1 ? 0 : a % b;
    }
    public static long RemU64(long a, long b)
    {
        if (b == 0)
            Trap("remainder by zero");
        return (long)((ulong)a % (ulong)b);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Clz32(int a) => BitOperations.LeadingZeroCount((uint)a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Ctz32(int a) => BitOperations.TrailingZeroCount((uint)a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Popcnt32(int a) => BitOperations.PopCount((uint)a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static long Clz64(long a) => BitOperations.LeadingZeroCount((ulong)a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static long Ctz64(long a) => a == 0 ? 64 : BitOperations.TrailingZeroCount((ulong)a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static long Popcnt64(long a) => BitOperations.PopCount((ulong)a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Rotl32(int a, int b) => (int)BitOperations.RotateLeft((uint)a, b & 31);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Rotr32(int a, int b) => (int)BitOperations.RotateRight((uint)a, b & 31);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static long Rotl64(long a, long b) => (long)BitOperations.RotateLeft((ulong)a, (int)(b & 63));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static long Rotr64(long a, long b) => (long)BitOperations.RotateRight((ulong)a, (int)(b & 63));

    // ── floats ──
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float MinF32(float a, float b) => float.IsNaN(a) || float.IsNaN(b) ? float.NaN : MathF.Min(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float MaxF32(float a, float b) => float.IsNaN(a) || float.IsNaN(b) ? float.NaN : MathF.Max(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double MinF64(double a, double b) => double.IsNaN(a) || double.IsNaN(b) ? double.NaN : Math.Min(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double MaxF64(double a, double b) => double.IsNaN(a) || double.IsNaN(b) ? double.NaN : Math.Max(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float NearestF32(float a) => MathF.Round(a, MidpointRounding.ToEven);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double NearestF64(double a) => Math.Round(a, MidpointRounding.ToEven);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float CopysignF32(float a, float b) => BitConverter.Int32BitsToSingle((BitConverter.SingleToInt32Bits(a) & 0x7FFFFFFF) | (BitConverter.SingleToInt32Bits(b) & int.MinValue));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double CopysignF64(double a, double b) => BitConverter.Int64BitsToDouble((BitConverter.DoubleToInt64Bits(a) & 0x7FFFFFFFFFFFFFFF) | (BitConverter.DoubleToInt64Bits(b) & long.MinValue));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float AbsF32(float a) => BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(a) & 0x7FFFFFFF);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double AbsF64(double a) => BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(a) & 0x7FFFFFFFFFFFFFFF);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float NegF32(float a) => BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(a) ^ int.MinValue);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double NegF64(double a) => BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(a) ^ long.MinValue);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float CeilF32(float a) => MathF.Ceiling(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float FloorF32(float a) => MathF.Floor(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float TruncF32(float a) => MathF.Truncate(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float SqrtF32(float a) => MathF.Sqrt(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double CeilF64(double a) => Math.Ceiling(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double FloorF64(double a) => Math.Floor(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double TruncF64(double a) => Math.Truncate(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double SqrtF64(double a) => Math.Sqrt(a);

    // ── conversions (trapping) ──
    public static int TruncF32S32(float a)
    {
        if (float.IsNaN(a))
            Trap("invalid conversion to integer");
        if (!(a >= -2147483648f && a < 2147483648f))
            Trap("integer overflow");
        return (int)a;
    }
    public static int TruncF32U32(float a)
    {
        if (float.IsNaN(a))
            Trap("invalid conversion to integer");
        if (!(a > -1f && a < 4294967296f))
            Trap("integer overflow");
        return (int)(uint)a;
    }
    public static int TruncF64S32(double a)
    {
        if (double.IsNaN(a))
            Trap("invalid conversion to integer");
        if (!(a > -2147483649.0 && a < 2147483648.0))
            Trap("integer overflow");
        return (int)a;
    }
    public static int TruncF64U32(double a)
    {
        if (double.IsNaN(a))
            Trap("invalid conversion to integer");
        if (!(a > -1.0 && a < 4294967296.0))
            Trap("integer overflow");
        return (int)(uint)a;
    }
    public static long TruncF32S64(float a)
    {
        if (float.IsNaN(a))
            Trap("invalid conversion to integer");
        if (!(a >= -9223372036854775808f && a < 9223372036854775808f))
            Trap("integer overflow");
        return (long)a;
    }
    public static long TruncF32U64(float a)
    {
        if (float.IsNaN(a))
            Trap("invalid conversion to integer");
        if (!(a > -1f && a < 18446744073709551616f))
            Trap("integer overflow");
        return (long)(ulong)a;
    }
    public static long TruncF64S64(double a)
    {
        if (double.IsNaN(a))
            Trap("invalid conversion to integer");
        if (!(a >= -9223372036854775808.0 && a < 9223372036854775808.0))
            Trap("integer overflow");
        return (long)a;
    }
    public static long TruncF64U64(double a)
    {
        if (double.IsNaN(a))
            Trap("invalid conversion to integer");
        if (!(a > -1.0 && a < 18446744073709551616.0))
            Trap("integer overflow");
        return (long)(ulong)a;
    }
    // saturating
    public static int SatF32S32(float a) => float.IsNaN(a) ? 0 : a <= -2147483648f ? int.MinValue : a >= 2147483648f ? int.MaxValue : (int)a;
    public static int SatF32U32(float a) => float.IsNaN(a) || a <= 0 ? 0 : a >= 4294967296f ? -1 : (int)(uint)a;
    public static int SatF64S32(double a) => double.IsNaN(a) ? 0 : a <= -2147483648.0 ? int.MinValue : a >= 2147483647.0 ? int.MaxValue : (int)a;
    public static int SatF64U32(double a) => double.IsNaN(a) || a <= 0 ? 0 : a >= 4294967295.0 ? -1 : (int)(uint)a;
    public static long SatF32S64(float a) => float.IsNaN(a) ? 0 : a <= -9223372036854775808f ? long.MinValue : a >= 9223372036854775808f ? long.MaxValue : (long)a;
    public static long SatF32U64(float a) => float.IsNaN(a) || a <= 0 ? 0 : a >= 18446744073709551616f ? -1 : (long)(ulong)a;
    public static long SatF64S64(double a) => double.IsNaN(a) ? 0 : a <= -9223372036854775808.0 ? long.MinValue : a >= 9223372036854775808.0 ? long.MaxValue : (long)a;
    public static long SatF64U64(double a) => double.IsNaN(a) || a <= 0 ? 0 : a >= 18446744073709551616.0 ? -1 : (long)(ulong)a;
    // int → float, correctly rounded
    public static float U32ToF32(int a) => (float)(uint)a;
    public static double U32ToF64(int a) => (uint)a;
    public static float I64ToF32(long a) => (float)a;
    public static float U64ToF32(long a)
    {
        ulong u = (ulong)a;
        if (u <= long.MaxValue)
            return (float)(long)u;
        // halve with the lost bit kept sticky (round-to-odd), convert, double: one correct rounding
        ulong h = (u >> 1) | (u & 1);
        return (float)(long)h * 2f;
    }
    public static double U64ToF64(long a)
    {
        ulong u = (ulong)a;
        if (u <= long.MaxValue)
            return (long)u;
        ulong h = (u >> 1) | (u & 1);
        return (double)(long)h * 2.0;
    }
}
