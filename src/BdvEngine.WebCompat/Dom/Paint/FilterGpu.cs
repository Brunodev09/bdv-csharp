using System.Numerics;
using System.Text;
using Silk.NET.OpenGL;

namespace BdvEngine.Dom.Paint;

// [dom-filter] Runs a FilterChain on the GPU over a composited layer (Filter Effects 1, Chrome / Skia semantics).
//
// The chain's graph is planned once per structure (FilterPlan, cached by the chain's key): primitives that only read their
// inputs at one point each (flood, image, tile, offset, colour matrix, component transfer, composite, blend, merge,
// displacement, drop-shadow tint, colour-space conversions) are FUSED into one generated fragment shader per materialised
// node, each primitive a GLSL function of the device pixel; primitives that need neighbourhoods (Gaussian blur, morphology,
// convolution, lighting) and feTurbulence (cached between frames) are their own passes over a materialised input. A node is
// materialised when it is the output, a special's input, or when fusing would evaluate it too often. All parameters are
// uniforms (an attribute animation re-runs the passes with new uniforms: no compile, no allocation); textures are layer-sized
// RGBA8 targets from the layer pool, released as soon as their last reader ran.

internal enum PassKind : byte
{
    Fused, Blur, Morph, Convolve, Light, Turb, Image
}

internal sealed class FxShader : Shader
{
    public FxShader(string name, string vs, string fs) : base(name) { LenientUniforms = true; Load(vs, fs); }
}

/// <summary>[dom-filter] One pass of a plan: computes node <see cref="Node"/> into a layer-sized texture.</summary>
internal sealed class FxPass
{
    public PassKind Kind;
    public int Node;
    /// <summary>Specials: the input (planned node, or FxNode.Src / SrcAlpha / None).</summary>
    public int Input = FxNode.None;
    public FxShader? Shader;
    /// <summary>Fused: the nodes whose parameters the pass reads (with their uniform slot), and its textures.</summary>
    public int[] SlotNodes = Array.Empty<int>(), Slots = Array.Empty<int>();
    public (int unit, int kind, int node)[] Tex = Array.Empty<(int, int, int)>();   // kind: 0 source, 1 node texture, 2 image, 3 LUT
    public int NumV;
    public Vector4[] V = Array.Empty<Vector4>();
    public bool ToSrgb;
}

/// <summary>[dom-filter] A chain structure planned into passes (shared by every chain with the same <see cref="FilterChain.Key"/>).</summary>
internal sealed class FilterPlan
{
    public int Count;
    public FxKind[] Kind = Array.Empty<FxKind>();
    public int[] A = Array.Empty<int>(), B = Array.Empty<int>(), Mode = Array.Empty<int>(), Mode2 = Array.Empty<int>();
    public int[][] M = Array.Empty<int[]>();
    /// <summary>Planned node → chain node (−1: a conversion the planner added, its region is its input's).</summary>
    public int[] Orig = Array.Empty<int>();
    public bool[] Lin = Array.Empty<bool>(), OutLin = Array.Empty<bool>(), Mat = Array.Empty<bool>();
    /// <summary>Per planned node: a Gaussian blur read only by fused passes — its downscaled result (σ &gt; 4) is not scaled back
    /// up into a layer-sized target, the readers sample the small one bilinearly (what the up pass did), one full-size pass less.</summary>
    public bool[] LowRes = Array.Empty<bool>();
    public FxPass[] Passes = Array.Empty<FxPass>();
    public int Out;
    /// <summary>Per planned node: the last pass that reads its texture.</summary>
    public int[] LastUse = Array.Empty<int>();

    private static readonly Dictionary<string, FilterPlan> _cache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, FxShader> _shaders = new(StringComparer.Ordinal);
    private static readonly bool _unfused = Environment.GetEnvironmentVariable("BDV_DOM_FILTER_UNFUSED") == "1";
    /// <summary>Distinct generated programs so far (diagnostics).</summary>
    public static int Programs => _shaders.Count;

    public static FilterPlan For(FilterChain c)
    {
        if (_cache.TryGetValue(c.Key, out var p))
            return p;
        p = Build(c);
        if (_cache.Count > 256)
            _cache.Clear();
        _cache[c.Key] = p;
        return p;
    }

    internal static bool IsSpecial(FxKind k) => k is FxKind.Blur or FxKind.Morphology or FxKind.Convolve or FxKind.DiffuseLighting or FxKind.SpecularLighting;

    /// <summary>Does <paramref name="k"/> read input <paramref name="which"/> (0 in, 1 in2, 2 merge) in its own colour space?
    /// Blink converts every primitive's inputs to its operating space (offset, tile and displacement too: their result is
    /// tagged with it, which the CSS functions after a url() stage inherit); tint and lighting read only alpha.</summary>
    private static bool Converts(FxKind k, int which) => k is not (FxKind.Tint or FxKind.DiffuseLighting or FxKind.SpecularLighting or FxKind.Convert);

