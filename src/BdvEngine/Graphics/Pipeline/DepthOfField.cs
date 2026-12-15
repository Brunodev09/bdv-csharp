using System.Numerics;
using System.Runtime.InteropServices;
using BdvEngine.Rhi;
using Silk.NET.OpenGL;

namespace BdvEngine;

// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
// [wyrdmark-post] Bokeh depth of field, near and far (docs/native/postfx2.md §3). Half resolution, scatter-as-gather
// (Jimenez, "Next-generation post-processing in Call of Duty: AW"): a prefilter (Karis-weighted colour + the signed circle
// of confusion from the nearest depth of each 2×2), the near CoC's max over 16×16 tiles dilated by one tile (so a blurred
// foreground spills over the sharp background like a real lens), a disc gather of N taps on a golden spiral that keeps a
// far layer (only samples whose own CoC reaches this pixel: no sharp foreground bleeding into the blur) and a near layer
// with coverage, highlights weighted so bright points open into bokeh discs; composited in the fused post pass from the
// full-resolution depth. TransparentsSharp: the blur is computed from the opaque world (the opaque grab) and only that part
// of the pixel is replaced — particles, glass and water drawn over it stay crisp (WYRDMARK drew its fx after the DOF).
// WebGPU: four compute dispatches; OpenGL 4.1: the same GLSL in fragment passes.
// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>
/// [wyrdmark-post] Bokeh depth of field. WYRDMARK's per-biome far DOF: sharp until <see cref="FarStart"/>, fully soft at
/// <see cref="FarEnd"/>; optional near blur.
/// <code>
/// var dof = rp.Post.Add(new DepthOfFieldEffect { FarStart = 55, FarEnd = 260, MaxRadius = 0.0125f, Taps = 36 });
/// dof.SkyBlur = MathX.Lerp(0.85f, 0.15f, night);    // per frame
/// </code>
/// </summary>
public sealed class DepthOfFieldEffect : PostEffect
{
    public DepthOfFieldEffect() : base("dof") { }
    /// <summary>Far field: view distance where the blur starts / is full (m).</summary>
    public float FarStart = 70f, FarEnd = 340f;
    /// <summary>Near field: full blur closer than <see cref="NearStart"/>, sharp beyond <see cref="NearEnd"/> (m; WYRDMARK's
    /// optional near blur 0.5 / 2). NearEnd ≤ NearStart = no near blur.</summary>
    public float NearStart, NearEnd;
    /// <summary>Blur of sky pixels (0..1 of the far blur; WYRDMARK 0.85 by day, 0.15 at night).</summary>
    [Range(0f, 1f)] public float SkyBlur = 0.85f;
    /// <summary>Largest blur radius as a fraction of the frame height (WYRDMARK 0.0125).</summary>
    [Range(0.001f, 0.05f)] public float MaxRadius = 0.0125f;
    /// <summary>Gather taps (20 low … 36 high … 64).</summary>
    [Range(8, 96)] public int Taps = 36;
    /// <summary>Extra weight of bright samples (bokeh discs on lights; 0 = a plain average).</summary>
    [Range(0f, 4f)] public float BokehBoost = 1f;
    /// <summary>Blur the opaque world only; transparent surfaces and particles drawn over it stay sharp (uses the opaque grab).</summary>
    public bool TransparentsSharp = true;
    /// <summary>0 off · 1 shows the signed CoC (red far, green near).</summary>
    [Range(0, 1)] public int Debug;
    public bool UsedCompute;

