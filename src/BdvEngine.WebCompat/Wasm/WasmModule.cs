using System.Text;

namespace BdvEngine.Wasm;

/// <summary>WebAssembly value types.</summary>
public enum WasmType : byte
{
    I32 = 0x7F, I64 = 0x7E, F32 = 0x7D, F64 = 0x7C, V128 = 0x7B, FuncRef = 0x70, ExternRef = 0x6F
}

/// <summary>A function signature.</summary>
public sealed class WasmFuncType
{
    public WasmType[] Params = Array.Empty<WasmType>(), Results = Array.Empty<WasmType>();
    public string Key => string.Join(",", Params) + "->" + string.Join(",", Results);
    public override string ToString() => "(" + string.Join(" ", Params) + ") -> (" + string.Join(" ", Results) + ")";
}

/// <summary>An import (module.name of a function / table / memory / global).</summary>
public sealed class WasmImport
{
    public string Module = "", Name = ""; public byte Kind; public int TypeIndex; public WasmLimits? Limits; public WasmType GlobalType; public bool GlobalMutable;
}
public sealed class WasmExport
{
    public string Name = ""; public byte Kind; public int Index;
}
public struct WasmLimits
{
    public uint Min; public uint? Max;
}
/// <summary>A constant expression (global initialisers, segment offsets): its instruction bytes.</summary>
public sealed class WasmConstExpr
{
    public byte[] Code = Array.Empty<byte>();
}
public sealed class WasmGlobalDef
{
    public WasmType Type; public bool Mutable; public WasmConstExpr Init = new();
}
public sealed class WasmDataSegment
{
    public bool Passive; public int Memory; public WasmConstExpr? Offset; public byte[] Bytes = Array.Empty<byte>();
}
public sealed class WasmElemSegment
{
    public int Mode; /* 0 active, 1 passive, 2 declarative */ public int Table; public WasmConstExpr? Offset; public WasmConstExpr?[] Items = Array.Empty<WasmConstExpr?>(); public int[] FuncIndices = Array.Empty<int>();
}
/// <summary>A function body: its locals (after the parameters) and its code (the instruction bytes up to the final end).</summary>
public sealed class WasmBody
{
    public WasmType[] Locals = Array.Empty<WasmType>(); public int CodeStart, CodeEnd;
}

/// <summary>
/// A WebAssembly module (<c>WebAssembly.Module</c>): the binary format of the core specification (all sections of the MVP
/// plus the data count section, passive / declarative segments, multi-value types, bulk memory, reference types' table
/// forms), parsed by <see cref="Parse"/>; <see cref="Compile"/> also compiles every function to .NET code
/// (<see cref="WasmCompiler"/>). Instantiate with <see cref="WasmInstance"/>.
/// </summary>
public sealed class WasmModule
{
    public byte[] Bytes = Array.Empty<byte>();
    public readonly List<WasmFuncType> Types = new();
    public readonly List<WasmImport> Imports = new();
    /// <summary>Type index of every function: imported ones first, then the module's own.</summary>
    public readonly List<int> FuncTypes = new();
    public int ImportedFuncs;
    public readonly List<WasmLimits> Tables = new();
    public readonly List<WasmLimits> Memories = new();
    public int ImportedGlobals;
    public readonly List<WasmGlobalDef> Globals = new();
    public readonly List<WasmExport> Exports = new();
    public int Start = -1;
    public readonly List<WasmElemSegment> Elements = new();
    public readonly List<WasmBody> Bodies = new();
    public readonly List<WasmDataSegment> Data = new();
    public readonly Dictionary<string, byte[]> CustomSections = new();
    /// <summary>The compiled code (set by <see cref="Compile"/>).</summary>
    internal WasmCompiled? Compiled;

    /// <summary><c>new WebAssembly.Module(bytes)</c>: parse and compile.</summary>
    public static WasmModule Compile(ReadOnlySpan<byte> bytes)
    {
        var m = Parse(bytes);
        m.Compiled = WasmCompiler.Compile(m);
        return m;
    }

