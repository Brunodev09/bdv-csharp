using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BdvEngine.Rhi.Shaders;

/// <summary>
/// [webgpu] GL GLSL (410 core / three.js style: loose uniforms, combined samplers, implicit locations) → GLSL 450 with
/// Vulkan semantics (std140 blocks in group 0, split textures/samplers in group 1, buffer textures as read-only storage
/// buffers in group 2, explicit locations, GL-in-memory vertex epilogue) + a GL 410 flavour with the SAME std140 blocks,
/// + optional SPIR-V via shaderc. See ProgramLayout.cs.
/// </summary>
public static class GlslTranslator
{
    public static TranslatedProgram Translate(string name, string vertexGlsl, string fragmentGlsl, GlslTranslateOptions? options = null)
    {
        options ??= GlslTranslateOptions.Default;
        var job = new TranslationJob(name, options);
        var prog = job.Run(vertexGlsl, fragmentGlsl);
        if (options.CompileSpirv && prog.Ok)
            CompileSpirv(prog, options.Optimize);
        return prog;
    }

    /// <summary>Compile the Vulkan flavour of <paramref name="prog"/> to SPIR-V (both stages); failures become
    /// <c>shaderc</c> Error issues. Returns true when both stages compiled.</summary>
    public static bool CompileSpirv(TranslatedProgram prog, bool optimize = true)
    {
        prog.SpirvVertex = ShadercCompiler.CompileToSpirv(prog.VulkanVertex, GlslStage.Vertex, out var lv, optimize);
        if (prog.SpirvVertex == null)
            prog.Issues.Add(new TranslationIssue(IssueSeverity.Error, "shaderc", "vertex: " + FirstLines(lv)));
        prog.SpirvFragment = ShadercCompiler.CompileToSpirv(prog.VulkanFragment, GlslStage.Fragment, out var lf, optimize);
        if (prog.SpirvFragment == null)
            prog.Issues.Add(new TranslationIssue(IssueSeverity.Error, "shaderc", "fragment: " + FirstLines(lf)));
        return prog.SpirvVertex != null && prog.SpirvFragment != null;
    }

    internal static string FirstLines(string s, int n = 4) => string.Join(" | ", s.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(n)).Trim();
}

internal sealed class GlslStageData
{
    public GlslStage Stage;
    public List<GlslTok> T = new();
    public List<GlslItem> Items = new();
    public Dictionary<string, long> ConstInts = new();
    public Dictionary<string, GlobalSampler> Samplers = new();
    public Dictionary<string, List<GlslFuncDef>> Funcs = new();
    public HashSet<int> HoistedStructItems = new();
    /// <summary>[wave 3 perf] Global const-array declarations moved into the frame block (not emitted).</summary>
    public HashSet<int> ConstUniformItems = new();
    public bool UsesSamplerless, UsesPointSize;
    public Dictionary<string, string> GlobalStructVars = new();
    public GlslFuncDef? Main;
    public string Label => Stage == GlslStage.Vertex ? "vertex" : "fragment";
}

internal sealed class GlobalSampler
{
    public string Name = "";
    public SamplerTypeInfo Info = null!;
    public int ArrayLength;              // 0 = not an array
    public List<TextureBindingInfo> Elements = new();
    /// <summary>Buffer textures (<c>samplerBuffer</c> family, <see cref="SamplerTypeInfo.IsBuffer"/>): the storage buffer
    /// binding (no <see cref="Elements"/>).</summary>
    public StorageBufferBindingInfo? Storage;
    public string TexName(int i) => ArrayLength > 0 ? $"{Name}_{i}_bdvT" : $"{Name}_bdvT";
    public string SampName(int i) => i < Elements.Count && Elements[i].SharedSampler is { } sh ? sh   // [integration] a shared engine sampler
        : ArrayLength > 0 ? $"{Name}_{i}_bdvS" : $"{Name}_bdvS";
}

internal sealed class LooseUniform
{
    public string Name = "", Type = "";
    public int ArrayLength;
    public ShaderStages Stages;
    public double[]? Default;
    public UniformFrequency Frequency;
}

internal sealed class IoVar
{
    public string Name = "", Type = "";
    public int ArrayLength;
    public int? ExplicitLocation;
    public List<string> Interp = new();   // flat / smooth / noperspective / centroid / sample
    public bool Invariant;
    public GlslDecl GlslDecl = null!;
    public int Location = -1;
    public int Locations = 1;
    public bool Dropped;                  // VS output nobody reads → private global (Vulkan flavour)
    public string FinalQuals = "";
    /// <summary>Array or matrix varying: WebGPU inter-stage variables are scalars/vectors only, so the Vulkan flavour
    /// keeps a private copy and passes one vector per location (<c>name_bdvV&lt;slot&gt;</c>).</summary>
    public bool Complex;
    public int Cols = 1;
    public string SlotType = "";

    public void Shape()
    {
        GlslTypes.TryBasic(Type, out _, out int rows, out int cols);
        Cols = cols;
        Complex = ArrayLength > 0 || cols > 1;
        SlotType = cols > 1 ? "vec" + rows : Type;
    }

    public IEnumerable<(int Slot, string Access)> Slots(string name)
    {
        for (int e = 0; e < Math.Max(1, ArrayLength); e++)
            for (int c = 0; c < Cols; c++)
                yield return (e * Cols + c, name + (ArrayLength > 0 ? $"[{e}]" : "") + (Cols > 1 ? $"[{c}]" : ""));
    }
}

internal sealed class TranslationJob
{
    private readonly string _name;
    private readonly GlslTranslateOptions _o;
    private readonly TranslatedProgram _p = new();
    private readonly GlslStageData _vs = new() { Stage = GlslStage.Vertex }, _fs = new() { Stage = GlslStage.Fragment };
    private readonly Dictionary<string, GlslStruct> _structs = new();
    private readonly Dictionary<string, string> _structSig = new();
    private readonly List<LooseUniform> _uniforms = new();
    private readonly Dictionary<string, LooseUniform> _uniformByName = new();
    private readonly List<(GlslDecl D, GlslStageData St)> _userBlocks = new();
    private readonly Dictionary<string, UniformBlockLayout> _userBlockByName = new();
    private readonly Dictionary<string, GlobalSampler> _samplerByName = new();
    private readonly List<IoVar> _vsIn = new(), _vsOut = new(), _fsIn = new(), _fsOut = new();
    private readonly List<IoVar> _addedVsOut = new();
    private readonly List<string> _hoisted = new();
    private readonly HashSet<string> _issueOnce = new();
    private readonly List<(string Name, string Type, int Cols)> _matInputs = new();
    private bool _fsWrap;
    private readonly Dictionary<string, string> _twoRow = new();
    private readonly Dictionary<string, string> _boolUniforms = new();

    /// <summary>A std140 array whose element is smaller than 16 bytes (float/int/uint/bool/vec2/...). naga 0.19 ignores the
    /// SPIR-V ArrayStride (16) of such arrays and reads them tightly packed, so the Vulkan flavour declares a 16-byte
    /// element (same bytes) and reads <c>name[i].x</c> / <c>.xy</c>.</summary>
    private sealed record PadInfo(string ElemType, string PadType, string Swz, string? Wrap, int Len, string EmitName);
    private readonly Dictionary<string, PadInfo> _padArr = new();      // global names: loose uniforms, members of instance-less user blocks
    private readonly Dictionary<string, PadInfo> _padMember = new();   // accessed after '.': uniform-struct members, instance-block members
    private readonly HashSet<string> _paddedStructs = new();
    private readonly Dictionary<string, List<GlslMember>> _userBlockMembers = new();

    private static PadInfo? Pad(string type, int len, string name, bool boolSuffix)
    {
        if (len <= 0)
            return null;
        (string? pad, string swz, string? wrap) = type switch
        {
            "float" => ("vec4", ".x", null),
            "int" => ("ivec4", ".x", null),
            "uint" => ("uvec4", ".x", null),
            "bool" => ("uvec4", ".x", "bool"),
            "vec2" => ("vec4", ".xy", null),
            "ivec2" => ("ivec4", ".xy", null),
            "uvec2" => ("uvec4", ".xy", null),
            "bvec2" => ("uvec4", ".xy", "bvec2"),
            _ => ((string?)null, "", (string?)null),
        };
        if (pad == null)
            return null;
        return new PadInfo(type, pad, swz, wrap, len, wrap != null && boolSuffix ? name + "_bdvB" : name);
    }

    private static bool Shadowed(FuncCtx? ctx, string name) => ctx != null && (ctx.Params.ContainsKey(name) || ctx.LocalNames.Contains(name));

    private static int MatchBack(List<GlslTok> t, int close)
    {
        string c = t[close].Text, o = c == "]" ? "[" : c == ")" ? "(" : "{";
        int depth = 0;
        for (int i = close; i >= 0; i--)
        {
            if (t[i].Is(c))
                depth++;
            else if (t[i].Is(o) && --depth == 0)
                return i;
        }
        return 0;
    }

    /// <summary>Type of the expression left of the '.' at <paramref name="dot"/>: a postfix chain
    /// <c>root([..])*(.member([..])*)*</c> resolved through uniforms, block instances, parameters, struct locals and struct
    /// members. "block:Name" for a user block instance; null when unknown (function results, swizzles of vectors...).</summary>
    private string? OwnerType(GlslStageData st, int dot, FuncCtx? ctx)
    {
        var t = st.T;
        var chain = new List<string>();
        int k = dot - 1;
        while (k >= 0)
        {
            if (t[k].Is("]"))
            {
                k = MatchBack(t, k) - 1;
                continue;
            }
            if (t[k].Kind != GlslTokKind.Ident)
                return null;
            chain.Add(t[k].Text);
            if (k > 0 && t[k - 1].Is("."))
            {
                k -= 2;
                continue;
            }
            break;
        }
        if (chain.Count == 0)
            return null;
        chain.Reverse();
        var root = chain[0];
        string? type = null;
        if (ctx != null && ctx.Locals.TryGetValue(root, out var lt))
            type = lt;
        else if (ctx != null && ctx.Params.TryGetValue(root, out var pp))
            type = pp.Type;
        else if (_uniformByName.TryGetValue(root, out var u))
            type = u.Type;
        else if (_p.Layout.Blocks.FirstOrDefault(b => b.UserDeclared && b.InstanceName == root) is { } ub)
            type = "block:" + ub.Name;
        else if (st.GlobalStructVars.TryGetValue(root, out var gt))
            type = gt;
        foreach (var m in chain.Skip(1))
        {
            if (type == null)
                return null;
            type = MembersOf(type)?.FirstOrDefault(x => x.Name == m)?.Type;
        }
        return type;
    }

    private IReadOnlyList<GlslMember>? MembersOf(string type) =>
        type.StartsWith("block:") ? _userBlockMembers.GetValueOrDefault(type[6..]) : _structs.TryGetValue(type, out var s) ? s.Members : null;

    /// <summary>Is <c>owner.member</c> a padded array (owner = hoisted uniform struct or a user block instance)?</summary>
    private PadInfo? MemberPad(string owner, string member)
    {
        bool rewritten = owner.StartsWith("block:") || _hoisted.Contains(owner);
        if (!rewritten)
            return null;
        var m = MembersOf(owner)?.FirstOrDefault(x => x.Name == member);
        return m == null ? null : Pad(m.Type, m.ArrayLength, m.Name, false) is { Wrap: null } pi ? pi : null;
    }