    public override EffectStage Stage => EffectStage.Color;
    public override bool IsProducer => true;
    public override bool ReadsScene => true;
    protected internal override bool NeedsDepth => true;
    internal override bool WantsOpaqueGrab => TransparentsSharp;
    protected internal override int Variant => (TransparentsSharp ? 1 : 0) + Debug * 2;
    protected internal override string Glsl => @"
uniform sampler2D $far, $near, $opaque;
uniform vec4 $p;     // far start, far end, max radius (half-res px), sky blur
uniform vec4 $q;     // near start, near end, opaque valid, debug
float $coc(float d) {
    if (d >= 0.9999999) return $p.w;
    float z = bdvViewDistance(d);
    float near = $q.y > $q.x ? 1.0 - smoothstep($q.x, $q.y, z) : 0.0;
    return near > 0.0 ? -near : smoothstep($p.x, $p.y, z);
}
vec3 $apply(vec3 c, vec2 uv) {
    float cc = $coc(bdvDepth(uv));
    if ($q.w > 0.5) return vec3(max(cc, 0.0), max(-cc, 0.0), 0.0);
    vec4 f = texture($far, uv);
    vec4 n = $q.y > $q.x ? texture($near, uv) : vec4(0.0);   // [wyrdmark-perf-render] no near blur: its layer's coverage is 0
    float a = clamp(max(cc, 0.0) * $p.z * 0.9 - 0.25, 0.0, 1.0);
    vec3 base = c;
    vec3 o = $q.z > 0.5 ? textureLod($opaque, uv, 0.0).rgb : c;
    vec3 r = mix(o, f.rgb, a);
    r = mix(r, n.rgb, clamp(n.a, 0.0, 1.0));
    return $q.z > 0.5 ? c + (r - o) : r;
}";

    // ── passes ──
    private RgTexture _scene, _pre, _tiles, _tilesD, _far, _near;
    private RgLambdaPass? _pass;
    private bool _produced;
    private int _hw, _hh, _tw, _th;
    private float _maxPx;
    private ComputeProgram? _cPre, _cTile, _cDilate, _cGather;
    private readonly ComputeUniforms<P> _ubo = new("dof.params");
    private readonly BindGroupEntry[] _e = new BindGroupEntry[6];
    private FullscreenShader? _fPre, _fTile, _fDilate, _fGather;

    [StructLayout(LayoutKind.Sequential)]
    private struct P
    {
        public Vector4 Size;    // half w, half h, full w, full h
        public Vector4 Far;     // far start, far end, max px (half res), sky blur
        public Vector4 Near;    // near start, near end, taps, bokeh boost
        public Vector4 Depth;   // depth proj terms
        public Vector4 Tiles;   // tile w, tile h, tile size, -
    }

    private const string Common = @"
float dofView(float d) { float n = d * 2.0 - 1.0; return -(pDepth.y - n * pDepth.w) / (n * pDepth.z - pDepth.x); }
float dofCoc(float d) {   // signed: + far, − near (0..1)
    if (d >= 0.9999999) return pFar.w;
    float z = dofView(d);
    float far = smoothstep(pFar.x, pFar.y, z);
    float near = pNear.y > pNear.x ? 1.0 - smoothstep(pNear.x, pNear.y, z) : 0.0;
    return near > 0.0 ? -near : far;
}
float dofLuma(vec3 c) { return dot(c, vec3(0.2126, 0.7152, 0.0722)); }
";

    private static string Uniforms(bool compute, int binding) => compute
        ? $"layout(std140, set = 0, binding = {binding}) uniform DofP {{ vec4 pSize; vec4 pFar; vec4 pNear; vec4 pDepth; vec4 pTiles; }};\n"
        : "uniform vec4 pSize; uniform vec4 pFar; uniform vec4 pNear; uniform vec4 pDepth; uniform vec4 pTiles;\n";