    /// <summary>Parse only (no code generation).</summary>
    public static WasmModule Parse(ReadOnlySpan<byte> bytes)
    {
        var m = new WasmModule { Bytes = bytes.ToArray() };
        var r = new WasmReader(m.Bytes, 0, m.Bytes.Length);
        if (r.U32Fixed() != 0x6D736100)
            throw new WasmCompileError("not a WebAssembly module (magic)");
        if (r.U32Fixed() != 1)
            throw new WasmCompileError("unsupported WebAssembly version");
        var funcDecls = new List<int>();
        while (!r.End)
        {
            byte id = r.Byte();
            int size = (int)r.U32();
            int end = r.Pos + size;
            var s = new WasmReader(m.Bytes, r.Pos, end);
            switch (id)
            {
                case 0:
                    {
                        string name = s.Name();
                        m.CustomSections[name] = m.Bytes[s.Pos..end];
                        break;
                    }
                case 1:
                    for (uint n = s.U32(), i = 0; i < n; i++)
                    {
                        if (s.Byte() != 0x60)
                            throw new WasmCompileError("type section: not a function type");
                        var ft = new WasmFuncType();
                        ft.Params = new WasmType[s.U32()];
                        for (int k = 0; k < ft.Params.Length; k++)
                            ft.Params[k] = s.ValType();
                        ft.Results = new WasmType[s.U32()];
                        for (int k = 0; k < ft.Results.Length; k++)
                            ft.Results[k] = s.ValType();
                        m.Types.Add(ft);
                    }
                    break;
                case 2:
                    for (uint n = s.U32(), i = 0; i < n; i++)
                    {
                        var im = new WasmImport { Module = s.Name(), Name = s.Name(), Kind = s.Byte() };
                        switch (im.Kind)
                        {
                            case 0:
                                im.TypeIndex = (int)s.U32();
                                m.FuncTypes.Add(im.TypeIndex);
                                m.ImportedFuncs++;
                                break;
                            case 1:
                                s.ValType();
                                im.Limits = s.Limits();
                                m.Tables.Add(im.Limits.Value);
                                break;
                            case 2:
                                im.Limits = s.Limits();
                                m.Memories.Add(im.Limits.Value);
                                break;
                            case 3:
                                im.GlobalType = s.ValType();
                                im.GlobalMutable = s.Byte() == 1;
                                m.ImportedGlobals++;
                                break;
                            default:
                                throw new WasmCompileError("import kind " + im.Kind);
                        }
                        m.Imports.Add(im);
                    }
                    break;
                case 3:
                    for (uint n = s.U32(), i = 0; i < n; i++)
                    {
                        int t = (int)s.U32();
                        funcDecls.Add(t);
                        m.FuncTypes.Add(t);
                    }
                    break;
                case 4:
                    for (uint n = s.U32(), i = 0; i < n; i++)
                    {
                        s.ValType();
                        m.Tables.Add(s.Limits());
                    }
                    break;
                case 5:
                    for (uint n = s.U32(), i = 0; i < n; i++)
                        m.Memories.Add(s.Limits());
                    break;
                case 6:
                    for (uint n = s.U32(), i = 0; i < n; i++)
                        m.Globals.Add(new WasmGlobalDef { Type = s.ValType(), Mutable = s.Byte() == 1, Init = s.ConstExpr() });
                    break;
                case 7:
                    for (uint n = s.U32(), i = 0; i < n; i++)
                        m.Exports.Add(new WasmExport { Name = s.Name(), Kind = s.Byte(), Index = (int)s.U32() });
                    break;
                case 8:
                    m.Start = (int)s.U32();
                    break;
                case 9:
                    for (uint n = s.U32(), i = 0; i < n; i++)
                    {
                        uint flags = s.U32();
                        var e = new WasmElemSegment { Mode = (flags & 1) == 0 ? 0 : (flags & 2) == 0 ? 1 : 2 };
                        if ((flags & 1) == 0)
                        {
                            if ((flags & 2) != 0)
                                e.Table = (int)s.U32();
                            e.Offset = s.ConstExpr();
                        }
                        bool exprs = (flags & 4) != 0;
                        if ((flags & 3) != 0)
                        {
                            if (exprs)
                                s.ValType();
                            else
                                s.Byte();
                        }   // reftype / elemkind
                        uint count = s.U32();
                        if (exprs)
                        {
                            e.Items = new WasmConstExpr?[count];
                            for (int k = 0; k < count; k++)
                                e.Items[k] = s.ConstExpr();
                        }
                        else
                        {
                            e.FuncIndices = new int[count];
                            for (int k = 0; k < count; k++)
                                e.FuncIndices[k] = (int)s.U32();
                        }
                        m.Elements.Add(e);
                    }
                    break;
                case 10:
                    for (uint n = s.U32(), i = 0; i < n; i++)
                    {
                        int bodySize = (int)s.U32();
                        int bodyEnd = s.Pos + bodySize;
                        var locals = new List<WasmType>();
                        for (uint ln = s.U32(), k = 0; k < ln; k++)
                        {
                            uint c = s.U32();
                            var t = s.ValType();
                            if (locals.Count + (long)c > 50000)
                                throw new WasmCompileError("too many locals");
                            for (uint q = 0; q < c; q++)
                                locals.Add(t);
                        }
                        m.Bodies.Add(new WasmBody { Locals = locals.ToArray(), CodeStart = s.Pos, CodeEnd = bodyEnd });
                        s.Pos = bodyEnd;
                    }
                    break;
                case 11:
                    for (uint n = s.U32(), i = 0; i < n; i++)
                    {
                        uint flags = s.U32();
                        var d = new WasmDataSegment { Passive = flags == 1 };
                        if (flags == 2)
                            d.Memory = (int)s.U32();
                        if (flags != 1)
                            d.Offset = s.ConstExpr();
                        d.Bytes = s.Bytes((int)s.U32());
                        m.Data.Add(d);
                    }
                    break;
                case 12:
                    s.U32();
                    break;   // data count
                default:
                    throw new WasmCompileError("unknown section " + id);
            }
            r.Pos = end;
        }
        if (funcDecls.Count != m.Bodies.Count)
            throw new WasmCompileError("function and code section counts differ");
        return m;
    }
}

