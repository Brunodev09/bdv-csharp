// [webgpu] Generates the engine's C# bindings for the standard WebGPU C API (webgpu.h) from the machine-readable spec
// that ships with every wgpu-native release (wgpu-native-meta/webgpu.yml, from webgpu-headers), then cross-checks the
// result against the release's own webgpu.h and, with --abi-check, against clang's struct layouts.
//
//   dotnet run tools/wgpu_bindgen.cs                                   regenerate from the newest natives/wgpu-native/v*/
//   dotnet run tools/wgpu_bindgen.cs -- --version v29.0.1.1 --abi-check also compile a sizeof/offsetof probe with clang
//   dotnet run tools/wgpu_bindgen.cs -- --check                         verify only: exit 1 if the checked-in file is stale
//
// Output: src/BdvEngine/Graphics/Rhi/WebGpu/Native/WebGpu.g.cs (namespace BdvEngine.Rhi.WebGpu.Native):
//   * opaque handles as one-pointer structs (WGPUBuffer, ...), WGPUBool, WGPUStringView;
//   * enums (int) and bitflags ([Flags] ulong) with webgpu.h's values, members PascalCase without the type prefix;
//   * every struct, blittable and sequential, fields PascalCase; arrays as (Count, pointer) pairs like the header;
//     callbacks as WGPU<Name>CallbackInfo structs holding `delegate* unmanaged[Cdecl]<...>` function pointers;
//   * every function as a function-pointer field of `static partial class Wgpu`, filled by Wgpu.LoadCore(getExport)
//     (the native library is opened by WgpuLibrary; the wgpu.h extensions are hand-written in Wgpu.Native.cs).
// Upgrading wgpu-native = drop the new release into natives/wgpu-native/<tag>/, run this, fix what no longer compiles.
//
// The YAML reader below understands exactly the subset webgpu.yml uses (block mappings and sequences, plain and quoted
// scalars, `|` literal blocks, `[]`); no package needed.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

string root = FindRoot();
string? version = Arg("--version");
bool abiCheck = args.Contains("--abi-check");
bool checkOnly = args.Contains("--check");
string nativesDir = Path.Combine(root, "natives", "wgpu-native");
version ??= Directory.GetDirectories(nativesDir).Select(Path.GetFileName).Where(n => n!.StartsWith("v")).OrderBy(n => n, Comparer<string?>.Create(CompareVersions)).Last()!;
string rel = Path.Combine(nativesDir, version, "release");
string ymlPath = Path.Combine(rel, "wgpu-native-meta", "webgpu.yml");
string headerPath = Path.Combine(rel, "include", "webgpu", "webgpu.h");
string outPath = Path.Combine(root, "src", "BdvEngine", "Graphics", "Rhi", "WebGpu", "Native", "WebGpu.g.cs");

var spec = (Dictionary<string, object?>)Yaml.Parse(File.ReadAllText(ymlPath))!;
var gen = new Generator(spec, version);
string code = gen.Emit();
var hc = new HeaderCheck(gen, File.ReadAllText(headerPath));
var problems = hc.Run();
foreach (var p in problems) Console.Error.WriteLine("  header mismatch: " + p);
if (abiCheck) foreach (var p in AbiCheck.Run(gen, Path.Combine(rel, "include"))) { problems.Add(p); Console.Error.WriteLine("  ABI mismatch: " + p); }
Console.WriteLine($"wgpu_bindgen {version}: {gen.Enums.Count} enums, {gen.Bitflags.Count} bitflags, {gen.Structs.Count} structs, {gen.Callbacks.Count} callbacks, {gen.Functions.Count} functions, {gen.Objects.Count} handles; header check ({hc.Compared}): {(problems.Count == 0 ? "ok" : problems.Count + " problem(s)")}{(abiCheck ? " (incl. clang sizeof/offsetof of every struct)" : "")}");
if (checkOnly)
{
    bool same = File.Exists(outPath) && File.ReadAllText(outPath) == code;
    Console.WriteLine(same ? "up to date: " + outPath : "STALE: " + outPath);
    return same && problems.Count == 0 ? 0 : 1;
}
Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
File.WriteAllText(outPath, code);
Console.WriteLine($"wrote {outPath} ({code.Length / 1024} KB)");
return problems.Count == 0 ? 0 : 1;

string? Arg(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }

static string FindRoot()
{
    var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
    while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "natives", "wgpu-native"))) dir = dir.Parent;
    return dir?.FullName ?? throw new InvalidOperationException("run from inside the engine repository (natives/wgpu-native not found)");
}

static int CompareVersions(string? a, string? b)
{
    int[] P(string? s) => (s ?? "").TrimStart('v').Split('.').Select(x => int.TryParse(x, out var n) ? n : 0).ToArray();
    var x = P(a); var y = P(b);
    for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
    {
        int c = (i < x.Length ? x[i] : 0).CompareTo(i < y.Length ? y[i] : 0);
        if (c != 0) return c;
    }
    return 0;
}

