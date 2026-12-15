using System.Diagnostics;
using System.Text;

namespace BdvEngine.Rhi.Shaders;

public sealed class SuiteProgramResult
{
    public string Name = "";
    public TranslatedProgram? Program;
    /// <summary>Translation produced no Error issue.</summary>
    public bool Translated;
    /// <summary>Both stages compiled to SPIR-V.</summary>
    public bool SpirvOk;
    /// <summary>The caller's validation (module + pipeline creation) passed.</summary>
    public bool Validated;
    public string? ValidateError;
    public List<string> LayoutMismatches = new();
    public double TranslateMs, ShadercMs, ValidateMs;
    /// <summary>First failing stage: "translate", "shaderc", "validate", "layout", or null when everything passed.</summary>
    public string? FailedAt;
    public string? Error;
}

public sealed class SuiteResult
{
    public List<SuiteProgramResult> Programs = new();
    public int Total => Programs.Count;
    public int Translated => Programs.Count(p => p.Translated);
    public int SpirvOk => Programs.Count(p => p.SpirvOk);
    public int Validated => Programs.Count(p => p.Validated);
    public int LayoutOk => Programs.Count(p => p.SpirvOk && p.LayoutMismatches.Count == 0);
    public int Passed => Programs.Count(p => p.FailedAt == null);
    public Dictionary<string, int> IssueCounts => Programs.Where(p => p.Program != null).SelectMany(p => p.Program!.Issues)
        .GroupBy(i => $"{i.Severity}:{i.Code}").OrderBy(g => g.Key).ToDictionary(g => g.Key, g => g.Count());

    public string Summary()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"programs {Total}: translate {Translated}, shaderc {SpirvOk}, validate {Validated}, layout {LayoutOk}, all-pass {Passed}");
        if (Total > 0)
            sb.AppendLine($"avg ms: translate {Programs.Average(p => p.TranslateMs):F1}, shaderc {Programs.Average(p => p.ShadercMs):F1}, validate {Programs.Average(p => p.ValidateMs):F1}");
        foreach (var g in Programs.Where(p => p.FailedAt != null).GroupBy(p => p.FailedAt + ": " + ErrorClass(p.Error)))
            sb.AppendLine($"  FAIL {g.Key}  x{g.Count()}  e.g. {g.First().Name}: {Trunc(g.First().Error, 300)}");
        foreach (var kv in IssueCounts)
            sb.AppendLine($"  issue {kv.Key} x{kv.Value}");
        return sb.ToString();
    }

    /// <summary>Error text with names/numbers removed, for grouping.</summary>
    public static string ErrorClass(string? e)
    {
        if (e == null)
            return "";
        // keep the reason lines of a wgpu/naga error (drop the "Caused by / In wgpu... / label / code frame" noise)
        var lines = e.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("Caused by") && !l.StartsWith("In wgpu") && !l.StartsWith("note:")
            && !l.Contains('┌') && !l.Contains('│') && !l.Contains('^') && !l.StartsWith("Validation:") && !l.StartsWith("Shader validation error")).ToList();
        var head = e.Split(':')[0];
        var s = (lines.Count > 0 && e.Contains('\n') ? head + ": " + string.Join(" / ", lines.Skip(1).Take(4)) : e);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"'[^']*'|""[^""]*""|`[^`]*`|\[[^\]]*\]|\d+|Span \{[^}]*\}", "#");
        return s.Length > 160 ? s[..160] : s;
    }

    private static string Trunc(string? s, int n) => s == null ? "" : s.Length > n ? s[..n] + "…" : s;
}

/// <summary>One built-in translator case (<see cref="TranslatorSuite.RunCases"/>): null <see cref="Error"/> = passed.</summary>
public sealed record SuiteCaseResult(string Name, string? Error);

