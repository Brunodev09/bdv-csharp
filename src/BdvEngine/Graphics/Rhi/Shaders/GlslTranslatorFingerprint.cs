using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace BdvEngine.Rhi.Shaders;

/// <summary>
/// [webgpu] A hash of the code that produces a <see cref="TranslatedProgram"/>: the on-disk shader cache
/// (<see cref="GlslProgramCache"/>) keys its entries by it, so an entry written by another build of the translator is
/// never served. Computed once per process, lazily, from the assembly itself (no version constant to bump):
/// <list type="bullet">
/// <item>the types reachable from <see cref="GlslTranslator"/> (+ the disk cache's own serializer) inside the
///   <c>BdvEngine.Rhi.Shaders</c> namespace — a type-level closure over every member/type token their IL references, plus
///   nested types. Consumers of translations (GpuGlslProgram, TranslatorSuite, SpirvReflect, the cache front end) are not
///   reachable, so editing them does not invalidate the cache;</item>
/// <item>per type: its name, base type, fields (literal values; RVA data such as <c>"..."u8</c> / array initialisers), and every
///   method's signature + IL with each token replaced by what it names (strings by their text, members by declaring type +
///   signature), so the hash is stable across unrelated changes elsewhere in the assembly and catches a changed string
///   literal of the same length;</item>
/// <item>the runtime version and the shaderc binding / native library (version, size).</item>
/// </list>
/// Engine types OUTSIDE the namespace that the translator references are hashed by name only (listed in
/// <see cref="Result.External"/>; currently none).
/// </summary>
public static class GlslTranslatorFingerprint
{
    public const string Namespace = "BdvEngine.Rhi.Shaders";

    public sealed class Result
    {
        /// <summary>SHA-256, 64 lowercase hex chars.</summary>
        public string Hex = "";
        public byte[] Bytes = Array.Empty<byte>();
        public double Ms;
        public int Types, Methods, IlBytes;
        /// <summary>Names of the types hashed (sorted).</summary>
        public List<string> Covered = new();
        /// <summary>Engine types outside the namespace that hashed code references (by name only).</summary>
        public List<string> External = new();
    }

    private static readonly Lazy<Result> _value = new(Compute, LazyThreadSafetyMode.ExecutionAndPublication);
    public static Result Value => _value.Value;

    /// <summary>Diagnostics (slow: enumerates the assembly): top-level types of the namespace the fingerprint does NOT
    /// cover, i.e. code the translator never references (consumers of translations); editing them keeps the cache.</summary>
    public static List<string> NotCovered()
    {
        var covered = new HashSet<string>(Value.Covered);
        return typeof(GlslTranslator).Assembly.GetTypes()
            .Where(t => t.DeclaringType == null && t.Namespace == Namespace && !covered.Contains(t.ToString()))
            .Select(t => t.Name).Order(StringComparer.Ordinal).ToList();
    }

    private static OpCode[]? _one, _two;

    private static void InitOpcodes()
    {
        if (_one != null)
            return;
        var one = new OpCode[256];
        var two = new OpCode[256];
        foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            if (f.GetValue(null) is OpCode op)
            {
                ushort v = unchecked((ushort)op.Value);
                if (op.Size == 1)
                    one[v & 0xFF] = op;
                else
                    two[v & 0xFF] = op;
            }
        _two = two;
        _one = one;
    }

    private static bool InScope(Type t)
    {
        while (t.DeclaringType != null)
            t = t.DeclaringType;
        return t.Namespace == Namespace;
    }