// ── a YAML subset reader ──────────────────────────────────────────────────────────────────────────────────────────────

static class Yaml
{
    private sealed record Line(int Indent, string Text, int No);

    public static object? Parse(string text)
    {
        var raw = text.Replace("\r\n", "\n").Split('\n');
        var lines = new List<Line>();
        for (int i = 0; i < raw.Length; i++)
        {
            string l = raw[i];
            int ind = 0;
            while (ind < l.Length && l[ind] == ' ') ind++;
            string t = l.Substring(ind).TrimEnd();
            lines.Add(new Line(t.Length == 0 ? -1 : ind, t, i + 1));   // blank: indent -1 (kept for block scalars)
        }
        int pos = 0;
        return Block(lines, ref pos, 0);
    }

    private static void SkipNoise(List<Line> ls, ref int pos)
    {
        while (pos < ls.Count && (ls[pos].Indent < 0 || ls[pos].Text.StartsWith('#'))) pos++;
    }

    private static object? Block(List<Line> ls, ref int pos, int minIndent)
    {
        SkipNoise(ls, ref pos);
        if (pos >= ls.Count || ls[pos].Indent < minIndent) return null;
        int ind = ls[pos].Indent;
        return ls[pos].Text.StartsWith("- ") || ls[pos].Text == "-" ? Seq(ls, ref pos, ind) : Map(ls, ref pos, ind, null);
    }

    private static List<object?> Seq(List<Line> ls, ref int pos, int ind)
    {
        var list = new List<object?>();
        while (true)
        {
            SkipNoise(ls, ref pos);
            if (pos >= ls.Count || ls[pos].Indent != ind || !(ls[pos].Text.StartsWith("- ") || ls[pos].Text == "-")) break;
            var line = ls[pos];
            string rest = line.Text.Length > 1 ? line.Text.Substring(2).TrimStart() : "";
            int itemIndent = ind + (line.Text.Length - line.Text.Substring(1).TrimStart().Length);
            if (rest.Length == 0) { pos++; list.Add(Block(ls, ref pos, ind + 1)); continue; }
            if (KeyOf(rest) != null)
            {
                // "- key: value" : a mapping whose first entry sits on the dash line
                list.Add(Map(ls, ref pos, itemIndent, rest));
                continue;
            }
            pos++;
            list.Add(Scalar(rest, ls, ref pos, ind));
        }
        return list;
    }

    private static string? KeyOf(string t)
    {
        if (t.StartsWith('"') || t.StartsWith('\'')) return null;
        var m = Regex.Match(t, @"^([A-Za-z_][A-Za-z0-9_]*):(\s|$)");
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>A mapping at <paramref name="ind"/>. <paramref name="first"/> = the first entry's text when it sits on a
    /// "- " line (already consumed position-wise: pos still points at that line).</summary>
    private static Dictionary<string, object?> Map(List<Line> ls, ref int pos, int ind, string? first)
    {
        var map = new Dictionary<string, object?>();
        bool firstLine = first != null;
        while (true)
        {
            string text;
            if (firstLine) { text = first!; firstLine = false; }
            else
            {
                SkipNoise(ls, ref pos);
                if (pos >= ls.Count || ls[pos].Indent != ind || ls[pos].Text.StartsWith("- ")) break;
                text = ls[pos].Text;
            }
            string? key = KeyOf(text) ?? throw new FormatException($"line {ls[pos].No}: expected 'key:' in '{text}'");
            string val = text.Substring(key.Length + 1).Trim();
            pos++;
            if (val.Length == 0)
            {
                SkipNoise(ls, ref pos);
                // a nested block, or a sequence at the key's own indent
                if (pos < ls.Count && (ls[pos].Indent > ind || (ls[pos].Indent == ind && ls[pos].Text.StartsWith("- "))))
                    map[key] = Block(ls, ref pos, ls[pos].Indent);
                else map[key] = null;
            }
            else if (val == "|" || val == "|-" || val == ">" || val == ">-") map[key] = BlockScalar(ls, ref pos, ind, val);
            else map[key] = Scalar(val, ls, ref pos, ind);
        }
        return map;
    }

    private static string BlockScalar(List<Line> ls, ref int pos, int parentIndent, string style)
    {
        var sb = new StringBuilder();
        int contentIndent = -1;
        while (pos < ls.Count)
        {
            var l = ls[pos];
            if (l.Indent >= 0 && l.Indent <= parentIndent) break;
            if (l.Indent >= 0 && contentIndent < 0) contentIndent = l.Indent;
            sb.Append(l.Indent < 0 ? "" : new string(' ', l.Indent - contentIndent) + l.Text).Append('\n');
            pos++;
        }
        string s = sb.ToString();
        if (style.EndsWith('-')) s = s.TrimEnd('\n');
        else s = s.TrimEnd('\n') + "\n";
        return style.StartsWith('>') ? s.Replace("\n", " ").Trim() : s;
    }

    private static object? Scalar(string v, List<Line> ls, ref int pos, int ind)
    {
        if (v == "[]") return new List<object?>();
        if (v == "{}") return new Dictionary<string, object?>();
        if (v.StartsWith('"') && v.EndsWith('"') && v.Length >= 2) return Regex.Unescape(v.Substring(1, v.Length - 2));
        if (v.StartsWith('\'') && v.EndsWith('\'') && v.Length >= 2) return v.Substring(1, v.Length - 2).Replace("''", "'");
        if (v == "null" || v == "~") return null;
        // plain multi-line scalar: continuation lines are more indented and are not keys / items
        var sb = new StringBuilder(v);
        while (pos < ls.Count && ls[pos].Indent > ind && KeyOf(ls[pos].Text) == null && !ls[pos].Text.StartsWith("- ") && !ls[pos].Text.StartsWith('#'))
        {
            sb.Append(' ').Append(ls[pos].Text);
            pos++;
        }
        return sb.ToString();
    }
}

// ── the model + C# emitter ────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>One resolved C type: how webgpu.h spells it, how C# spells it, and its size/alignment (LP64).</summary>
sealed record CType(string C, string Cs, int Size, int Align);

sealed record Field(string CName, string CsName, CType Type);
sealed record StructDef(string Name, string Kind, List<Field> Fields, bool FreeMembers);
sealed record EnumDef(string Name, List<(string Member, long Value)> Entries, bool Flags);
sealed record FuncDef(string CName, string CsName, CType Ret, List<Field> Args);
sealed record CallbackDef(string Name, string Style, List<Field> Args);

sealed class Generator
{
    private readonly Dictionary<string, object?> _spec;
    private readonly string _version;
    public readonly List<EnumDef> Enums = new(), Bitflags = new();
    public readonly List<StructDef> Structs = new();
    public readonly List<FuncDef> Functions = new();
    public readonly List<CallbackDef> Callbacks = new();
    public readonly List<string> Objects = new();
    public readonly List<(string Name, string CsType, string Value, string Doc)> Constants = new();
    private readonly Dictionary<string, StructDef> _structByName = new();
    private readonly Dictionary<string, Dictionary<string, object?>> _structSpecs = new();