/// <summary>A malformed or unsupported module (<c>WebAssembly.CompileError</c>).</summary>
public sealed class WasmCompileError : Exception
{
    public WasmCompileError(string message) : base("WebAssembly.Module(): " + message) { }
}

/// <summary>Little-endian / LEB128 reader over a module's bytes.</summary>
internal struct WasmReader
{
    public readonly byte[] B;
    public int Pos;
    public readonly int Limit;
    public WasmReader(byte[] b, int pos, int limit)
    {
        B = b;
        Pos = pos;
        Limit = limit;
    }
    public bool End => Pos >= Limit;
    public byte Byte()
    {
        if (Pos >= Limit)
            throw new WasmCompileError("unexpected end");
        return B[Pos++];
    }
    public uint U32Fixed()
    {
        uint v = BitConverter.ToUInt32(B, Pos);
        Pos += 4;
        return v;
    }
    public ulong U64Fixed()
    {
        ulong v = BitConverter.ToUInt64(B, Pos);
        Pos += 8;
        return v;
    }
    public uint U32()
    {
        uint result = 0;
        int shift = 0;
        while (true)
        {
            byte b = Byte();
            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return result;
            shift += 7;
            if (shift > 35)
                throw new WasmCompileError("LEB128 too long");
        }
    }
    public int S32()
    {
        int result = 0;
        int shift = 0;
        byte b;
        do
        {
            b = Byte();
            result |= (b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0 && shift < 35);
        if (shift < 32 && (b & 0x40) != 0)
            result |= -1 << shift;
        return result;
    }
    public long S64()
    {
        long result = 0;
        int shift = 0;
        byte b;
        do
        {
            b = Byte();
            result |= (long)(b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0 && shift < 70);
        if (shift < 64 && (b & 0x40) != 0)
            result |= -1L << shift;
        return result;
    }
    /// <summary>A block type: -1 empty, -2.. a value type (−(code)), ≥ 0 a type index (s33).</summary>
    public long BlockType()
    {
        byte b = B[Pos];
        if (b == 0x40)
        {
            Pos++;
            return -1;
        }
        if (b is 0x7F or 0x7E or 0x7D or 0x7C or 0x7B or 0x70 or 0x6F)
        {
            Pos++;
            return -0x100 - b;
        }
        return S64();
    }
    public WasmType ValType()
    {
        byte b = Byte();
        if (b is 0x7F or 0x7E or 0x7D or 0x7C or 0x7B or 0x70 or 0x6F)
            return (WasmType)b;
        throw new WasmCompileError("bad value type 0x" + b.ToString("x2"));
    }
    public string Name()
    {
        int n = (int)U32();
        var s = Encoding.UTF8.GetString(B, Pos, n);
        Pos += n;
        return s;
    }
    public byte[] Bytes(int n)
    {
        if (Pos + n > Limit)
            throw new WasmCompileError("unexpected end");
        var r = B[Pos..(Pos + n)];
        Pos += n;
        return r;
    }
    public WasmLimits Limits()
    {
        byte f = Byte();
        var l = new WasmLimits { Min = U32() };
        if ((f & 1) != 0)
            l.Max = U32();
        return l;
    }
    public WasmConstExpr ConstExpr()
    {
        int start = Pos;
        while (true)
        {
            byte op = Byte();
            switch (op)
            {
                case 0x0B:
                    return new WasmConstExpr { Code = B[start..Pos] };
                case 0x41:
                    S32();
                    break;
                case 0x42:
                    S64();
                    break;
                case 0x43:
                    Pos += 4;
                    break;
                case 0x44:
                    Pos += 8;
                    break;
                case 0x23:
                    U32();
                    break;           // global.get
                case 0xD0:
                    Byte();
                    break;          // ref.null t
                case 0xD2:
                    U32();
                    break;           // ref.func
                case 0x6A:
                case 0x6B:
                case 0x6C:
                case 0x7C:
                case 0x7D:
                case 0x7E:
                    break;   // extended const
                default:
                    throw new WasmCompileError("unsupported constant expression opcode 0x" + op.ToString("x2"));
            }
        }
    }
}