    public static Result Compute()
    {
        var sw = Stopwatch.StartNew();
        InitOpcodes();
        var asm = typeof(GlslTranslator).Assembly;
        var res = new Result();
        var seen = new HashSet<Type>();
        var external = new SortedSet<string>(StringComparer.Ordinal);
        var queue = new Queue<Type>();
        var perType = new List<(string Key, byte[] Data)>();

        void Consider(Type? t)
        {
            while (t != null && (t.IsArray || t.IsByRef || t.IsPointer))
                t = t.GetElementType();
            if (t == null || t.IsGenericParameter)
                return;
            if (t.IsGenericType && !t.IsGenericTypeDefinition)
            {
                foreach (var a in t.GetGenericArguments())
                    Consider(a);
                t = t.GetGenericTypeDefinition();
            }
            if (t.Assembly != asm)
                return;
            if (!InScope(t))
            {
                var outer = t;
                while (outer.DeclaringType != null)
                    outer = outer.DeclaringType;
                if (!outer.Name.StartsWith("<PrivateImplementationDetails>", StringComparison.Ordinal))
                    external.Add(t.FullName ?? t.Name);   // RVA data is hashed via its field
                return;
            }
            if (seen.Add(t))
                queue.Enqueue(t);
        }

        Consider(typeof(GlslTranslator));
        Consider(typeof(GlslTranslateOptions));
        Consider(typeof(TranslatedProgram));
        Consider(typeof(GlslCacheFormat)); // the on-disk format: changing the serializer invalidates entries too

        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var tokenNames = new Dictionary<int, string>();
        while (queue.Count > 0)
        {
            var t = queue.Dequeue();
            foreach (var n in t.GetNestedTypes(All))
                Consider(n);
            Consider(t.BaseType);
            foreach (var i in t.GetInterfaces())
                Consider(i);

            var buf = new MemoryStream();
            var w = new BinaryWriter(buf, Encoding.UTF8);
            w.Write("type " + t + " : " + t.BaseType + " attrs=" + (int)t.Attributes);
            foreach (var f in t.GetFields(All).OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                w.Write("field " + f.Name + " " + f.FieldType + " " + (int)f.Attributes);
                Consider(f.FieldType);
                if (f.IsLiteral)
                    w.Write("= " + Convert.ToString(f.GetRawConstantValue(), System.Globalization.CultureInfo.InvariantCulture));
            }
            var methods = new List<(string Sig, byte[] Il)>();
            var members = new List<MethodBase>();
            members.AddRange(t.GetMethods(All));
            members.AddRange(t.GetConstructors(All));
            if (t.TypeInitializer is { } cctor && !members.Contains(cctor))
                members.Add(cctor);
            foreach (var m in members)
            {
                var sig = m.ToString() + " attrs=" + (int)m.Attributes + " impl=" + (int)m.MethodImplementationFlags;
                var body = m.GetMethodBody();
                byte[] norm = Array.Empty<byte>();
                if (body != null)
                {
                    var il = body.GetILAsByteArray() ?? Array.Empty<byte>();
                    res.IlBytes += il.Length;
                    norm = NormalizeIl(m, il, body, tokenNames, Consider);
                }
                methods.Add((sig, norm));
                res.Methods++;
            }
            foreach (var (sig, il) in methods.OrderBy(x => x.Sig, StringComparer.Ordinal))
            {
                w.Write(sig);
                w.Write(il.Length);
                w.Write(il);
            }
            w.Flush();
            perType.Add((t.ToString(), buf.ToArray()));
        }

        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Str(string s)
        {
            var b = Encoding.UTF8.GetBytes(s);
            Span<byte> n = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(n, b.Length);
            h.AppendData(n);
            h.AppendData(b);
        }
        Str("bdv-glsl-translator-fingerprint/1");
        Str(RuntimeInformation.FrameworkDescription);
        Str(RuntimeInformation.ProcessArchitecture.ToString());
        Str(ShadercIdentity());
        foreach (var (key, data) in perType.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            Str(key);
            h.AppendData(data);
            res.Covered.Add(key);
        }
        foreach (var e in external)
            Str("external " + e);
        res.Bytes = h.GetHashAndReset();
        res.Hex = Convert.ToHexStringLower(res.Bytes);
        res.Types = perType.Count;
        res.External = external.ToList();
        res.Ms = sw.Elapsed.TotalMilliseconds;
        return res;
    }

    /// <summary>The shaderc binding's version + the native library's size (the native package is pinned to the binding's
    /// version in the csproj; the size catches a swapped dylib).</summary>
    private static string ShadercIdentity()
    {
        var a = typeof(Silk.NET.Shaderc.Shaderc).Assembly;
        var v = a.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? a.GetName().Version?.ToString() ?? "?";
        string lib = OperatingSystem.IsMacOS() ? "libshaderc_shared.dylib" : OperatingSystem.IsWindows() ? "shaderc_shared.dll" : "libshaderc_shared.so";
        long size = -1;
        try
        {
            var fi = new FileInfo(Path.Combine(AppContext.BaseDirectory, lib));
            if (fi.Exists)
                size = fi.Length;
        }
        catch { }
        return $"shaderc {v} native={size}";
    }