    private static FilterPlan Build(FilterChain c)
    {
        var kind = new List<FxKind>();
        var a = new List<int>();
        var b = new List<int>();
        var m = new List<int[]>();
        var orig = new List<int>();
        var lin = new List<bool>();
        var mode = new List<int>();
        var mode2 = new List<int>();
        var outLin = new List<bool>();
        bool OL(int x) => x >= 0 && outLin[x];
        void Add(FxKind k, int x, int y, int[] mm, int o, bool l, int md, int md2, bool ol)
        {
            kind.Add(k);
            a.Add(x);
            b.Add(y);
            m.Add(mm);
            orig.Add(o);
            lin.Add(l);
            mode.Add(md);
            mode2.Add(md2);
            outLin.Add(ol);
        }
        for (int i = 0; i < c.Count; i++)
        {
            var nd = c.N[i];
            bool crop = nd.Kind == FxKind.Convert && nd.Mode3 == 9;
            // CSS filter functions (and the chain's crops) work in their input's colour space: after a linearRGB url() stage
            // Chrome blurs / colour-matrixes in linear light, and the chain converts to sRGB at its end
            bool l = crop ? OL(c.In1[i]) : nd.Css ? (c.Ins[i].Length > 0 ? OL(c.Ins[i][^1]) : OL(c.In1[i])) : nd.Linear;
            // output spaces: feImage is sRGB, offset / tile / displacement pass their input's through (chain nodes are in
            // topological order)
            bool ol = nd.Kind == FxKind.Image ? false : l;   // (feImage "does not perform colour interpolation": sRGB)
            Add(nd.Kind, c.In1[i], c.In2[i], c.Ins[i], i, l, nd.Mode, nd.Mode2, ol);
        }
        // a special reads a texture in its own space: convert its input first when the spaces differ
        int n0 = kind.Count;
        for (int i = 0; i < n0; i++)
        {
            if (!IsSpecial(kind[i]))
                continue;
            int x = a[i];
            if (x is FxNode.None or FxNode.SrcAlpha)
                continue;
            bool from = x == FxNode.Src ? false : outLin[x];
            // (lighting reads only the alpha: no conversion; an feImage raster covers its cropped subregion only, not the
            // layer a special reads: copied out)
            bool to = kind[i] is FxKind.DiffuseLighting or FxKind.SpecularLighting ? from : lin[i];
            if (from == to && (x < 0 || kind[x] != FxKind.Image))
                continue;
            Add(FxKind.Convert, x, FxNode.None, Array.Empty<int>(), -1, to, 0, 0, to);
            a[i] = kind.Count - 1;
        }
        // the output: in sRGB, and never a cached turbulence texture
        int outNode = c.Out;
        if (kind[outNode] is FxKind.Turbulence or FxKind.Image || (IsSpecial(kind[outNode]) && outLin[outNode]))
        {
            Add(FxKind.Convert, outNode, FxNode.None, Array.Empty<int>(), -1, false, 0, 0, false);
            outNode = kind.Count - 1;
        }
        var p = new FilterPlan
        {
            Count = kind.Count,
            Kind = kind.ToArray(),
            A = a.ToArray(),
            B = b.ToArray(),
            M = m.ToArray(),
            Orig = orig.ToArray(),
            Lin = lin.ToArray(),
            OutLin = outLin.ToArray(),
            Mode = mode.ToArray(),
            Mode2 = mode2.ToArray(),
            Out = outNode,
        };
        int n = p.Count;
        var mat = new bool[n];
        p.Mat = mat;
        mat[outNode] = true;
        for (int i = 0; i < n; i++)
            if (IsSpecial(p.Kind[i]) || p.Kind[i] == FxKind.Turbulence)
            {
                mat[i] = true;
                if (p.A[i] >= 0)
                    mat[p.A[i]] = true;
            }
            else if (p.Kind[i] == FxKind.Image)
                mat[i] = true;   // rasterised once into its cropped subregion (cubic sampling is 16 reads)
        var live = new bool[n];
        void Mark(int x)
        {
            if (x < 0 || live[x])
                return;
            live[x] = true;
            foreach (var y in p.InputsOf(x))
                Mark(y);
        }
        Mark(outNode);
        if (_unfused)
        for (int i = 0; i < n; i++)
        if (live[i])
            mat[i] = true;
        // fusing a node read by several consumers evaluates it once per read: materialise it when that gets expensive
        var consumers = new int[n];
        for (int i = 0; i < n; i++)
        if (live[i])
        foreach (var y in p.InputsOf(i))
        if (y >= 0)
            consumers[y]++;
        for (bool again = true; again;)
        {
            again = false;
            var memo = new int[n];
            Array.Fill(memo, -1);
            for (int i = 0; i < n; i++)
                if (live[i] && !mat[i] && consumers[i] >= 2 && p.Cost(i, memo) * consumers[i] >= 12)
                {
                    mat[i] = true;
                    again = true;
                    break;
                }
        }
        p.LowRes = new bool[n];
        if (!_unfused)
            for (int i = 0; i < n; i++)
            {
                if (p.Kind[i] != FxKind.Blur || i == outNode || !live[i])
                    continue;
                bool ok = true;
                for (int j = 0; j < n && ok; j++)
                    if (live[j] && (IsSpecial(p.Kind[j]) || p.Kind[j] == FxKind.Turbulence) && p.InputsOf(j).Contains(i))
                        ok = false;
                p.LowRes[i] = ok;
            }
        // passes in dependency order; a fused pass that would bind more than 6 textures gets its heaviest input split off
        var passes = new List<FxPass>();
        var done = new bool[n];
        void Visit(int x)
        {
            if (x < 0 || done[x])
                return;
            done[x] = true;
            foreach (var y in p.InputsOf(x))
                Visit(y);
            if (mat[x])
                AddPass(x);
        }
        void AddPass(int x)
        {
            var pass = p.MakePass(x, force: false);
            if (pass == null)
            {
                int best = p.HeaviestFusedInput(x);
                if (best >= 0)
                {
                    mat[best] = true;
                    AddPass(best);
                    AddPass(x);
                    return;
                }
                pass = p.MakePass(x, force: true)!;
            }
            passes.Add(pass);
        }
        Visit(outNode);
        p.Passes = passes.ToArray();
        p.LastUse = new int[n];
        Array.Fill(p.LastUse, -1);
        for (int pi = 0; pi < p.Passes.Length; pi++)
        {
            var ps = p.Passes[pi];
            if (ps.Kind == PassKind.Fused)
            {
                foreach (var (_, k, nd) in ps.Tex)
                if (k == 1)
                    p.LastUse[nd] = pi;
            }
            else if (ps.Input >= 0)
                p.LastUse[ps.Input] = pi;
        }
        return p;
    }

    internal IEnumerable<int> InputsOf(int i)
    {
        switch (Kind[i])
        {
            case FxKind.Flood:
            case FxKind.Image:
            case FxKind.Turbulence:
            case FxKind.Empty:
                yield break;
            case FxKind.Merge:
                foreach (var x in M[i])
                    yield return x;
                yield break;
            case FxKind.Composite:
            case FxKind.Blend:
            case FxKind.Displacement:
                yield return A[i];
                yield return B[i];
                yield break;
            default:
                yield return A[i];
                yield break;
        }
    }

    /// <summary>Texture reads to evaluate node <paramref name="i"/> once (fusing through unmaterialised inputs).</summary>
    private int Cost(int i, int[] memo)
    {
        if (i < 0)
            return i == FxNode.None ? 0 : 1;
        if (memo[i] >= 0)
            return memo[i];
        // (a displacement's unpremultiply + displaced read chain weighs like several reads: a displaced image consumed three
        // times — MOTHLIGHT's torn desk under the RGB split — is worth one pass of its own)
        int c = Kind[i] switch
        {
            FxKind.ComponentTransfer => 1,
            FxKind.Displacement => 4,
            _ => 0
        };
        foreach (var y in InputsOf(i))
            c += y >= 0 && Mat[y] ? 1 : Cost(y, memo);
        return memo[i] = Math.Min(c, 1 << 20);
    }

    /// <summary>The unmaterialised node in <paramref name="root"/>'s fused closure that binds the most textures.</summary>
    private int HeaviestFusedInput(int root)
    {
        int best = -1, bestN = 0;
        var seen = new HashSet<int>();
        void Walk(int x)
        {
            if (x < 0 || !seen.Add(x))
                return;
            if (x != root)
            {
                if (Mat[x])
                    return;
                var t = new List<(int, int)>();
                Collect(x, t, new HashSet<int>(), x);
                if (t.Count > bestN)
                {
                    bestN = t.Count;
                    best = x;
                }
            }
            foreach (var y in InputsOf(x))
                Walk(y);
        }
        Walk(root);
        return best;
    }