    public Generator(Dictionary<string, object?> spec, string version)
    {
        _spec = spec;
        _version = version;
        foreach (var o in List("objects")) Objects.Add("WGPU" + Pascal(Str(o, "name")));
        foreach (var s in List("structs")) _structSpecs[Str(s, "name")] = s;
        BuildConstants();
        BuildEnums();
        // the header's hand-written basics (not in the yml's struct list)
        Builtin("string_view", new StructDef("WGPUStringView", "standalone",
            new() { new("data", "Data", new("char const *", "byte*", 8, 8)), new("length", "Length", new("size_t", "nuint", 8, 8)) }, false));
        Builtin("chained_struct", new StructDef("WGPUChainedStruct", "standalone",
            new() { new("next", "Next", new("struct WGPUChainedStruct *", "WGPUChainedStruct*", 8, 8)), new("sType", "SType", new("WGPUSType", "WGPUSType", 4, 4)) }, false));
        Builtin("future", new StructDef("WGPUFuture", "standalone", new() { new("id", "Id", new("uint64_t", "ulong", 8, 8)) }, false));
        BuildCallbacks();
        foreach (var cb in Callbacks) CallbackInfo(cb);
        // structs reference each other (nested by value: sizes) — resolved on demand, emitted in spec order
        foreach (var s in List("structs")) Struct(Str(s, "name"));
        BuildFunctions();
    }

    private void Builtin(string key, StructDef def) { _structByName[key] = def; Structs.Add(def); }

    // ── spec access ──

    private List<Dictionary<string, object?>> List(string key) =>
        (_spec.GetValueOrDefault(key) as List<object?> ?? new()).OfType<Dictionary<string, object?>>().ToList();
    private static string Str(Dictionary<string, object?> d, string k) => d.GetValueOrDefault(k)?.ToString() ?? "";
    private static List<Dictionary<string, object?>> Items(Dictionary<string, object?> d, string k) =>
        (d.GetValueOrDefault(k) as List<object?> ?? new()).OfType<Dictionary<string, object?>>().ToList();

    // ── naming (webgpu-headers' gen: snake_case → PascalCase / camelCase, parts keep their own capitals) ──