    private void PlanPadding()
    {
        foreach (var u in _uniforms.Where(u => u.ArrayLength > 0))
            if (Pad(u.Type, u.ArrayLength, u.Name, true) is { } pi)
            {
                _padArr[u.Name] = pi;
                _boolUniforms.Remove(u.Name);
            }
        void Member(string owner, GlslMember m)
        {
            if (Pad(m.Type, m.ArrayLength, m.Name, false) is not { } pi)
                return;
            if (pi.Wrap != null)
            {
                Issue(IssueSeverity.Error, "uniform-array-bool-struct", $"{owner}.{m.Name}: a bool array inside a uniform struct/block instance cannot be expressed (use int)");
                return;
            }
            _padMember[m.Name] = pi;
        }
        foreach (var sn in _hoisted)
            foreach (var m in _structs[sn].Members.Where(m => m.ArrayLength > 0))
                if (Pad(m.Type, m.ArrayLength, m.Name, false) != null)
                {
                    Member(sn, m);
                    _paddedStructs.Add(sn);
                }
        if (_padArr.Count > 0)
            Issue(IssueSeverity.Info, "uniform-array-padded", $"{string.Join(", ", _padArr.Values.Select(v => $"{v.ElemType} {v.EmitName}[{v.Len}]"))} → 16-byte elements in the Vulkan flavour (naga ignores the std140 ArrayStride)");
        foreach (var sn in _hoisted)
        {
            int end = Std140.RawEnd(_structs[sn], _structs);
            if (end % 16 != 0)
                Issue(IssueSeverity.Info, "struct-padded", $"struct {sn}: {(16 - end % 16) / 4} trailing float(s) in the Vulkan flavour (naga sizes structs by their members)");
        }
        foreach (var b in _p.Layout.Blocks.Where(b => b.UserDeclared))
            foreach (var m in _userBlockMembers.GetValueOrDefault(b.Name) ?? new List<GlslMember>())
            {
                if (b.InstanceName == null)
                {
                    if (Pad(m.Type, m.ArrayLength, m.Name, true) is { } pi)
                        _padArr[m.Name] = pi;
                }
                else
                    Member(b.Name, m);
            }
    }

    public TranslationJob(string name, GlslTranslateOptions o)
    {
        _name = name;
        _o = o;
        _p.Name = name;
    }

    private void Issue(IssueSeverity s, string code, string msg) => _p.Issues.Add(new TranslationIssue(s, code, msg));
    private void IssueOnce(IssueSeverity s, string code, string msg)
    {
        if (_issueOnce.Add(code + "|" + msg))
            Issue(s, code, msg);
    }
    private UniformFrequency Classify(string n) => (_o.Classify ?? UniformClassifier.Default)(n);

    public TranslatedProgram Run(string vsSrc, string fsSrc)
    {
        (vsSrc, fsSrc) = PointSprites(vsSrc, fsSrc);
        if (!Load(_vs, vsSrc) | !Load(_fs, fsSrc))
            return _p;
        foreach (var st in new[] { _vs, _fs })
            CollectConstsAndStructs(st);
        foreach (var st in new[] { _vs, _fs })
            CollectUniforms(st);
        if (_o.ConstArraysAsUniforms)
            ConstArraysToUniforms();   // [wave 3 perf]
        foreach (var st in new[] { _vs, _fs })
            CollectFunctions(st);
        CollectInterface();
        BuildBlocks();
        if (_o.TwoRowMatricesAsVec4)
            CheckTwoRowMatrices();
        foreach (var u in _uniforms.Where(u => u.Type is "bool" or "bvec2" or "bvec3" or "bvec4"))
            _boolUniforms[u.Name] = u.Type;
        if (_o.PadSmallArrays)
            PlanPadding();
        BuildTextures();
        AssignLocations();
        if (!_p.Ok)
            return _p;
        _p.VulkanVertex = Emit(_vs, vulkan: true);
        _p.VulkanFragment = Emit(_fs, vulkan: true);
        _p.GlVertex = Emit(_vs, vulkan: false);
        _p.GlFragment = Emit(_fs, vulkan: false);
        return _p;
    }

    /// <summary>[wave 2] Point sprites (WebGPU points are 1 px): a vertex stage writing <c>gl_PointSize</c> gets a uniform
    /// <c>bdv_pointViewport</c> (the viewport in pixels, set by the context; 0 = not drawing sprites) and, in the Vulkan
    /// flavour's epilogue, expands each point into a screen-aligned quad of that many pixels when the draw is instanced 6
    /// vertices × N points (RhiGl draws GL_POINTS that way: every vertex attribute steps per instance). A fragment stage
    /// reading <c>gl_PointCoord</c> reads the varying <c>bdv_pointCoord</c> instead (GL's upper-left origin).</summary>
    private (string vs, string fs) PointSprites(string vs, string fs)
    {
        if (!vs.Contains("gl_PointSize", StringComparison.Ordinal))
            return (vs, fs);
        bool coord = fs.Contains("gl_PointCoord", StringComparison.Ordinal);
        _pointSprites = true;
        _pointCoord = coord;
        vs = AfterVersion(vs, "uniform vec2 bdv_pointViewport;\n" + (coord ? "out vec2 bdv_pointCoord;\n" : ""));
        if (coord)
            fs = AfterVersion(fs.Replace("gl_PointCoord", "bdv_pointCoord", StringComparison.Ordinal), "in vec2 bdv_pointCoord;\n");
        Issue(IssueSeverity.Info, "point-sprite", "gl_PointSize: points drawn as quads (bdv_pointViewport)" + (coord ? ", gl_PointCoord → bdv_pointCoord" : ""));
        return (vs, fs);
    }
    private bool _pointSprites, _pointCoord;

    private static string AfterVersion(string src, string decl)
    {
        int v = src.IndexOf("#version", StringComparison.Ordinal);
        if (v < 0)
            return decl + src;
        int eol = src.IndexOf('\n', v);
        return eol < 0 ? src + "\n" + decl : src[..(eol + 1)] + decl + src[(eol + 1)..];
    }

    // ───────────────────────────── load ─────────────────────────────

    private bool Load(GlslStageData st, string src)
    {
        var pp = ShadercCompiler.Preprocess(src, st.Stage, out var log);
        if (pp == null)
        {
            Issue(IssueSeverity.Error, "preprocess", $"{st.Label}: {GlslTranslator.FirstLines(log)}");
            return false;
        }
        st.T = GlslLexer.Lex(pp);
        var errs = new List<string>();
        st.Items = GlslParser.Parse(st.T, errs);
        foreach (var e in errs)
            Issue(IssueSeverity.Error, "parse", $"{st.Label}: {e}");
        return errs.Count == 0;
    }

    // ───────────────────────────── analysis ─────────────────────────────

    private void CollectConstsAndStructs(GlslStageData st)
    {
        var t = st.T;
        for (int ii = 0; ii < st.Items.Count; ii++)
        {
            var it = st.Items[ii];
            if (it.Kind != GlslItemKind.GlslDecl)
                continue;
            var d = it.D!;
            // [wave 2] a big global const array: glslang → SPIR-V → naga copies it into function memory on every invocation
            // that indexes it dynamically (three's DFG_LUT[256]: a full-screen pass 12 → 263 ms) — say so
            if (d.Has("const") && !d.Has("uniform"))
                foreach (var v in d.Vars)
                {
                    long n = 1;
                    foreach (var (ds, de) in v.Dims.Concat(d.TypeDims))
                        n *= ds == de && v.InitStart >= 0 ? CountInitElems(st, v) : TryEvalInt(st, ds, de, out var k) && k > 0 ? k : 1;
                    if ((v.Dims.Count > 0 || d.TypeDims.Count > 0) && n >= 64)
                        IssueOnce(IssueSeverity.Warning, "const-array", $"{st.Label}: const array '{v.Name}' ({n} elements) is copied per invocation on WebGPU when indexed dynamically (naga): use a uniform array or a texture lookup in hot shaders");
                }
            if (d.Has("const") && d.TypeName is "int" or "uint" && d.TypeDims.Count == 0)
                foreach (var v in d.Vars)
                    if (v.Dims.Count == 0 && v.InitStart >= 0 && TryEvalInt(st, v.InitStart, v.InitEnd, out var n))
                        st.ConstInts[v.Name] = n;
            if (!d.Has("uniform") && d.TypeName != null)
                foreach (var v in d.Vars)
                    st.GlobalStructVars[v.Name] = d.TypeName;
            if (d.IsStructDef && d.StructName != null)
            {
                var errs = new List<string>();
                var members = new List<GlslMember>();
                foreach (var md in GlslParser.ParseMembers(t, d.BodyStart, d.BodyEnd, errs))
                {
                    if (md.IsStructDef)
                    {
                        errs.Add($"nested struct definition in '{d.StructName}'");
                        continue;
                    }
                    foreach (var v in md.Vars)
                        members.Add(new GlslMember(md.TypeName ?? "?", v.Name, ArrayLen(st, md, v)));
                }
                foreach (var e in errs)
                    Issue(IssueSeverity.Error, "parse", $"{st.Label}: {e}");
                var sig = string.Join(";", members.Select(m => $"{m.Type} {m.Name}[{m.ArrayLength}]"));
                if (_structSig.TryGetValue(d.StructName, out var prev))
                {
                    if (prev != sig)
                        Issue(IssueSeverity.Error, "struct-mismatch", $"struct {d.StructName} differs between stages");
                }
                else
                {
                    _structSig[d.StructName] = sig;
                    _structs[d.StructName] = new GlslStruct(d.StructName, members);
                }
            }
        }
    }

    /// <summary>[wave 3 perf] <see cref="GlslTranslateOptions.ConstArraysAsUniforms"/>: a global <c>const</c> array of scalars /
    /// vectors / matrices that the code only ever reads as <c>name[i]</c>, with at least one index that is not a constant,
    /// becomes a uniform array in the frame block whose initializer is its default value (both flavours; the program writes
    /// the defaults into its block once). glslang → SPIR-V → naga materialises such an array in function memory at every
    /// dynamic access (Netherreign's and NovaRoma's terrain splat / palette tables: the 1280×720 main pass took 20+ ms of GPU
    /// instead of ~2); a uniform array is read in place. Same values, same results.</summary>
    private void ConstArraysToUniforms()
    {
        var found = new Dictionary<string, List<(GlslStageData St, int Item, GlslDecl D, GlslDeclarator V, int Len)>>();
        foreach (var st in new[] { _vs, _fs })
            for (int ii = 0; ii < st.Items.Count; ii++)
            {
                var it = st.Items[ii];
                if (it.Kind != GlslItemKind.GlslDecl)
                    continue;
                var d = it.D!;
                if (!d.Has("const") || d.Has("uniform") || d.IsBlock || d.IsStructDef || d.TypeName == null || d.Vars.Count != 1)
                    continue;
                if (!GlslTypes.TryBasic(d.TypeName, out var bt, out _, out _) || bt is GlslBaseType.Bool or GlslBaseType.Struct)
                    continue;
                var v = d.Vars[0];
                if (v.InitStart < 0 || v.Dims.Count + d.TypeDims.Count != 1)
                    continue;
                if (_uniformByName.ContainsKey(v.Name) || _samplerByName.ContainsKey(v.Name))
                    continue;
                var (ds, de) = v.Dims.Count > 0 ? v.Dims[0] : d.TypeDims[0];
                int len = ds == de ? CountInitElems(st, v) : TryEvalInt(st, ds, de, out var n) ? (int)n : 0;
                if (len <= 1)
                    continue;
                if (!found.TryGetValue(v.Name, out var l))
                    found[v.Name] = l = new();
                l.Add((st, ii, d, v, len));
            }
        foreach (var (name, decls) in found)
        {
            if (decls.Count != decls.Select(x => x.St).Distinct().Count())
                continue;   // declared twice in a stage (scoped elsewhere?)
            var type = decls[0].D.TypeName!;
            if (decls.Any(x => x.D.TypeName != type || x.Len != decls[0].Len))
                continue;
            // every other mention must read an element (name[...]), not declare a local of that name or use the whole array
            bool ok = true, dynamic = false;
            foreach (var st in new[] { _vs, _fs })
            {
                var t = st.T;
                var own = decls.FirstOrDefault(x => x.St == st);
                for (int i = 0; i < t.Count && ok; i++)
                {
                    if (t[i].Kind != GlslTokKind.Ident || t[i].Text != name || (own.D != null && i == own.V.NameTok))
                        continue;
                    if (i > 0 && (t[i - 1].Is(".") || (t[i - 1].Kind == GlslTokKind.Ident && (GlslTypes.TryBasic(t[i - 1].Text, out _, out _, out _) || _structs.ContainsKey(t[i - 1].Text)))))
                    {
                        ok = false;
                        break;
                    }
                    if (i + 1 >= t.Count || !t[i + 1].Is("["))
                    {
                        ok = false;
                        break;
                    }
                    int c = GlslParser.Match(t, i + 1);
                    if (c <= i + 2 || !TryEvalInt(st, i + 2, c, out _))
                        dynamic = true;
                }
            }
            if (!ok || !dynamic)
                continue;
            double[]? def = null;
            bool same = true;
            foreach (var x in decls)
            {
                int issues = _p.Issues.Count;
                var dv = EvalDefault(x.St, type, x.Len, x.V);
                if (dv == null)
                {
                    _p.Issues.RemoveRange(issues, _p.Issues.Count - issues);
                    same = false;
                    break;
                }
                if (def == null)
                    def = dv;
                else if (!def.SequenceEqual(dv))
                {
                    same = false;
                    break;
                }
            }
            GlslTypes.TryBasic(type, out _, out int rows, out int cols);
            if (!same || def == null || def.Length != decls[0].Len * rows * cols)
                continue;
            var stages = ShaderStages.None;
            foreach (var x in decls)
            {
                x.St.ConstUniformItems.Add(x.Item);
                stages |= x.St.Stage == GlslStage.Vertex ? ShaderStages.Vertex : ShaderStages.Fragment;
            }
            var u = new LooseUniform { Name = name, Type = type, ArrayLength = decls[0].Len, Stages = stages, Frequency = UniformFrequency.Frame, Default = def };
            _uniforms.Add(u);
            _uniformByName[name] = u;
            _p.Issues.RemoveAll(i => i.Code == "const-array" && i.Message.Contains($"'{name}'", StringComparison.Ordinal));
            Issue(IssueSeverity.Info, "const-array-uniform", $"const {type} {name}[{decls[0].Len}] (indexed dynamically) → a frame-block uniform with its values as defaults");
        }
    }