    // prefilter: half-res colour (Karis) + signed CoC in half-res pixels (from the nearest of the 2×2 depths)
    private const string PreBody = @"
vec4 dofPre(ivec2 ip) {
    ivec2 f = ip * 2; ivec2 m = ivec2(pSize.zw) - 1;
    float d = min(min(DEPTH(min(f, m)), DEPTH(min(f + ivec2(1, 0), m))), min(DEPTH(min(f + ivec2(0, 1), m)), DEPTH(min(f + ivec2(1, 1), m))));
    vec3 a = COLOR(min(f, m)), b = COLOR(min(f + ivec2(1, 0), m)), c = COLOR(min(f + ivec2(0, 1), m)), e = COLOR(min(f + ivec2(1, 1), m));
    float wa = 1.0 / (1.0 + dofLuma(a)), wb = 1.0 / (1.0 + dofLuma(b)), wc = 1.0 / (1.0 + dofLuma(c)), we = 1.0 / (1.0 + dofLuma(e));
    vec3 col = (a * wa + b * wb + c * wc + e * we) / (wa + wb + wc + we);
    return vec4(min(col, vec3(60.0)), dofCoc(d) * pFar.z);
}";
    // tile max of the near CoC (one invocation per tile; 16×16 half-res px)
    private const string TileBody = @"
float dofTile(ivec2 t) {
    float m = 0.0; ivec2 mx = ivec2(pSize.xy) - 1; int ts = int(pTiles.z);
    for (int y = 0; y < 16; y++) for (int x = 0; x < 16; x++) {
        if (x >= ts || y >= ts) continue;
        m = max(m, -PRE(min(t * ts + ivec2(x, y), mx)).a);
    }
    return m;
}
float dofDilate(ivec2 t) {
    float m = 0.0; ivec2 mx = ivec2(pTiles.xy) - 1;
    for (int y = -1; y <= 1; y++) for (int x = -1; x <= 1; x++) m = max(m, TILE(clamp(t + ivec2(x, y), ivec2(0), mx)));
    return m;
}";
    // gather: far layer (scatter-as-gather, Karis + bokeh boost) and near layer with coverage
    private const string GatherBody = @"
void dofGather(ivec2 ip, out vec4 far, out vec4 near) {
    vec4 c0 = PRE(ip);
    float nearR = pTiles.w > 0.5 ? TILED(ivec2(vec2(ip) / pTiles.z)) : 0.0;   // [wyrdmark-perf-render] w 0: no near blur (every tile max is 0)
    float farR = max(c0.a, 0.0);
    float R = max(farR, nearR);
    if (R < 0.5) { far = vec4(c0.rgb, 0.0); near = vec4(c0.rgb, 0.0); return; }
    int N = int(pNear.z);
    float k0 = 1.0 / (1.0 + dofLuma(c0.rgb));
    vec3 fs = c0.rgb * k0; float fw = k0;
    vec3 ns = vec3(0.0); float nw = 0.0, ncov = 0.0;
    ivec2 mx = ivec2(pSize.xy) - 1;
    for (int i = 0; i < 96; i++) {
        if (i >= N) break;
        float a = (float(i) + 0.5) / float(N);
        float r = sqrt(a) * R;
        float th = float(i) * 2.39996323;
        vec2 o = vec2(cos(th), sin(th)) * r;
        vec4 t = PRE(clamp(ip + ivec2(round(o)), ivec2(0), mx));
        float boost = 1.0 + pNear.w * smoothstep(1.0, 4.0, dofLuma(t.rgb));
        float kk = boost / (1.0 + dofLuma(t.rgb));
        // far: only samples blurred enough to reach this pixel, never nearer ones than this pixel's own far blur
        float wf = clamp(t.a - r + 1.0, 0.0, 1.0) * step(0.0, t.a) * clamp(farR - r + 1.0, 0.0, 1.0);
        fs += t.rgb * wf * kk; fw += wf * kk;
        // near: foreground samples whose blur covers this pixel ([wyrdmark-perf-render] only with a near blur: else its coverage is 0)
        if (pTiles.w > 0.5) {
            float wn = clamp(-t.a - r + 1.0, 0.0, 1.0);
            ns += t.rgb * wn * kk; nw += wn * kk; ncov += wn;
        }
    }
    far = vec4(fs / max(fw, 1e-4), 1.0);
    near = vec4(nw > 1e-4 ? ns / nw : c0.rgb, clamp(ncov / float(N) * 3.0, 0.0, 1.0) * smoothstep(0.5, 2.0, nearR));
}";

