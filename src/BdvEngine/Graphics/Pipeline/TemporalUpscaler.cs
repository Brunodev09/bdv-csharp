using System.Numerics;
using System.Runtime.InteropServices;
using BdvEngine.Rhi;
using Silk.NET.OpenGL;

namespace BdvEngine;

// ───────────────────────────────────────────────────────────────────────────────
// [upscale] Temporal upscaling (docs/native/postfx2.md §6b), the resolve behind TaaEffect.Upscale. The world renders at
// RenderPipelineSettings.RenderScale with a sub-pixel jitter; the history lives at the WINDOW's resolution, and every
// frame adds its samples to the window pixels they landed next to. A window pixel therefore collects, over a few
// frames, samples from many sub-pixel positions: more detail than one low-resolution frame holds.
//   - the frame's 3×3 samples around a window pixel are weighted by their distance to it (a wide kernel where there is
//     no history yet, a narrow one once there is);
//   - the history's alpha counts how much evidence a pixel has: a new sample weighs `cover / (count + cover)`, so a
//     sample right on the pixel counts more than one half a pixel away, and a disoccluded pixel starts over at once;
//   - a pixel something nearer covered last frame starts over (last frame's distances are kept), so a passing creature
//     leaves no trail;
//   - reprojection follows the camera, and moving objects through the motion they wrote (MeshRenderer.Motion.cs);
//     variance clipping and the reactive mask are TaaEffect's own.
// The input size may change every frame (dynamic resolution): the history does not depend on it and is kept.
// WebGPU: one compute dispatch; OpenGL 4.1: the same GLSL in a fragment pass.
// ───────────────────────────────────────────────────────────────────────────────

/// <summary>[upscale] The window-resolution history and resolve of <see cref="TaaEffect.Upscale"/>.</summary>
internal sealed class TemporalUpscaler : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Params
    {
        public Matrix4x4 InverseViewProjection;
        public Matrix4x4 PreviousViewProjection;
        /// <summary>Rendered width, height and their inverses.</summary>
        public Vector4 Input;
        /// <summary>Window width, height and their inverses.</summary>
        public Vector4 Output;
        /// <summary>Jitter in rendered pixels (xy), most evidence a pixel keeps, variance box size.</summary>
        public Vector4 Jitter;
        /// <summary>Reactive strength, history valid, opaque grab valid, debug view.</summary>
        public Vector4 Flags;
        /// <summary>Reactivity from the scene's alpha, first-person depth valid; the rest unused.</summary>
        public Vector4 Extra;
        /// <summary>Projection terms that turn a depth value into a view distance (SceneTextures.DepthProj).</summary>
        public Vector4 DepthTerms;
    }

    private const string Members =
        "mat4 tInvVP; mat4 tPrevVP; vec4 tIn; vec4 tOut; vec4 tJit; vec4 tMisc; vec4 tMisc2; vec4 tDepth;";

    private const string Resolve = @"
vec3 upYCoCg(vec3 c) { return vec3(dot(c, vec3(0.25, 0.5, 0.25)), dot(c, vec3(0.5, 0.0, -0.5)),
    dot(c, vec3(-0.25, 0.5, -0.25))); }
vec3 upRgb(vec3 y) { return vec3(y.x + y.y - y.z, y.x + y.z, y.x - y.y - y.z); }
vec3 upTonemap(vec3 c) { return c / (1.0 + dot(c, vec3(0.2126, 0.7152, 0.0722))); }
vec3 upUntonemap(vec3 c) { return c / max(1.0 - dot(c, vec3(0.2126, 0.7152, 0.0722)), 1e-3); }