    private int ArrayLen(GlslStageData st, GlslDecl d, GlslDeclarator v)
    {
        var dims = d.TypeDims.Concat(v.Dims).ToList();
        if (dims.Count == 0)
            return 0;
        if (dims.Count > 1)
        {
            Issue(IssueSeverity.Error, "multidim-array", $"{st.Label}: '{v.Name}' is a multi-dimensional array");
            return 1;
        }
        var (s, e) = dims[0];
        if (s == e)
        {
            if (v.InitStart >= 0)
                return CountInitElems(st, v);
            Issue(IssueSeverity.Error, "unsized-array", $"{st.Label}: '{v.Name}' has no size");
            return 1;
        }
        if (TryEvalInt(st, s, e, out var n))
            return (int)n;
        Issue(IssueSeverity.Error, "array-size", $"{st.Label}: cannot evaluate the size of '{v.Name}'");
        return 1;
    }

    private int CountInitElems(GlslStageData st, GlslDeclarator v)
    {
        // T[](a, b, c): count top-level commas inside the outer parentheses
        var t = st.T;
        for (int i = v.InitStart; i < v.InitEnd; i++)
            if (t[i].Is("("))
            {
                int c = GlslParser.Match(t, i), depth = 0, n = 1;
                for (int k = i + 1; k < c; k++)
                {
                    if (t[k].Is("(") || t[k].Is("[") || t[k].Is("{"))
                        depth++;
                    else if (t[k].Is(")") || t[k].Is("]") || t[k].Is("}"))
                        depth--;
                    else if (t[k].Is(",") && depth == 0)
                        n++;
                }
                return n;
            }
        return 1;
    }

    private void CollectUniforms(GlslStageData st)
    {
        var stage = st.Stage == GlslStage.Vertex ? ShaderStages.Vertex : ShaderStages.Fragment;
        foreach (var it in st.Items)
        {
            if (it.Kind != GlslItemKind.GlslDecl || !it.D!.Has("uniform"))
                continue;
            var d = it.D;
            if (d.IsBlock)
            {
                if (d.Vars.Count > 0 && d.Vars[0].Dims.Count > 0)
                    Issue(IssueSeverity.Error, "block-array", $"{st.Label}: uniform block {d.BlockName} is an array");
                _userBlocks.Add((d, st));
                continue;
            }
            var type = d.TypeName ?? "";
            if (GlslTypes.IsAnySampler(type))
            {
                var info = GlslTypes.Sampler(type);
                foreach (var v in d.Vars)
                {
                    if (info == null)
                    {
                        Issue(IssueSeverity.Error, "sampler-unsupported", $"{st.Label}: '{type} {v.Name}' has no WebGPU equivalent");
                        continue;
                    }
                    int len = ArrayLen(st, d, v);
                    if (info.IsBuffer && len > 0)
                    {
                        Issue(IssueSeverity.Error, "buffer-array", $"{st.Label}: '{type} {v.Name}[{len}]': arrays of buffer textures are not supported");
                        continue;
                    }
                    var gs = new GlobalSampler { Name = v.Name, Info = info, ArrayLength = len };
                    st.Samplers[v.Name] = gs;
                    if (_samplerByName.TryGetValue(v.Name, out var other))
                    {
                        if (other.Info.GlslType != type || other.ArrayLength != len)
                        {
                            Issue(IssueSeverity.Error, "uniform-type-mismatch", $"sampler {v.Name} differs between stages");
                            continue;
                        }
                        gs.Elements = other.Elements;
                        foreach (var e in gs.Elements)
                            e.Stages |= stage;
                        gs.Storage = other.Storage;
                        if (gs.Storage != null)
                            gs.Storage.Stages |= stage;
                    }
                    else
                        _samplerByName[v.Name] = gs;
                    if (info.IsBuffer)
                    {
                        // GL buffer texture → read-only storage buffer of texels (binding assigned in BuildTextures)
                        GlslTypes.TryBasic(info.BufferElement!, out var ebt, out _, out _);
                        gs.Storage ??= new StorageBufferBindingInfo { Name = v.Name, GlslType = type, ElementType = info.BufferElement!, BaseType = ebt, Stages = stage };
                        continue;
                    }
                    if (gs.Elements.Count == 0)
                        for (int i = 0; i < Math.Max(1, len); i++)
                            gs.Elements.Add(new TextureBindingInfo { Name = len > 0 ? $"{v.Name}[{i}]" : v.Name, GlslType = type, Dim = info.Dim, Stages = stage });
                }
                continue;
            }
            if (!GlslTypes.TryBasic(type, out _, out _, out _) && !_structs.ContainsKey(type))
            {
                Issue(IssueSeverity.Error, "unknown-type", $"{st.Label}: uniform type '{type}'");
                continue;
            }
            if (_structs.TryGetValue(type, out var sdef) && StructHasSampler(sdef))
            {
                Issue(IssueSeverity.Error, "sampler-in-struct", $"{st.Label}: uniform struct {type} contains a sampler");
                continue;
            }
            foreach (var v in d.Vars)
            {
                int len = ArrayLen(st, d, v);
                if (_uniformByName.TryGetValue(v.Name, out var u))
                {
                    if (u.Type != type || u.ArrayLength != len)
                        Issue(IssueSeverity.Error, "uniform-type-mismatch", $"uniform {v.Name}: {u.Type}[{u.ArrayLength}] vs {type}[{len}]");
                    u.Stages |= stage;
                    if (u.Default == null && v.InitStart >= 0)
                        u.Default = EvalDefault(st, type, len, v);
                    continue;
                }
                u = new LooseUniform { Name = v.Name, Type = type, ArrayLength = len, Stages = stage, Frequency = Classify(v.Name) };
                if (v.InitStart >= 0)
                    u.Default = EvalDefault(st, type, len, v);
                _uniforms.Add(u);
                _uniformByName[v.Name] = u;
            }
        }
    }

    private bool StructHasSampler(GlslStruct s, int depth = 0) =>
        depth < 8 && s.Members.Any(m => GlslTypes.IsAnySampler(m.Type) || (_structs.TryGetValue(m.Type, out var n) && StructHasSampler(n, depth + 1)));

    private void CollectFunctions(GlslStageData st)
    {
        foreach (var it in st.Items)
        {
            if (it.Kind != GlslItemKind.Function)
                continue;
            var f = it.F!;
            if (!st.Funcs.TryGetValue(f.Name, out var l))
                st.Funcs[f.Name] = l = new List<GlslFuncDef>();
            l.Add(f);
            if (f.Name == "main" && !f.IsPrototype)
                st.Main = f;
            foreach (var p in f.Params)
            {
                if (GlslTypes.Sampler(p.Type) != null && p.HasDims && _o.SamplerParams != SamplerParamMode.Combined)
                    Issue(IssueSeverity.Error, "sampler-array-param", $"{st.Label}: {f.Name}() takes a sampler array");
                // a buffer texture parameter only works when the function is specialised per global buffer (it reads the
                // global storage buffer directly); Split/Combined would need storage buffers as function arguments
                if (GlslTypes.Sampler(p.Type) is { IsBuffer: true } && _o.SamplerParams != SamplerParamMode.Specialize && !f.IsPrototype)
                    Issue(IssueSeverity.Error, "buffer-param", $"{st.Label}: {f.Name}() takes a {p.Type}: buffer textures passed to functions need SamplerParamMode.Specialize");
            }
        }
        if (st.Main == null)
            Issue(IssueSeverity.Error, "no-main", $"{st.Label}: no main()");
    }

    private void CollectInterface()
    {
        foreach (var st in new[] { _vs, _fs })
            foreach (var it in st.Items)
            {
                if (it.Kind != GlslItemKind.GlslDecl)
                    continue;
                var d = it.D!;
                if (d.Has("uniform") || d.IsQualifierOnly || d.IsPrecisionStmt)
                    continue;
                bool isIn = d.Has("in") || d.Has("attribute") || (d.Has("varying") && st.Stage == GlslStage.Fragment);
                bool isOut = d.Has("out") || (d.Has("varying") && st.Stage == GlslStage.Vertex);
                if (!isIn && !isOut)
                    continue;
                if (d.IsBlock)
                {
                    Issue(IssueSeverity.Error, "interface-block", $"{st.Label}: interface block {d.BlockName} is not supported");
                    continue;
                }
                foreach (var v in d.Vars)
                {
                    var io = new IoVar { Name = v.Name, Type = d.TypeName ?? "?", ArrayLength = ArrayLen(st, d, v), ExplicitLocation = d.LayoutInt("location"), GlslDecl = d };
                    io.Interp.AddRange(d.Quals.Where(q => GlslTypes.InterpQualifiers.Contains(q)));
                    io.Invariant = d.Has("invariant");
                    if (!GlslTypes.TryBasic(io.Type, out _, out _, out int cols))
                    {
                        Issue(IssueSeverity.Error, "interface-type", $"{st.Label}: '{io.Type} {io.Name}' (struct/opaque interface variables are not supported)");
                        continue;
                    }
                    io.Locations = cols * Math.Max(1, io.ArrayLength);
                    (st.Stage == GlslStage.Vertex ? (isIn ? _vsIn : _vsOut) : (isIn ? _fsIn : _fsOut)).Add(io);
                }
            }
    }

    // ───────────────────────────── layout ─────────────────────────────