    private string PreC() => "#version 450\nlayout(local_size_x = 8, local_size_y = 8) in;\n" + @"
layout(set = 0, binding = 0, rgba16f) uniform writeonly image2D outPre;
layout(set = 0, binding = 1) uniform texture2D colorTex;
layout(set = 0, binding = 2) uniform texture2D depthTex;
layout(set = 0, binding = 3) uniform sampler pointClamp;
" + Uniforms(true, 4) + @"
#define DEPTH(c) texelFetch(sampler2D(depthTex, pointClamp), c, 0).r
#define COLOR(c) texelFetch(sampler2D(colorTex, pointClamp), c, 0).rgb
" + Common + PreBody + @"
void main() { ivec2 ip = ivec2(gl_GlobalInvocationID.xy); if (ip.x >= int(pSize.x) || ip.y >= int(pSize.y)) return; imageStore(outPre, ip, dofPre(ip)); }";
    private string TileC() => "#version 450\nlayout(local_size_x = 8, local_size_y = 8) in;\n" + @"
layout(set = 0, binding = 0, rgba16f) uniform writeonly image2D outTile;
layout(set = 0, binding = 1) uniform texture2D preTex;
layout(set = 0, binding = 2) uniform sampler pointClamp;
" + Uniforms(true, 3) + @"
#define PRE(c) texelFetch(sampler2D(preTex, pointClamp), c, 0)
#define TILE(c) 0.0
" + Common + TileBody + @"
void main() { ivec2 t = ivec2(gl_GlobalInvocationID.xy); if (t.x >= int(pTiles.x) || t.y >= int(pTiles.y)) return; imageStore(outTile, t, vec4(dofTile(t), 0.0, 0.0, 1.0)); }";
    private string DilateC() => "#version 450\nlayout(local_size_x = 8, local_size_y = 8) in;\n" + @"
layout(set = 0, binding = 0, rgba16f) uniform writeonly image2D outTile;
layout(set = 0, binding = 1) uniform texture2D tileTex;
layout(set = 0, binding = 2) uniform sampler pointClamp;
" + Uniforms(true, 3) + @"
#define PRE(c) vec4(0.0)
#define TILE(c) texelFetch(sampler2D(tileTex, pointClamp), c, 0).r
" + Common + TileBody + @"
void main() { ivec2 t = ivec2(gl_GlobalInvocationID.xy); if (t.x >= int(pTiles.x) || t.y >= int(pTiles.y)) return; imageStore(outTile, t, vec4(dofDilate(t), 0.0, 0.0, 1.0)); }";
    private string GatherC() => "#version 450\nlayout(local_size_x = 8, local_size_y = 8) in;\n" + @"
layout(set = 0, binding = 0, rgba16f) uniform writeonly image2D outFar;
layout(set = 0, binding = 1, rgba16f) uniform writeonly image2D outNear;
layout(set = 0, binding = 2) uniform texture2D preTex;
layout(set = 0, binding = 3) uniform texture2D tileTex;
layout(set = 0, binding = 4) uniform sampler pointClamp;
" + Uniforms(true, 5) + @"
#define PRE(c) texelFetch(sampler2D(preTex, pointClamp), c, 0)
#define TILED(c) texelFetch(sampler2D(tileTex, pointClamp), clamp(c, ivec2(0), ivec2(pTiles.xy) - 1), 0).r
" + Common + GatherBody + @"
void main() {
    ivec2 ip = ivec2(gl_GlobalInvocationID.xy); if (ip.x >= int(pSize.x) || ip.y >= int(pSize.y)) return;
    vec4 f, n; dofGather(ip, f, n);
    imageStore(outFar, ip, f); imageStore(outNear, ip, n);
}";

    // GL fragment versions (the gather writes two targets: MRT)
    private string PreF() => Uniforms(false, 0) + @"
uniform sampler2D u_color, u_depth; out vec4 fragColor;
#define DEPTH(c) texelFetch(u_depth, c, 0).r
#define COLOR(c) texelFetch(u_color, c, 0).rgb
" + Common + PreBody + "void main() { fragColor = dofPre(ivec2(gl_FragCoord.xy)); }";
    private string TileF() => Uniforms(false, 0) + @"
uniform sampler2D u_pre; out vec4 fragColor;
#define PRE(c) texelFetch(u_pre, c, 0)
#define TILE(c) 0.0
" + Common + TileBody + "void main() { fragColor = vec4(dofTile(ivec2(gl_FragCoord.xy)), 0.0, 0.0, 1.0); }";
    private string DilateF() => Uniforms(false, 0) + @"
uniform sampler2D u_tile; out vec4 fragColor;
#define PRE(c) vec4(0.0)
#define TILE(c) texelFetch(u_tile, c, 0).r
" + Common + TileBody + "void main() { fragColor = vec4(dofDilate(ivec2(gl_FragCoord.xy)), 0.0, 0.0, 1.0); }";
    private string GatherF() => Uniforms(false, 0) + @"
uniform sampler2D u_pre, u_tile;
layout(location = 0) out vec4 oFar; layout(location = 1) out vec4 oNear;
#define PRE(c) texelFetch(u_pre, c, 0)
#define TILED(c) texelFetch(u_tile, clamp(c, ivec2(0), ivec2(pTiles.xy) - 1), 0).r
" + Common + GatherBody + "void main() { vec4 f, n; dofGather(ivec2(gl_FragCoord.xy), f, n); oFar = f; oNear = n; }";