    /// <summary>The textures a fused pass rooted at <paramref name="root"/> binds (0 source, 1 node texture, 2 image, 3 LUT),
    /// walking <paramref name="x"/>'s inputs.</summary>
    private void Collect(int x, List<(int kind, int node)> t, HashSet<int> seen, int root)
    {
        if (x == FxNode.Src || x == FxNode.SrcAlpha)
        {
            if (!t.Contains((0, 0)))
                t.Insert(0, (0, 0));
            return;
        }
        if (x < 0 || !seen.Add(x))
            return;
        if (Mat[x] && x != root)
        {
            t.Add((1, x));
            return;
        }
        if (Kind[x] == FxKind.Image)
            t.Add((2, x));
        if (Kind[x] == FxKind.ComponentTransfer)
            t.Add((3, x));
        foreach (var y in InputsOf(x))
            Collect(y, t, seen, root);
    }

    // ── code generation ──────────────────────────────────────────────────────────

    private static readonly int[] Units = { 8, 9, 11, 12, 13, 14 };

    internal const string Vs = @"#version 410 core
uniform vec4 u_L;
out vec2 v_p;
void main(){
    vec2 c = vec2(float(gl_VertexID & 1), float((gl_VertexID >> 1) & 1));
    v_p = vec2(u_L.x + c.x * u_L.z, u_L.y + (1.0 - c.y) * u_L.w);
    gl_Position = vec4(c * 2.0 - 1.0, 0.0, 1.0);
}";

    internal const string Prelude = @"#version 410 core
in vec2 v_p;
out vec4 o;
uniform vec4 u_L;
vec4 ld(sampler2D t, vec2 p) {
    vec2 q = floor(p - u_L.xy);
    if (q.x < 0.0 || q.y < 0.0 || q.x >= u_L.z || q.y >= u_L.w) return vec4(0.0);
    return texelFetch(t, ivec2(int(q.x), int(u_L.w - 1.0 - q.y)), 0);
}
bool outR(vec2 p, vec4 r) { return p.x < r.x || p.y < r.y || p.x >= r.z || p.y >= r.w; }
vec4 ldb(sampler2D t, vec2 p, vec4 k) {
    vec2 q = floor(p - u_L.xy);
    if (q.x < 0.0 || q.y < 0.0 || q.x >= u_L.z || q.y >= u_L.w) return vec4(0.0);
    return textureLod(t, (vec2(q.x, u_L.w - 1.0 - q.y) + 0.5) * k.xy / k.zw, 0.0);
}
vec4 unpre(vec4 c) { return c.a > 0.0 ? vec4(clamp(c.rgb / c.a, 0.0, 1.0), c.a) : vec4(0.0); }
vec4 pre(vec4 c) { return vec4(c.rgb * c.a, c.a); }
vec3 s2l(vec3 c) { return mix(c / 12.92, pow((c + 0.055) / 1.055, vec3(2.4)), step(vec3(0.04045), c)); }
vec3 l2s(vec3 c) { return mix(c * 12.92, 1.055 * pow(c, vec3(1.0 / 2.4)) - 0.055, step(vec3(0.0031308), c)); }
vec4 toL(vec4 c) { vec4 u = unpre(c); return pre(vec4(s2l(u.rgb), u.a)); }
vec4 toS(vec4 c) { vec4 u = unpre(c); return pre(vec4(l2s(u.rgb), u.a)); }
";

    /// <summary>feImage sampling as Chrome draws the image (Skia's high quality): Mitchell–Netravali cubic (B = C = ⅓) when
    /// magnified, edge texels clamped, the result clamped to valid premultiplied colour; trilinear mipmaps when minified.</summary>
    private const string ImageFns = @"
vec4 ldr(sampler2D t, vec2 p, vec4 o) {
    vec2 q = floor(p - o.xy);
    if (q.x < 0.0 || q.y < 0.0 || q.x >= o.z || q.y >= o.w) return vec4(0.0);
    return texelFetch(t, ivec2(int(q.x), int(o.w) - 1 - int(q.y)), 0);
}
float mk(float x) {
    x = abs(x);
    if (x < 1.0) return ((7.0 * x - 12.0) * x * x + 16.0 / 3.0) / 6.0;
    if (x < 2.0) return (((-7.0 / 3.0 * x + 12.0) * x - 20.0) * x + 32.0 / 3.0) / 6.0;
    return 0.0;
}
vec4 img(sampler2D t, vec2 q, float mag) {
    if (mag < 0.999) return texture(t, q);
    ivec2 sz = textureSize(t, 0);
    if (mag < 1.001) return texelFetch(t, clamp(ivec2(floor(q * vec2(sz))), ivec2(0), sz - 1), 0);   // 1:1 (Skia: nearest)
    vec2 x = q * vec2(sz) - 0.5, f = floor(x), fr = x - f;
    vec4 wx = vec4(mk(1.0 + fr.x), mk(fr.x), mk(1.0 - fr.x), mk(2.0 - fr.x));
    vec4 wy = vec4(mk(1.0 + fr.y), mk(fr.y), mk(1.0 - fr.y), mk(2.0 - fr.y));
    ivec2 b = ivec2(f) - 1, hi = sz - 1;
    vec4 acc = vec4(0.0);
    for (int j = 0; j < 4; j++) {
        vec4 row = vec4(0.0);
        for (int i = 0; i < 4; i++) row += wx[i] * texelFetch(t, clamp(b + ivec2(i, j), ivec2(0), hi), 0);
        acc += wy[j] * row;
    }
    acc = clamp(acc, 0.0, 1.0);
    return vec4(min(acc.rgb, vec3(acc.a)), acc.a);
}
";