    private void BuildBlocks()
    {
        var defaults = _uniforms.Where(u => u.Default != null).ToDictionary(u => u.Name, u => u.Default!);
        foreach (var f in new[] { UniformFrequency.Frame, UniformFrequency.Material, UniformFrequency.Object })
        {
            var us = _uniforms.Where(u => u.Frequency == f).ToList();
            if (us.Count == 0)
                continue;
            var b = new UniformBlockLayout { Name = "Bdv" + f, Binding = _p.Layout.Blocks.Count, Frequency = f, Stages = ShaderStages.Vertex | ShaderStages.Fragment };
            Std140.Layout(b, us.Select(u => new GlslMember(u.Type, u.Name, u.ArrayLength)).ToList(), _structs, defaults);
            _p.Layout.Blocks.Add(b);
        }
        foreach (var (d, st) in _userBlocks)
        {
            var stage = st.Stage == GlslStage.Vertex ? ShaderStages.Vertex : ShaderStages.Fragment;
            var errs = new List<string>();
            var members = new List<GlslMember>();
            foreach (var md in GlslParser.ParseMembers(st.T, d.BodyStart, d.BodyEnd, errs))
                foreach (var v in md.Vars)
                    members.Add(new GlslMember(md.TypeName ?? "?", v.Name, ArrayLen(st, md, v)));
            foreach (var e in errs)
                Issue(IssueSeverity.Error, "parse", $"{st.Label}: {e}");
            if (members.Any(m => !GlslTypes.TryBasic(m.Type, out _, out _, out _) && !_structs.ContainsKey(m.Type)))
            {
                Issue(IssueSeverity.Error, "unknown-type", $"uniform block {d.BlockName} has a member of unknown type");
                continue;
            }
            var name = d.BlockName!;
            _userBlockMembers.TryAdd(name, members);
            if (_userBlockByName.TryGetValue(name, out var existing))
            {
                var tmp = new UniformBlockLayout();
                Std140.Layout(tmp, members, _structs);
                if (tmp.Fields.Count != existing.Fields.Count || tmp.Fields.Zip(existing.Fields).Any(z => z.First.Name != z.Second.Name || z.First.Offset != z.Second.Offset))
                    Issue(IssueSeverity.Error, "block-mismatch", $"uniform block {name} differs between stages");
                existing.Stages |= stage;
                continue;
            }
            if (d.Layout.Any(l => l.Key is "row_major" or "packed" or "shared" or "std430"))
                Issue(IssueSeverity.Warning, "block-layout", $"uniform block {name}: layout({string.Join(",", d.Layout.Select(l => l.Key))}) replaced by std140");
            var b = new UniformBlockLayout
            {
                Name = name,
                Binding = _p.Layout.Blocks.Count,
                Frequency = Classify(name),
                UserDeclared = true,
                InstanceName = d.Vars.Count > 0 ? d.Vars[0].Name : null,
                Stages = stage,
            };
            Std140.Layout(b, members, _structs);
            _p.Layout.Blocks.Add(b);
            _userBlockByName[name] = b;
        }
        // structs used by any block → hoisted to the top of both stages, dependencies first
        var need = new List<string>();
        void Visit(string type, int depth)
        {
            if (depth > 16 || !_structs.TryGetValue(type, out var s) || need.Contains(type))
                return;
            foreach (var m in s.Members)
                Visit(m.Type, depth + 1);
            need.Add(type);
        }
        foreach (var u in _uniforms)
            Visit(u.Type, 0);
        foreach (var (d, st) in _userBlocks)
            foreach (var md in GlslParser.ParseMembers(st.T, d.BodyStart, d.BodyEnd, new List<string>()))
                if (md.TypeName != null)
                    Visit(md.TypeName, 0);
        _hoisted.AddRange(need);
        foreach (var st in new[] { _vs, _fs })
            for (int i = 0; i < st.Items.Count; i++)
                if (st.Items[i].D is { IsStructDef: true, StructName: { } sn } && need.Contains(sn))
                    st.HoistedStructItems.Add(i);
    }

    /// <summary>naga 0.19 cannot express a std140 matrix with 2 rows (column stride 16 ≠ WGSL's 8). A loose uniform
    /// <c>matCx2 m</c> becomes <c>vec4 m_bdvM[C]</c> in the Vulkan flavour (same bytes; vec4 because naga also ignores the
    /// 16-byte stride of vec2 arrays) and every use reads <c>matCx2(m_bdvM[0].xy, ...)</c>; arrays / struct members /
    /// user-block members of such types are reported.</summary>
    private void CheckTwoRowMatrices()
    {
        static bool TwoRow(string t) => GlslTypes.TryBasic(t, out _, out int rows, out int cols) && cols > 1 && rows == 2;
        foreach (var u in _uniforms.Where(u => TwoRow(u.Type)))
        {
            if (u.ArrayLength > 0)
                Issue(IssueSeverity.Error, "matrix-2row", $"uniform {u.Type} {u.Name}[{u.ArrayLength}]: arrays of 2-row matrices cannot be expressed for naga (use vec4 pairs)");
            else
            {
                _twoRow[u.Name] = u.Type;
                Issue(IssueSeverity.Info, "matrix-2row", $"uniform {u.Type} {u.Name} → vec4 {u.Name}_bdvM[] in the Vulkan flavour (same std140 bytes)");
            }
        }
        foreach (var sn in _hoisted)
            foreach (var m in _structs[sn].Members.Where(m => TwoRow(m.Type)))
                Issue(IssueSeverity.Error, "matrix-2row", $"struct {sn}.{m.Name} is a {m.Type}: 2-row matrices in uniform structs cannot be expressed for naga");
        foreach (var b in _p.Layout.Blocks.Where(b => b.UserDeclared))
            foreach (var f in b.Fields.Where(f => f.Columns > 1 && f.Components == 2))
                Issue(IssueSeverity.Error, "matrix-2row", $"uniform block {b.Name}.{f.Name} is a {f.GlslType}: 2-row matrices cannot be expressed for naga");
    }

    /// <summary>[integration] The shared sampler an engine frame texture is read through (<see cref="GlslTranslateOptions.SharedEngineSamplers"/>),
    /// or null: <c>bdv_sampNearest</c> for the depth maps (shadow box, spot array, cascades, point cubes: clamp + nearest,
    /// what their textures specify), <c>bdv_sampLinear</c> for the probe, the BRDF table and the scene colour (clamp +
    /// trilinear).</summary>
    public static string? EngineSamplerClass(string name) => name switch
    {
        "u_shadowMap" or "u_shadowSpots" or "u_shadowCascades" or "u_shadowPointMap" => "bdv_sampNearest",
        "u_envMap" or "u_brdfLut" or "u_sceneColor" or "u_volFog" or "u_bounce" => "bdv_sampLinear",   // [wyrdmark-post] u_volFog
        _ => null,
    };

    private void BuildTextures()
    {
        int j = 0;
        bool share = _o.SharedEngineSamplers && _o.CompileSpirv;
        var shared = new Dictionary<string, SharedSamplerInfo>(StringComparer.Ordinal);
        // VS samplers first, then FS-only ones (dictionary keeps first-insertion order of _samplerByName)
        foreach (var gs in _samplerByName.Values)
            foreach (var e in gs.Elements)   // buffer textures have no elements (storage buffers, below)
            {
                var info = gs.Info;
                TextureSampleKind? kind = _o.TextureKind?.Invoke(e.Name, info.GlslType);
                if (kind == null)
                {
                    kind = info.DefaultKind;
                    // [phase B] a plain sampler named like a depth / shadow map reads a depth texture: unfilterable (WebGPU binds
                    // depth formats only to depth / unfilterable-float slots)
                    if (!info.Shadow && kind == TextureSampleKind.Float && (e.Name.Contains("shadow", StringComparison.OrdinalIgnoreCase) || e.Name.Contains("depth", StringComparison.OrdinalIgnoreCase)))
                        kind = TextureSampleKind.UnfilterableFloat;
                }
                if (kind == TextureSampleKind.Depth && !info.Shadow)
                {
                    Issue(IssueSeverity.Warning, "texture-kind", $"{e.Name}: Depth needs a *Shadow sampler; using UnfilterableFloat");
                    kind = TextureSampleKind.UnfilterableFloat;
                }
                if (info.Shadow && kind != TextureSampleKind.Depth)
                {
                    Issue(IssueSeverity.Warning, "texture-kind", $"{e.Name}: a {info.GlslType} is always Depth");
                    kind = TextureSampleKind.Depth;
                }
                e.SampleKind = kind.Value;
                e.Comparison = info.Shadow;
                // [integration] an engine frame texture of a compatible kind reads a shared sampler: one binding for the texture only
                string? cls = share && !info.Shadow && gs.ArrayLength == 0 ? EngineSamplerClass(e.Name) : null;
                if (cls != null && (cls == "bdv_sampLinear") != (e.SampleKind == TextureSampleKind.Float))
                    cls = null;
                e.SharedSampler = cls;
                if (cls != null)
                {
                    if (!shared.TryGetValue(cls, out var si))
                        shared[cls] = si = new SharedSamplerInfo { Name = cls, Filtering = cls == "bdv_sampLinear" };
                    si.Stages |= e.Stages;
                    e.TextureBinding = j++;
                }
                else
                {
                    e.TextureBinding = j++;
                    e.SamplerBinding = j++;
                }
                _p.Layout.Textures.Add(e);
            }
        foreach (var si in shared.Values)
        {
            si.Binding = j++;
            _p.Layout.SharedSamplers.Add(si);
        }
        foreach (var e in _p.Layout.Textures)
            if (e.SharedSampler is { } sn)
                e.SamplerBinding = shared[sn].Binding;
        // [phase B] blocks: one bind group per frequency (ProgramLayout); bindings count up within each group, and the
        // material group's textures follow its blocks
        int[] next = new int[3];
        foreach (var b in _p.Layout.Blocks)
        {
            b.Group = ProgramLayout.GroupOf(b.Frequency);
            b.Binding = next[b.Group]++;
        }
        int matBlocks = next[ProgramLayout.MaterialGroup];
        foreach (var t in _p.Layout.Textures)
        {
            t.TextureBinding += matBlocks;
            t.SamplerBinding += matBlocks;
        }
        foreach (var si in _p.Layout.SharedSamplers)
            si.Binding += matBlocks;
        // buffer textures: group 3, binding k; on GL the texture unit after the program's textures
        int k = 0;
        foreach (var gs in _samplerByName.Values)
        {
            if (gs.Storage == null)
                continue;
            gs.Storage.Binding = k;
            gs.Storage.GlTextureUnit = _p.Layout.Textures.Count + k;
            k++;
            _p.Layout.StorageBuffers.Add(gs.Storage);
        }
    }

    private void AssignLocations()
    {
        // vertex inputs: explicit locations kept, the rest fill free slots in declaration order
        var used = new bool[256];
        foreach (var v in _vsIn.Where(v => v.ExplicitLocation != null))
        {
            v.Location = v.ExplicitLocation!.Value;
            Mark(used, v);
        }
        foreach (var v in _vsIn.Where(v => v.ExplicitLocation == null))
        {
            v.Location = Free(used, v.Locations);
            Mark(used, v);
        }
        foreach (var v in _vsIn.OrderBy(v => v.Location))
        {
            GlslTypes.TryBasic(v.Type, out var bt, out int rows, out _);
            _p.Layout.VertexInputs.Add(new VertexInputInfo { Name = v.Name, Location = v.Location, GlslType = v.Type, BaseType = bt, Components = rows, Locations = v.Locations });
        }

        // varyings: matched by name; FS-read ones first (VS order), FS-only ones after; unread VS outputs dropped
        var vsOut = _vsOut.ToDictionary(v => v.Name);
        var fsIn = _fsIn.ToDictionary(v => v.Name);
        var pairs = new List<(IoVar? Vs, IoVar Fs)>();
        foreach (var v in _vsOut)
            if (fsIn.TryGetValue(v.Name, out var f))
                pairs.Add((v, f));
        foreach (var f in _fsIn)
            if (!vsOut.ContainsKey(f.Name))
                pairs.Add((null, f));
        foreach (var v in _vsOut.Where(v => !fsIn.ContainsKey(v.Name)))
        {
            if (_o.DropUnusedVaryings)
            {
                v.Dropped = true;
                Issue(IssueSeverity.Info, "varying-unused", $"VS output {v.Name} is not read by the fragment stage (private global in the Vulkan flavour)");
            }
        }
        used = new bool[256];
        foreach (var (vs, fs) in pairs)
        {
            int? ex = fs.ExplicitLocation ?? vs?.ExplicitLocation;
            if (ex != null)
            {
                fs.Location = ex.Value;
                Mark(used, fs);
            }
        }
        foreach (var (vs, fs) in pairs)
        {
            if (vs != null && (vs.Type != fs.Type || vs.ArrayLength != fs.ArrayLength))
                Issue(IssueSeverity.Error, "varying-type-mismatch", $"varying {fs.Name}: {vs.Type}[{vs.ArrayLength}] vs {fs.Type}[{fs.ArrayLength}]");
            if (fs.Location < 0)
            {
                fs.Location = Free(used, fs.Locations);
                Mark(used, fs);
            }
            // interpolation: the fragment stage decides (GLSL 4.3+), both stages get the same qualifiers
            var interp = fs.Interp.Count > 0 ? fs.Interp : vs?.Interp ?? new List<string>();
            if (vs != null && fs.Interp.Count > 0 && vs.Interp.Count > 0 && !vs.Interp.SequenceEqual(fs.Interp))
                Issue(IssueSeverity.Info, "interp-mismatch", $"varying {fs.Name}: '{string.Join(" ", vs.Interp)}' vs '{string.Join(" ", fs.Interp)}' (fragment wins)");
            interp = interp.ToList();
            if (GlslTypes.IsIntegral(fs.Type) && !interp.Contains("flat"))
            {
                interp.RemoveAll(q => q is "smooth" or "noperspective");
                interp.Insert(0, "flat");
                Issue(IssueSeverity.Warning, "flat-added", $"integer varying {fs.Name} made flat");
            }
            fs.FinalQuals = string.Join(" ", interp);
            if (vs != null)
            {
                vs.Location = fs.Location;
                vs.FinalQuals = fs.FinalQuals;
            }
            else
            {
                var add = new IoVar { Name = fs.Name, Type = fs.Type, ArrayLength = fs.ArrayLength, Location = fs.Location, Locations = fs.Locations, FinalQuals = fs.FinalQuals, GlslDecl = fs.GlslDecl };
                _addedVsOut.Add(add);
                Issue(IssueSeverity.Warning, "varying-unwritten", $"FS input {fs.Name} has no VS output; the vertex stage writes 0");
            }
            _p.Layout.Varyings.Add(new InterfaceVar { Name = fs.Name, Location = fs.Location, GlslType = fs.Type, Locations = fs.Locations, Qualifiers = fs.FinalQuals });
        }
        if (!_o.DropUnusedVaryings)
            foreach (var v in _vsOut.Where(v => !fsIn.ContainsKey(v.Name)))
            {
                v.Location = v.ExplicitLocation ?? Free(used, v.Locations);
                Mark(used, v);
                var q = v.Interp.ToList();
                if (GlslTypes.IsIntegral(v.Type) && !q.Contains("flat"))
                {
                    q.RemoveAll(z => z is "smooth" or "noperspective");
                    q.Insert(0, "flat");
                }
                v.FinalQuals = string.Join(" ", q);
            }
        _p.Layout.Varyings.Sort((a, b) => a.Location.CompareTo(b.Location));
        foreach (var v in _vsOut.Concat(_fsIn).Concat(_addedVsOut))
            v.Shape();
        _fsWrap = _fsIn.Any(v => v.Complex && v.Location >= 0);

        used = new bool[256];
        foreach (var v in _fsOut.Where(v => v.ExplicitLocation != null))
        {
            v.Location = v.ExplicitLocation!.Value;
            Mark(used, v);
        }
        foreach (var v in _fsOut.Where(v => v.ExplicitLocation == null))
        {
            v.Location = Free(used, v.Locations);
            Mark(used, v);
        }
        foreach (var v in _fsOut.OrderBy(v => v.Location))
            _p.Layout.FragmentOutputs.Add(new InterfaceVar { Name = v.Name, Location = v.Location, GlslType = v.Type, Locations = v.Locations });
    }