    protected internal override void Produce(PostContext ctx, RgTexture input)
    {
        _produced = Weight > 0 && (FarEnd > FarStart || NearEnd > NearStart) && MaxRadius > 0;
        if (!_produced)
            return;
        _scene = input;
        _hw = Math.Max(1, ctx.Width / 2);
        _hh = Math.Max(1, ctx.Height / 2);
        _tw = (_hw + 15) / 16;
        _th = (_hh + 15) / 16;
        _maxPx = ctx.Height * MaxRadius * 0.5f;   // in half-res pixels
        bool compute = ctx.Compute;
        UsedCompute = compute;
        ctx.RenderGraph.Add(_pass ??= new RgLambdaPass("dof", RgPassKind.Compute)
        {
            OnSetup = b =>
            {
                b.Read(_scene);
                var hd = new RgTextureDesc(_hw, _hh, RgFormat.Rgba16f, 1, storage: ComputeProgram.Supported);
                var td = new RgTextureDesc(_tw, _th, RgFormat.Rgba16f, 1, storage: ComputeProgram.Supported) { Nearest = true };
                _pre = b.Create("dof.pre", hd);
                _tiles = b.Create("dof.tiles", td);
                _tilesD = b.Create("dof.tilesD", td);
                _far = b.Create("dof.far", hd);
                _near = b.Create("dof.near", hd);
            },
            OnExecute = Exec,
        });
        _pass.Kind = compute ? RgPassKind.Compute : RgPassKind.Raster;
    }

    protected internal override void DeclareReads(RgBuilder b)
    {
        if (_produced)
        {
            b.Read(_far);
            b.Read(_near);
        }
    }

    private P Params(RgContext c)
    {
        var sd = c.Desc(_scene);
        return new P
        {
            Size = new Vector4(_hw, _hh, sd.Width, sd.Height),
            Far = new Vector4(FarStart, MathF.Max(FarStart + 0.01f, FarEnd), _maxPx, SkyBlur),
            Near = new Vector4(NearStart, NearEnd, Math.Clamp(Taps, 4, 96), BokehBoost),
            Depth = SceneTextures.DepthProj,
            Tiles = new Vector4(_tw, _th, 16, NearBlur ? 1 : 0),   // [wyrdmark-perf-render] w: the near tiles are read
        };
    }

    /// <summary>[wyrdmark-perf-render] A near field is blurred: only then do the near CoC tiles (a tile max of 256 prefiltered
    /// pixels per invocation, then a dilation) hold anything but 0 — without it both dispatches are skipped and the gather reads
    /// no tile (the same result: its near radius was 0 everywhere).</summary>
    private bool NearBlur => NearEnd > NearStart || ForceTiles;
    /// <summary>A/B: <c>BDV_DOF_TILES=1</c> runs the near tiles also without a near blur (the old frame).</summary>
    internal static bool ForceTiles = Environment.GetEnvironmentVariable("BDV_DOF_TILES") == "1";

    private uint ColorSource(RgContext c) => TransparentsSharp && SceneTextures.Info.Z > 0.5f && _opaqueValid ? SceneTextures.ColorName : c.Gl(_scene);
    internal bool _opaqueValid;

    private void Exec(RgContext c)
    {
        var p = Params(c);
        if (ComputeProgram.Supported && ExecCompute(c, p))
            return;
        ExecFragment(c, p);
    }