    private const string BlendFns = @"
float lum(vec3 c) { return dot(c, vec3(0.3, 0.59, 0.11)); }
vec3 clipColor(vec3 c) {
    float l = lum(c), n = min(min(c.r, c.g), c.b), x = max(max(c.r, c.g), c.b);
    if (n < 0.0) c = l + (c - l) * l / (l - n);
    if (x > 1.0) c = l + (c - l) * (1.0 - l) / (x - l);
    return c;
}
vec3 setLum(vec3 c, float l) { return clipColor(c + (l - lum(c))); }
float sat(vec3 c) { return max(max(c.r, c.g), c.b) - min(min(c.r, c.g), c.b); }
vec3 setSat(vec3 c, float s) { float mx = max(max(c.r, c.g), c.b), mn = min(min(c.r, c.g), c.b); return mx > mn ? (c - mn) * s / (mx - mn) : vec3(0.0); }
float dodge(float b, float s) { return b == 0.0 ? 0.0 : s >= 1.0 ? 1.0 : min(1.0, b / (1.0 - s)); }
float burn(float b, float s) { return b >= 1.0 ? 1.0 : s <= 0.0 ? 0.0 : 1.0 - min(1.0, (1.0 - b) / s); }
float hard(float b, float s) { return s <= 0.5 ? b * 2.0 * s : b + (2.0 * s - 1.0) - b * (2.0 * s - 1.0); }
float soft(float b, float s) {
    if (s <= 0.5) return b - (1.0 - 2.0 * s) * b * (1.0 - b);
    float d = b <= 0.25 ? ((16.0 * b - 12.0) * b + 4.0) * b : sqrt(b);
    return b + (2.0 * s - 1.0) * (d - b);
}
vec3 blendFn(vec3 b, vec3 s, int m) {
    if (m == 1) return b * s;
    if (m == 2) return b + s - b * s;
    if (m == 3) return vec3(hard(s.r, b.r), hard(s.g, b.g), hard(s.b, b.b));
    if (m == 4) return min(b, s);
    if (m == 5) return max(b, s);
    if (m == 6) return vec3(dodge(b.r, s.r), dodge(b.g, s.g), dodge(b.b, s.b));
    if (m == 7) return vec3(burn(b.r, s.r), burn(b.g, s.g), burn(b.b, s.b));
    if (m == 8) return vec3(hard(b.r, s.r), hard(b.g, s.g), hard(b.b, s.b));
    if (m == 9) return vec3(soft(b.r, s.r), soft(b.g, s.g), soft(b.b, s.b));
    if (m == 10) return abs(b - s);
    if (m == 11) return b + s - 2.0 * b * s;
    if (m == 12) return setLum(setSat(s, sat(b)), lum(b));
    if (m == 13) return setLum(setSat(b, sat(s)), lum(b));
    if (m == 14) return setLum(s, lum(b));
    if (m == 15) return setLum(b, lum(s));
    return s;
}
vec4 blendPm(vec4 s, vec4 d, int m) {
    vec3 cs = s.a > 0.0 ? s.rgb / s.a : vec3(0.0), cb = d.a > 0.0 ? d.rgb / d.a : vec3(0.0);
    vec3 r = s.rgb * (1.0 - d.a) + d.rgb * (1.0 - s.a) + s.a * d.a * clamp(blendFn(cb, cs, m), 0.0, 1.0);
    return vec4(r, s.a + d.a - s.a * d.a);
}
";