    public static string Pascal(string snake)
    {
        var sb = new StringBuilder();
        foreach (var part in snake.Split('_'))
        {
            if (part.Length == 0) { sb.Append('_'); continue; }   // "unorm10__10__10__2" → Unorm10_10_10_2
            sb.Append(char.ToUpperInvariant(part[0])).Append(part, 1, part.Length - 1);
        }
        return sb.ToString();
    }
    public static string Camel(string snake) { var p = Pascal(snake); return char.ToLowerInvariant(p[0]) + p.Substring(1); }
    private static string Singular(string snake) => snake.EndsWith("ies") ? snake[..^3] + "y" : snake.EndsWith('s') ? snake[..^1] : snake;
    private static string CsMember(string pascal) => char.IsDigit(pascal[0]) ? "_" + pascal : pascal;
    private static string CsField(string camel)
    {
        string p = char.ToUpperInvariant(camel[0]) + camel.Substring(1);
        return p is "Type" ? "Type" : p;
    }

    // ── constants ──

    private void BuildConstants()
    {
        foreach (var c in List("constants"))
        {
            string name = Pascal(Str(c, "name")), v = Str(c, "value");
            var (t, val) = v switch
            {
                "uint32_max" => ("uint", "uint.MaxValue"),
                "uint64_max" => ("ulong", "ulong.MaxValue"),
                "usize_max" => ("nuint", "nuint.MaxValue"),
                "nan" => ("float", "float.NaN"),
                _ => ("ulong", v),
            };
            Constants.Add((name, t, val, Str(c, "doc")));
        }
    }

    // ── enums / bitflags ──