    private bool ExecCompute(RgContext c, in P p)
    {
        var rhi = Gfx.Rhi!;
        _cPre ??= new ComputeProgram("dof.pre", PreC(), PostTex.Image(0, GpuFormat.Rgba16Float, TextureDimension.D2), PostTex.Tex2D(1, TextureSampleType.UnfilterableFloat), PostTex.Tex2D(2, TextureSampleType.UnfilterableFloat), PostTex.Samp(3, false), PostTex.Ubo(4));
        _cTile ??= new ComputeProgram("dof.tile", TileC(), PostTex.Image(0, GpuFormat.Rgba16Float, TextureDimension.D2), PostTex.Tex2D(1, TextureSampleType.UnfilterableFloat), PostTex.Samp(2, false), PostTex.Ubo(3));
        _cDilate ??= new ComputeProgram("dof.dilate", DilateC(), PostTex.Image(0, GpuFormat.Rgba16Float, TextureDimension.D2), PostTex.Tex2D(1, TextureSampleType.UnfilterableFloat), PostTex.Samp(2, false), PostTex.Ubo(3));
        _cGather ??= new ComputeProgram("dof.gather", GatherC(), PostTex.Image(0, GpuFormat.Rgba16Float, TextureDimension.D2), PostTex.Image(1, GpuFormat.Rgba16Float, TextureDimension.D2), PostTex.Tex2D(2, TextureSampleType.UnfilterableFloat), PostTex.Tex2D(3, TextureSampleType.UnfilterableFloat), PostTex.Samp(4, false), PostTex.Ubo(5));
        if (!_cPre.Ok || !_cTile.Ok || !_cDilate.Ok || !_cGather.Ok)
            return false;
        uint colGl = ColorSource(c);
        var col = rhi.TextureOf(colGl);
        var dep = rhi.TextureOf(SceneTextures.DepthName);
        var pre = c.GpuTexture(_pre);
        var ti = c.GpuTexture(_tiles);
        var td = c.GpuTexture(_tilesD);
        var fa = c.GpuTexture(_far);
        var ne = c.GpuTexture(_near);
        if (col == null || dep == null || pre == null || ti == null || td == null || fa == null || ne == null)
            return false;
        _ubo.Upload(in p);
        var e = _e;
        e[0] = BindGroupEntry.Tex(0, pre.View);
        e[1] = BindGroupEntry.Tex(1, col.View);
        e[2] = BindGroupEntry.Tex(2, dep.View);
        e[3] = BindGroupEntry.Samp(3, PostTex.PointClamp);
        e[4] = BindGroupEntry.Buf(4, _ubo.Buffer);
        var g1 = _cPre.Group(e.AsSpan(0, 5));
        e[0] = BindGroupEntry.Tex(0, ti.View);
        e[1] = BindGroupEntry.Tex(1, pre.View);
        e[2] = BindGroupEntry.Samp(2, PostTex.PointClamp);
        e[3] = BindGroupEntry.Buf(3, _ubo.Buffer);
        var g2 = _cTile.Group(e.AsSpan(0, 4));
        e[0] = BindGroupEntry.Tex(0, td.View);
        e[1] = BindGroupEntry.Tex(1, ti.View);
        var g3 = _cDilate.Group(e.AsSpan(0, 4));
        e[0] = BindGroupEntry.Tex(0, fa.View);
        e[1] = BindGroupEntry.Tex(1, ne.View);
        e[2] = BindGroupEntry.Tex(2, pre.View);
        e[3] = BindGroupEntry.Tex(3, td.View);
        e[4] = BindGroupEntry.Samp(4, PostTex.PointClamp);
        e[5] = BindGroupEntry.Buf(5, _ubo.Buffer);
        var g4 = _cGather.Group(e.AsSpan(0, 6));
        rhi.MarkTextureUsed(colGl);
        rhi.MarkTextureUsed(SceneTextures.DepthName);
        rhi.MarkTextureUsed(c.Gl(_pre));
        rhi.MarkTextureUsed(c.Gl(_tiles));
        rhi.MarkTextureUsed(c.Gl(_tilesD));
        rhi.MarkTextureUsed(c.Gl(_far));
        rhi.MarkTextureUsed(c.Gl(_near));
        var cp = rhi.BeginComputePass("dof");
        int gx = (_hw + 7) / 8, gy = (_hh + 7) / 8, tx = (_tw + 7) / 8, ty = (_th + 7) / 8;
        cp.SetPipeline(_cPre.Pipeline);
        cp.SetBindGroup(0, g1);
        cp.Dispatch(gx, gy);
        if (p.Tiles.W > 0.5f)   // [wyrdmark-perf-render] (no near blur: no tiles)
        {
            cp.SetPipeline(_cTile.Pipeline);
            cp.SetBindGroup(0, g2);
            cp.Dispatch(tx, ty);
            cp.SetPipeline(_cDilate.Pipeline);
            cp.SetBindGroup(0, g3);
            cp.Dispatch(tx, ty);
        }
        cp.SetPipeline(_cGather.Pipeline);
        cp.SetBindGroup(0, g4);
        cp.Dispatch(gx, gy);
        cp.End();
        return true;
    }