// the history's colour, 5-tap Catmull-Rom (bilinear taps)
vec3 upHistory(vec2 uv) {
    vec2 sz = tOut.xy;
    vec2 p = uv * sz;
    vec2 t1 = floor(p - 0.5) + 0.5;
    vec2 f = p - t1;
    vec2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f));
    vec2 w1 = 1.0 + f * f * (-2.5 + 1.5 * f);
    vec2 w2 = f * (0.5 + f * (2.0 - 1.5 * f));
    vec2 w3 = f * f * (-0.5 + 0.5 * f);
    vec2 w12 = w1 + w2;
    vec2 tc12 = (t1 + w2 / w12) / sz;
    vec2 tc0 = (t1 - 1.0) / sz;
    vec2 tc3 = (t1 + 2.0) / sz;
    vec3 r = HIST(vec2(tc12.x, tc0.y)).rgb * (w12.x * w0.y)
           + HIST(vec2(tc0.x, tc12.y)).rgb * (w0.x * w12.y)
           + HIST(tc12).rgb * (w12.x * w12.y)
           + HIST(vec2(tc3.x, tc12.y)).rgb * (w3.x * w12.y)
           + HIST(vec2(tc12.x, tc3.y)).rgb * (w12.x * w3.y);
    float ws = w12.x * w0.y + w0.x * w12.y + w12.x * w12.y + w3.x * w12.y + w12.x * w3.y;
    return max(r / ws, vec3(0.0));
}

float upViewDistance(float depth) {
    float n = depth * 2.0 - 1.0;
    return -(tDepth.y - n * tDepth.w) / (n * tDepth.z - tDepth.x);
}

// how far away this pixel's surface is, for the next frame's upCovered: negative where a moving object is (or touches)
float standing;

// last frame something nearer was where this surface is: its history shows that thing, not the surface. A moving object
// leaves a clean start behind it, up to its softened edge; for the rest all four neighbours have to agree, so an edge
// that wobbles with the jitter keeps its history
bool upCovered(vec2 puv, float expected, bool carried) {
    vec2 r = 0.75 * tIn.zw;
    vec4 last = vec4(LAST(puv + vec2(-r.x, -r.y)), LAST(puv + vec2(r.x, -r.y)),
                     LAST(puv + vec2(-r.x, r.y)), LAST(puv + vec2(r.x, r.y)));
    vec4 nearer = step(abs(last), vec4(expected * 0.97 - 0.02));
    if (dot(nearer, vec4(1.0)) > 3.5) return true;
    return !carried && dot(nearer, step(last, vec4(0.0))) > 0.5;
}