/// <summary>
/// [webgpu] Runs the translator over a shader corpus (<c>&lt;name&gt;__&lt;hash&gt;.vert/.frag</c> pairs, as written by the GL
/// backend's corpus dump): translate → shaderc SPIR-V → caller validation (wgpu modules + pipeline) → SPIR-V layout
/// cross-check. wgpu-free: <c>validate</c> receives the program and returns an error message or null.
/// <see cref="RunCases"/> runs the built-in cases (shapes the corpus may not contain yet: buffer textures, ...).
/// </summary>
public static class TranslatorSuite
{
    public static SuiteResult Run(string corpusDir, Func<TranslatedProgram, string?> validate, GlslTranslateOptions? options = null)
    {
        var res = new SuiteResult();
        var opts = options ?? GlslTranslateOptions.Default;
        var noSpv = new GlslTranslateOptions
        {
            Classify = opts.Classify,
            TextureKind = opts.TextureKind,
            FlipY = opts.FlipY,
            RemapDepth = opts.RemapDepth,
            Optimize = opts.Optimize,
            SamplerlessQueries = opts.SamplerlessQueries,
            SamplerParams = opts.SamplerParams,
            DropUnusedVaryings = opts.DropUnusedVaryings,
            CompileSpirv = false,
        };
        foreach (var vert in Directory.GetFiles(corpusDir, "*.vert").OrderBy(f => f, StringComparer.Ordinal))
        {
            var frag = Path.ChangeExtension(vert, ".frag");
            if (!File.Exists(frag))
                continue;
            var r = new SuiteProgramResult { Name = Path.GetFileNameWithoutExtension(vert) };
            res.Programs.Add(r);
            try
            {
                var sw = Stopwatch.StartNew();
                var p = GlslTranslator.Translate(r.Name, File.ReadAllText(vert), File.ReadAllText(frag), noSpv);
                r.TranslateMs = sw.Elapsed.TotalMilliseconds;
                r.Program = p;
                r.Translated = p.Ok;
                if (!p.Ok)
                {
                    r.FailedAt = "translate";
                    r.Error = string.Join("; ", p.Issues.Where(i => i.Severity == IssueSeverity.Error).Select(i => $"[{i.Code}] {i.Message}"));
                    continue;
                }
                sw.Restart();
                r.SpirvOk = GlslTranslator.CompileSpirv(p, opts.Optimize);
                r.ShadercMs = sw.Elapsed.TotalMilliseconds;
                if (!r.SpirvOk)
                {
                    r.FailedAt = "shaderc";
                    r.Error = string.Join("; ", p.Issues.Where(i => i.Code == "shaderc").Select(i => i.Message));
                    continue;
                }
                r.LayoutMismatches = ProgramLayoutCheck.Verify(p);
                sw.Restart();
                r.ValidateError = validate(p);
                r.ValidateMs = sw.Elapsed.TotalMilliseconds;
                r.Validated = r.ValidateError == null;
                if (!r.Validated)
                {
                    r.FailedAt = "validate";
                    r.Error = r.ValidateError;
                    continue;
                }
                if (r.LayoutMismatches.Count > 0)
                {
                    r.FailedAt = "layout";
                    r.Error = string.Join("; ", r.LayoutMismatches.Take(5));
                }
            }
            catch (Exception ex)
            {
                r.FailedAt ??= "exception";
                r.Error = ex.GetType().Name + ": " + ex.Message;
            }
        }
        return res;
    }
    // ───────────────────────────── built-in cases ─────────────────────────────

    private const string BufVs = @"#version 410 core
layout(location = 0) in vec3 a_pos;
layout(location = 14) in float bdvItem;
uniform mat4 u_viewProj;
uniform highp samplerBuffer bdvItems;
out vec4 v_color;
void main() {
    int b = int(bdvItem) * 5;
    mat4 m = mat4(texelFetch(bdvItems, b), texelFetch(bdvItems, b + 1), texelFetch(bdvItems, b + 2), texelFetch(bdvItems, b + 3));
    v_color = texelFetch( bdvItems, b + 4 );
    gl_Position = u_viewProj * m * vec4(a_pos, 1.0);
}";
    private const string ColorFs = "#version 410 core\nin vec4 v_color; out vec4 o; void main() { o = v_color; }";

