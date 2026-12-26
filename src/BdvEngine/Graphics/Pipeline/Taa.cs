using System.Numerics;
using System.Runtime.InteropServices;
using BdvEngine.Rhi;
using Silk.NET.OpenGL;

namespace BdvEngine;

// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
// [wyrdmark-post] Temporal anti-aliasing (docs/native/postfx2.md §6). The world pass renders with a sub-pixel Halton
// jitter; a compute pass resolves each pixel against the previous output reprojected through depth (the camera's motion;
// the nearest depth of the 3×3 so edges carry their foreground), clipped to the current 3×3 neighbourhood's YCoCg
// variance box (no ghosts from disocclusion or moving creatures), sampled with a 5-tap Catmull-Rom, luminance-weighted
// (no flicker on bright pixels), and blended at Feedback. The REACTIVE mask lowers the history's weight where the history
// can't be trusted: built automatically from the opaque grab vs the final image (FSR2-style — wherever particles, glass,
// water or fire changed the pixel the frame is taken nearly as is). Gap: no per-object motion vectors yet (moving
// creatures and wind-swayed foliage rely on the variance clip) — see the doc.
// WebGPU: one compute dispatch; OpenGL 4.1: the same GLSL in a fragment pass.
// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>
/// [wyrdmark-post] Temporal anti-aliasing. Add it FIRST in the post chain (it replaces the scene with the resolved image);
/// it jitters the world pass's projection by itself.
/// <code>
/// rp.Msaa = 0;                                    // TAA instead of MSAA (or both)
/// rp.Post.Insert(0, new TaaEffect { Feedback = 0.9f, Sharpness = 0.25f });
/// </code>
/// </summary>
public sealed partial class TaaEffect : PostEffect
{
    public TaaEffect() : base("taa") { }
    /// <summary>Weight of the history (0.85 – 0.95).</summary>
    [Range(0.5f, 0.98f)] public float Feedback = 0.9f;
    /// <summary>Variance clip box size (σ multiples; smaller = less ghosting, more flicker).</summary>
    [Range(0.5f, 3f)] public float ClipGamma = 1.1f;
    /// <summary>Auto-reactive mask strength (opaque grab vs final: particles, glass, fire take the new frame).</summary>
    [Range(0f, 1f)] public float Reactive = 0.8f;
    /// <summary>Reactivity from the scene's alpha: a pixel written with alpha &lt; 1 by an OPAQUE material is (1 − alpha) ×
    /// this reactive — wind-swayed foliage marks itself (a SurfaceHook: <c>base.a = 1.0 - 0.6 * windAmount;</c> on a material
    /// without blending), and the cut-out edges of leaf cards are reactive by themselves. 0 = ignore the alpha.</summary>
    [Range(0f, 1f)] public float AlphaReactive = 0.5f;
    /// <summary>Sharpen the resolved image (TAA softens slightly; 0 = off).</summary>
    [Range(0f, 1f)] public float Sharpness = 0.25f;
    /// <summary>Jitter sequence length (Halton 2,3).</summary>
    [Range(2, 32)] public int Phases = 8;
    /// <summary>[upscale] Temporal upscaling: with <see cref="RenderPipelineSettings.RenderScale"/> below 1 the
    /// history lives at the window's resolution and gathers the detail of many jittered low-resolution frames, and
    /// this effect and every one after it run at the window's resolution. Off (the default): the anti-aliased image
    /// keeps the rendered resolution and is enlarged at the end. <c>BDV_UPSCALE=1</c> / <c>0</c> forces it on / off
    /// in any game (comparisons).
    /// <code>
    /// rp.RenderScale = 0.6f;                                        // the world at 36 % of the window's pixels
    /// rp.Post.Insert(0, new TaaEffect { Upscale = true });
    /// </code></summary>
    public bool Upscale;
    /// <summary>[upscale] Follow objects that move on their own (meshes whose transform changed, skeletons whose pose
    /// changed): they are drawn once more, writing how far each pixel travelled. Off: only the camera's motion is
    /// known and a moving creature's detail is rebuilt from single frames.</summary>
    public bool ObjectMotion = true;
    /// <summary>0 off · 1 reactive mask · 2 history rejection (red).</summary>
    [Range(0, 2)] public int Debug;
    public bool UsedCompute;