vec4 upResolve(ivec2 op) {
    vec2 uv = (vec2(op) + 0.5) * tOut.zw;
    vec2 at = uv * tIn.xy;                          // this window pixel in rendered pixels
    ivec2 mx = ivec2(tIn.xy) - 1;
    ivec2 c0 = ivec2(floor(at + tJit.xy));          // rendered pixel i sampled the scene at i + 0.5 - jitter
    vec2 zoom = tOut.xy * tIn.zw;                   // window pixels per rendered pixel

    // where this pixel was last frame: the camera's motion through the nearest depth of the 3x3, or what a moving
    // object wrote there (a first-person layer moves with the camera: it stays where it was)
    float dmin = 1.0;
    bool held = false;
    ivec2 front = clamp(c0, ivec2(0), mx);
    for (int y = -1; y <= 1; y++) for (int x = -1; x <= 1; x++) {
        ivec2 q = clamp(c0 + ivec2(x, y), ivec2(0), mx);
        float depth = DEPTH(q);
        if (depth < dmin) { dmin = depth; front = q; }
        held = held || (tMisc2.y > 0.5 && OVERLAY(q) < 1.0);
    }
    vec4 wp = tInvVP * vec4(uv * 2.0 - 1.0, dmin * 2.0 - 1.0, 1.0);
    wp /= wp.w;
    vec4 pc = tPrevVP * vec4(wp.xyz, 1.0);
    vec4 moved = MOTION(front);
    bool carried = moved.a > 0.5;
    vec2 puv = held ? uv : carried ? uv - moved.xy : pc.xy / pc.w * 0.5 + 0.5;
    bool ahead = held || carried || pc.w > 0.0;
    bool inside = all(greaterThanEqual(puv, vec2(0.0))) && all(lessThanEqual(puv, vec2(1.0)));
    bool known = ahead && inside && tMisc.y > 0.5;
    if (known && !held) known = !upCovered(puv, min(carried ? moved.z : pc.w, 60000.0), carried);
    standing = min(upViewDistance(carried ? dmin : DEPTH(clamp(c0, ivec2(0), mx))), 60000.0) * (carried ? -1.0 : 1.0);
    float count = known ? HIST(puv).a : 0.0;
    float speed = length((puv - uv) * tOut.xy);

    // the frame's samples around it, twice: a wide kernel (the picture where there is no history) and a narrow one (the
    // detail the history gathers)
    float tight = max(zoom.x * zoom.y, 1.0);
    vec3 wide = vec3(0.0), narrow = vec3(0.0), m1 = vec3(0.0), m2 = vec3(0.0);
    vec3 lo = vec3(1e9), hi = vec3(-1e9);
    float wideW = 0.0, narrowW = 0.0, cover = 0.0;
    for (int y = -1; y <= 1; y++) for (int x = -1; x <= 1; x++) {
        ivec2 q = c0 + ivec2(x, y);
        vec3 c = upYCoCg(upTonemap(max(CUR(clamp(q, ivec2(0), mx)).rgb, vec3(0.0))));
        vec2 d = vec2(q) + 0.5 - tJit.xy - at;
        float a = exp(-2.29 * dot(d, d)) + 1e-6;
        float b = exp(-2.29 * tight * dot(d, d)) + 1e-9;
        wide += c * a;
        wideW += a;
        narrow += c * b;
        narrowW += b;
        m1 += c;
        m2 += c * c;
        lo = min(lo, c);
        hi = max(hi, c);
        vec2 dw = d * zoom;
        cover = max(cover, exp(-2.4 * dot(dw, dw)));
    }
    wide = clamp(wide / wideW, lo, hi);
    narrow = clamp(narrow / narrowW, lo, hi);
    m1 /= 9.0;
    m2 /= 9.0;

    // pixels the history can't be trusted for: materials that marked themselves, particles, glass, fire
    ivec2 cc = clamp(c0, ivec2(0), mx);
    float react = clamp(1.0 - CUR(cc).a, 0.0, 1.0) * tMisc2.x;
    if (tMisc.z > 0.5 && !held) {
        vec3 fin = CUR(cc).rgb, opq = OPAQUE(cc);
        float bright = max(max(dot(fin, vec3(0.333)), dot(opq, vec3(0.333))), 0.05);
        react = max(react, clamp(length(fin - opq) / bright * 1.5, 0.0, 1.0) * tMisc.x);
    }

    vec3 outc = wide;
    float kept = 0.0;
    if (known) {
        // one low-resolution frame shows less contrast than the history gathered: a still picture gets a wider box
        float box = tJit.w * mix(1.6, 1.0, clamp(speed * 0.5, 0.0, 1.0));
        vec3 sig = sqrt(max(m2 - m1 * m1, vec3(0.0))) * box;
        vec3 h = upYCoCg(upTonemap(upHistory(puv)));
        vec3 ext = max(sig, vec3(1e-4));
        vec3 off = abs((h - m1) / ext);
        float outside = max(off.x, max(off.y, off.z));
        vec3 hc = outside > 1.0 ? m1 + (h - m1) / outside : h;
        // evidence shrinks where the history had to be pulled in, where it is reactive and where the picture moves fast
        kept = min(count, tJit.z * (1.0 - clamp(speed * 0.02, 0.0, 0.5)));
        kept *= (1.0 - react) / max(1.0, outside * 0.75);
        float a = max(cover, 0.02) / (kept + max(cover, 0.02));
        vec3 cur = mix(wide, narrow, clamp(kept / 4.0, 0.0, 1.0));
        float wc = a / (1.0 + max(cur.x, 0.0)), wh = (1.0 - a) / (1.0 + max(hc.x, 0.0));
        outc = (cur * wc + hc * wh) / (wc + wh);
    }
    vec3 rgb = upUntonemap(clamp(upRgb(outc), 0.0, 0.995));
    if (tMisc.w > 0.5) rgb = tMisc.w < 1.5 ? vec3(react)
        : (known ? vec3(kept / max(tJit.z, 1.0)) : vec3(1.0, 0.0, 0.0));
    return vec4(rgb, min(kept + cover, tJit.z));
}";

    private static string ComputeSource() => "#version 450\nlayout(local_size_x = 8, local_size_y = 8) in;\n" + @"