    private static void Mark(bool[] used, IoVar v)
    {
        for (int i = 0; i < v.Locations; i++)
            if (v.Location + i < used.Length && v.Location + i >= 0)
                used[v.Location + i] = true;
    }
    private static int Free(bool[] used, int n)
    {
        for (int l = 0; l + n <= used.Length; l++)
        {
            bool ok = true;
            for (int k = 0; k < n && ok; k++)
                ok = !used[l + k];
            if (ok)
                return l;
        }
        return 0;
    }

    // ───────────────────────────── emission ─────────────────────────────

    private string Emit(GlslStageData st, bool vulkan)
    {
        var t = st.T;
        var body = new StringBuilder();
        var exts = new List<string>();
        bool vs = st.Stage == GlslStage.Vertex;
        if (vulkan)
            DiscoverSpecs(st);
        for (int ii = 0; ii < st.Items.Count; ii++)
        {
            var it = st.Items[ii];
            switch (it.Kind)
            {
                case GlslItemKind.Directive:
                    {
                        var txt = t[it.Start].Text;
                        var dir = Regex.Match(txt, @"^#\s*(\w+)").Groups[1].Value;
                        if (dir == "extension")
                            exts.Add(txt.Trim());
                        else if (dir is "version" or "line" or "")
                        {
                        }
                        else
                            body.Append(t[it.Start].Pre).Append(txt);
                        break;
                    }
                case GlslItemKind.Empty:
                    body.Append(t[it.Start].Pre).Append(';');
                    break;
                case GlslItemKind.Function:
                    EmitFunction(st, it.F!, vulkan, body);
                    break;
                case GlslItemKind.GlslDecl:
                    EmitDecl(st, ii, it.D!, vulkan, body);
                    break;
            }
        }
        body.Append(t[^1].Pre);

        var sb = new StringBuilder();
        if (vulkan)
        {
            sb.Append("#version 450\n");
            if (st.UsesSamplerless)
                sb.Append("#extension GL_EXT_samplerless_texture_functions : require\n");
        }
        else
            sb.Append("#version 410 core\n");
        foreach (var e in exts)
            sb.Append(e).Append('\n');
        sb.Append($"// [bdv] translated by BdvEngine.Rhi.Shaders.GlslTranslator: {_name} ({st.Label}, {(vulkan ? "Vulkan" : "GL")} flavour)\n");
        if (vulkan && vs)
            sb.Append("out gl_PerVertex { vec4 gl_Position; };\n");
        foreach (var sn in _hoisted)
        {
            var s = _structs[sn];
            sb.Append("struct ").Append(sn).Append(" {");
            foreach (var m in s.Members)
                sb.Append(' ').Append(vulkan && _o.PadSmallArrays && m.ArrayLength > 0 && Pad(m.Type, m.ArrayLength, m.Name, false) is { Wrap: null } pi ? pi.PadType : m.Type)
                  .Append(' ').Append(Ren(m.Name, vulkan)).Append(m.ArrayLength > 0 ? $"[{m.ArrayLength}]" : "").Append(';');
            if (vulkan && _o.PadUniformStructs)
            {
                // naga 0.19 sized a struct by its members (alignment < 16 when it holds only scalars/vec2): trailing floats make
                // its natural size the std140 size, so arrays of it keep the 16-byte-multiple stride
                int end = Std140.RawEnd(s, _structs), pads = ((end + 15) / 16 * 16 - end) / 4;
                for (int k = 0; k < pads; k++)
                    sb.Append($" float _bdvPad{k};");
            }
            sb.Append(" };\n");
        }
        foreach (var b in _p.Layout.Blocks.Where(b => !b.UserDeclared))
        {
            sb.Append(vulkan ? $"layout(std140, set = {b.Group}, binding = {b.Binding}) uniform {b.Name} {{\n" : $"layout(std140) uniform {b.Name} {{\n");
            foreach (var u in _uniforms.Where(u => u.Frequency == b.Frequency))
                if (vulkan && _twoRow.ContainsKey(u.Name))
                {
                    GlslTypes.TryBasic(u.Type, out _, out _, out int mc);
                    sb.Append($"    vec4 {u.Name}_bdvM[{mc}];\n");
                }
                else if (vulkan && _padArr.TryGetValue(u.Name, out var pa))
                    sb.Append($"    {pa.PadType} {Ren(pa.EmitName, true)}[{pa.Len}];\n");
                else if (vulkan && _boolUniforms.TryGetValue(u.Name, out var bty))
                    sb.Append($"    {(bty == "bool" ? "uint" : "u" + bty[1..])} {u.Name}_bdvB{(u.ArrayLength > 0 ? $"[{u.ArrayLength}]" : "")};\n");   // bvec3/bvec4 arrays (16-byte stride already)
                else
                    sb.Append("    ").Append(u.Type).Append(' ').Append(Ren(u.Name, vulkan)).Append(u.ArrayLength > 0 ? $"[{u.ArrayLength}]" : "").Append(";\n");
            sb.Append("};\n");
        }
        if (vulkan)
        {
            foreach (var gs in st.Samplers.Values)
            {
                if (gs.Storage is { } sbuf)
                    sb.Append($"layout(std430, set = {ProgramLayout.StorageGroup}, binding = {sbuf.Binding}) readonly buffer {sbuf.BlockName} {{ {sbuf.ElementType} {sbuf.ArrayName}[]; }};\n");
                for (int i = 0; i < gs.Elements.Count; i++)
                {
                    var e = gs.Elements[i];
                    sb.Append($"layout(set = {ProgramLayout.TextureGroup}, binding = {e.TextureBinding}) uniform {gs.Info.TextureType} {gs.TexName(i)};\n");
                    if (e.SharedSampler == null)
                        sb.Append($"layout(set = {ProgramLayout.TextureGroup}, binding = {e.SamplerBinding}) uniform {gs.Info.SamplerType} {gs.SampName(i)};\n");
                }
            }
            // [integration] the shared engine samplers this stage's textures read (declared once)
            foreach (var si in _p.Layout.SharedSamplers)
            {
                bool used = false;
                foreach (var gs in st.Samplers.Values)
                    foreach (var e in gs.Elements)
                        used |= e.SharedSampler == si.Name;
                if (used)
                    sb.Append($"layout(set = {ProgramLayout.TextureGroup}, binding = {si.Binding}) uniform sampler {si.Name};\n");
            }
            if (vs)
            {
                if (st.UsesPointSize)
                    sb.Append("float bdv_pointSize;\n");
                foreach (var a in _addedVsOut)
                {
                    if (a.Complex)
                        foreach (var (slot, _) in a.Slots(a.Name))
                            sb.Append($"layout(location = {a.Location + slot}) {Q(a.FinalQuals)}out ")
                                .Append($"{a.SlotType} {a.Name}_bdvV{slot};\n");
                    else
                        sb.Append($"layout(location = {a.Location}) {Q(a.FinalQuals)}out {a.Type} {a.Name};\n");
                }
            }
        }
        sb.Append(body);
        if (vulkan && vs)
        {
            sb.Append("\nvoid main() {\n");
            foreach (var a in _addedVsOut)
            {
                if (a.Complex)
                    foreach (var (slot, _) in a.Slots(a.Name))
                        sb.Append($"    {a.Name}_bdvV{slot} = {a.SlotType}(0);\n");
                else
                    sb.Append($"    {a.Name} = {a.Type}(0);\n");
            }
            foreach (var (n, ty, cols) in _matInputs)
                sb.Append($"    {Ren(n, true)} = {ty}({string.Join(", ", Enumerable.Range(0, cols).Select(k => $"{n}_bdvC{k}"))});\n");
            sb.Append("    bdv_main();\n");
            foreach (var v in _vsOut.Where(v => v.Complex && !v.Dropped && v.Location >= 0))
                foreach (var (slot, acc) in v.Slots(v.Name))
                    sb.Append($"    {v.Name}_bdvV{slot} = {acc};\n");
            if (_pointSprites && st.UsesPointSize)
            {
                // [wave 2] GL_POINTS as instanced quads: vertex k of 6 is a corner, ±gl_PointSize/2 pixels around the point
                sb.Append("    if (bdv_pointViewport.x > 0.0) {\n");
                sb.Append("        int bdv_pk = int(gl_VertexIndex) % 6;\n");
                sb.Append("        vec2 bdv_pq = vec2((bdv_pk == 1 || bdv_pk == 2 || bdv_pk == 4) ? 1.0 : -1.0, (bdv_pk == 2 || bdv_pk == 4 || bdv_pk == 5) ? 1.0 : -1.0);\n");
                // aliased GL points: the size rounds to a whole number of pixels, at least 1 (as Apple's GL draws them)
                sb.Append("        gl_Position.xy += bdv_pq * (max(1.0, floor(bdv_pointSize + 0.5)) / bdv_pointViewport) * gl_Position.w;\n");
                if (_pointCoord)
                    sb.Append("        bdv_pointCoord = vec2(0.5 + 0.5 * bdv_pq.x, 0.5 - 0.5 * bdv_pq.y);\n");
                sb.Append("    }\n");
            }
            if (_o.FlipY)
                sb.Append("    gl_Position.y = -gl_Position.y;\n");
            if (_o.RemapDepth)
                sb.Append("    gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5;\n");
            sb.Append("}\n");
        }
        if (vulkan && !vs && _fsWrap)
        {
            sb.Append("\nvoid main() {\n");
            foreach (var v in _fsIn.Where(v => v.Complex && v.Location >= 0))
                foreach (var (slot, acc) in v.Slots(v.Name))
                    sb.Append($"    {acc} = {v.Name}_bdvV{slot};\n");
            sb.Append("    bdv_main();\n}\n");
        }
        return Regex.Replace(sb.ToString(), @"\n[ \t]*(\n[ \t]*){2,}", "\n\n");
    }

    private static string Q(string quals) => quals.Length == 0 ? "" : quals + " ";

    private string Ren(string ident, bool vulkan) => vulkan && GlslTypes.VulkanKeywords.Contains(ident) ? ident + "_bdvR" : ident;