    public override EffectStage Stage => EffectStage.Color;
    public override bool IsProducer => true;
    public override bool ReadsScene => true;
    protected internal override bool NeedsDepth => true;
    internal override bool WantsOpaqueGrab => Reactive > 0;
    protected internal override string Glsl => @"
uniform sampler2D $taa; uniform vec4 $s;   // sharpness, texel x, texel y, on
vec3 $apply(vec3 c, vec2 uv) {
    if ($s.w < 0.5) return c;
    vec3 m = texture($taa, uv).rgb;
    if ($s.x <= 0.0) return m;
    vec3 n = texture($taa, uv + vec2($s.y, 0.0)).rgb + texture($taa, uv - vec2($s.y, 0.0)).rgb + texture($taa, uv + vec2(0.0, $s.z)).rgb + texture($taa, uv - vec2(0.0, $s.z)).rgb;
    vec3 d = m - n * 0.25;
    float l = dot(m, vec3(0.2126, 0.7152, 0.0722));
    return max(m + d * $s.x * (1.0 / (1.0 + l)), vec3(0.0));
}";

    // ── jitter (read by the pipeline) ──
    private int _phase;
    internal Vector2 JitterPx;   // this frame's sub-pixel offset (pixels, −0.5 .. 0.5)
    internal Vector2 NextJitter(int w, int h)
    {
        _phase = (_phase + 1) % JitterPhases;
        JitterPx = new Vector2(Halton(_phase + 1, 2) - 0.5f, Halton(_phase + 1, 3) - 0.5f);
        return new Vector2(2f * JitterPx.X / Math.Max(1, w), 2f * JitterPx.Y / Math.Max(1, h));
    }
    private static float Halton(int i, int b)
    {
        float f = 1, r = 0;
        while (i > 0)
        {
            f /= b;
            r += f * (i % b);
            i /= b;
        }
        return r;
    }

    // camera of this and the previous frame (unjittered)
    internal Matrix4x4 VP, PrevVP;
    internal bool HavePrev;

    private Texture? _histA, _histB;
    private RenderTexture? _rtA, _rtB;
    private bool _flip, _valid;
    private int _w, _h;
    private RgTexture _scene;
    private RgLambdaPass? _pass;
    private bool _produced;
    private ComputeProgram? _prog;
    private FullscreenShader? _frag;
    private readonly ComputeUniforms<P> _ubo = new("taa.params");
    private readonly BindGroupEntry[] _e = new BindGroupEntry[8];
    internal bool OpaqueValid;

    [StructLayout(LayoutKind.Sequential)]
    private struct P
    {
        public Matrix4x4 InvVP, PrevVP;
        public Vector4 Size;    // w, h, 1/w, 1/h
        public Vector4 Jitter;  // jitter ndc xy, feedback, clip gamma
        public Vector4 Misc;    // reactive, history valid, opaque valid, debug
        public Vector4 Misc2;   // alpha reactive, -, -, -
    }