    private void ExecFragment(RgContext c, in P p)
    {
        var gl = Gfx.Ctx;
        _fPre ??= new FullscreenShader("dof_pre", PreF());
        _fTile ??= new FullscreenShader("dof_tile", TileF());
        _fDilate ??= new FullscreenShader("dof_dilate", DilateF());
        _fGather ??= new FullscreenShader("dof_gather", GatherF());
        var saved = PassState.Save(gl);
        saved.DisableForPasses(gl);
        Draw(c, _fPre, _pre, p, ("u_color", ColorSource(c)), ("u_depth", SceneTextures.DepthName));
        if (p.Tiles.W > 0.5f)   // [wyrdmark-perf-render] (no near blur: no tiles)
        {
            Draw(c, _fTile, _tiles, p, ("u_pre", c.Gl(_pre)), default);
            Draw(c, _fDilate, _tilesD, p, ("u_tile", c.Gl(_tiles)), default);
        }
        // gather: two colour attachments
        c.BindTarget(_far);
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment1, TextureTarget.Texture2D, c.Gl(_near), 0);
        gl.DrawBuffers(2);
        var s = _fGather;
        s.Use();
        SetP(s, p);
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
        gl.BindTexture(TextureTarget.Texture2D, c.Gl(_pre));
        s.SetUniform(s.UniformIfPresent("u_pre"), 0);
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture1);
        gl.BindTexture(TextureTarget.Texture2D, c.Gl(_tilesD));
        s.SetUniform(s.UniformIfPresent("u_tile"), 1);
        BloomFrag.Draw();
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment1, TextureTarget.Texture2D, 0, 0);
        gl.DrawBuffers(1);
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
        gl.BindVertexArray(0);
        saved.Restore(gl);
        FullscreenPass.ForgetBindings();
    }

    private static void Draw(RgContext c, FullscreenShader s, RgTexture target, in P p, (string name, uint tex) a, (string? name, uint tex) b)
    {
        var gl = Gfx.Ctx;
        c.BindTarget(target);
        s.Use();
        SetP(s, p);
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
        gl.BindTexture(TextureTarget.Texture2D, a.tex);
        s.SetUniform(s.UniformIfPresent(a.name), 0);
        if (b.name != null)
        {
            gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture1);
            gl.BindTexture(TextureTarget.Texture2D, b.tex);
            s.SetUniform(s.UniformIfPresent(b.name), 1);
        }
        BloomFrag.Draw();
    }

    private static void SetP(Shader s, in P p)
    {
        s.SetUniform(s.UniformIfPresent("pSize"), p.Size);
        s.SetUniform(s.UniformIfPresent("pFar"), p.Far);
        s.SetUniform(s.UniformIfPresent("pNear"), p.Near);
        s.SetUniform(s.UniformIfPresent("pDepth"), p.Depth);
        s.SetUniform(s.UniformIfPresent("pTiles"), p.Tiles);
    }

    protected internal override void Bind(EffectBinder b)
    {
        if (_produced)
        {
            b.Texture("far", _far);
            b.Texture("near", _near);
        }
        else
        {
            b.Texture("far", FramePipeline.BlackTexture);
            b.Texture("near", FramePipeline.BlackTexture);
        }
        bool opq = _produced && TransparentsSharp && _opaqueValid && SceneTextures.Info.Z > 0.5f;
        b.Texture("opaque", opq ? SceneTextures.Color : FramePipeline.BlackTexture);
        b.Set("p", new Vector4(FarStart, MathF.Max(FarStart + 0.01f, FarEnd), _produced ? _maxPx : 0, SkyBlur));
        b.Set("q", new Vector4(NearStart, NearEnd, opq ? 1 : 0, Debug));
    }
}