    private void EmitDecl(GlslStageData st, int itemIndex, GlslDecl d, bool vulkan, StringBuilder sb)
    {
        var t = st.T;
        string pre = t[d.Start].Pre;
        bool vs = st.Stage == GlslStage.Vertex;
        if (st.ConstUniformItems.Contains(itemIndex))
        {
            sb.Append(pre);
            return;
        }   // [wave 3 perf] now a frame-block uniform
        if (d.IsPrecisionStmt || d.IsQualifierOnly)
        {
            EmitRange(st, d.Start, d.End, null, vulkan, sb);
            return;
        }
        if (d.Has("uniform"))
        {
            if (d.IsBlock)
            {
                var b = _userBlockByName.GetValueOrDefault(d.BlockName!);
                if (b == null)
                    return;
                sb.Append(pre).Append(vulkan ? $"layout(std140, set = {b.Group}, binding = {b.Binding}) uniform {b.Name} {{" : $"layout(std140) uniform {b.Name} {{");
                if (vulkan && _userBlockMembers.TryGetValue(b.Name, out var bms))
                    foreach (var m in bms)
                    {
                        var pm = m.ArrayLength > 0 ? (b.InstanceName == null ? _padArr.GetValueOrDefault(m.Name) : _padMember.GetValueOrDefault(m.Name)) : null;
                        if (pm != null)
                            sb.Append($" {pm.PadType} {Ren(pm.EmitName, true)}[{pm.Len}];");
                        else
                            sb.Append($" {m.Type} {Ren(m.Name, true)}{(m.ArrayLength > 0 ? $"[{m.ArrayLength}]" : "")};");
                    }
                else
                    EmitRange(st, d.BodyStart, d.BodyEnd, null, vulkan, sb);
                sb.Append(" }");
                if (d.Vars.Count > 0)
                    sb.Append(' ').Append(Ren(d.Vars[0].Name, vulkan));
                sb.Append(';');
                return;
            }
            if (!vulkan && GlslTypes.IsAnySampler(d.TypeName ?? ""))
            {
                EmitRange(st, d.Start, d.End, null, false, sb);
                return;
            }
            sb.Append(pre);   // loose uniforms live in the generated blocks; samplers in the split declarations
            return;
        }
        if (d.IsStructDef && st.HoistedStructItems.Contains(itemIndex))
        {
            if (d.Vars.Count == 0)
                return;
            sb.Append(pre);
            foreach (var q in d.Quals)
                sb.Append(q).Append(' ');
            sb.Append(d.StructName).Append(' ');
            EmitRange(st, d.Vars[0].NameTok, d.End, null, vulkan, sb);
            return;
        }
        bool isIn = d.Has("in") || d.Has("attribute") || (d.Has("varying") && !vs);
        bool isOut = d.Has("out") || (d.Has("varying") && vs);
        if ((isIn || isOut) && !d.IsBlock && d.Vars.Count > 0)
        {
            var list = vs ? (isIn ? _vsIn : _vsOut) : (isIn ? _fsIn : _fsOut);
            sb.Append(pre);
            foreach (var v in d.Vars)
            {
                var io = list.FirstOrDefault(x => x.Name == v.Name && x.GlslDecl == d);
                if (io == null)
                    continue;
                string arr = io.ArrayLength > 0 ? $"[{io.ArrayLength}]" : "";
                string inv = io.Invariant ? "invariant " : "";
                bool varying = (vs && isOut) || (!vs && isIn);
                if (varying && !vulkan)
                {
                    // GL links varyings by name: keep them as written (qualifiers normalised, no location)
                    var q = io.FinalQuals.Length > 0 ? io.FinalQuals : string.Join(" ", io.Interp);
                    sb.Append($"{inv}{Q(q)}{(isIn ? "in" : "out")} {io.Type} {v.Name}{arr}; ");
                    continue;
                }
                if (varying && io.Dropped)
                {
                    sb.Append($"{io.Type} {Ren(v.Name, vulkan)}{arr}; ");
                    continue;
                }
                if (varying && io.Complex && io.Location >= 0)
                {
                    sb.Append($"{io.Type} {Ren(v.Name, vulkan)}{arr}; ");
                    foreach (var (slot, _) in io.Slots(v.Name))
                        sb.Append($"layout(location = {io.Location + slot}) {Q(io.FinalQuals)}{(isIn ? "in" : "out")} {io.SlotType} {v.Name}_bdvV{slot}; ");
                    continue;
                }
                if (varying && io.Location < 0)
                {
                    sb.Append($"{io.Type} {Ren(v.Name, vulkan)}{arr}; ");
                    continue;
                }   // FS input from nowhere already reported
                if (vulkan && vs && isIn && GlslTypes.TryBasic(io.Type, out _, out int mrows, out int mcols) && mcols > 1)
                {
                    // WebGPU has no matrix vertex attributes: one vecN attribute per column, the matrix rebuilt in main()
                    if (io.ArrayLength > 0)
                    {
                        Issue(IssueSeverity.Error, "matrix-input-array", $"vertex input {v.Name} is an array of matrices");
                        continue;
                    }
                    string vt = (io.Type.StartsWith("d") ? "dvec" : "vec") + mrows;
                    for (int k = 0; k < mcols; k++)
                        sb.Append($"layout(location = {io.Location + k}) in {vt} {v.Name}_bdvC{k}; ");
                    sb.Append($"{io.Type} {Ren(v.Name, vulkan)}; ");
                    _matInputs.Add((v.Name, io.Type, mcols));
                    continue;
                }
                sb.Append($"layout(location = {io.Location}) {inv}{Q(varying ? io.FinalQuals : "")}{(isIn ? "in" : "out")} {io.Type} {Ren(v.Name, vulkan)}{arr}; ");
            }
            return;
        }
        EmitRange(st, d.Start, d.End, null, vulkan, sb);
    }

    // ── functions ──

    private sealed class SamplerRef
    {
        public GlobalSampler Gs = null!;
        public int Idx;
        public string Key => Gs.ArrayLength > 0 ? $"{Gs.Name}_{Idx}" : Gs.Name;
    }

    /// <summary>A copy of a function with sampler parameters, bound to concrete global samplers (Specialize mode).</summary>
    private sealed class Spec
    {
        public GlslFuncDef F = null!;
        public SamplerRef[] Args = Array.Empty<SamplerRef>();   // one per sampler parameter, in parameter order
        public string Name = "";
    }

    private sealed class FuncCtx
    {
        public Dictionary<string, GlslParam> Params = new();
        /// <summary>Sampler parameters bound to a global sampler element (specialised copies).</summary>
        public Dictionary<string, SamplerRef> Bound = new();
        /// <summary>Locals of struct type (name → struct), for resolving which struct a member access reads.</summary>
        public Dictionary<string, string> Locals = new();
        /// <summary>Every local variable name declared in the body (no scoping): a local shadowing a uniform is not rewritten.</summary>
        public HashSet<string> LocalNames = new();
    }

    private readonly Dictionary<GlslFuncDef, List<Spec>> _specs = new();
    private readonly Dictionary<string, Spec> _specByKey = new();
    private readonly Queue<Spec> _specQueue = new();

    private static bool IsSamplerParam(GlslParam p) => GlslTypes.Sampler(p.Type) != null && !p.HasDims;
    private bool IsSplitParam(GlslParam p) => _o.SamplerParams == SamplerParamMode.Split && IsSamplerParam(p);
    private bool Specializing => _o.SamplerParams == SamplerParamMode.Specialize;

    /// <summary>Specialize mode: find every (function, global samplers) combination reachable from the functions without
    /// sampler parameters, so each specialised copy can be emitted where the original function was defined.</summary>
    private void DiscoverSpecs(GlslStageData st)
    {
        _specs.Clear();
        _specByKey.Clear();
        _specQueue.Clear();
        if (!Specializing)
            return;
        var sink = new StringBuilder();
        foreach (var it in st.Items)
        {
            var f = it.F;
            if (f == null || f.IsPrototype || f.Params.Any(IsSamplerParam))
                continue;
            EmitRange(st, f.BodyOpen, f.BodyClose + 1, CtxOf(st, f, null), true, sink);
        }
        while (_specQueue.Count > 0)
        {
            var sp = _specQueue.Dequeue();
            EmitRange(st, sp.F.BodyOpen, sp.F.BodyClose + 1, CtxOf(st, sp.F, sp), true, sink);
        }
    }

    private FuncCtx CtxOf(GlslStageData st, GlslFuncDef f, Spec? sp)
    {
        var ctx = new FuncCtx();
        if (!f.IsPrototype)
            for (int i = f.BodyOpen + 1; i + 1 < f.BodyClose; i++)
                if (st.T[i].Kind == GlslTokKind.Ident && _structs.ContainsKey(st.T[i].Text) && st.T[i + 1].Kind == GlslTokKind.Ident && !(i > 0 && st.T[i - 1].Is(".")))
                    ctx.Locals[st.T[i + 1].Text] = st.T[i].Text;
        if (!f.IsPrototype)
            for (int i = f.BodyOpen + 1; i + 2 < f.BodyClose; i++)
            {
                var ty = st.T[i].Text;
                if (st.T[i].Kind == GlslTokKind.Ident && (GlslTypes.TryBasic(ty, out _, out _, out _) || _structs.ContainsKey(ty)) && st.T[i + 1].Kind == GlslTokKind.Ident
                    && !(i > 0 && st.T[i - 1].Is(".")) && (st.T[i + 2].Is(";") || st.T[i + 2].Is("=") || st.T[i + 2].Is("[") || st.T[i + 2].Is(",")))
                    ctx.LocalNames.Add(st.T[i + 1].Text);
            }
        int k = 0;
        foreach (var p in f.Params)
        {
            if (p.Name != null)
                ctx.Params[p.Name] = p;
            if (sp != null && IsSamplerParam(p))
            {
                if (p.Name != null)
                    ctx.Bound[p.Name] = sp.Args[k];
                k++;
            }
        }
        return ctx;
    }

    private Spec GetSpec(GlslStageData st, GlslFuncDef f, SamplerRef[] refs)
    {
        bool overloaded = st.Funcs.TryGetValue(f.Name, out var defs) && defs.Count(d => !d.IsPrototype) > 1;
        string name = $"{f.Name}_{string.Join("_", refs.Select(r => r.Key))}{(overloaded ? "_" + f.Params.Count : "")}_bdv";
        if (_specByKey.TryGetValue(name, out var sp))
            return sp;
        // the definition (not a prototype) carries the body
        var def = defs?.FirstOrDefault(d => !d.IsPrototype && d.Params.Count == f.Params.Count) ?? f;
        sp = new Spec { F = def, Args = refs, Name = name };
        _specByKey[name] = sp;
        if (!_specs.TryGetValue(def, out var l))
            _specs[def] = l = new List<Spec>();
        l.Add(sp);
        if (!def.IsPrototype)
            _specQueue.Enqueue(sp);
        return sp;
    }

    private void EmitFunction(GlslStageData st, GlslFuncDef f, bool vulkan, StringBuilder sb)
    {
        var t = st.T;
        if (!vulkan)
        {
            EmitRaw(t, f.HeaderStart, (f.IsPrototype ? f.ParenClose + 1 : f.BodyClose + 1), sb);
            if (f.IsPrototype)
                EmitRaw(t, f.ParenClose + 1, ItemEnd(st, f), sb);
            return;
        }
        if (Specializing && f.Params.Any(IsSamplerParam))
        {
            // one copy per (global sampler) binding; prototypes get one prototype per copy
            var key = f.IsPrototype ? st.Funcs[f.Name].FirstOrDefault(d => !d.IsPrototype && d.Params.Count == f.Params.Count) : f;
            if (key == null || !_specs.TryGetValue(key, out var list))
                return;
            foreach (var sp in list)
                EmitFunctionCopy(st, f, sp, sb);
            return;
        }
        EmitFunctionCopy(st, f, null, sb);
    }