    private const string Body = @"
vec3 taaYCoCg(vec3 c) { return vec3(dot(c, vec3(0.25, 0.5, 0.25)), dot(c, vec3(0.5, 0.0, -0.5)), dot(c, vec3(-0.25, 0.5, -0.25))); }
vec3 taaRgb(vec3 y) { return vec3(y.x + y.y - y.z, y.x + y.z, y.x - y.y - y.z); }
vec3 taaTonemap(vec3 c) { return c / (1.0 + dot(c, vec3(0.2126, 0.7152, 0.0722))); }
vec3 taaUntonemap(vec3 c) { return c / max(1.0 - dot(c, vec3(0.2126, 0.7152, 0.0722)), 1e-3); }
// 5-tap Catmull-Rom of the history (bilinear taps)
vec3 taaHistory(vec2 uv) {
    vec2 sz = tSize.xy; vec2 p = uv * sz; vec2 t1 = floor(p - 0.5) + 0.5; vec2 f = p - t1;
    vec2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f)), w1 = 1.0 + f * f * (-2.5 + 1.5 * f), w2 = f * (0.5 + f * (2.0 - 1.5 * f)), w3 = f * f * (-0.5 + 0.5 * f);
    vec2 w12 = w1 + w2; vec2 tc12 = (t1 + w2 / w12) / sz; vec2 tc0 = (t1 - 1.0) / sz; vec2 tc3 = (t1 + 2.0) / sz;
    vec3 r = HIST(vec2(tc12.x, tc0.y)) * (w12.x * w0.y) + HIST(vec2(tc0.x, tc12.y)) * (w0.x * w12.y) + HIST(tc12) * (w12.x * w12.y)
           + HIST(vec2(tc3.x, tc12.y)) * (w3.x * w12.y) + HIST(vec2(tc12.x, tc3.y)) * (w12.x * w3.y);
    float ws = w12.x * w0.y + w0.x * w12.y + w12.x * w12.y + w3.x * w12.y + w12.x * w3.y;
    return max(r / ws, vec3(0.0));
}
vec4 taaResolve(ivec2 ip) {
    vec2 uv = (vec2(ip) + 0.5) * tSize.zw;
    ivec2 mx = ivec2(tSize.xy) - 1;
    // neighbourhood (tonemapped YCoCg moments) and the nearest depth of the 3×3
    vec3 m1 = vec3(0.0), m2 = vec3(0.0); vec3 cur = vec3(0.0); float dmin = 1.0; ivec2 dpos = ip;
    for (int y = -1; y <= 1; y++) for (int x = -1; x <= 1; x++) {
        ivec2 q = clamp(ip + ivec2(x, y), ivec2(0), mx);
        vec3 c = taaYCoCg(taaTonemap(max(CUR(q), vec3(0.0))));
        if (x == 0 && y == 0) cur = c;
        m1 += c; m2 += c * c;
        float d = DEPTH(q); if (d < dmin) { dmin = d; dpos = q; }
    }
    m1 /= 9.0; m2 /= 9.0;
    vec3 sig = sqrt(max(m2 - m1 * m1, vec3(0.0))) * tJit.w;
    // reproject (the camera's motion) through the nearest depth; the world point at this pixel without the jitter
    vec2 ndc = uv * 2.0 - 1.0 - tJit.xy;
    vec4 wp = tInvVP * vec4(ndc, dmin * 2.0 - 1.0, 1.0); wp /= wp.w;
    vec4 pc = tPrevVP * vec4(wp.xyz, 1.0);
    vec2 puv = pc.xy / pc.w * 0.5 + 0.5;
    bool inside = all(greaterThanEqual(puv, vec2(0.0))) && all(lessThanEqual(puv, vec2(1.0))) && pc.w > 0.0 && tMisc.y > 0.5;
    float react = clamp(1.0 - CURA(ip), 0.0, 1.0) * tMisc2.x;   // materials that marked themselves (alpha < 1)
    if (tMisc.z > 0.5) {
        vec3 fin = CUR(ip), opq = OPAQUE(ip);
        react = max(react, clamp(length(fin - opq) / max(max(dot(fin, vec3(0.333)), dot(opq, vec3(0.333))), 0.05) * 1.5, 0.0, 1.0) * tMisc.x);
    }
    vec3 outc;
    if (!inside) outc = cur;
    else {
        vec3 h = taaYCoCg(taaTonemap(taaHistory(puv)));
        vec3 lo = m1 - sig, hi = m1 + sig;
        // clip toward the box centre (variance clipping)
        vec3 cdir = h - m1; vec3 ext = max(hi - m1, vec3(1e-5)); vec3 r3 = abs(cdir / ext);
        float rm = max(r3.x, max(r3.y, r3.z));
        vec3 hc = rm > 1.0 ? m1 + cdir / rm : h;
        float fb = tJit.z * (1.0 - react);
        // less history where the camera moved a lot (sub-pixel detail can't follow)
        float vel = length((puv - uv) * tSize.xy);
        fb *= 1.0 - clamp(vel * 0.02, 0.0, 0.4);
        float wc = 1.0 / (1.0 + cur.x), wh = 1.0 / (1.0 + hc.x);
        outc = (cur * (1.0 - fb) * wc + hc * fb * wh) / ((1.0 - fb) * wc + fb * wh);
    }
    vec3 rgb = taaUntonemap(clamp(taaRgb(outc), 0.0, 0.995));   // (YCoCg clipping can leave tiny negative channels: no black specks)
    if (tMisc.w > 0.5) rgb = tMisc.w < 1.5 ? vec3(react) : (inside ? rgb * 0.3 : vec3(1.0, 0.0, 0.0));
    return vec4(rgb, 1.0);
}";

    private const string Members = "mat4 tInvVP; mat4 tPrevVP; vec4 tSize; vec4 tJit; vec4 tMisc; vec4 tMisc2;";
    private static string ComputeSrc() => "#version 450\nlayout(local_size_x = 8, local_size_y = 8) in;\n" + @"