    private void BuildEnums()
    {
        long prefix = Convert.ToInt64(Str(_spec, "enum_prefix"), 16) << 16;
        foreach (var e in List("enums"))
        {
            var entries = new List<(string, long)>();
            var list = e.GetValueOrDefault("entries") as List<object?> ?? new();
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is not Dictionary<string, object?> en) continue;   // "- null": a reserved value
                long v = en.TryGetValue("value", out var ev) && ev != null ? ParseNum(ev.ToString()!) : i;
                entries.Add((CsMember(Pascal(Str(en, "name"))), prefix | v));
            }
            Enums.Add(new EnumDef("WGPU" + Pascal(Str(e, "name")), entries, false));
        }
        foreach (var b in List("bitflags"))
        {
            var entries = new List<(string, long)>();
            var list = Items(b, "entries");
            var byName = new Dictionary<string, long>();
            for (int i = 0; i < list.Count; i++)
            {
                var en = list[i];
                long v;
                if (en.TryGetValue("value", out var ev) && ev != null) v = ParseNum(ev.ToString()!);
                else if (en.GetValueOrDefault("value_combination") is List<object?> combo) v = combo.Aggregate(0L, (a, n) => a | byName[n!.ToString()!]);
                else v = i == 0 ? 0 : 1L << (i - 1);
                byName[Str(en, "name")] = v;
                entries.Add((CsMember(Pascal(Str(en, "name"))), v));
            }
            Bitflags.Add(new EnumDef("WGPU" + Pascal(Str(b, "name")), entries, true));
        }
    }

    private static long ParseNum(string s) => s.StartsWith("0x") ? Convert.ToInt64(s.Substring(2), 16) : long.Parse(s, CultureInfo.InvariantCulture);

    // ── types ──

    private bool IsEnum(string n) => Enums.Any(e => e.Name == n);

    /// <summary>Resolve a spec type (+ pointer qualifier) to its C / C# spelling.</summary>
    private CType Type(string t, string? pointer, bool callbackArg = false)
    {
        CType baseT = t switch
        {
            "bool" => new("WGPUBool", "WGPUBool", 4, 4),
            "uint16" => new("uint16_t", "ushort", 2, 2),
            "uint32" => new("uint32_t", "uint", 4, 4),
            "uint64" => new("uint64_t", "ulong", 8, 8),
            "int32" => new("int32_t", "int", 4, 4),
            "usize" => new("size_t", "nuint", 8, 8),
            "float32" or "nullable_float32" => new("float", "float", 4, 4),
            "float64" or "float64_supertype" => new("double", "double", 8, 8),
            "c_void" => new("void", "void", 0, 1),
            "string_with_default_empty" or "nullable_string" or "out_string" => new("WGPUStringView", "WGPUStringView", 16, 8),
            _ when t.StartsWith("enum.") => new("WGPU" + Pascal(t[5..]), "WGPU" + Pascal(t[5..]), 4, 4),
            _ when t.StartsWith("bitflag.") => new("WGPU" + Pascal(t[8..]), "WGPU" + Pascal(t[8..]), 8, 8),
            _ when t.StartsWith("object.") => new("WGPU" + Pascal(t[7..]), "WGPU" + Pascal(t[7..]), 8, 8),
            _ when t.StartsWith("struct.") => StructType(t[7..]),
            _ when t.StartsWith("callback.") => CallbackInfoType(Pascal(t[9..])),
            _ => throw new NotSupportedException("type " + t),
        };
        if (pointer == null) return baseT;
        bool isConst = pointer == "immutable";
        string cStruct = callbackArg && t.StartsWith("struct.") ? "struct " : "";
        return new((isConst ? $"{cStruct}{baseT.C} const *" : $"{cStruct}{baseT.C} *"), baseT.Cs + "*", 8, 8);
    }

    private CType CallbackInfoType(string pascal)
    {
        var (size, align, _) = Layout(_structByName["callback_info." + pascal]);
        return new("WGPU" + pascal + "CallbackInfo", "WGPU" + pascal + "CallbackInfo", size, align);
    }

    private CType StructType(string name)
    {
        var s = Struct(name);
        int size = 0, align = 1;
        foreach (var f in s.Fields) { size = (size + f.Type.Align - 1) / f.Type.Align * f.Type.Align + f.Type.Size; align = Math.Max(align, f.Type.Align); }
        size = (size + align - 1) / align * align;
        return new(s.Name, s.Name, size, align);
    }

    public static (int Size, int Align, List<int> Offsets) Layout(StructDef s)
    {
        int size = 0, align = 1;
        var offs = new List<int>();
        foreach (var f in s.Fields)
        {
            size = (size + f.Type.Align - 1) / f.Type.Align * f.Type.Align;
            offs.Add(size);
            size += f.Type.Size;
            align = Math.Max(align, f.Type.Align);
        }
        return ((size + align - 1) / align * align, align, offs);
    }

    /// <summary>Array members/args: (count, pointer) — "entries" → entryCount + entries.</summary>
    private IEnumerable<Field> Expand(Dictionary<string, object?> m, bool callbackArg = false)
    {
        string name = Str(m, "name"), t = Str(m, "type");
        string? ptr = m.GetValueOrDefault("pointer")?.ToString();
        if (t.StartsWith("array<"))
        {
            string inner = t[6..^1];
            var elem = Type(inner, null);
            string count = Camel(Singular(name)) + "Count";
            yield return new(count, CsField(count), new("size_t", "nuint", 8, 8));
            bool isConst = ptr != "mutable";
            yield return new(Camel(name), CsField(Camel(name)), new(isConst ? $"{elem.C} const *" : $"{elem.C} *", elem.Cs + "*", 8, 8));
            yield break;
        }
        yield return new(Camel(name), CsField(Camel(name)), Type(t, ptr, callbackArg));
    }

    private StructDef Struct(string name)
    {
        if (_structByName.TryGetValue(name, out var have)) return have;
        if (!_structSpecs.TryGetValue(name, out var s)) throw new KeyNotFoundException("struct " + name);
        string kind = Str(s, "type");
        var fields = new List<Field>();
        if (kind is "extensible" or "extensible_callback_arg")
            fields.Add(new("nextInChain", "NextInChain", new("WGPUChainedStruct *", "WGPUChainedStruct*", 8, 8)));
        else if (kind == "extension")
            fields.Add(new("chain", "Chain", new("WGPUChainedStruct", "WGPUChainedStruct", 16, 8)));
        else if (kind != "standalone") throw new NotSupportedException($"struct {name}: kind {kind}");
        foreach (var m in Items(s, "members")) fields.AddRange(Expand(m));
        var def = new StructDef("WGPU" + Pascal(name), kind, fields, s.GetValueOrDefault("free_members") is "true");
        _structByName[name] = def;
        Structs.Add(def);
        return def;
    }

    // ── callbacks ──

    private void BuildCallbacks()
    {
        foreach (var c in List("callbacks"))
        {
            var args = new List<Field>();
            foreach (var a in Items(c, "args")) args.AddRange(Expand(a, callbackArg: true));
            Callbacks.Add(new CallbackDef(Pascal(Str(c, "name")), Str(c, "style"), args));
        }
    }

    public string CallbackPtr(CallbackDef cb)
        => "delegate* unmanaged[Cdecl]<" + string.Join(", ", cb.Args.Select(a => a.Type.Cs).Concat(new[] { "void*", "void*", "void" })) + ">";
    public string CallbackCSig(CallbackDef cb)
        => $"void (*)({string.Join(", ", cb.Args.Select(a => a.Type.C).Concat(new[] { "void*", "void*" }))})";

    private void CallbackInfo(CallbackDef cb)
    {
        var fields = new List<Field> { new("nextInChain", "NextInChain", new("WGPUChainedStruct *", "WGPUChainedStruct*", 8, 8)) };
        if (cb.Style == "callback_mode") fields.Add(new("mode", "Mode", new("WGPUCallbackMode", "WGPUCallbackMode", 4, 4)));
        fields.Add(new("callback", "Callback", new("WGPU" + cb.Name + "Callback", CallbackPtr(cb), 8, 8)));
        fields.Add(new("userdata1", "Userdata1", new("void*", "void*", 8, 8)));
        fields.Add(new("userdata2", "Userdata2", new("void*", "void*", 8, 8)));
        var def = new StructDef("WGPU" + cb.Name + "CallbackInfo", "callback_info", fields, false);
        Structs.Add(def);
        _structByName["callback_info." + cb.Name] = def;
    }

    // ── functions ──

    private void BuildFunctions()
    {
        foreach (var f in List("functions")) Functions.Add(Func("wgpu" + Pascal(Str(f, "name")), Pascal(Str(f, "name")), f, null));
        Functions.Add(new FuncDef("wgpuGetProcAddress", "GetProcAddress", new("WGPUProc", "void*", 8, 8),
            new() { new("procName", "procName", new("WGPUStringView", "WGPUStringView", 16, 8)) }));
        foreach (var o in List("objects"))
        {
            string on = Str(o, "name"), op = Pascal(on);
            var self = new Field(Camel(on), Camel(on), new("WGPU" + op, "WGPU" + op, 8, 8));
            foreach (var m in Items(o, "methods")) Functions.Add(Func("wgpu" + op + Pascal(Str(m, "name")), op + Pascal(Str(m, "name")), m, self));
            Functions.Add(new FuncDef($"wgpu{op}AddRef", op + "AddRef", new("void", "void", 0, 1), new() { self }));
            Functions.Add(new FuncDef($"wgpu{op}Release", op + "Release", new("void", "void", 0, 1), new() { self }));
        }
        foreach (var s in Structs.Where(s => s.FreeMembers))
        {
            string bare = s.Name.Substring(4);
            Functions.Add(new FuncDef($"wgpu{bare}FreeMembers", bare + "FreeMembers", new("void", "void", 0, 1),
                new() { new(char.ToLowerInvariant(bare[0]) + bare.Substring(1), "value", new(s.Name, s.Name, 0, 8)) }));
        }
    }

    private FuncDef Func(string cName, string csName, Dictionary<string, object?> f, Field? self)
    {
        var args = new List<Field>();
        if (self != null) args.Add(self);
        foreach (var a in Items(f, "args")) args.AddRange(Expand(a));
        CType ret = new("void", "void", 0, 1);
        if (f.GetValueOrDefault("returns") is Dictionary<string, object?> r) ret = Type(Str(r, "type"), r.GetValueOrDefault("pointer")?.ToString());
        if (f.GetValueOrDefault("callback") is string cb)
        {
            string n = Pascal(cb.Substring("callback.".Length));
            args.Add(new("callbackInfo", "callbackInfo", CallbackInfoType(n)));
            ret = new("WGPUFuture", "WGPUFuture", 8, 8);
        }
        return new FuncDef(cName, csName, ret, args);
    }

    // ── emit ──

    public string Emit()
    {
        var w = new StringBuilder();
        w.Append($$"""
            // <auto-generated>
            // Generated by tools/wgpu_bindgen.cs from natives/wgpu-native/{{_version}}/release/wgpu-native-meta/webgpu.yml
            // (webgpu-headers, the WebGPU C API that wgpu-native {{_version}} implements). Do not edit: regenerate.
            // Cross-checked against that release's include/webgpu/webgpu.h (struct fields, enum values, prototypes).
            // </auto-generated>
            #pragma warning disable CS1591, CS0649, CS8981, IDE1006
            using System.Runtime.InteropServices;

            namespace BdvEngine.Rhi.WebGpu.Native;


            """);
        // constants
        w.Append("public static unsafe partial class Wgpu\n{\n");
        w.Append($"    /// <summary>The wgpu-native release these bindings were generated from.</summary>\n    public const string BindingsVersion = \"{_version}\";\n");
        foreach (var c in Constants)
        {
            string kw = c.CsType is "nuint" or "float" ? "static readonly" : "const";
            w.Append($"    public {kw} {c.CsType} {c.Name} = {c.Value};\n");
        }
        w.Append("}\n\n");

        // handles
        foreach (var o in Objects)
            w.Append($"public readonly struct {o} : IEquatable<{o}> {{ public readonly nint Handle; public {o}(nint h) => Handle = h; public bool IsNull => Handle == 0; " +
                     $"public bool Equals({o} o) => Handle == o.Handle; public override bool Equals(object? o) => o is {o} x && x.Handle == Handle; public override int GetHashCode() => Handle.GetHashCode(); " +
                     $"public static bool operator ==({o} a, {o} b) => a.Handle == b.Handle; public static bool operator !=({o} a, {o} b) => a.Handle != b.Handle; }}\n");
        w.Append('\n');

        foreach (var e in Enums)
        {
            w.Append($"public enum {e.Name}\n{{\n");
            foreach (var (m, v) in e.Entries) w.Append($"    {m} = 0x{v:X8},\n");
            w.Append("}\n\n");
        }
        foreach (var e in Bitflags)
        {
            w.Append($"[Flags]\npublic enum {e.Name} : ulong\n{{\n");
            foreach (var (m, v) in e.Entries) w.Append($"    {m} = 0x{v:X},\n");
            w.Append("}\n\n");
        }

        foreach (var s in Structs)
        {
            w.Append($"[StructLayout(LayoutKind.Sequential)]\npublic unsafe partial struct {s.Name}\n{{\n");
            foreach (var f in s.Fields) w.Append($"    public {f.Type.Cs} {f.CsName};\n");
            w.Append("}\n\n");
        }

        // functions
        w.Append("public static unsafe partial class Wgpu\n{\n");
        foreach (var f in Functions)
        {
            var sig = string.Join(", ", f.Args.Select(a => a.Type.Cs).Append(f.Ret.Cs));
            w.Append($"    /// <summary><c>{f.CName}</c></summary>\n    public static delegate* unmanaged[Cdecl]<{sig}> {f.CsName};\n");
        }
        w.Append("\n    /// <summary>Resolve every webgpu.h entry point; returns the names the library does not export (left null).</summary>\n");
        w.Append("    public static List<string> LoadCore(Func<string, nint> getExport)\n    {\n        var missing = new List<string>();\n");
        w.Append("        nint P(string n) { var p = getExport(n); if (p == 0) missing.Add(n); return p; }\n");
        foreach (var f in Functions)
        {
            var sig = string.Join(", ", f.Args.Select(a => a.Type.Cs).Append(f.Ret.Cs));
            w.Append($"        {f.CsName} = (delegate* unmanaged[Cdecl]<{sig}>)P(\"{f.CName}\");\n");
        }
        w.Append("        return missing;\n    }\n}\n");
        return w.ToString().Replace("\r\n", "\n");
    }
}