    private void EmitFunctionCopy(GlslStageData st, GlslFuncDef f, Spec? sp, StringBuilder sb)
    {
        var t = st.T;
        bool rename = f.Name == "main" && (st.Stage == GlslStage.Vertex || _fsWrap);
        EmitRange(st, f.HeaderStart, f.NameTok, null, true, sb);
        sb.Append(sp == null ? t[f.NameTok].Pre : "\n").Append(sp != null ? sp.Name : rename ? "bdv_main" : Ren(f.Name, true));
        sb.Append(t[f.ParenOpen].Pre).Append('(');
        var ctx = CtxOf(st, f, sp);
        bool first = true;
        for (int k = 0; k < f.Params.Count; k++)
        {
            var p = f.Params[k];
            if (sp != null && IsSamplerParam(p))
                continue;
            if (!first)
                sb.Append(',');
            first = false;
            if (IsSplitParam(p))
            {
                var info = GlslTypes.Sampler(p.Type)!;
                var n = p.Name ?? $"bdvP{k}";
                sb.Append($" {info.TextureType} {n}_bdvPT, {info.SamplerType} {n}_bdvPS");
            }
            else
            {
                // "const in T x": const on a parameter only forbids writes (the source compiled, so there are none);
                // naga's GLSL front end rejects the qualifier order, glslang does not care
                int ps = p.Start;
                if (t[ps].Is("const") && ps + 1 < p.End)
                {
                    sb.Append(t[ps].Pre);
                    ps++;
                }
                EmitRange(st, ps, p.End, null, true, sb);
            }
        }
        if (f.Params.Count == 0)
            EmitRange(st, f.ParenOpen + 1, f.ParenClose, null, true, sb);
        sb.Append(t[f.ParenClose].Pre).Append(')');
        if (f.IsPrototype)
        {
            EmitRange(st, f.ParenClose + 1, ItemEnd(st, f), null, true, sb);
            return;
        }
        EmitRange(st, f.BodyOpen, f.BodyClose + 1, ctx, true, sb);
    }

    private static int ItemEnd(GlslStageData st, GlslFuncDef f)
    {
        foreach (var it in st.Items)
            if (it.F == f)
                return it.End;
        return f.ParenClose + 1;
    }

    private static void EmitRaw(List<GlslTok> t, int s, int e, StringBuilder sb)
    {
        for (int i = s; i < e; i++)
            sb.Append(t[i].Pre).Append(t[i].Text);
    }

    private static readonly HashSet<string> SamplerlessFns = new() { "textureSize", "texelFetch", "texelFetchOffset", "textureQueryLevels", "textureSamples" };

    private sealed class Frame
    {
        public string? Fn; public int Arg;
    }

    private static List<(int S, int E)> SplitArgs(List<GlslTok> t, int open, int close)
    {
        var res = new List<(int, int)>();
        int a = open + 1, depth = 0;
        for (int k = open + 1; k < close; k++)
        {
            if (t[k].Is("(") || t[k].Is("[") || t[k].Is("{"))
                depth++;
            else if (t[k].Is(")") || t[k].Is("]") || t[k].Is("}"))
                depth--;
            else if (t[k].Is(",") && depth == 0)
            {
                res.Add((a, k));
                a = k + 1;
            }
        }
        if (a < close)
            res.Add((a, close));
        return res;
    }

    /// <summary>A whole argument naming a sampler: <c>tex</c>, <c>maps[1]</c> or a bound sampler parameter.</summary>
    private SamplerRef? ParseSamplerArg(GlslStageData st, int s, int e, FuncCtx? ctx)
    {
        var t = st.T;
        if (s >= e || t[s].Kind != GlslTokKind.Ident)
            return null;
        var name = t[s].Text;
        if (ctx != null && ctx.Bound.TryGetValue(name, out var b))
            return e == s + 1 ? b : null;
        if (ctx != null && ctx.Params.ContainsKey(name))
            return null;
        if (!st.Samplers.TryGetValue(name, out var gs))
            return null;
        if (gs.ArrayLength == 0)
            return e == s + 1 ? new SamplerRef { Gs = gs } : null;
        if (!t[s + 1].Is("[") || GlslParser.Match(t, s + 1) != e - 1)
            return null;
        if (!TryEvalInt(st, s + 2, e - 1, out var n) || n < 0 || n >= gs.ArrayLength)
            return null;
        return new SamplerRef { Gs = gs, Idx = (int)n };
    }

    /// <summary>Emit tokens [s, e) — Vulkan flavour rewrites identifiers (keywords, builtins, sampler references, calls of
    /// functions taking samplers), GL flavour emits them unchanged.</summary>
    private void EmitRange(GlslStageData st, int s, int e, FuncCtx? ctx, bool vulkan, StringBuilder sb)
    {
        var t = st.T;
        if (!vulkan)
        {
            EmitRaw(t, s, e, sb);
            return;
        }
        var frames = new List<Frame>();
        string? pendingFn = null;
        HashSet<int>? lodClose = null;
        for (int i = s; i < e; i++)
        {
            var x = t[i];
            if (x.Kind == GlslTokKind.Ident)
            {
                bool member = i > 0 && t[i - 1].Is(".");
                // vertex stage: texture()/textureProj() sample the base level → explicit textureLod(..., 0.0)
                // (what glslang emits anyway; naga's GLSL front end rejects implicit-LOD sampling outside fragment)
                if (!member && st.Stage == GlslStage.Vertex && (x.Text == "texture" || x.Text == "textureProj") && t[i + 1].Is("("))
                {
                    (lodClose ??= new HashSet<int>()).Add(GlslParser.Match(t, i + 1));
                    sb.Append(x.Pre).Append(x.Text == "texture" ? "textureLod" : "textureProjLod");
                    pendingFn = x.Text == "texture" ? "textureLod" : "textureProjLod";
                    continue;
                }
                // buffer texture reads: texelFetch(buf, i) → buf_data[i], textureSize(buf) → int(buf_data.length())
                if (!member && (x.Text == "texelFetch" || x.Text == "textureSize") && t[i + 1].Is("("))
                {
                    int open = i + 1, close = GlslParser.Match(t, open);
                    var args = SplitArgs(t, open, close);
                    if (args.Count > 0 && ParseSamplerArg(st, args[0].S, args[0].E, ctx) is { Gs.Storage: { } buf })
                    {
                        if (x.Text == "texelFetch" && args.Count == 2)
                        {
                            sb.Append(x.Pre).Append(buf.ArrayName).Append('[');
                            EmitRange(st, args[1].S, args[1].E, ctx, true, sb);
                            sb.Append(t[close].Pre).Append(']');
                        }
                        else if (x.Text == "textureSize" && args.Count == 1)
                            sb.Append(x.Pre).Append($"int({buf.ArrayName}.length())");
                        else
                        {
                            IssueOnce(IssueSeverity.Error, "buffer-call", $"{st.Label}: {x.Text}() on buffer texture {buf.Name} with {args.Count} arguments");
                            sb.Append(x.Pre).Append(x.Text).Append("()");
                        }
                        pendingFn = null;
                        i = close;
                        continue;
                    }
                }
                // call of a function with sampler parameters → its specialised copy, sampler arguments dropped
                if (!member && Specializing && t[i + 1].Is("(") && st.Funcs.TryGetValue(x.Text, out var defs) && defs.Any(d => d.Params.Any(IsSamplerParam))
                    && !(ctx != null && ctx.Params.ContainsKey(x.Text)))
                {
                    int open = i + 1, close = GlslParser.Match(t, open);
                    var args = SplitArgs(t, open, close);
                    var cands = defs.Where(d => d.Params.Count == args.Count && d.Params.Any(IsSamplerParam)).ToList();
                    if (cands.Count > 0)
                    {
                        var f = cands.FirstOrDefault(d => !d.IsPrototype) ?? cands[0];
                        var refs = new List<SamplerRef>();
                        bool ok = true;
                        for (int k = 0; k < f.Params.Count && ok; k++)
                        {
                            if (!IsSamplerParam(f.Params[k]))
                                continue;
                            var r = ParseSamplerArg(st, args[k].S, args[k].E, ctx);
                            if (r == null)
                            {
                                ok = false;
                                IssueOnce(IssueSeverity.Error, "sampler-expression", $"{st.Label}: {x.Text}() argument {k + 1} '{string.Concat(t.Skip(args[k].S).Take(args[k].E - args[k].S).Select(z => z.Text))}' is not a sampler uniform (or a constant-indexed element)");
                            }
                            else
                                refs.Add(r);
                        }
                        if (ok)
                        {
                            var sp = GetSpec(st, f, refs.ToArray());
                            sb.Append(x.Pre).Append(sp.Name).Append(t[open].Pre).Append('(');
                            bool first = true;
                            for (int k = 0; k < args.Count; k++)
                            {
                                if (IsSamplerParam(f.Params[k]))
                                    continue;
                                if (!first)
                                    sb.Append(',');
                                first = false;
                                EmitRange(st, args[k].S, args[k].E, ctx, true, sb);
                            }
                            sb.Append(t[close].Pre).Append(')');
                            pendingFn = null;
                            i = close;
                            continue;
                        }
                    }
                }
                if (!member && TryResolveSampler(st, x.Text, ctx, out var gs, out int boundIdx, out var param))
                {
                    if (gs?.Storage != null || (param != null && GlslTypes.Sampler(param.Type) is { IsBuffer: true }))
                    {
                        // any other use of a buffer texture (texelFetch/textureSize and specialised calls are handled above)
                        IssueOnce(IssueSeverity.Error, "buffer-expression", $"{st.Label}: buffer texture '{x.Text}' can only be read with texelFetch({x.Text}, i), textureSize({x.Text}) or passed to a function");
                        sb.Append(x.Pre).Append(x.Text);
                        pendingFn = null;
                        continue;
                    }
                    int k = i + 1;
                    string tn, sn;
                    SamplerTypeInfo info;
                    if (gs != null)
                    {
                        info = gs.Info;
                        int idx = Math.Max(0, boundIdx);
                        if (gs.ArrayLength > 0 && boundIdx < 0)
                        {
                            if (t[k].Is("["))
                            {
                                int c = GlslParser.Match(t, k);
                                if (!TryEvalInt(st, k + 1, c, out var n) || n < 0 || n >= gs.ArrayLength)
                                    IssueOnce(IssueSeverity.Error, "sampler-dynamic-index", $"{st.Label}: {gs.Name}[{string.Concat(t.Skip(k + 1).Take(c - k - 1).Select(z => z.Text))}] is not a constant in range");
                                else
                                    idx = (int)n;
                                k = c + 1;
                            }
                            else
                                IssueOnce(IssueSeverity.Error, "sampler-expression", $"{st.Label}: sampler array {gs.Name} used without an index");
                        }
                        tn = gs.TexName(idx);
                        sn = gs.SampName(idx);
                    }
                    else
                    {
                        info = GlslTypes.Sampler(param!.Type)!;
                        tn = param.Name + "_bdvPT";
                        sn = param.Name + "_bdvPS";
                    }
                    var top = frames.Count > 0 ? frames[^1] : null;
                    bool wholeArg = top != null && (t[i - 1].Is("(") || t[i - 1].Is(",")) && (t[k].Is(",") || t[k].Is(")"));
                    string expr;
                    if (wholeArg && top!.Fn != null && SplitPositions(st, top.Fn, i).Contains(top.Arg))
                        expr = $"{tn}, {sn}";
                    else if (wholeArg && top!.Arg == 0 && top.Fn != null && SamplerlessFns.Contains(top.Fn) && _o.SamplerlessQueries)
                    {
                        expr = tn;
                        st.UsesSamplerless = true;
                    }
                    else
                        expr = $"{info.GlslType}({tn}, {sn})";
                    sb.Append(x.Pre).Append(expr);
                    pendingFn = null;
                    i = k - 1;
                    continue;
                }
                string txt = x.Text;
                if (!member && _paddedStructs.Contains(txt) && t[i + 1].Is("("))
                    IssueOnce(IssueSeverity.Error, "uniform-struct-ctor", $"{st.Label}: constructor {txt}(...) of a uniform struct whose small arrays are padded in the Vulkan flavour");
                PadInfo? pad = null;
                if (!member && _padArr.TryGetValue(txt, out var pg) && !Shadowed(ctx, txt))
                    pad = pg;
                else if (member && _padMember.ContainsKey(txt))
                {
                    var owner = OwnerType(st, i - 1, ctx);
                    if (owner != null)
                        pad = MemberPad(owner, txt);
                    else if (_structs.Values.Any(sd => sd.Members.Any(m => m.Name == txt && (!_hoisted.Contains(sd.Name) || Pad(m.Type, m.ArrayLength, m.Name, false) == null)))
                             || _userBlockMembers.Values.Any(l => l.Any(m => m.Name == txt && Pad(m.Type, m.ArrayLength, m.Name, false) == null)))
                        IssueOnce(IssueSeverity.Error, "uniform-array-ambiguous", $"{st.Label}: cannot tell which struct '.{txt}' belongs to (a padded uniform-struct array and another member share the name)");
                    else
                        pad = _padMember[txt];
                }
                if (pad != null)
                {
                    if (t[i + 1].Is("["))
                    {
                        int c = GlslParser.Match(t, i + 1);
                        sb.Append(x.Pre);
                        if (pad.Wrap != null)
                            sb.Append(pad.Wrap).Append('(');
                        sb.Append(Ren(pad.EmitName, true)).Append('[');
                        EmitRange(st, i + 2, c, ctx, true, sb);
                        sb.Append(t[c].Pre).Append(']').Append(pad.Swz);
                        if (pad.Wrap != null)
                            sb.Append(')');
                        i = c;
                    }
                    else if (t[i + 1].Is(".") && t[i + 2].Is("length"))
                        sb.Append(x.Pre).Append(Ren(pad.EmitName, true));   // vec4[N].length() == N
                    else if (!member)
                    {
                        IssueOnce(IssueSeverity.Info, "uniform-array-whole", $"{st.Label}: whole-array use of {txt} rebuilt as {pad.ElemType}[{pad.Len}](...)");
                        sb.Append(x.Pre).Append($"{pad.ElemType}[{pad.Len}]({string.Join(", ", Enumerable.Range(0, pad.Len).Select(k => pad.Wrap != null ? $"{pad.Wrap}({pad.EmitName}[{k}]{pad.Swz})" : $"{pad.EmitName}[{k}]{pad.Swz}"))})");
                    }
                    else
                    {
                        IssueOnce(IssueSeverity.Error, "uniform-array-whole", $"{st.Label}: whole-array use of uniform member .{txt} (padded in the Vulkan flavour)");
                        sb.Append(x.Pre).Append(txt);
                    }
                    pendingFn = null;
                    continue;
                }
                if (!member && _boolUniforms.TryGetValue(txt, out var bt) && !Shadowed(ctx, txt))
                {
                    // bool uniforms live as uint in the block (identical std140 bytes; host-shareable for naga)
                    sb.Append(x.Pre).Append(bt).Append('(').Append(txt).Append("_bdvB");
                    if (t[i + 1].Is("[") && _uniformByName[txt].ArrayLength > 0)   // bvec3/bvec4 arrays; a '[' after a plain bvec is a component
                    {
                        int c = GlslParser.Match(t, i + 1);
                        sb.Append('[');
                        EmitRange(st, i + 2, c, ctx, true, sb);
                        sb.Append(t[c].Pre).Append(']');
                        i = c;
                    }
                    sb.Append(')');
                    pendingFn = null;
                    continue;
                }
                if (!member && _twoRow.TryGetValue(txt, out var mty) && !Shadowed(ctx, txt))
                {
                    GlslTypes.TryBasic(mty, out _, out _, out int mc);
                    sb.Append(x.Pre).Append($"{mty}({string.Join(", ", Enumerable.Range(0, mc).Select(k => $"{txt}_bdvM[{k}].xy"))})");
                    pendingFn = null;
                    continue;
                }
                if (!member)
                {
                    switch (txt)
                    {
                        // int(...) is a no-op for glslang; naga's GLSL front end types these builtins as uint
                        case "gl_VertexID":
                            txt = "int(gl_VertexIndex)";
                            break;
                        case "gl_InstanceID":
                            txt = "int(gl_InstanceIndex)";
                            IssueOnce(IssueSeverity.Info, "instance-id-base", "gl_InstanceID → gl_InstanceIndex (includes firstInstance; draw with firstInstance 0 or subtract it)");
                            break;
                        case "gl_PointSize":
                            txt = "bdv_pointSize";
                            st.UsesPointSize = true;
                            IssueOnce(IssueSeverity.Info, "point-size", "gl_PointSize → bdv_pointSize: points are drawn as quads of that size (point sprites, RhiGl)");
                            break;
                        case "gl_PointCoord":
                            txt = "vec2(0.5)";
                            IssueOnce(IssueSeverity.Warning, "point-coord", "gl_PointCoord → vec2(0.5): WebGPU has no point sprites");
                            break;
                        case "gl_ClipDistance":
                            IssueOnce(IssueSeverity.Error, "clip-distance", "gl_ClipDistance is not supported by WebGPU");
                            break;
                    }
                }
                if (GlslTypes.VulkanKeywords.Contains(txt))
                {
                    IssueOnce(IssueSeverity.Info, "identifier-renamed", $"'{txt}' is a Vulkan GLSL keyword → '{txt}_bdvR'");
                    txt += "_bdvR";
                }
                sb.Append(x.Pre).Append(txt);
                pendingFn = t[i + 1].Is("(") ? x.Text : null;
                continue;
            }
            if (x.Is("("))
            {
                frames.Add(new Frame { Fn = pendingFn });
            }
            else if (x.Is(")"))
            {
                if (frames.Count > 0)
                    frames.RemoveAt(frames.Count - 1);
            }
            else if (x.Is(","))
            {
                if (frames.Count > 0)
                    frames[^1].Arg++;
            }
            pendingFn = null;
            if (lodClose != null && lodClose.Contains(i))
                sb.Append(x.Pre).Append(", 0.0)");
            else
                sb.Append(x.Pre).Append(x.Text);
        }
    }