layout(set = 0, binding = 0, rgba16f) uniform writeonly image2D outHist;
layout(set = 0, binding = 1) uniform texture2D curTex;
layout(set = 0, binding = 2) uniform texture2D histTex;
layout(set = 0, binding = 3) uniform texture2D depthTex;
layout(set = 0, binding = 4) uniform texture2D opaqueTex;
layout(set = 0, binding = 5) uniform sampler pointClamp;
layout(set = 0, binding = 6) uniform sampler linClamp;
layout(std140, set = 0, binding = 7) uniform UpscaleP { " + Members + @" };
layout(set = 0, binding = 8) uniform texture2D overlayTex;
layout(set = 0, binding = 9) uniform texture2D motionTex;
layout(set = 0, binding = 10, r32f) uniform writeonly image2D outDistance;
layout(set = 0, binding = 11) uniform texture2D lastTex;
#define CUR(c) texelFetch(sampler2D(curTex, pointClamp), c, 0)
#define DEPTH(c) texelFetch(sampler2D(depthTex, pointClamp), c, 0).r
#define OPAQUE(c) texelFetch(sampler2D(opaqueTex, pointClamp), c, 0).rgb
#define HIST(uv) textureLod(sampler2D(histTex, linClamp), uv, 0.0)
#define OVERLAY(c) texelFetch(sampler2D(overlayTex, pointClamp), c, 0).r
#define MOTION(c) texelFetch(sampler2D(motionTex, pointClamp), c, 0)
#define LAST(uv) textureLod(sampler2D(lastTex, pointClamp), uv, 0.0).r
" + Resolve + @"
void main() {
    ivec2 op = ivec2(gl_GlobalInvocationID.xy);
    if (op.x >= int(tOut.x) || op.y >= int(tOut.y)) return;
    imageStore(outHist, op, upResolve(op));
    imageStore(outDistance, op, vec4(standing));
}";

    private static string FragmentSource(string result)
        => "uniform " + Members.TrimEnd(';').Replace("; ", "; uniform ") + @";