layout(set = 0, binding = 0, rgba16f) uniform writeonly image2D outHist;
layout(set = 0, binding = 1) uniform texture2D curTex;
layout(set = 0, binding = 2) uniform texture2D histTex;
layout(set = 0, binding = 3) uniform texture2D depthTex;
layout(set = 0, binding = 4) uniform texture2D opaqueTex;
layout(set = 0, binding = 5) uniform sampler pointClamp;
layout(set = 0, binding = 6) uniform sampler linClamp;
layout(std140, set = 0, binding = 7) uniform TaaP { " + Members + @" };
#define CUR(c) texelFetch(sampler2D(curTex, pointClamp), c, 0).rgb
#define CURA(c) texelFetch(sampler2D(curTex, pointClamp), c, 0).a
#define DEPTH(c) texelFetch(sampler2D(depthTex, pointClamp), c, 0).r
#define OPAQUE(c) texelFetch(sampler2D(opaqueTex, pointClamp), c, 0).rgb
#define HIST(uv) textureLod(sampler2D(histTex, linClamp), uv, 0.0).rgb
" + Body + @"
void main() {
    ivec2 ip = ivec2(gl_GlobalInvocationID.xy);
    if (ip.x >= int(tSize.x) || ip.y >= int(tSize.y)) return;
    imageStore(outHist, ip, taaResolve(ip));
}";
    private static string FragSrc() => "uniform " + Members.Replace("; ", "; uniform ") + @"