    /// <summary>The pass computing <paramref name="root"/>: a special / turbulence pass, or a generated fused shader (null
    /// when it would bind more than 6 textures and <paramref name="force"/> is false).</summary>
    private FxPass? MakePass(int root, bool force)
    {
        if (Kind[root] == FxKind.Turbulence)
            return new FxPass { Kind = PassKind.Turb, Node = root, Shader = Turbulence() };
        if (Kind[root] == FxKind.Image)
            return new FxPass { Kind = PassKind.Image, Node = root, Shader = ImageShader() };
        if (IsSpecial(Kind[root]))
        {
            var k = Kind[root] switch
            {
                FxKind.Blur => PassKind.Blur,
                FxKind.Morphology => PassKind.Morph,
                FxKind.Convolve => PassKind.Convolve,
                _ => PassKind.Light
            };
            return new FxPass { Kind = k, Node = root, Input = A[root] };
        }
        // the textures, the source first
        var texList = new List<(int kind, int node)>();
        Collect(root, texList, new HashSet<int>(), root);
        if (texList.Count > Units.Length && !force)
            return null;
        var tex = new (int unit, int kind, int node)[Math.Min(texList.Count, Units.Length)];
        for (int i = 0; i < tex.Length; i++)
            tex[i] = (Units[i], texList[i].kind, texList[i].node);
        string T(int kind, int node)
        {
            foreach (var t in tex)
            if (t.kind == kind && t.node == node)
                return "t" + t.unit;
            return "t" + Units[^1];
        }
        bool src = texList.Count > 0 && texList[0].kind == 0;
        var body = new StringBuilder();
        var slots = new List<(int node, int slot)>();
        var emitted = new HashSet<int>();
        int nv = 1;   // slot 0: the source's region (the first stage's filter region)
        bool blend = false, images = false;
        string Fn(int x) => x == FxNode.Src ? "nS" : x == FxNode.SrcAlpha ? "nSA" : x == FxNode.None ? "nZ" : "n" + x;
        bool OL(int x) => x >= 0 && OutLin[x];
        string In(int consumer, int x, int which, string pos)
        {
            string call = Fn(x) + "(" + pos + ")";
            if (x != FxNode.None && Converts(Kind[consumer], which) && OL(x) != Lin[consumer])
                call = (Lin[consumer] ? "toL(" : "toS(") + call + ")";
            return call;
        }
        string Ch(int c) => c switch
        {
            0 => "r",
            1 => "g",
            2 => "b",
            _ => "a"
        };
        void Emit(int x)
        {
            if (x < 0 || !emitted.Add(x))
                return;
            bool read = Mat[x] && x != root;
            if (!read)
            foreach (var y in InputsOf(x))
                Emit(y);
            int s = nv++;
            slots.Add((x, s));
            var f = new StringBuilder();
            f.Append("vec4 ").Append(Fn(x)).Append("(vec2 p) {\n    if (outR(p, u_v[").Append(s).Append("])) return vec4(0.0);\n");
            if (read && Kind[x] == FxKind.Image)
            {
                // an image raster covers the node's cropped subregion only: its origin in the next slot
                f.Append($"    return ldr({T(1, x)}, p, u_v[{nv++}]);\n}}\n");
                body.Append(f);
                images = true;
                return;
            }
            if (read && Kind[x] == FxKind.Blur && LowRes[x])
            {
                // a downscaled blur: its small texture, bilinearly (scale and size in the next slot)
                f.Append($"    return ldb({T(1, x)}, p, u_v[{nv++}]);\n}}\n");
                body.Append(f);
                return;
            }
            if (read)
            {
                f.Append("    return ld(").Append(T(1, x)).Append(", p);\n}\n");
                body.Append(f);
                return;
            }
            switch (Kind[x])
            {
                case FxKind.Flood:
                    f.Append($"    return u_v[{nv++}];\n");
                    break;
                case FxKind.Image:
                    f.Append($"    vec4 r = u_v[{nv}]; vec2 q = (p - r.xy) / r.zw;\n");
                    f.Append("    if (q.x < 0.0 || q.y < 0.0 || q.x >= 1.0 || q.y >= 1.0) return vec4(0.0);\n");
                    f.Append($"    return img({T(2, x)}, q, u_v[{nv + 1}].x);\n");
                    nv += 2;
                    images = true;
                    break;
                case FxKind.Tile:
                    f.Append($"    vec4 t = u_v[{nv++}]; if (t.z <= 0.0 || t.w <= 0.0) return vec4(0.0);\n    vec2 q = t.xy + mod(p - t.xy, t.zw);\n");
                    f.Append($"    return {In(x, A[x], 0, "floor(q) + 0.5")};\n");
                    break;
                case FxKind.Offset:
                    // nearest sampling with anti-aliased edges, like Skia drawing the input at a fractional translate
                    f.Append($"    vec2 d = u_v[{nv}].xy; vec4 c = {In(x, A[x], 0, "floor(p - d) + 0.5")};\n");
                    f.Append($"    vec4 bb = u_v[{nv + 1}] + vec4(d, d); vec2 lo = max(p - 0.5, bb.xy), hi = min(p + 0.5, bb.zw);\n");
                    f.Append("    return c * clamp(hi.x - lo.x, 0.0, 1.0) * clamp(hi.y - lo.y, 0.0, 1.0);\n");
                    nv += 2;
                    break;
                case FxKind.ColorMatrix:
                    f.Append($"    vec4 u = unpre({In(x, A[x], 0, "p")});\n");
                    f.Append($"    vec4 r = vec4(dot(u_v[{nv}], u), dot(u_v[{nv + 1}], u), dot(u_v[{nv + 2}], u), dot(u_v[{nv + 3}], u)) + u_v[{nv + 4}];\n");
                    f.Append("    return pre(clamp(r, 0.0, 1.0));\n");
                    nv += 5;
                    break;
                case FxKind.ComponentTransfer:
                    {
                        string t = T(3, x);
                        f.Append($"    vec4 u = unpre({In(x, A[x], 0, "p")}); ivec4 ix = ivec4(clamp(u, 0.0, 1.0) * 255.0 + 0.5);\n");
                        f.Append($"    return pre(vec4(texelFetch({t}, ivec2(ix.r, 0), 0).r, texelFetch({t}, ivec2(ix.g, 0), 0).g, texelFetch({t}, ivec2(ix.b, 0), 0).b, texelFetch({t}, ivec2(ix.a, 0), 0).a));\n");
                        break;
                    }
                case FxKind.Composite:
                    f.Append($"    vec4 a = {In(x, A[x], 0, "p")}, b = {In(x, B[x], 1, "p")};\n");
                    f.Append(Mode[x] switch
                    {
                        1 => "    return a * b.a;\n",
                        2 => "    return a * (1.0 - b.a);\n",
                        3 => "    return a * b.a + b * (1.0 - a.a);\n",
                        4 => "    return a * (1.0 - b.a) + b * (1.0 - a.a);\n",
                        5 => $"    vec4 k = u_v[{nv}]; vec4 r = clamp(k.x * a * b + k.y * a + k.z * b + k.w, 0.0, 1.0); return vec4(min(r.rgb, vec3(r.a)), r.a);\n",
                        6 => "    return min(a + b, vec4(1.0));\n",
                        _ => "    return a + b * (1.0 - a.a);\n",
                    });
                    if (Mode[x] == 5)
                        nv++;
                    break;
                case FxKind.Blend:
                    f.Append($"    vec4 s = {In(x, A[x], 0, "p")}, d = {In(x, B[x], 1, "p")};\n");
                    if (Mode[x] == 0)
                        f.Append("    return s + d * (1.0 - s.a);\n");
                    else
                    {
                        f.Append($"    return blendPm(s, d, {Mode[x]});\n");
                        blend = true;
                    }
                    break;
                case FxKind.Merge:
                    f.Append("    vec4 r = vec4(0.0), c;\n");
                    foreach (var y in M[x])
                        f.Append($"    c = {In(x, y, 2, "p")}; r = c + r * (1.0 - c.a);\n");
                    f.Append("    return r;\n");
                    break;
                case FxKind.Displacement:
                    // Skia's displacement: the map unpremultiplied, the image read nearest at the displaced point
                    f.Append($"    vec4 m = unpre({In(x, B[x], 1, "p")});\n");
                    f.Append($"    vec2 q = p + u_v[{nv++}].xy * (vec2(m.{Ch(Mode[x])}, m.{Ch(Mode2[x])}) - 0.5);\n");
                    f.Append($"    return {In(x, A[x], 0, "floor(q) + 0.5")};\n");
                    break;
                case FxKind.Tint:
                    f.Append($"    return u_v[{nv++}] * {Fn(A[x])}(p).a;\n");
                    break;
                case FxKind.Convert:
                    {
                        bool from = OL(A[x]), to = OutLin[x];
                        f.Append(from == to ? $"    return {Fn(A[x])}(p);\n" : to ? $"    return toL({Fn(A[x])}(p));\n" : $"    return toS({Fn(A[x])}(p));\n");
                        break;
                    }
                default:
                    f.Append("    return vec4(0.0);\n");
                    break;
            }
            f.Append("}\n");
            body.Append(f);
        }
        Emit(root);
        int nvAlloc = Math.Max(8, (nv + 7) / 8 * 8);
        var sb = new StringBuilder(Prelude);
        sb.Append($"uniform vec4 u_v[{nvAlloc}];\n");
        foreach (var t in tex)
            sb.Append($"uniform sampler2D t{t.unit};\n");
        if (blend)
            sb.Append(BlendFns);
        if (images)
            sb.Append(ImageFns);
        if (src)
            sb.Append($"vec4 nS(vec2 p) {{ if (outR(p, u_v[0])) return vec4(0.0); return ld({T(0, 0)}, p); }}\n")
                   .Append("vec4 nSA(vec2 p) { return vec4(0.0, 0.0, 0.0, nS(p).a); }\n");
        sb.Append("vec4 nZ(vec2 p) { return vec4(0.0); }\n");
        sb.Append(body);
        bool toSrgb = root == Out && OutLin[root];
        sb.Append("void main() {\n    vec4 c = ").Append(Fn(root)).Append("(v_p);\n").Append(toSrgb ? "    o = toS(c);\n" : "    o = c;\n").Append("}\n");
        string fs = sb.ToString();
        if (!_shaders.TryGetValue(fs, out var sh))
        {
            sh = new FxShader("dom_filter_" + _shaders.Count, Vs, fs);
            _shaders[fs] = sh;
        }
        return new FxPass
        {
            Kind = PassKind.Fused,
            Node = root,
            Shader = sh,
            Tex = tex,
            NumV = nvAlloc,
            V = new Vector4[nvAlloc],
            ToSrgb = toSrgb,
            SlotNodes = slots.Select(q => q.node).ToArray(),
            Slots = slots.Select(q => q.slot).ToArray(),
        };
    }

    // ── special shaders ──────────────────────────────────────────────────────────

    internal const string TexelVs = @"#version 410 core
uniform vec2 u_size;
out vec2 v_t;
void main(){
    vec2 c = vec2(float(gl_VertexID & 1), float((gl_VertexID >> 1) & 1));
    v_t = c * u_size;
    gl_Position = vec4(c * 2.0 - 1.0, 0.0, 1.0);
}";