    private const string QuadVs = "#version 410 core\nlayout(location = 0) in vec2 a_pos; out vec2 v_uv; void main() { v_uv = a_pos * 0.5 + 0.5; gl_Position = vec4(a_pos, 0.0, 1.0); }";
    private const string IntFs = @"#version 410 core
uniform sampler2D u_tex;
uniform isamplerBuffer u_ids;
uniform usamplerBuffer u_flags;
in vec2 v_uv;
out vec4 o;
void main() {
    int n = textureSize(u_ids);
    ivec4 id = texelFetch(u_ids, int(v_uv.x * float(n)));
    uvec4 f = texelFetch(u_flags, id.x);
    o = texture(u_tex, v_uv) * float(id.y) + vec4(f);
}";

    private const string ParamVs = @"#version 410 core
uniform samplerBuffer items;
layout(location = 0) in vec3 a_pos;
layout(location = 1) in float a_item;
flat out int v_item;
vec4 fetchItem(samplerBuffer buf, int i) { return texelFetch(buf, i); }
void main() { v_item = int(a_item); gl_Position = vec4(a_pos, 1.0) + fetchItem(items, v_item); }";
    private const string ParamFs = @"#version 410 core
uniform samplerBuffer items;
flat in int v_item;
out vec4 o;
vec4 tint(samplerBuffer b, int i, float k) { return texelFetch(b, i) * k + vec4(float(textureSize(b))); }
void main() { o = tint(items, v_item + 1, 0.5); }";