    /// <summary>The IL with every metadata token replaced by a stable description of what it names (so the bytes don't
    /// depend on token numbering, which shifts whenever anything is added elsewhere in the assembly).</summary>
    private static byte[] NormalizeIl(MethodBase m, byte[] il, MethodBody body, Dictionary<int, string> cache, Action<Type?> consider)
    {
        var module = m.Module;
        var dt = m.DeclaringType;
        Type[]? targs = dt != null && dt.IsGenericType ? dt.GetGenericArguments() : null;
        Type[]? margs = m.IsGenericMethod ? m.GetGenericArguments() : null;
        bool cacheable = targs == null && margs == null;
        var o = new MemoryStream(il.Length * 2);
        var w = new BinaryWriter(o, Encoding.UTF8);
        int pc = 0;
        while (pc < il.Length)
        {
            OpCode op;
            byte b = il[pc++];
            if (b == 0xFE)
            {
                if (pc >= il.Length)
                    break;
                op = _two![il[pc++]];
            }
            else
                op = _one![b];
            if (op.Size == 0)
            {
                w.Write((byte)0xFF);
                w.Write(il, pc - 1, il.Length - (pc - 1));
                break;
            }   // unknown: hash the rest raw
            w.Write(unchecked((short)op.Value));
            switch (op.OperandType)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    w.Write(il[pc]);
                    pc += 1;
                    break;
                case OperandType.InlineVar:
                    w.Write(il, pc, 2);
                    pc += 2;
                    break;
                case OperandType.InlineBrTarget:
                case OperandType.InlineI:
                case OperandType.ShortInlineR:
                    w.Write(il, pc, 4);
                    pc += 4;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    w.Write(il, pc, 8);
                    pc += 8;
                    break;
                case OperandType.InlineSwitch:
                    {
                        int n = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(pc));
                        w.Write(il, pc, 4 + 4 * n);
                        pc += 4 + 4 * n;
                        break;
                    }
                case OperandType.InlineString:
                case OperandType.InlineMethod:
                case OperandType.InlineField:
                case OperandType.InlineType:
                case OperandType.InlineTok:
                case OperandType.InlineSig:
                    {
                        int tok = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(pc));
                        pc += 4;
                        if (!cacheable || !cache.TryGetValue(tok, out var s))
                        {
                            s = DescribeToken(module, tok, op.OperandType, targs, margs, consider);
                            if (cacheable)
                                cache[tok] = s;
                        }
                        w.Write(s);
                        break;
                    }
                default:
                    w.Write(il, pc, 4);
                    pc += 4;
                    break;
            }
        }
        foreach (var c in body.ExceptionHandlingClauses)
        {
            w.Write((int)c.Flags);
            w.Write(c.TryOffset);
            w.Write(c.TryLength);
            w.Write(c.HandlerOffset);
            w.Write(c.HandlerLength);
            if (c.Flags == ExceptionHandlingClauseOptions.Clause)
                w.Write(c.CatchType?.ToString() ?? "");
            else if (c.Flags == ExceptionHandlingClauseOptions.Filter)
                w.Write(c.FilterOffset);
        }
        foreach (var l in body.LocalVariables)
            w.Write(l.LocalType.ToString());
        w.Flush();
        return o.ToArray();
    }

    private static string DescribeToken(Module module, int tok, OperandType kind, Type[]? targs, Type[]? margs, Action<Type?> consider)
    {
        try
        {
            if (kind == OperandType.InlineString)
                return "S:" + module.ResolveString(tok);
            if (kind == OperandType.InlineSig)
                return "G:" + Convert.ToHexString(module.ResolveSignature(tok));
            var mi = module.ResolveMember(tok, targs, margs);
            switch (mi)
            {
                case Type t:
                    consider(t);
                    return "T:" + t;
                case FieldInfo f:
                    {
                        consider(f.DeclaringType);
                        consider(f.FieldType);
                        var s = "F:" + f.DeclaringType + "::" + f.Name + ":" + f.FieldType;
                        if (f.IsStatic && (f.Attributes & FieldAttributes.HasFieldRVA) != 0)
                            s += "=" + RvaData(f);
                        return s;
                    }
                case MethodBase mb:
                    consider(mb.DeclaringType);
                    if (mb is MethodInfo { IsGenericMethod: true } gm)
                    foreach (var a in gm.GetGenericArguments())
                        consider(a);
                    return "M:" + mb.DeclaringType + "::" + mb;
                case null:
                    return "?:" + tok.ToString("x8");
                default:
                    return "X:" + mi;
            }
        }
        catch (Exception e)
        {
            // Unresolvable in this context: the raw token (stable for a given build) keeps the hash conservative.
            return "R:" + tok.ToString("x8") + ":" + e.GetType().Name;
        }
    }

    /// <summary>The bytes of an RVA static field (array initialisers, <c>"..."u8</c> literals).</summary>
    private static string RvaData(FieldInfo f)
    {
        try
        {
            int size = f.FieldType.StructLayoutAttribute?.Size ?? 0;
            if (size <= 0 && f.FieldType.IsPrimitive)
                size = Marshal.SizeOf(f.FieldType);
            if (size <= 0)
                return "?";
            var data = new byte[size];
            RuntimeHelpers.InitializeArray(data, f.FieldHandle);
            return Convert.ToHexString(SHA256.HashData(data));
        }
        catch { return "?"; }
    }
}