    private const string TapFn = @"
uniform sampler2D u_in;
uniform vec4 u_B;
uniform vec4 u_C;      // the output's clip (texel rect): transparent outside
uniform int u_alpha;
bool outC(ivec2 c) { return float(c.x) < u_C.x || float(c.y) < u_C.y || float(c.x) >= u_C.z || float(c.y) >= u_C.w; }
vec4 tap(ivec2 q) {
    if (float(q.x) < u_B.x || float(q.y) < u_B.y || float(q.x) >= u_B.z || float(q.y) >= u_B.w) return vec4(0.0);
    vec4 t = texelFetch(u_in, q, 0);
    return u_alpha == 1 ? vec4(0.0, 0.0, 0.0, t.a) : t;
}
";

    private static FxShader? _blur, _down, _up, _morph, _conv, _light, _turb, _copy;

    /// <summary>Gaussian pass along u_dir: u_k[j] = (first tap offset, weight 0, weight 1 (0: a single tap), offset of the pair's
    /// bilinear sample) with the weights normalised over the whole kernel (transparent outside the valid rect, like Skia's decal).
    /// Pixels whose whole window lies inside the valid rect take one bilinear fetch per pair, no bounds tests.</summary>
    internal static FxShader BlurShader() => _blur ??= new FxShader("dom_filter_blur", TexelVs, @"#version 410 core
in vec2 v_t;
out vec4 o;" + TapFn + @"
uniform vec2 u_dir;
uniform int u_r;
uniform int u_np;
uniform vec4 u_k[16];
uniform int u_pairs;
bool inB(ivec2 q) { return !(float(q.x) < u_B.x || float(q.y) < u_B.y || float(q.x) >= u_B.z || float(q.y) >= u_B.w); }
void main(){
    ivec2 c = ivec2(floor(v_t));
    if (outC(c)) { o = vec4(0.0); return; }
    ivec2 d = ivec2(u_dir);
    vec2 sz = vec2(textureSize(u_in, 0));
    vec4 acc = vec4(0.0);
    bool pairs = u_alpha == 0 && u_pairs == 1;
    if (pairs && inB(c - d * u_r) && inB(c + d * u_r)) {
        // one bilinear fetch per pair; the kernel's single tap (if any) is its last entry
        int np = u_np;
        vec4 e = u_k[np - 1];
        if (e.z == 0.0) { acc = texelFetch(u_in, c + d * int(e.x), 0) * e.y; np--; }
        for (int j = 0; j < np; j++) {
            vec4 k = u_k[j];
            acc += textureLod(u_in, (vec2(c + d * int(k.x)) + 0.5 + vec2(d) * k.w) / sz, 0.0) * (k.y + k.z);
        }
    } else {
        for (int j = 0; j < u_np; j++) {
            vec4 k = u_k[j];
            ivec2 a = c + d * int(k.x);
            if (k.z == 0.0) { acc += tap(a) * k.y; continue; }
            ivec2 b = a + d;
            if (pairs && inB(a) && inB(b)) acc += textureLod(u_in, (vec2(a) + 0.5 + vec2(d) * k.w) / sz, 0.0) * (k.y + k.z);
            else acc += tap(a) * k.y + tap(b) * k.z;
        }
    }
    o = acc;
}");

    internal static FxShader DownShader() => _down ??= new FxShader("dom_filter_down", TexelVs, @"#version 410 core
in vec2 v_t;
out vec4 o;" + TapFn + @"
uniform vec2 u_r;
void main(){
    vec2 x = (floor(v_t) + 0.5) / u_r - 0.5;
    vec2 f = floor(x), w = x - f;
    ivec2 i = ivec2(f);
    o = mix(mix(tap(i), tap(i + ivec2(1, 0)), w.x), mix(tap(i + ivec2(0, 1)), tap(i + ivec2(1, 1)), w.x), w.y);
}");

    internal static FxShader UpShader() => _up ??= new FxShader("dom_filter_up", TexelVs, @"#version 410 core
in vec2 v_t;
out vec4 o;
uniform sampler2D u_in;
uniform vec2 u_k;
uniform vec2 u_lo;
uniform vec4 u_C;
vec4 tl(ivec2 q) { return texelFetch(u_in, clamp(q, ivec2(0), ivec2(u_lo) - 1), 0); }
void main(){
    vec2 c = floor(v_t);
    if (c.x < u_C.x || c.y < u_C.y || c.x >= u_C.z || c.y >= u_C.w) { o = vec4(0.0); return; }
    // the bilinear tap at (c + ½)·k in low-res texels (edges clamped, as the texture's wrap does)
    o = textureLod(u_in, (c + 0.5) * u_k / u_lo, 0.0);
}");

    internal static FxShader CopyShader() => _copy ??= new FxShader("dom_filter_copy", TexelVs, @"#version 410 core
in vec2 v_t;
out vec4 o;" + TapFn + @"
void main(){ ivec2 c = ivec2(floor(v_t)); o = outC(c) ? vec4(0.0) : tap(c); }");

    internal static FxShader MorphShader() => _morph ??= new FxShader("dom_filter_morph", TexelVs, @"#version 410 core
in vec2 v_t;
out vec4 o;" + TapFn + @"
uniform vec2 u_dir;
uniform int u_r;
uniform int u_op;
void main(){
    ivec2 c = ivec2(floor(v_t));
    ivec2 d = ivec2(u_dir);
    if (outC(c)) { o = vec4(0.0); return; }
    vec4 m = u_op == 1 ? vec4(0.0) : vec4(1.0);
    for (int i = -u_r; i <= u_r; i++) { vec4 t = tap(c + d * i); m = u_op == 1 ? max(m, t) : min(m, t); }
    o = m;
}");

    internal static FxShader ConvolveShader() => _conv ??= new FxShader("dom_filter_convolve", TexelVs, @"#version 410 core
in vec2 v_t;
out vec4 o;
uniform sampler2D u_in;
uniform vec4 u_B;
uniform vec4 u_C;
uniform int u_alpha;
uniform vec4 u_k[64];
uniform vec4 u_p0;   // orderX, orderY, targetX, targetY
uniform vec4 u_p1;   // 1 / divisor, bias, edgeMode (0 duplicate, 1 wrap, 2 none), preserveAlpha
vec4 fetchE(ivec2 q) {
    ivec2 lo = ivec2(u_B.xy), hi = ivec2(u_B.zw);
    if (hi.x <= lo.x || hi.y <= lo.y) return vec4(0.0);
    int em = int(u_p1.z);
    if (q.x < lo.x || q.y < lo.y || q.x >= hi.x || q.y >= hi.y) {
        if (em == 2) return vec4(0.0);
        if (em == 0) q = clamp(q, lo, hi - 1);
        else {
            ivec2 sz = hi - lo, r = q - lo;
            r = ivec2(r.x - sz.x * int(floor(float(r.x) / float(sz.x))), r.y - sz.y * int(floor(float(r.y) / float(sz.y))));
            q = lo + r;
        }
    }
    vec4 t = texelFetch(u_in, q, 0);
    return u_alpha == 1 ? vec4(0.0, 0.0, 0.0, t.a) : t;
}
void main(){
    ivec2 c = ivec2(floor(v_t));
    if (float(c.x) < u_C.x || float(c.y) < u_C.y || float(c.x) >= u_C.z || float(c.y) >= u_C.w) { o = vec4(0.0); return; }
    int ox = int(u_p0.x), oy = int(u_p0.y), tx = int(u_p0.z), ty = int(u_p0.w);
    bool pa = u_p1.w > 0.5;
    vec4 sum = vec4(0.0);
    for (int i = 0; i < oy; i++)
        for (int j = 0; j < ox; j++) {
            int kk = (oy - 1 - i) * ox + (ox - 1 - j);
            vec4 kv = u_k[kk >> 2];
            int kc = kk & 3;
            float k = kc == 0 ? kv.x : kc == 1 ? kv.y : kc == 2 ? kv.z : kv.w;
            vec4 t = fetchE(ivec2(c.x - tx + j, c.y + ty - i));   // (device rows run down, texel rows up)
            if (pa) t = t.a > 0.0 ? vec4(t.rgb / t.a, t.a) : vec4(0.0);
            sum += t * k;
        }
    vec4 r = sum * u_p1.x + u_p1.y;
    if (pa) {
        float a = fetchE(c).a;
        o = vec4(clamp(r.rgb, 0.0, 1.0) * a, a);
    } else {
        float a = clamp(r.a, 0.0, 1.0);
        o = vec4(clamp(r.rgb, vec3(0.0), vec3(a)), a);
    }
}");

    internal static FxShader LightShader() => _light ??= new FxShader("dom_filter_light", FilterPlan.Vs, @"#version 410 core
in vec2 v_p;
out vec4 o;
uniform vec4 u_L;
uniform sampler2D u_in;
uniform vec4 u_B;      // the input's valid texel rect (GL rows: row 0 at the bottom)
uniform vec4 u_R;      // the node's region (device)
uniform vec4 u_l0;     // surfaceScale, kd / ks, specular exponent, light type (0 distant, 1 point, 2 spot, 3 none)
uniform vec4 u_l1;     // light colour (rgb), specular (1) / diffuse (0)
uniform vec4 u_l2;     // distant: L; point / spot: position (device)
uniform vec4 u_l3;     // spot: S (unit, light → pointsAt), spot exponent
uniform vec4 u_l4;     // spot: cos outer cone, cos inner cone, has cone
int W, H;
// (x, y): device-oriented integer coordinates in the bounds (y down)
float A(int x, int y) { return texelFetch(u_in, ivec2(int(u_B.x) + x, int(u_B.w) - 1 - y), 0).a; }
void main(){
    vec2 pp = v_p;
    if (pp.x < u_R.x || pp.y < u_R.y || pp.x >= u_R.z || pp.y >= u_R.w) { o = vec4(0.0); return; }
    W = int(u_B.z - u_B.x); H = int(u_B.w - u_B.y);
    vec2 q = floor(pp - u_L.xy);                       // device texel from the layer's top-left
    int x = int(q.x) - int(u_B.x);
    int y = int(q.y) - (int(u_L.w) - int(u_B.w));      // device row from the bounds' top
    if (x < 0 || y < 0 || x >= W || y >= H) { o = vec4(0.0); return; }
    float ss = u_l0.x;
    // Filter Effects 1 surface normal: Sobel inside, one-sided differences (×2) and partial rows (2, 1 weights) at the edges
    bool l = x > 0, r = x < W - 1, t = y > 0, b = y < H - 1;
    float acc = 0.0, ws = 0.0;
    for (int dy = -1; dy <= 1; dy++) {
        if ((dy < 0 && !t) || (dy > 0 && !b)) continue;
        float w = dy == 0 ? 2.0 : 1.0;
        acc += w * ((r ? A(x + 1, y + dy) : A(x, y + dy)) - (l ? A(x - 1, y + dy) : A(x, y + dy)));
        ws += w;
    }
    float nx = W > 1 ? -ss * ((l && r) ? 1.0 : 2.0) * acc / ws : 0.0;
    acc = 0.0; ws = 0.0;
    for (int dx = -1; dx <= 1; dx++) {
        if ((dx < 0 && !l) || (dx > 0 && !r)) continue;
        float w = dx == 0 ? 2.0 : 1.0;
        acc += w * ((b ? A(x + dx, y + 1) : A(x + dx, y)) - (t ? A(x + dx, y - 1) : A(x + dx, y)));
        ws += w;
    }
    float ny = H > 1 ? -ss * ((t && b) ? 1.0 : 2.0) * acc / ws : 0.0;
    vec3 N = normalize(vec3(nx, ny, 1.0));
    int type = int(u_l0.w);
    bool spec = u_l1.w > 0.5;
    if (type == 3) { o = vec4(0.0, 0.0, 0.0, spec ? 0.0 : 1.0); return; }
    vec3 col = u_l1.rgb, L;
    if (type == 0) L = u_l2.xyz;
    else {
        L = normalize(u_l2.xyz - vec3(pp, ss * A(x, y)));
        if (type == 2) {
            float c = -dot(L, u_l3.xyz), s = 0.0;
            if (u_l4.z < 0.5 || c >= u_l4.x) {
                s = c > 0.0 ? pow(c, u_l3.w) : 0.0;
                if (u_l4.z > 0.5 && c < u_l4.y) s *= (c - u_l4.x) / (u_l4.y - u_l4.x);
            }
            col *= s;
        }
    }
    if (spec) {
        vec3 hv = normalize(L + vec3(0.0, 0.0, 1.0));
        vec3 c = clamp(u_l0.y * pow(max(dot(N, hv), 0.0), u_l0.z) * col, 0.0, 1.0);
        o = vec4(c, max(c.r, max(c.g, c.b)));
    } else {
        o = vec4(clamp(u_l0.y * max(dot(N, L), 0.0) * col, 0.0, 1.0), 1.0);
    }
}");

    private static FxShader? _image;
    /// <summary>feImage rasterised into its cropped subregion (device px; the quad is u_L): the image fitted at u_r, sampled like Chrome.</summary>
    internal static FxShader ImageShader() => _image ??= new FxShader("dom_filter_image", FilterPlan.Vs, @"#version 410 core
in vec2 v_p;
out vec4 o;
uniform vec4 u_L;
uniform sampler2D u_img;
uniform vec4 u_r;
uniform float u_mag;" + ImageFns + @"
void main(){
    vec2 q = (v_p - u_r.xy) / u_r.zw;
    o = (q.x < 0.0 || q.y < 0.0 || q.x >= 1.0 || q.y >= 1.0) ? vec4(0.0) : img(u_img, q, u_mag);
}");

    private static FxShader? _imgH, _imgV;
    private const string Mk = @"
float mk(float x) {
    x = abs(x);
    if (x < 1.0) return ((7.0 * x - 12.0) * x * x + 16.0 / 3.0) / 6.0;
    if (x < 2.0) return (((-7.0 / 3.0 * x + 12.0) * x - 20.0) * x + 32.0 / 3.0) / 6.0;
    return 0.0;
}";
    /// <summary>Separable Mitchell, pass 1: for every raster column and image row r0 + j, the horizontal cubic (half float, unclamped).</summary>
    internal static FxShader ImageH() => _imgH ??= new FxShader("dom_filter_image_h", TexelVs, @"#version 410 core
in vec2 v_t;
out vec4 o;
uniform sampler2D u_img;
uniform vec4 u_r;      // the image's device rect
uniform vec2 u_x0;     // device x of the raster's first column, the first image row
" + Mk + @"
void main(){
    ivec2 c = ivec2(floor(v_t));
    ivec2 sz = textureSize(u_img, 0);
    float x = (u_x0.x + float(c.x) + 0.5 - u_r.x) / u_r.z * float(sz.x) - 0.5;
    float f = floor(x), fr = x - f;
    int row = clamp(int(u_x0.y) + c.y, 0, sz.y - 1);
    vec4 acc = vec4(0.0);
    for (int i = -1; i <= 2; i++) acc += mk(float(i) - fr) * texelFetch(u_img, ivec2(clamp(int(f) + i, 0, sz.x - 1), row), 0);
    o = acc;
}");
    /// <summary>Separable Mitchell, pass 2: the vertical cubic of pass 1's rows, clamped to valid premultiplied colour.</summary>
    internal static FxShader ImageV() => _imgV ??= new FxShader("dom_filter_image_v", FilterPlan.Vs, @"#version 410 core
in vec2 v_p;
out vec4 o;
uniform vec4 u_L;
uniform sampler2D u_h;
uniform vec4 u_r;
uniform vec3 u_rows;   // first image row in u_h, rows in u_h, image height
" + Mk + @"
void main(){
    vec2 q = (v_p - u_r.xy) / u_r.zw;
    if (q.x < 0.0 || q.y < 0.0 || q.x >= 1.0 || q.y >= 1.0) { o = vec4(0.0); return; }
    int col = int(floor(v_p.x - u_L.x));
    float y = q.y * u_rows.z - 0.5;
    float f = floor(y), fr = y - f;
    vec4 acc = vec4(0.0);
    for (int j = -1; j <= 2; j++) {
        int r = clamp(int(f) + j, 0, int(u_rows.z) - 1) - int(u_rows.x);
        acc += mk(float(j) - fr) * texelFetch(u_h, ivec2(col, clamp(r, 0, int(u_rows.y) - 1)), 0);
    }
    acc = clamp(acc, 0.0, 1.0);
    o = vec4(min(acc.rgb, vec3(acc.a)), acc.a);
}");

    internal static FxShader Turbulence() => _turb ??= new FxShader("dom_filter_turbulence", FilterPlan.Vs, @"#version 410 core
in vec2 v_p;
out vec4 o;
uniform vec4 u_L;
uniform sampler2D u_lat;   // 514 × 5 (rows 0–3: gradients per channel in rg, row 4: the lattice selector in r)
uniform vec4 u_t0;         // baseFrequency x, y, numOctaves, fractalNoise
uniform vec4 u_t1;         // stitch, floor the user coordinate (1), Skia's +0.5 parameter-space shift (in user units)
uniform vec4 u_t2;         // stitch: width, height, wrapX, wrapY
uniform vec4 u_xf;         // user = (device − xy) · zw
uniform vec4 u_R;          // the node's region (device)
int sel(int i) { return int(texelFetch(u_lat, ivec2(i, 4), 0).r + 0.5); }
vec2 gr(int ch, int i) { return texelFetch(u_lat, ivec2(i, ch), 0).rg; }
vec4 noise2(vec2 v, bool st, ivec4 S) {
    vec2 fl = floor(v);
    int bx0 = int(fl.x) + 4096, by0 = int(fl.y) + 4096;
    int bx1 = bx0 + 1, by1 = by0 + 1;
    float rx0 = v.x - fl.x, ry0 = v.y - fl.y, rx1 = rx0 - 1.0, ry1 = ry0 - 1.0;
    if (st) {
        if (bx0 >= S.z) bx0 -= S.x;
        if (bx1 >= S.z) bx1 -= S.x;
        if (by0 >= S.w) by0 -= S.y;
        if (by1 >= S.w) by1 -= S.y;
    }
    bx0 &= 255; bx1 &= 255; by0 &= 255; by1 &= 255;
    int i = sel(bx0), j = sel(bx1);
    int b00 = sel(i + by0), b10 = sel(j + by0), b01 = sel(i + by1), b11 = sel(j + by1);
    float sx = rx0 * rx0 * (3.0 - 2.0 * rx0), sy = ry0 * ry0 * (3.0 - 2.0 * ry0);
    vec4 r;
    for (int ch = 0; ch < 4; ch++) {
        float u = rx0 * gr(ch, b00).x + ry0 * gr(ch, b00).y;
        float w = rx1 * gr(ch, b10).x + ry0 * gr(ch, b10).y;
        float a = u + sx * (w - u);
        u = rx0 * gr(ch, b01).x + ry1 * gr(ch, b01).y;
        w = rx1 * gr(ch, b11).x + ry1 * gr(ch, b11).y;
        float b = u + sx * (w - u);
        r[ch] = a + sy * (b - a);
    }
    return r;
}
void main(){
    if (v_p.x < u_R.x || v_p.y < u_R.y || v_p.x >= u_R.z || v_p.y >= u_R.w) { o = vec4(0.0); return; }
    vec2 u = (v_p - u_xf.xy) * u_xf.zw;
    if (u_t1.y > 0.5) u = floor(u); else u += vec2(u_t1.z);
    bool st = u_t1.x > 0.5;
    ivec4 S = ivec4(u_t2);
    bool fractal = u_t0.w > 0.5;
    vec2 v = u * u_t0.xy;
    vec4 sum = vec4(0.0);
    float ratio = 1.0;
    int oct = int(u_t0.z);
    for (int k = 0; k < oct; k++) {
        vec4 n = noise2(v, st, S);
        sum += (fractal ? n : abs(n)) / ratio;
        v *= 2.0; ratio *= 2.0;
        if (st) { S.x *= 2; S.z = 2 * S.z - 4096; S.y *= 2; S.w = 2 * S.w - 4096; }
    }
    vec4 c = clamp(fractal ? (sum + 1.0) * 0.5 : sum, 0.0, 1.0);
    o = vec4(c.rgb * c.a, c.a);
}");
}