uniform sampler2D u_cur, u_hist, u_depth, u_opaque;
out vec4 fragColor;
#define CUR(c) texelFetch(u_cur, c, 0).rgb
#define CURA(c) texelFetch(u_cur, c, 0).a
#define DEPTH(c) texelFetch(u_depth, c, 0).r
#define OPAQUE(c) texelFetch(u_opaque, c, 0).rgb
#define HIST(uv) textureLod(u_hist, uv, 0.0).rgb
" + Body + "void main() { fragColor = taaResolve(ivec2(gl_FragCoord.xy)); }";

    protected internal override void Produce(PostContext ctx, RgTexture input)
    {
        _produced = Weight > 0;
        if (!_produced)
            return;
        _scene = input;
        bool compute = ctx.Compute;
        if (Upscaling)
        {
            ProduceUpscaled(ctx, compute);
            return;
        }
        if (ctx.Width != _w || ctx.Height != _h || (compute ? _histA == null : _rtA == null))
            Allocate(ctx.Width, ctx.Height, compute);
        ctx.RenderGraph.Add(_pass ??= new RgLambdaPass("taa", RgPassKind.Compute) { OnSetup = b => { b.Read(_scene); b.SideEffect(); }, OnExecute = Exec });
        _pass.Kind = compute ? RgPassKind.Compute : RgPassKind.Raster;
    }

    private void Allocate(int w, int h, bool compute)
    {
        _histA?.Dispose();
        _histB?.Dispose();
        _rtA?.Dispose();
        _rtB?.Dispose();
        _histA = _histB = null;
        _rtA = _rtB = null;
        _prog?.ForgetGroups();
        if (compute)
        {
            _histA = PostTex.Plane("taa.a", w, h, RgFormat.Rgba16f);
            _histB = PostTex.Plane("taa.b", w, h, RgFormat.Rgba16f);
        }
        else
        {
            _rtA = new RenderTexture("taa.a", w, h);
            _rtB = new RenderTexture("taa.b", w, h);
        }
        _w = w;
        _h = h;
        _valid = false;
    }

    private uint OutGl => _histA != null ? (_flip ? _histB! : _histA).GlHandle : (_flip ? _rtB! : _rtA!).Texture.GlHandle;
    private uint InGl => _histA != null ? (_flip ? _histA : _histB!).GlHandle : (_flip ? _rtA! : _rtB!).Texture.GlHandle;
    private Texture OutTex => _histA != null ? (_flip ? _histB! : _histA) : (_flip ? _rtB! : _rtA!).Texture;

    private P Params()
    {
        Matrix4x4.Invert(VP, out var inv);
        var jn = new Vector2(2f * JitterPx.X / _w, 2f * JitterPx.Y / _h);
        return new P
        {
            InvVP = inv,
            PrevVP = HavePrev ? PrevVP : VP,
            Size = new Vector4(_w, _h, 1f / _w, 1f / _h),
            Jitter = new Vector4(jn, Math.Clamp(Feedback, 0, 0.98f), ClipGamma),
            Misc = new Vector4(Reactive, _valid && HavePrev ? 1 : 0, OpaqueValid ? 1 : 0, Debug),
            Misc2 = new Vector4(AlphaReactive, 0, 0, 0),
        };
    }

    private void Exec(RgContext c)
    {
        _flip = !_flip;
        var p = Params();
        bool ok = ComputeProgram.Supported && ExecCompute(c, p);
        if (!ok)
            ExecFragment(c, p);
        UsedCompute = ok;
        _valid = true;
    }

    private bool ExecCompute(RgContext c, in P p)
    {
        var rhi = Gfx.Rhi!;
        _prog ??= new ComputeProgram("taa", ComputeSrc(), PostTex.Image(0, GpuFormat.Rgba16Float, TextureDimension.D2),
            PostTex.Tex2D(1, TextureSampleType.UnfilterableFloat), PostTex.Tex2D(2), PostTex.Tex2D(3, TextureSampleType.UnfilterableFloat),
            PostTex.Tex2D(4, TextureSampleType.UnfilterableFloat), PostTex.Samp(5, false), PostTex.Samp(6), PostTex.Ubo(7));
        if (!_prog.Ok)
            return false;
        var o = rhi.TextureOf(OutGl);
        var cur = c.GpuTexture(_scene);
        var h = rhi.TextureOf(InGl);
        var d = rhi.TextureOf(SceneTextures.DepthName);
        var op = rhi.TextureOf(OpaqueValid ? SceneTextures.ColorName : c.Gl(_scene));
        if (o == null || cur == null || h == null || d == null || op == null)
            return false;
        _ubo.Upload(in p);
        _e[0] = BindGroupEntry.Tex(0, o.View);
        _e[1] = BindGroupEntry.Tex(1, cur.View);
        _e[2] = BindGroupEntry.Tex(2, h.View);
        _e[3] = BindGroupEntry.Tex(3, d.View);
        _e[4] = BindGroupEntry.Tex(4, op.View);
        _e[5] = BindGroupEntry.Samp(5, PostTex.PointClamp);
        _e[6] = BindGroupEntry.Samp(6, PostTex.LinearClamp);
        _e[7] = BindGroupEntry.Buf(7, _ubo.Buffer);
        var g = _prog.Group(_e);
        rhi.MarkTextureUsed(OutGl);
        rhi.MarkTextureUsed(InGl);
        rhi.MarkTextureUsed(c.Gl(_scene));
        rhi.MarkTextureUsed(SceneTextures.DepthName);
        rhi.MarkTextureUsed(SceneTextures.ColorName);
        var cp = rhi.BeginComputePass("taa");
        cp.SetPipeline(_prog.Pipeline);
        cp.SetBindGroup(0, g);
        cp.Dispatch((_w + 7) / 8, (_h + 7) / 8);
        cp.End();
        return true;
    }

    private void ExecFragment(RgContext c, in P p)
    {
        var gl = Gfx.Ctx;
        _frag ??= new FullscreenShader("taa_resolve", FragSrc());
        var saved = PassState.Save(gl);
        saved.DisableForPasses(gl);
        var target = _flip ? _rtB! : _rtA!;
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, target.Fbo);
        gl.Viewport(0, 0, (uint)_w, (uint)_h);
        var s = _frag;
        s.Use();
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
        gl.BindTexture(TextureTarget.Texture2D, c.Gl(_scene));
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture1);
        gl.BindTexture(TextureTarget.Texture2D, InGl);
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture2);
        gl.BindTexture(TextureTarget.Texture2D, SceneTextures.DepthName);
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture3);
        gl.BindTexture(TextureTarget.Texture2D, OpaqueValid ? SceneTextures.ColorName : c.Gl(_scene));
        s.SetUniform(s.UniformIfPresent("u_cur"), 0);
        s.SetUniform(s.UniformIfPresent("u_hist"), 1);
        s.SetUniform(s.UniformIfPresent("u_depth"), 2);
        s.SetUniform(s.UniformIfPresent("u_opaque"), 3);
        s.SetUniform(s.UniformIfPresent("tInvVP"), p.InvVP);
        s.SetUniform(s.UniformIfPresent("tPrevVP"), p.PrevVP);
        s.SetUniform(s.UniformIfPresent("tSize"), p.Size);
        s.SetUniform(s.UniformIfPresent("tJit"), p.Jitter);
        s.SetUniform(s.UniformIfPresent("tMisc"), p.Misc);
        s.SetUniform(s.UniformIfPresent("tMisc2"), p.Misc2);
        BloomFrag.Draw();
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
        gl.BindVertexArray(0);
        saved.Restore(gl);
        FullscreenPass.ForgetBindings();
    }

    /// <summary>Forget the history (a teleport, a cut).</summary>
    public void Reset()
    {
        _valid = false;
        _upscaler?.Reset();
        HavePrev = false;
    }

    protected internal override void Bind(EffectBinder b)
    {
        if (Upscaling)
        {
            BindUpscaled(b);
            return;
        }
        b.Texture("taa", _produced && _valid ? OutTex : FramePipeline.BlackTexture);
        b.Set("s", new Vector4(Sharpness, 1f / Math.Max(1, _w), 1f / Math.Max(1, _h), _produced && _valid ? 1 : 0));
    }
}
