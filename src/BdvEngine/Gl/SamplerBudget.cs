using System.Text;

namespace BdvEngine;

/// <summary>
/// [integration] The texture budget of a program, checked before the driver sees it. GL 4.1 on macOS has a hard limit of 16
/// active samplers per stage (GL_MAX_TEXTURE_IMAGE_UNITS); WebGPU's per-stage limits are the adapter's
/// (maxSampledTexturesPerShaderStage, maxSamplersPerShaderStage — 128 / 16 on Apple GPUs; the engine's frame textures share
/// two samplers there, see docs/native/materials.md "Texture budget").
/// <para>A program over the limit never crashes the engine: it is reported ONCE with one line naming the program, its
/// frame variant, the count against the limit and the samplers split into the material's and the frame's — then its draws
/// are skipped (GL: the program is a no-op stand-in; WebGPU: the translated program is not created), exactly as WebGPU
/// already skipped a program it could not build.</para>
/// </summary>
internal static class SamplerBudget
{
    private static int _glFragLimit = -1, _glVertLimit = -1;

    /// <summary>GL's per-stage limits (queried once per process).</summary>
    public static (int vertex, int fragment) GlLimits(Silk.NET.OpenGL.GL gl)
    {
        if (_glFragLimit < 0)
        {
            gl.GetInteger(Silk.NET.OpenGL.GetPName.MaxTextureImageUnits, out int f);
            gl.GetInteger(Silk.NET.OpenGL.GetPName.MaxVertexTextureImageUnits, out int v);
            _glFragLimit = f > 0 ? f : 16;
            _glVertLimit = v > 0 ? v : 16;
        }
        return (_glVertLimit, _glFragLimit);
    }

    /// <summary>Upper bound of a stage's samplers from the raw text (every declaration, active or not): when it is within
    /// the limit, the precise census (preprocessing + reachability) is skipped.</summary>
    private static int Declared(string src)
    {
        int n = 0, i = 0;
        while ((i = src.IndexOf("sampler", i, StringComparison.Ordinal)) >= 0)
        {
            n++;
            i += 7;
        }
        return n;
    }

    /// <summary>The samplers a stage really uses (what GL counts), or null when the cheap bound says it cannot be over
    /// <paramref name="limit"/>.</summary>
    public static List<GlslActive.SamplerUse>? Census(string src, int limit)
    {
        if (Declared(src) <= limit)
            return null;
        return GlslActive.Samplers(GlslActive.Text(src));
    }

    public static int Count(List<GlslActive.SamplerUse> uses)
    {
        int n = 0;
        foreach (var u in uses)
        if (u.Used)
            n += u.Count;
        return n;
    }

    /// <summary>The one-line report: <c>[budget] program 'x' [sun=box spots=0] needs 17 fragment samplers, the limit is 16:
    /// material 12 (…) + frame 5 (…); its draws are skipped</c>.</summary>
    public static string Report(string backend, string program, string? tag, string stage, string what, int count, int limit, IEnumerable<string> names)
    {
        var mat = new List<string>();
        var frame = new List<string>();
        foreach (var n in names)
            (SurfaceFrame.IsFrameSampler(n) ? frame : mat).Add(n);
        var sb = new StringBuilder();
        sb.Append('[').Append(backend).Append("] texture budget: program '").Append(program).Append('\'');
        if (!string.IsNullOrEmpty(tag))
            sb.Append(" [").Append(tag).Append(']');
        sb.Append(" needs ").Append(count).Append(' ').Append(stage).Append(' ').Append(what).Append(", the limit is ").Append(limit)
          .Append(": material ").Append(mat.Count).Append(" (").Append(string.Join(' ', mat)).Append(") + frame ").Append(frame.Count)
          .Append(" (").Append(string.Join(' ', frame)).Append("); its draws are skipped");
        return sb.ToString();
    }

    /// <summary>GL: check both stages before link. Null = within budget; else the report line.</summary>
    public static string? CheckGl(Silk.NET.OpenGL.GL gl, string name, string? tag, string vs, string fs)
    {
        var (vl, fl) = GlLimits(gl);
        var f = Census(fs, fl);
        if (f != null && Count(f) > fl)
            return Report("gl", name, tag, "fragment", "samplers", Count(f), fl, UsedNames(f));
        var v = Census(vs, vl);
        if (v != null && Count(v) > vl)
            return Report("gl", name, tag, "vertex", "samplers", Count(v), vl, UsedNames(v));
        return null;
    }

    private static IEnumerable<string> UsedNames(List<GlslActive.SamplerUse> uses)
    {
        foreach (var u in uses)
        if (u.Used)
            yield return u.Count > 1 ? $"{u.Name}[{u.Count}]" : u.Name;
    }

    /// <summary>True when a GL link log says the program exceeded a sampler limit (the census missed it: still survivable).</summary>
    public static bool IsBudgetLinkError(string log) =>
        log.Contains("sampler", StringComparison.OrdinalIgnoreCase)
        && (log.Contains("exceed", StringComparison.OrdinalIgnoreCase) || log.Contains("limit", StringComparison.OrdinalIgnoreCase) || log.Contains("too many", StringComparison.OrdinalIgnoreCase));

    // ── per-program report (gates: check_samplers) ──
    /// <summary>Every program checked or built, with its sampler counts (GL: active samplers per stage from the driver;
    /// WebGPU: textures / sampler bindings per stage of the translated layout). Filled only when <see cref="Record"/> is on
    /// (<c>BDV_SAMPLER_REPORT=1</c>), printed by <see cref="PrintReport"/>.</summary>
    public static bool Record = Environment.GetEnvironmentVariable("BDV_SAMPLER_REPORT") == "1";
    private static readonly List<string> _lines = new();
    public static void Add(string line)
    {
        if (!Record)
            return;
        lock (_lines)
            _lines.Add(line);
    }
    public static void PrintReport()
    {
        if (!Record)
            return;
        lock (_lines)
        foreach (var l in _lines)
            Console.WriteLine("[samplers] " + l);
    }
}