    /// <summary>Translator cases with exact expectations on the layout, both flavours and the SPIR-V (reflection + the
    /// C# layout cross-check); <paramref name="validate"/> (optional) builds each program on a device.</summary>
    public static List<SuiteCaseResult> RunCases(Func<TranslatedProgram, string?>? validate = null)
    {
        var res = new List<SuiteCaseResult>();
        void Case(string name, Func<string?> body)
        {
            string? err;
            try
            {
                err = body();
            }
            catch (Exception e) { err = e.GetType().Name + ": " + e.Message; }
            res.Add(new SuiteCaseResult(name, err));
        }
        string? Common(TranslatedProgram p)
        {
            if (!p.Ok)
                return "translate: " + string.Join("; ", p.Issues.Where(i => i.Severity == IssueSeverity.Error).Select(i => $"[{i.Code}] {i.Message}"));
            if (p.SpirvVertex == null || p.SpirvFragment == null)
                return "no SPIR-V";
            var mm = ProgramLayoutCheck.Verify(p);
            if (mm.Count > 0)
                return "layout vs SPIR-V: " + string.Join("; ", mm.Take(4));
            // the GL flavour still compiles (glslang's GL front end; the device check is webgpu_test --mode storage --backend gl)
            if (!ShadercCompiler.CheckGl(p.GlVertex, GlslStage.Vertex, out var lv))
                return "GL flavour VS: " + GlslTranslator.FirstLines(lv);
            if (!ShadercCompiler.CheckGl(p.GlFragment, GlslStage.Fragment, out var lf))
                return "GL flavour FS: " + GlslTranslator.FirstLines(lf);
            return validate?.Invoke(p) is { } v ? "validate: " + v : null;
        }
        static string? Expect(bool ok, string what) => ok ? null : what;
        // whitespace-insensitive search in generated GLSL
        static bool In(string src, string what) => System.Text.RegularExpressions.Regex.Replace(src, @"\s+", "").Contains(System.Text.RegularExpressions.Regex.Replace(what, @"\s+", ""));
        static SpirvResource[] Storage(byte[] spv) => SpirvReflect.Parse(spv).Resources.Where(r => r.Set == ProgramLayout.StorageGroup).OrderBy(r => r.Binding).ToArray();

        // 1. the batched-draw shape: samplerBuffer + texelFetch in the vertex stage
        Case("buffer texture in the vertex stage", () =>
        {
            var p = GlslTranslator.Translate("case_buffer_vs", BufVs, ColorFs);
            if (Common(p) is { } e)
                return e;
            var L = p.Layout;
            if (L.StorageBuffers.Count != 1)
                return $"{L.StorageBuffers.Count} storage buffers";
            var b = L.StorageBuffers[0];
            return Expect(b.Name == "bdvItems" && b.GlslType == "samplerBuffer" && b.ElementType == "vec4" && b.BaseType == GlslBaseType.Float && b.ElementStride == 16, $"binding {b.Name} {b.GlslType} {b.ElementType}")
                ?? Expect(b.Stages == ShaderStages.Vertex && b.Binding == 0 && b.GlTextureUnit == L.Textures.Count, $"stages {b.Stages} binding {b.Binding} unit {b.GlTextureUnit}")
                ?? Expect(In(p.VulkanVertex, "layout(std430, set = 3, binding = 0) readonly buffer bdvItems_buf { vec4 bdvItems_data[]; };"), "no storage block in the Vulkan VS")
                ?? Expect(In(p.VulkanVertex, "bdvItems_data[ b + 4]") && !In(p.VulkanVertex, "texelFetch") && !In(p.VulkanVertex, "samplerBuffer"), "texelFetch not rewritten")
                ?? Expect(In(p.GlVertex, "samplerBuffer bdvItems") && In(p.GlVertex, "texelFetch(bdvItems, b + 1)"), "GL flavour changed")
                ?? Expect(Storage(p.SpirvVertex!) is [{ Kind: SpirvResourceKind.StorageBuffer, Binding: 0, ReadOnly: true, Fields: [{ RuntimeArray: true, ArrayStride: 16, Offset: 0 }] }], "SPIR-V VS: no read-only std430 vec4[] at set 2 binding 0")
                ?? Expect(Storage(p.SpirvFragment!).Length == 0, "SPIR-V FS has a storage buffer");
        });

        // 2. integer variants, textureSize, next to a regular texture (whose bindings must not move)
        Case("isamplerBuffer / usamplerBuffer + textureSize in the fragment stage", () =>
        {
            var p = GlslTranslator.Translate("case_buffer_int", QuadVs, IntFs);
            if (Common(p) is { } e)
                return e;
            var L = p.Layout;
            if (L.StorageBuffers.Count != 2 || L.Textures.Count != 1)
                return $"{L.StorageBuffers.Count} storage buffers, {L.Textures.Count} textures";
            var (ids, flags) = (L.StorageBuffer("u_ids"), L.StorageBuffer("u_flags"));
            if (ids == null || flags == null)
                return "u_ids / u_flags missing";
            return Expect(ids.ElementType == "ivec4" && ids.BaseType == GlslBaseType.Int && ids.Binding == 0 && ids.GlTextureUnit == 1 && ids.Stages == ShaderStages.Fragment, $"u_ids {ids.ElementType} {ids.Binding} unit {ids.GlTextureUnit} {ids.Stages}")
                ?? Expect(flags.ElementType == "uvec4" && flags.BaseType == GlslBaseType.UInt && flags.Binding == 1 && flags.GlTextureUnit == 2 && flags.Stages == ShaderStages.Fragment, $"u_flags {flags.ElementType} {flags.Binding} unit {flags.GlTextureUnit} {flags.Stages}")
                ?? Expect(L.Textures[0] is { Name: "u_tex", TextureBinding: 0, SamplerBinding: 1 }, "texture bindings moved")
                ?? Expect(In(p.VulkanFragment, "readonly buffer u_ids_buf { ivec4 u_ids_data[]; }") && In(p.VulkanFragment, "readonly buffer u_flags_buf { uvec4 u_flags_data[]; }"), "storage blocks")
                ?? Expect(In(p.VulkanFragment, "int(u_ids_data.length())") && In(p.VulkanFragment, "u_flags_data[id.x]"), "textureSize / texelFetch not rewritten")
                ?? Expect(Storage(p.SpirvFragment!) is [{ Binding: 0, ReadOnly: true }, { Binding: 1, ReadOnly: true }], "SPIR-V FS storage bindings")
                ?? Expect(Storage(p.SpirvVertex!).Length == 0, "SPIR-V VS has a storage buffer");
        });

        // 3. passed to user functions (specialised per buffer, like sampler parameters), shared by both stages
        Case("buffer texture passed to functions, both stages", () =>
        {
            var p = GlslTranslator.Translate("case_buffer_param", ParamVs, ParamFs);
            if (Common(p) is { } e)
                return e;
            var L = p.Layout;
            return Expect(L.StorageBuffers is [{ Name: "items", Binding: 0, Stages: ShaderStages.Vertex | ShaderStages.Fragment }], $"storage {string.Join(",", L.StorageBuffers.Select(b => $"{b.Name}:{b.Stages}"))}")
                ?? Expect(In(p.VulkanVertex, "fetchItem_items_bdv(") && In(p.VulkanFragment, "tint_items_bdv(") && !In(p.VulkanFragment, "samplerBuffer"), "functions not specialised")
                ?? Expect(Storage(p.SpirvVertex!).Length == 1 && Storage(p.SpirvFragment!).Length == 1, "SPIR-V: one storage buffer per stage");
        });

        // 4. what cannot be expressed is reported, not mistranslated
        Case("unsupported buffer texture uses are errors", () =>
        {
            var arr = GlslTranslator.Translate("case_buffer_array", QuadVs, "#version 410 core\nuniform samplerBuffer t[2]; out vec4 o; void main() { o = texelFetch(t[1], 0); }", new GlslTranslateOptions { CompileSpirv = false });
            var split = GlslTranslator.Translate("case_buffer_split", ParamVs, ParamFs, new GlslTranslateOptions { CompileSpirv = false, SamplerParams = SamplerParamMode.Split });
            var call = GlslTranslator.Translate("case_buffer_call", QuadVs, "#version 410 core\nuniform samplerBuffer t; out vec4 o; void main() { o = texelFetch(t, 0, 1); }", new GlslTranslateOptions { CompileSpirv = false });
            bool Has(TranslatedProgram p, string code) => p.Issues.Any(i => i.Severity == IssueSeverity.Error && i.Code == code);
            return Expect(Has(arr, "buffer-array"), "array of samplerBuffer not reported")
                ?? Expect(Has(split, "buffer-param"), "samplerBuffer parameter in Split mode not reported")
                ?? Expect(Has(call, "buffer-call"), "texelFetch with 3 arguments not reported");
        });
        // 5. [wave 3 perf] global const arrays indexed dynamically become frame-block uniforms (values as defaults; naga copies
        //    a dynamically indexed const array into function memory at every access); constant-indexed ones stay const
        Case("dynamically indexed const arrays → frame-block uniforms", () =>
        {
            const string fs = @"#version 410 core
const float K[4] = float[4](0.1, 0.2, 0.3, 0.4);
const vec3 P[3] = vec3[](vec3(1.0, 0.0, 0.0), vec3(0.0, 1.0, 0.0), vec3(0.0, 0.0, 1.0));
const float C[2] = float[2](5.0, 6.0);
in vec2 v_uv;
out vec4 o;
void main() { int i = int(v_uv.x * 3.0); o = vec4(P[i] * K[i + 1], C[1]); }";
            var p = GlslTranslator.Translate("case_const_arrays", QuadVs, fs);
            if (Common(p) is { } e)
                return e;
            var frame = p.Layout.Blocks.FirstOrDefault(b => b.Name == "BdvFrame");
            var k = frame?.Find("K");
            var pp = frame?.Find("P");
            return Expect(k != null && pp != null && frame!.Find("C") == null, "K / P not in BdvFrame (or C moved)")
                ?? Expect(k!.ArrayLength == 4 && k.Default is { Length: 4 } kd && Math.Abs(kd[2] - 0.3) < 1e-9, $"K default {string.Join(",", k.Default ?? Array.Empty<double>())}")
                ?? Expect(pp!.ArrayLength == 3 && pp.Default is { Length: 9 } pd && pd[4] == 1 && pd[8] == 1 && pd[1] == 0, $"P default {string.Join(",", pp.Default ?? Array.Empty<double>())}")
                ?? Expect(!In(p.VulkanFragment, "const float K") && !In(p.GlFragment, "const float K") && In(p.VulkanFragment, "K[i+1].x"), "K not rewritten (Vulkan: padded vec4 + .x)")
                ?? Expect(In(p.VulkanFragment, "const float C[2]") && In(p.GlFragment, "const float C[2]"), "a constant-indexed const array must stay const")
                ?? Expect(p.Issues.Count(i => i.Code == "const-array-uniform") == 2, "const-array-uniform issues");
        });
        return res;
    }
}