// ── cross-check against webgpu.h ──────────────────────────────────────────────────────────────────────────────────────

sealed class HeaderCheck
{
    private readonly Generator _g;
    private readonly string _h;
    public HeaderCheck(Generator g, string header) { _g = g; _h = header; }
    public string Compared = "";

    private static string Norm(string s) => Regex.Replace(Regex.Replace(s.Replace("WGPU_NULLABLE", "").Replace("struct ", ""), @"\s+", " ").Trim(), @"\s*\*\s*", " *").Replace(" *", "*");

    public List<string> Run()
    {
        var p = new List<string>();
        string h = Regex.Replace(_h, @"/\*.*?\*/", "", RegexOptions.Singleline);
        h = Regex.Replace(h, @"//[^\n]*", "");

        // enums
        var hEnums = new Dictionary<string, Dictionary<string, long>>();
        foreach (Match m in Regex.Matches(h, @"typedef enum (WGPU\w+) \{(.*?)\} \1", RegexOptions.Singleline))
        {
            var d = new Dictionary<string, long>();
            foreach (Match e in Regex.Matches(m.Groups[2].Value, @"(WGPU\w+?)_(\w+) = 0x([0-9A-Fa-f]+)"))
                if (e.Groups[2].Value != "Force32") d[e.Groups[2].Value] = Convert.ToInt64(e.Groups[3].Value, 16);
            hEnums[m.Groups[1].Value] = d;
        }
        foreach (var e in _g.Enums)
        {
            if (!hEnums.TryGetValue(e.Name, out var d)) { p.Add($"enum {e.Name} missing from the header"); continue; }
            foreach (var (mem, v) in e.Entries)
                if (!d.TryGetValue(mem.TrimStart('_'), out var hv)) p.Add($"{e.Name}.{mem} missing from the header");
                else if (hv != v) p.Add($"{e.Name}.{mem} = {v} but the header says {hv}");
            if (d.Count != e.Entries.Count) p.Add($"enum {e.Name}: {e.Entries.Count} members generated, header has {d.Count}");
        }
        foreach (var name in hEnums.Keys.Except(_g.Enums.Select(e => e.Name))) p.Add($"header enum {name} not generated");

        // bitflags
        foreach (var b in _g.Bitflags)
            foreach (var (mem, v) in b.Entries)
            {
                var m = Regex.Match(h, $@"static const {b.Name} {b.Name}_{mem.TrimStart('_')} = 0x([0-9A-Fa-f]+);");
                if (!m.Success) p.Add($"flag {b.Name}_{mem} missing from the header");
                else if (Convert.ToInt64(m.Groups[1].Value, 16) != v) p.Add($"flag {b.Name}_{mem} = {v:X} but the header says {m.Groups[1].Value}");
            }

        // structs: field types and names in order
        var hStructs = new Dictionary<string, List<string>>();
        foreach (Match m in Regex.Matches(h, @"typedef struct (WGPU\w+) \{(.*?)\} \1", RegexOptions.Singleline))
            hStructs[m.Groups[1].Value] = m.Groups[2].Value.Split(';').Select(x => x.Trim()).Where(x => x.Length > 0).Select(Norm).ToList();
        foreach (var s in _g.Structs)
        {
            if (!hStructs.TryGetValue(s.Name, out var hf)) { p.Add($"struct {s.Name} missing from the header"); continue; }
            var gf = s.Fields.Select(f => Norm(f.Type.C + " " + f.CName)).ToList();
            if (!gf.SequenceEqual(hf)) p.Add($"struct {s.Name}:\n      generated {string.Join("; ", gf)}\n      header    {string.Join("; ", hf)}");
        }
        foreach (var name in hStructs.Keys.Except(_g.Structs.Select(s => s.Name)))
            p.Add($"header struct {name} not generated");

        // callbacks
        foreach (var cb in _g.Callbacks)
        {
            var m = Regex.Match(h, $@"typedef void \(\*WGPU{cb.Name}Callback\)\((.*?)\)", RegexOptions.Singleline);
            if (!m.Success) { p.Add($"callback WGPU{cb.Name}Callback missing"); continue; }
            var hp = m.Groups[1].Value.Split(',').Select(x => Norm(x)).ToList();
            var gp = cb.Args.Select(a => Norm(a.Type.C + " " + a.CName)).Concat(new[] { Norm("void* userdata1"), Norm("void* userdata2") }).ToList();
            if (!gp.SequenceEqual(hp)) p.Add($"callback {cb.Name}: generated ({string.Join(", ", gp)}) header ({string.Join(", ", hp)})");
        }

        // functions
        var hFuncs = new Dictionary<string, (string Ret, List<string> Args)>();
        foreach (Match m in Regex.Matches(h, @"^WGPU_EXPORT ([^\n(]*?)\s*\b(wgpu\w+)\(([^)]*)\)\s*WGPU_FUNCTION_ATTRIBUTE;", RegexOptions.Multiline))
        {
            var a = m.Groups[3].Value.Trim();
            hFuncs[m.Groups[2].Value] = (Norm(m.Groups[1].Value), a == "void" || a == "" ? new() : a.Split(',').Select(x => Norm(x)).ToList());
        }
        foreach (var f in _g.Functions)
        {
            if (!hFuncs.TryGetValue(f.CName, out var hf)) { p.Add($"function {f.CName} missing from the header"); continue; }
            var ga = f.Args.Select(a => Norm(a.Type.C + " " + a.CName)).ToList();
            string gr = Norm(f.Ret.C);
            if (gr != hf.Ret || !ga.SequenceEqual(hf.Args))
                p.Add($"function {f.CName}:\n      generated {gr} ({string.Join(", ", ga)})\n      header    {hf.Ret} ({string.Join(", ", hf.Args)})");
        }
        foreach (var name in hFuncs.Keys.Except(_g.Functions.Select(f => f.CName))) p.Add($"header function {name} not generated");
        Compared = $"{hEnums.Count} enums, {hStructs.Count} structs, {hFuncs.Count} functions in webgpu.h";
        return p;
    }
}