uniform sampler2D u_cur, u_hist, u_depth, u_opaque, u_overlay, u_motion, u_last;
out vec4 fragColor;
#define CUR(c) texelFetch(u_cur, c, 0)
#define DEPTH(c) texelFetch(u_depth, c, 0).r
#define OPAQUE(c) texelFetch(u_opaque, c, 0).rgb
#define HIST(uv) textureLod(u_hist, uv, 0.0)
#define OVERLAY(c) texelFetch(u_overlay, c, 0).r
#define MOTION(c) texelFetch(u_motion, c, 0)
#define LAST(uv) textureLod(u_last, uv, 0.0).r
" + Resolve + "\nvoid main() { vec4 color = upResolve(ivec2(gl_FragCoord.xy)); fragColor = " + result + "; }";

    private Texture? _planeA;
    private Texture? _planeB;
    private RenderTexture? _targetA;
    private RenderTexture? _targetB;
    private Texture? _distancePlaneA;
    private Texture? _distancePlaneB;
    private RenderTexture? _distanceTargetA;
    private RenderTexture? _distanceTargetB;
    private bool _flip;
    private ComputeProgram? _program;
    private FullscreenShader? _fragment;
    private FullscreenShader? _distanceFragment;
    private readonly ComputeUniforms<Params> _uniforms = new("upscale.params");
    private readonly BindGroupEntry[] _entries = new BindGroupEntry[12];

    public int Width
    {
        get; private set;
    }

    public int Height
    {
        get; private set;
    }

    /// <summary>The history holds a resolved image (false after an allocation or <see cref="Reset"/>).</summary>
    public bool Valid
    {
        get; private set;
    }

    public void Reset() => Valid = false;

    /// <summary>The image the last <see cref="Run"/> wrote.</summary>
    public Texture Output => _planeA != null
        ? (_flip ? _planeB! : _planeA)
        : (_flip ? _targetB! : _targetA!).Texture;

    private Texture History => _planeA != null
        ? (_flip ? _planeA : _planeB!)
        : (_flip ? _targetA! : _targetB!).Texture;

    private Texture Distances => _distancePlaneA != null
        ? (_flip ? _distancePlaneB! : _distancePlaneA)
        : (_flip ? _distanceTargetB! : _distanceTargetA!).Texture;

    private Texture LastDistances => _distancePlaneA != null
        ? (_flip ? _distancePlaneA : _distancePlaneB!)
        : (_flip ? _distanceTargetA! : _distanceTargetB!).Texture;

    /// <summary>History at the window's size (kept while that size stays the same).</summary>
    public void Allocate(int width, int height, bool compute)
    {
        bool same = width == Width && height == Height && (compute ? _planeA != null : _targetA != null);
        if (same)
            return;
        Free();
        if (compute)
        {
            _planeA = PostTex.Plane("upscale.a", width, height, RgFormat.Rgba16f);
            _planeB = PostTex.Plane("upscale.b", width, height, RgFormat.Rgba16f);
            _distancePlaneA = PostTex.Plane("upscale.distance.a", width, height, RgFormat.R32f, smooth: false);
            _distancePlaneB = PostTex.Plane("upscale.distance.b", width, height, RgFormat.R32f, smooth: false);
        }
        else
        {
            _targetA = new RenderTexture("upscale.a", width, height);
            _targetB = new RenderTexture("upscale.b", width, height);
            _distanceTargetA = new RenderTexture("upscale.distance.a", width, height, smooth: false);
            _distanceTargetB = new RenderTexture("upscale.distance.b", width, height, smooth: false);
        }
        Width = width;
        Height = height;
        Valid = false;
    }

    /// <summary>Adds a frame to the history. Returns true when compute did it.</summary>
    public bool Run(RgContext context, RgTexture scene, RgTexture motion, uint opaque, uint overlay,
        in Params parameters)
    {
        _flip = !_flip;
        bool computed = ComputeProgram.Supported && _planeA != null
            && RunCompute(context, scene, motion, opaque, overlay, parameters);
        if (!computed && _targetA != null)
            RunFragment(context, scene, motion, opaque, overlay, parameters);
        Valid = true;
        return computed;
    }

    private bool RunCompute(RgContext context, RgTexture scene, RgTexture motion, uint opaque, uint overlay,
        in Params parameters)
    {
        var rhi = Gfx.Rhi!;
        _program ??= new ComputeProgram("upscale", ComputeSource(),
            PostTex.Image(0, GpuFormat.Rgba16Float, TextureDimension.D2),
            PostTex.Tex2D(1, TextureSampleType.UnfilterableFloat),
            PostTex.Tex2D(2),
            PostTex.Tex2D(3, TextureSampleType.UnfilterableFloat),
            PostTex.Tex2D(4, TextureSampleType.UnfilterableFloat),
            PostTex.Samp(5, false),
            PostTex.Samp(6),
            PostTex.Ubo(7),
            PostTex.Tex2D(8, TextureSampleType.UnfilterableFloat),
            PostTex.Tex2D(9, TextureSampleType.UnfilterableFloat),
            PostTex.Image(10, GpuFormat.R32Float, TextureDimension.D2),
            PostTex.Tex2D(11, TextureSampleType.UnfilterableFloat));
        if (!_program.Ok)
            return false;
        var output = rhi.TextureOf(Output.GlHandle);
        var history = rhi.TextureOf(History.GlHandle);
        var current = context.GpuTexture(scene);
        var depth = rhi.TextureOf(SceneTextures.DepthName);
        var opaqueTexture = rhi.TextureOf(opaque);
        var overlayTexture = rhi.TextureOf(overlay);
        var moved = context.GpuTexture(motion);
        if (output == null || history == null || current == null || moved == null)
            return false;
        if (depth == null || opaqueTexture == null || overlayTexture == null)
            return false;
        var distances = rhi.TextureOf(Distances.GlHandle);
        var lastDistances = rhi.TextureOf(LastDistances.GlHandle);
        if (distances == null || lastDistances == null)
            return false;
        _uniforms.Upload(in parameters);
        _entries[0] = BindGroupEntry.Tex(0, output.View);
        _entries[1] = BindGroupEntry.Tex(1, current.View);
        _entries[2] = BindGroupEntry.Tex(2, history.View);
        _entries[3] = BindGroupEntry.Tex(3, depth.View);
        _entries[4] = BindGroupEntry.Tex(4, opaqueTexture.View);
        _entries[5] = BindGroupEntry.Samp(5, PostTex.PointClamp);
        _entries[6] = BindGroupEntry.Samp(6, PostTex.LinearClamp);
        _entries[7] = BindGroupEntry.Buf(7, _uniforms.Buffer);
        _entries[8] = BindGroupEntry.Tex(8, overlayTexture.View);
        _entries[9] = BindGroupEntry.Tex(9, moved.View);
        _entries[10] = BindGroupEntry.Tex(10, distances.View);
        _entries[11] = BindGroupEntry.Tex(11, lastDistances.View);
        var group = _program.Group(_entries);
        rhi.MarkTextureUsed(Output.GlHandle);
        rhi.MarkTextureUsed(History.GlHandle);
        rhi.MarkTextureUsed(context.Gl(scene));
        rhi.MarkTextureUsed(SceneTextures.DepthName);
        rhi.MarkTextureUsed(opaque);
        rhi.MarkTextureUsed(overlay);
        rhi.MarkTextureUsed(context.Gl(motion));
        rhi.MarkTextureUsed(Distances.GlHandle);
        rhi.MarkTextureUsed(LastDistances.GlHandle);
        var pass = rhi.BeginComputePass("upscale");
        pass.SetPipeline(_program.Pipeline);
        pass.SetBindGroup(0, group);
        pass.Dispatch((Width + 7) / 8, (Height + 7) / 8);
        pass.End();
        return true;
    }

    private void RunFragment(RgContext context, RgTexture scene, RgTexture motion, uint opaque, uint overlay,
        in Params parameters)
    {
        var gl = Gfx.Ctx;
        _fragment ??= new FullscreenShader("temporal_upscale", FragmentSource("color"));
        _distanceFragment ??= new FullscreenShader("temporal_upscale_distance", FragmentSource("vec4(standing)"));
        var saved = PassState.Save(gl);
        saved.DisableForPasses(gl);
        gl.Viewport(0, 0, (uint)Width, (uint)Height);
        Pass(_fragment, _flip ? _targetB! : _targetA!, parameters);
        Pass(_distanceFragment, _flip ? _distanceTargetB! : _distanceTargetA!, parameters);
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
        gl.BindVertexArray(0);
        saved.Restore(gl);
        FullscreenPass.ForgetBindings();

        void Pass(FullscreenShader shader, RenderTexture target, in Params values)
        {
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, target.Fbo);
            shader.Use();
            BindInput(gl, shader, "u_cur", 0, context.Gl(scene));
            BindInput(gl, shader, "u_hist", 1, History.GlHandle);
            BindInput(gl, shader, "u_depth", 2, SceneTextures.DepthName);
            BindInput(gl, shader, "u_opaque", 3, opaque);
            BindInput(gl, shader, "u_overlay", 4, overlay);
            BindInput(gl, shader, "u_motion", 5, context.Gl(motion));
            BindInput(gl, shader, "u_last", 6, LastDistances.GlHandle);
            shader.SetUniform(shader.UniformIfPresent("tInvVP"), values.InverseViewProjection);
            shader.SetUniform(shader.UniformIfPresent("tPrevVP"), values.PreviousViewProjection);
            shader.SetUniform(shader.UniformIfPresent("tIn"), values.Input);
            shader.SetUniform(shader.UniformIfPresent("tOut"), values.Output);
            shader.SetUniform(shader.UniformIfPresent("tJit"), values.Jitter);
            shader.SetUniform(shader.UniformIfPresent("tMisc"), values.Flags);
            shader.SetUniform(shader.UniformIfPresent("tMisc2"), values.Extra);
            shader.SetUniform(shader.UniformIfPresent("tDepth"), values.DepthTerms);
            BloomFrag.Draw();
        }
    }

    private static void BindInput(GfxContext gl, FullscreenShader shader, string name, int unit, uint texture)
    {
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0 + unit);
        gl.BindTexture(TextureTarget.Texture2D, texture);
        shader.SetUniform(shader.UniformIfPresent(name), unit);
    }

    private void Free()
    {
        _planeA?.Dispose();
        _planeB?.Dispose();
        _targetA?.Dispose();
        _targetB?.Dispose();
        _distancePlaneA?.Dispose();
        _distancePlaneB?.Dispose();
        _distanceTargetA?.Dispose();
        _distanceTargetB?.Dispose();
        _distancePlaneA = null;
        _distancePlaneB = null;
        _distanceTargetA = null;
        _distanceTargetB = null;
        _planeA = null;
        _planeB = null;
        _targetA = null;
        _targetB = null;
        _program?.ForgetGroups();
    }

    public void Dispose()
    {
        Free();
        _program?.Dispose();
        _uniforms.Dispose();
        _fragment?.Dispose();
        _distanceFragment?.Dispose();
        _distanceFragment = null;
        _program = null;
        _fragment = null;
        Width = 0;
        Height = 0;
        Valid = false;
    }
}