    private bool TryResolveSampler(GlslStageData st, string name, FuncCtx? ctx, out GlobalSampler? gs, out int boundIdx, out GlslParam? param)
    {
        gs = null;
        param = null;
        boundIdx = -1;
        if (ctx != null && ctx.Bound.TryGetValue(name, out var b))
        {
            gs = b.Gs;
            boundIdx = b.Idx;
            return true;
        }
        if (ctx != null && ctx.Params.TryGetValue(name, out var p))
        {
            if (IsSplitParam(p))
            {
                param = p;
                return true;
            }
            return false;   // a combined param (Combined mode) or a non-sampler param shadowing a global
        }
        return st.Samplers.TryGetValue(name, out gs);
    }

    /// <summary>Split mode: original argument positions that are split sampler parameters of the user function
    /// <paramref name="fn"/> called around token <paramref name="at"/>. Overloads resolve by argument count.</summary>
    private HashSet<int> SplitPositions(GlslStageData st, string fn, int at)
    {
        if (_o.SamplerParams != SamplerParamMode.Split || !st.Funcs.TryGetValue(fn, out var defs))
            return Empty;
        var cands = defs.Where(d => d.Params.Any(IsSplitParam)).ToList();
        if (cands.Count == 0)
            return Empty;
        if (cands.Select(c => c.Params.Count).Distinct().Count() > 1)
        {
            int open = at;
            while (open > 0 && !(st.T[open].Is("(") && st.T[open - 1].Is(fn)))
                open--;
            int n = SplitArgs(st.T, open, GlslParser.Match(st.T, open)).Count;
            cands = cands.Where(c => c.Params.Count == n).ToList();
            if (cands.Count == 0)
                return Empty;
        }
        var f = cands[0];
        var set = new HashSet<int>();
        for (int k = 0; k < f.Params.Count; k++)
            if (IsSplitParam(f.Params[k]))
                set.Add(k);
        return set;
    }

    private static readonly HashSet<int> Empty = new();

    // ───────────────────────────── constant evaluation ─────────────────────────────

    private bool TryEvalInt(GlslStageData st, int s, int e, out long v)
    {
        int i = s;
        try
        {
            v = Add(st, ref i, e);
            return i == e;
        }
        catch { v = 0; return false; }
    }

    private long Add(GlslStageData st, ref int i, int e)
    {
        long a = Mul(st, ref i, e);
        while (i < e && (st.T[i].Is("+") || st.T[i].Is("-")))
        {
            bool plus = st.T[i].Is("+");
            i++;
            long b = Mul(st, ref i, e);
            a = plus ? a + b : a - b;
        }
        return a;
    }

    private long Mul(GlslStageData st, ref int i, int e)
    {
        long a = Unary(st, ref i, e);
        while (i < e && (st.T[i].Is("*") || st.T[i].Is("/") || st.T[i].Is("%")))
        {
            var op = st.T[i].Text;
            i++;
            long b = Unary(st, ref i, e);
            a = op == "*" ? a * b : op == "/" ? a / b : a % b;
        }
        return a;
    }

    private long Unary(GlslStageData st, ref int i, int e)
    {
        if (i >= e)
            throw new FormatException();
        var x = st.T[i];
        if (x.Is("-"))
        {
            i++;
            return -Unary(st, ref i, e);
        }
        if (x.Is("+"))
        {
            i++;
            return Unary(st, ref i, e);
        }
        if (x.Is("("))
        {
            int c = GlslParser.Match(st.T, i);
            int j = i + 1;
            long v = Add(st, ref j, c);
            if (j != c)
                throw new FormatException();
            i = c + 1;
            return v;
        }
        if (x.Kind == GlslTokKind.Number)
        {
            i++;
            var s = x.Text.TrimEnd('u', 'U');
            if (s.StartsWith("0x") || s.StartsWith("0X"))
                return long.Parse(s[2..], NumberStyles.HexNumber);
            return long.Parse(s, CultureInfo.InvariantCulture);
        }
        if (x.Kind == GlslTokKind.Ident)
        {
            if ((x.Text == "int" || x.Text == "uint") && i + 1 < e && st.T[i + 1].Is("("))
            {
                i++;
                return Unary(st, ref i, e);
            }
            if (st.ConstInts.TryGetValue(x.Text, out var v))
            {
                i++;
                return v;
            }
        }
        throw new FormatException();
    }

    /// <summary>Uniform initializer → flattened column-major doubles (literals, unary minus, constructors, booleans).</summary>
    private double[]? EvalDefault(GlslStageData st, string type, int arrayLen, GlslDeclarator v)
    {
        int i = v.InitStart;
        List<double>? vals;
        try
        {
            vals = EvalValues(st, ref i, v.InitEnd);
        }
        catch { vals = null; }
        if (vals == null || i != v.InitEnd)
        {
            Issue(IssueSeverity.Warning, "uniform-initializer", $"{st.Label}: cannot evaluate the initializer of uniform {v.Name}");
            return null;
        }
        return vals.ToArray();
    }

    private List<double> EvalValues(GlslStageData st, ref int i, int e)
    {
        var x = st.T[i];
        if (x.Is("-"))
        {
            i++;
            return EvalValues(st, ref i, e).Select(d => -d).ToList();
        }
        if (x.Is("+"))
        {
            i++;
            return EvalValues(st, ref i, e);
        }
        if (x.Kind == GlslTokKind.Number)
        {
            i++;
            var s = x.Text.TrimEnd('u', 'U', 'f', 'F', 'l', 'L');
            if (s.StartsWith("0x") || s.StartsWith("0X"))
                return new List<double> { long.Parse(s[2..], NumberStyles.HexNumber) };
            return new List<double> { double.Parse(s, CultureInfo.InvariantCulture) };
        }
        if (x.Is("true"))
        {
            i++;
            return new List<double> { 1 };
        }
        if (x.Is("false"))
        {
            i++;
            return new List<double> { 0 };
        }
        if (x.Kind == GlslTokKind.Ident && st.ConstInts.TryGetValue(x.Text, out var cv))
        {
            i++;
            return new List<double> { cv };
        }
        if (x.Kind == GlslTokKind.Ident)
        {
            string ctor = x.Text;
            i++;
            bool arrayCtor = st.T[i].Is("[");   // [wave 3 perf] T[N](a, b, ...): every element, not the first T's worth
            if (arrayCtor)
                i = GlslParser.Match(st.T, i) + 1;   // T[](...)
            if (!st.T[i].Is("("))
                throw new FormatException();
            int c = GlslParser.Match(st.T, i);
            i++;
            var args = new List<double>();
            int nargs = 0;
            while (i < c)
            {
                args.AddRange(EvalValues(st, ref i, c));
                nargs++;
                if (st.T[i].Is(","))
                    i++;
                else if (i != c)
                    throw new FormatException();
            }
            i = c + 1;
            if (!arrayCtor && GlslTypes.TryBasic(ctor, out _, out int rows, out int cols))
            {
                int n = rows * cols;
                if (args.Count == 1 && nargs == 1 && n > 1)
                {
                    if (cols > 1)
                    {
                        var m = new double[n];
                        for (int k = 0; k < Math.Min(rows, cols); k++)
                            m[k * rows + k] = args[0];
                        return m.ToList();
                    }
                    return Enumerable.Repeat(args[0], n).ToList();
                }
                return args.Take(n).ToList();
            }
            return args;
        }
        throw new FormatException();
    }
}