// ── ABI check: clang's sizeof/offsetof of every struct vs the C# layout the generator emits ──────────────────────────

static class AbiCheck
{
    public static List<string> Run(Generator g, string includeDir)
    {
        var p = new List<string>();
        string dir = Path.Combine(Path.GetTempPath(), "wgpu_bindgen_abi");
        Directory.CreateDirectory(dir);
        var c = new StringBuilder("#include <stdio.h>\n#include <stddef.h>\n#include <webgpu/webgpu.h>\nint main(void) {\n");
        foreach (var s in g.Structs)
        {
            c.Append($"  printf(\"{s.Name} %zu %zu\", sizeof({s.Name}), _Alignof({s.Name}));\n");
            foreach (var f in s.Fields) c.Append($"  printf(\" %zu\", offsetof({s.Name}, {f.CName}));\n");
            c.Append("  printf(\"\\n\");\n");
        }
        c.Append("  return 0;\n}\n");
        File.WriteAllText(Path.Combine(dir, "abi.c"), c.ToString());
        var cc = Process.Start(new ProcessStartInfo("clang", $"-std=c11 -I \"{includeDir}\" -o \"{Path.Combine(dir, "abi")}\" \"{Path.Combine(dir, "abi.c")}\"") { RedirectStandardError = true })!;
        string err = cc.StandardError.ReadToEnd();
        cc.WaitForExit();
        if (cc.ExitCode != 0) { p.Add("clang failed: " + err); return p; }
        var run = Process.Start(new ProcessStartInfo(Path.Combine(dir, "abi")) { RedirectStandardOutput = true })!;
        var lines = run.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        run.WaitForExit();
        var byName = lines.Select(l => l.Split(' ')).ToDictionary(x => x[0], x => x.Skip(1).Select(int.Parse).ToArray());
        foreach (var s in g.Structs)
        {
            var (size, align, offs) = Generator.Layout(s);
            var want = byName[s.Name];
            var got = new[] { size, align }.Concat(offs).ToArray();
            if (!got.SequenceEqual(want)) p.Add($"{s.Name}: C# layout size/align/offsets {string.Join(" ", got)} vs clang {string.Join(" ", want)}");
        }
        Directory.Delete(dir, true);
        return p;
    }
}
