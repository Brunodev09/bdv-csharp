using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// The 3D post-process stack: an HDR scene target, a bloom chain, and a resolve that tonemaps and
/// grades on the way to the screen.
///
/// <para>Used by the engine around the scene pass, and inert unless
/// <see cref="PostFxSettings.Enabled"/> is set:</para>
/// <code>
/// if (post.Begin(env, fbW, fbH)) { RenderScene(); post.End(env, fbW, fbH); }
/// else                           { RenderScene(); }
/// </code>
///
/// <para><b>Why HDR is the whole point.</b> Rendering to an 8-bit buffer clamps every pixel at 1
/// before anything can look at it, so a bright highlight and a merely-white surface become the same
/// number and the information needed to bloom or tonemap is already gone. A half-float target keeps
/// values above 1, which is what makes a luminance threshold meaningful and what lets the tonemap
/// roll highlights off instead of clipping them flat.</para>
///
/// <para>Every pass is a full-screen triangle generated from <c>gl_VertexID</c> — no quad mesh, no
/// vertex buffer, and one fewer draw than a two-triangle quad.</para>
/// </summary>
public sealed class PostProcess : IDisposable
{
    private readonly GfxContext _gl = Gfx.Ctx;

    private Framebuffer? _hdr;
    private Framebuffer? _pingA;
    private Framebuffer? _pingB;

    private BrightPassShader? _bright;
    private BlurPassShader? _blur;
    // UnrealBloom path: high-pass target + 5 mips × (horizontal, vertical) + composite.
    private const int Mips = 5;
    private static readonly int[] KernelSizes = { 6, 10, 14, 18, 22 };   // three r186 UnrealBloomPass
    private static readonly float[] BloomFactors = { 1.0f, 0.8f, 0.6f, 0.4f, 0.2f };
    private Framebuffer? _uBright, _uComposite;
    private readonly Framebuffer?[] _uH = new Framebuffer?[Mips], _uV = new Framebuffer?[Mips];
    private LuminosityHighPassShader? _uHigh;
    private UnrealBlurShader? _uBlur;
    private UnrealCompositeShader? _uComp;
    private ResolveShader? _resolve;
    private uint _vao;
    // Pixel-art path: the HDR target is art-resolution with a sampleable depth texture; the outline
    // pass writes _pixOut, which then feeds bloom and the nearest-neighbour resolve.
    private Framebuffer? _pixOut;
    private PixelOutlineShader? _outline;
    private bool _hdrPixel;
    private bool _pixelActive;
    private int _pixSize, _artW, _artH;

    /// <summary>Projection the scene was rendered with this frame (set by the engine before
    /// <see cref="End"/>) — the pixel-art outline pass reconstructs view-space positions from depth.</summary>
    public Matrix4x4 SceneProjection = Matrix4x4.Identity;
    /// <summary>View matrix the scene was rendered with (battlemap light pool).</summary>
    public Matrix4x4 SceneView = Matrix4x4.Identity;

    // Battlemap path: full-res HDR target with a depth texture; light pool → quarter-res light map;
    // the composite writes _bmOut which then feeds bloom and the resolve.
    private Framebuffer? _bmOut, _bmLight;
    private BattlemapShader? _bmShader;
    private bool _bmActive;

    /// <summary>True while the HDR target is bound — the engine uses it to decide whether the
    /// resolve is owed.</summary>
    public bool Active
    {
        get; private set;
    }

    /// <summary>Bind the HDR target and clear it. Returns false when post-processing is off, in
    /// which case the caller renders straight to the window exactly as before.</summary>
    public bool Begin(WorldEnvironment env, int fbWidth, int fbHeight) => Begin(env, fbWidth, fbHeight, 1f);

    /// <summary><see cref="Begin(WorldEnvironment, int, int)"/> clearing the HDR target's alpha to
    /// <paramref name="clearAlpha"/> (0 for a transparent snapshot).</summary>
    public bool Begin(WorldEnvironment env, int fbWidth, int fbHeight, float clearAlpha)
    {
        var cfg = env.PostFx;
        if (!cfg.Enabled || cfg.InShader || fbWidth <= 0 || fbHeight <= 0)   // InShader: materials tonemap themselves
        {
            Active = false;
            return false;
        }

        _pixelActive = cfg.PixelArt.Enabled;
        _bmActive = !_pixelActive && cfg.Battlemap.Enabled;
        if (_pixelActive)
        {
            (_pixSize, _artW, _artH) = cfg.PixelArt.Layout(fbWidth, fbHeight);
            EnsureTargets(_artW, _artH, cfg);
        }
        else
            EnsureTargets(fbWidth, fbHeight, cfg);

        _hdr!.Bind();
        var sky = env.Sky;
        if (clearAlpha < 1f)
            _gl.ClearColor(0f, 0f, 0f, clearAlpha);
        else
            _gl.ClearColor(sky.X, sky.Y, sky.Z, 1f);
        _gl.DepthMask(true);
        _gl.Clear((uint)(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit));
        Active = true;
        return true;
    }

    /// <summary>Bloom, tonemap and grade the HDR target onto the default framebuffer.</summary>
    public void End(WorldEnvironment env, int fbWidth, int fbHeight) => End(env, fbWidth, fbHeight, null, false);

    /// <summary><see cref="End(WorldEnvironment, int, int)"/> resolving into framebuffer <paramref name="targetFbo"/>
    /// (null = the screen), optionally keeping the scene's alpha instead of writing 1 (three.js OutputPass on a
    /// transparent render target: the premultiplied colour is tonemapped as-is).</summary>
    public void End(WorldEnvironment env, int fbWidth, int fbHeight, uint? targetFbo, bool keepAlpha)
    {
        if (!Active)
            return;
        Active = false;

        var cfg = env.PostFx;
        var bloom = cfg.Bloom;

        // Full-screen work never depth-tests and must not be culled by winding.
        _gl.Disable(EnableCap.DepthTest);
        _gl.Disable(EnableCap.CullFace);
        _gl.Disable(EnableCap.Blend);
        _gl.BindVertexArray(_vao);

        // ── pixel art: outline the low-res scene from its depth
        uint sceneTex = _hdr!.ColorTex;
        if (_pixelActive)
        {
            var px = cfg.PixelArt;
            _pixOut!.Bind();
            _outline!.Use();
            Matrix4x4.Invert(SceneProjection, out var invProj);
            _outline.SetUniform("u_invProj", invProj);
            _outline.SetUniform("u_texel", new Vector2(1f / _artW, 1f / _artH));
            _outline.SetUniform("u_outline", px.Outline);
            _outline.SetUniform("u_highlight", px.Highlight);
            _outline.SetUniform("u_dmin", px.OutlineDepthMin);
            _outline.SetUniform("u_dmax", MathF.Max(px.OutlineDepthMax, px.OutlineDepthMin + 1e-3f));
            _outline.SetUniform("u_shade", px.OutlineShade);
            _outline.SetUniform("u_lightDir", px.LightDirView);
            Sample(_hdr.ColorTex, 0, _outline, "u_color");
            Sample(_hdr.DepthTex, 1, _outline, "u_depth");
            DrawFullscreen();
            sceneTex = _pixOut.ColorTex;
        }
        else if (_bmActive)
        {
            var bm = cfg.Battlemap;
            bool lit = bm.Darkness > 0.001f && bm.Lights.Count > 0;
            if (lit)
            {
                _bmLight!.Bind();
                _gl.ClearColor(0f, 0f, 0f, 1f);
                _gl.Clear((uint)ClearBufferMask.ColorBufferBit);
                bm.Lights.Render(_gl, SceneView * SceneProjection, (float)(Environment.TickCount64 % 1000000) / 1000f);
                _gl.BindVertexArray(_vao);
            }
            _bmOut!.Bind();
            _bmShader!.Use();
            Matrix4x4.Invert(SceneProjection, out var invProj);
            _bmShader.SetUniform("u_invProj", invProj);
            _bmShader.SetUniform("u_texel", new Vector2(1f / _hdr.Width, 1f / _hdr.Height));
            _bmShader.SetUniform("u_pxPerUnit", bm.PxPerUnit);
            _bmShader.SetUniform("u_outline", bm.Outline);
            _bmShader.SetUniform("u_ao", bm.Ao);
            _bmShader.SetUniform("u_dark", bm.Darkness);
            _bmShader.SetUniform("u_sat", bm.Saturation);
            _bmShader.SetUniform("u_vig", bm.Vignette);
            _bmShader.SetUniform("u_clamp", bm.Clamp);
            _bmShader.SetUniform("u_nightAmb", bm.NightAmbient);
            _bmShader.SetUniform("u_tint", bm.Tint);
            _bmShader.SetUniform("u_ink", bm.Ink);
            _bmShader.SetUniform("u_hasLight", lit ? 1 : 0);
            Sample(_hdr.ColorTex, 0, _bmShader, "u_color");
            Sample(_hdr.DepthTex, 1, _bmShader, "u_depth");
            Sample(lit ? _bmLight!.ColorTex : _hdr.ColorTex, 2, _bmShader, "u_light");
            DrawFullscreen();
            sceneTex = _bmOut.ColorTex;
        }

        uint bloomTex = 0;
        float bloomScale = bloom.Intensity;
        if (bloom.Enabled && bloom.Intensity > 0f && bloom.Mode == BloomMode.Unreal)
        {
            bloomTex = RunUnrealBloom(bloom, sceneTex);
            bloomScale = 1f;   // strength is applied in the composite, like three
        }
        else if (bloom.Enabled && bloom.Intensity > 0f)
        {
            // ── bright pass: HDR -> half(ish)-res ping A, keeping only what exceeds the threshold
            _pingA!.Bind();
            _bright!.Use();
            _bright.SetUniform("u_threshold", bloom.Threshold);
            _bright.SetUniform("u_knee", MathF.Max(bloom.Knee, 1e-4f));
            Sample(sceneTex, 0, _bright, "u_source");
            DrawFullscreen();

            // ── separable blur, ping-ponging. Two 1D passes per iteration is O(2n) taps instead of
            //    the O(n^2) a single 2D kernel would cost for the same radius.
            var src = _pingA;
            var dst = _pingB!;
            int iterations = Math.Clamp(bloom.Iterations, 1, 6);
            for (int i = 0; i < iterations * 2; i++)
            {
                dst.Bind();
                _blur!.Use();
                _blur.SetUniform("u_texel", new Vector2(1f / src.Width, 1f / src.Height));
                // Alternate horizontal/vertical; the pair is what makes it a 2D Gaussian.
                _blur.SetUniform("u_direction", (i & 1) == 0 ? new Vector2(1, 0) : new Vector2(0, 1));
                Sample(src.ColorTex, 0, _blur, "u_source");
                DrawFullscreen();
                (src, dst) = (dst, src);
            }
            bloomTex = src.ColorTex;   // the last thing written is now `src` after the final swap
        }

        // ── [three] custom HDR passes (PostFxSettings.Passes, three.js ShaderPass before OutputPass): scene + bloom are
        //    combined first, then each pass reads the previous output; the resolve then sees the result without bloom.
        bool hdrPasses = false, displayPasses = false;
        foreach (var pp in cfg.Passes)
            if (pp.Enabled)
            {
                if (pp.Stage == PostPassStage.Hdr)
                    hdrPasses = true;
                else
                    displayPasses = true;
            }
        if (hdrPasses)
        {
            int pw = _hdr.Width, ph = _hdr.Height;
            _combine ??= new CombineShader();
            (_passA ??= new Framebuffer(pw, ph, InternalFormat.Rgba16f)).Resize(pw, ph);
            (_passB ??= new Framebuffer(pw, ph, InternalFormat.Rgba16f)).Resize(pw, ph);
            _passA.Bind();
            _combine.Use();
            _combine.SetUniform("u_bloomIntensity", bloomTex != 0 ? bloomScale : 0f);
            Sample(sceneTex, 0, _combine, "u_scene");
            Sample(bloomTex != 0 ? bloomTex : sceneTex, 1, _combine, "u_bloom");
            DrawFullscreen();
            Framebuffer src = _passA, dst = _passB;
            foreach (var pp in cfg.Passes)
            {
                if (!pp.Enabled || pp.Stage != PostPassStage.Hdr)
                    continue;
                dst.Bind();
                RunPass(pp, src.ColorTex, pw, ph);
                (src, dst) = (dst, src);
            }
            sceneTex = src.ColorTex;
            bloomTex = 0;
        }

        // ── resolve to the window (or the caller's target) — or, with display passes, into a target they read
        if (displayPasses)
        {
            (_dispA ??= new Framebuffer(fbWidth, fbHeight, InternalFormat.Rgba16f)).Resize(fbWidth, fbHeight);
            (_dispB ??= new Framebuffer(fbWidth, fbHeight, InternalFormat.Rgba16f)).Resize(fbWidth, fbHeight);
            _dispA.Bind();
        }
        else if (targetFbo is uint tfbo)
        {
            _gl.BindFramebuffer(FramebufferTarget.Framebuffer, tfbo);
            _gl.Viewport(0, 0, (uint)fbWidth, (uint)fbHeight);
        }
        else
            Framebuffer.Unbind(fbWidth, fbHeight);
        _resolve!.Use();
        _resolve.SetUniform("u_keepAlpha", keepAlpha ? 1 : 0);
        _resolve.SetUniform("u_exposure", cfg.Exposure);
        _resolve.SetUniform("u_tonemap", (int)cfg.Tonemap);
        _resolve.SetUniform("u_bloomIntensity", bloomTex != 0 ? bloomScale : 0f);
        _resolve.SetUniform("u_contrast", cfg.Contrast);
        _resolve.SetUniform("u_saturation", cfg.Saturation);
        _resolve.SetUniform("u_tint", cfg.Tint);
        _resolve.SetUniform("u_vignette", Math.Clamp(cfg.Vignette, 0f, 1f));
        _resolve.SetUniform("u_gamma", MathF.Max(cfg.Gamma, 0.01f));
        _resolve.SetUniform("u_srgbOut", cfg.SrgbOutput ? 1 : 0);
        _resolve.SetUniform("u_grain", cfg.Grain);
        _resolve.SetUniform("u_ca", cfg.ChromaticAberration);
        _resolve.SetUniform("u_vignetteColor", cfg.VignetteColor);
        _resolve.SetUniform("u_flash", new Vector4(cfg.FlashColor, cfg.FlashAmount));
        _resolve.SetUniform("u_flashEdge", cfg.FlashEdge);
        _resolve.SetUniform("u_fade", new Vector4(cfg.FadeColor, cfg.Fade));
        _resolve.SetUniform("u_time", (float)(Environment.TickCount64 % 100000) / 1000f);
        _resolve.SetUniform("u_pixel", _pixelActive ? 1 : 0);
        if (_pixelActive)
        {
            _resolve.SetUniform("u_lowSize", new Vector2(_artW, _artH));
            _resolve.SetUniform("u_screenArt", new Vector2(fbWidth / (float)_pixSize, fbHeight / (float)_pixSize));
            _resolve.SetUniform("u_frac", cfg.PixelArt.SubPixel);
            _resolve.SetUniform("u_pxSat", cfg.PixelArt.PreSaturation);
            _resolve.SetUniform("u_pxVig", cfg.PixelArt.PreVignette);
        }
        Sample(sceneTex, 0, _resolve, "u_scene");
        // Bind the scene again when bloom is off, so the sampler points at a real texture rather
        // than at whatever happened to be left on unit 1.
        Sample(bloomTex != 0 ? bloomTex : sceneTex, 1, _resolve, "u_bloom");
        DrawFullscreen();

        // ── [three] custom display passes (three.js ShaderPass after OutputPass); the last one writes the real target
        if (displayPasses)
        {
            int last = cfg.Passes.FindLastIndex(pp => pp.Enabled && pp.Stage == PostPassStage.Display);
            Framebuffer src = _dispA!, dst = _dispB!;
            for (int i = 0; i < cfg.Passes.Count; i++)
            {
                var pp = cfg.Passes[i];
                if (!pp.Enabled || pp.Stage != PostPassStage.Display)
                    continue;
                if (i == last)
                {
                    if (targetFbo is uint tf)
                    {
                        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, tf);
                        _gl.Viewport(0, 0, (uint)fbWidth, (uint)fbHeight);
                    }
                    else
                        Framebuffer.Unbind(fbWidth, fbHeight);
                }
                else
                    dst.Bind();
                RunPass(pp, src.ColorTex, fbWidth, fbHeight);
                (src, dst) = (dst, src);
            }
        }

        _gl.BindVertexArray(0);
        _gl.Enable(EnableCap.DepthTest);
        _gl.Enable(EnableCap.CullFace);
        _gl.Enable(EnableCap.Blend);
    }

    private void Sample(uint tex, uint unit, Shader shader, string uniform)
    {
        _gl.ActiveTexture(TextureUnit.Texture0 + (int)unit);
        _gl.BindTexture(TextureTarget.Texture2D, tex);
        shader.SetUniform(uniform, (int)unit);
        _gl.ActiveTexture(TextureUnit.Texture0);
    }

    /// <summary>One triangle that covers the screen. Larger than the viewport on purpose: a single
    /// oversized triangle has no diagonal seam and rasterises marginally better than two.</summary>
    /// <summary>three.js UnrealBloomPass: high pass → 5 blurred mips → weighted composite.</summary>
    private uint RunUnrealBloom(BloomSettings bloom, uint source)
    {
        _uBright!.Bind();
        _uHigh!.Use();
        _uHigh.SetUniform("u_threshold", bloom.Threshold);
        _uHigh.SetUniform("u_smoothWidth", 0.01f);
        Sample(source, 0, _uHigh, "u_source");
        DrawFullscreen();

        uint input = _uBright.ColorTex;
        for (int i = 0; i < Mips; i++)
        {
            int radius = KernelSizes[i];
            var h = _uH[i]!;
            var v = _uV[i]!;
            _uBlur!.Use();
            for (int k = 0; k < UnrealBlurShader.MaxTaps; k++)
            {
                float x = k, sigma = radius / 3f;   // r186: sigma = kernelRadius / 3, unnormalized Gaussian taps
                _uBlur.SetUniform(UnrealBlurShader.CoeffNames[k], k < radius ? 0.39894f * MathF.Exp(-0.5f * x * x / (sigma * sigma)) / sigma : 0f);
            }
            _uBlur.SetUniform("u_radius", radius);
            h.Bind();
            _uBlur.SetUniform("u_invSize", new Vector2(1f / h.Width, 1f / h.Height));
            _uBlur.SetUniform("u_direction", new Vector2(1, 0));
            Sample(input, 0, _uBlur, "u_source");
            DrawFullscreen();
            v.Bind();
            _uBlur.SetUniform("u_direction", new Vector2(0, 1));
            Sample(h.ColorTex, 0, _uBlur, "u_source");
            DrawFullscreen();
            input = v.ColorTex;
        }

        _uComposite!.Bind();
        _uComp!.Use();
        _uComp.SetUniform("u_strength", bloom.Intensity);
        _uComp.SetUniform("u_radius", Math.Clamp(bloom.Radius, 0f, 1f));
        for (int i = 0; i < Mips; i++)
        {
            _uComp.SetUniform(UnrealCompositeShader.FactorNames[i], BloomFactors[i]);
            Sample(_uV[i]!.ColorTex, (uint)i, _uComp, UnrealCompositeShader.TexNames[i]);
        }
        DrawFullscreen();
        return _uComposite.ColorTex;
    }

    private Framebuffer? _passA, _passB, _dispA, _dispB;   // [three] custom pass targets (created on first use)
    private CombineShader? _combine;

    private void RunPass(PostPass pp, uint input, int w, int h)
    {
        pp.Shader.Use();
        pp.OnBind?.Invoke(pp.Shader, w, h);
        _gl.BindVertexArray(_vao);
        _gl.Disable(EnableCap.DepthTest);
        _gl.Disable(EnableCap.CullFace);
        _gl.Disable(EnableCap.Blend);
        Sample(input, 0, pp.Shader, pp.InputUniform);
        if (pp.DepthUniform is { } du && _hdr is { DepthTex: not 0 } hdr)
            Sample(hdr.DepthTex, PostPass.DepthTextureUnit, pp.Shader, du);
        DrawFullscreen();
    }

    /// <summary>A custom pass samples the scene depth (<see cref="PostPass.DepthUniform"/>).</summary>
    private static bool PassesWantDepth(PostFxSettings cfg)
    {
        foreach (var pp in cfg.Passes)
        if (pp.Enabled && pp.DepthUniform != null)
            return true;
        return false;
    }

    private void DrawFullscreen()
    {
        _gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
        GLStats.IncDrawCalls(3);
    }

    private void EnsureTargets(int w, int h, PostFxSettings cfg)
    {
        if (_vao == 0)
            _vao = _gl.GenVertexArray();
        _bright ??= new BrightPassShader();
        _blur ??= new BlurPassShader();
        _resolve ??= new ResolveShader();

        // Half-float, not 8-bit: the whole stack depends on values above 1 surviving the scene pass.
        // The pixel-art path needs a sampleable depth texture; switching modes rebuilds the target.
        bool pix = cfg.PixelArt.Enabled;
        bool needDepthTex = pix || cfg.Battlemap.Enabled || PassesWantDepth(cfg);
        if (_hdr != null && _hdrPixel != needDepthTex)
        {
            _hdr.Dispose();
            _hdr = null;
        }
        _hdrPixel = needDepthTex;
        _hdr ??= new Framebuffer(w, h, InternalFormat.Rgba16f, withDepth: true, depthTexture: needDepthTex);
        _hdr.Resize(w, h);
        if (pix)
        {
            _outline ??= new PixelOutlineShader();
            (_pixOut ??= new Framebuffer(w, h, InternalFormat.Rgba16f)).Resize(w, h);
            // Art targets are nearest-filtered (three.js NearestFilter): the half-res bloom high pass then picks
            // single bright art pixels (embers, sparks) instead of averaging them under the threshold.
            _hdr.SetColorFilter(true);
            _pixOut.SetColorFilter(true);
        }
        else if (cfg.Battlemap.Enabled)
        {
            _bmShader ??= new BattlemapShader();
            (_bmOut ??= new Framebuffer(w, h, InternalFormat.Rgba16f)).Resize(w, h);
            int lw = Math.Max(w >> 2, 1), lh = Math.Max(h >> 2, 1);
            (_bmLight ??= new Framebuffer(lw, lh, InternalFormat.Rgba16f)).Resize(lw, lh);
        }

        int div = Math.Clamp(cfg.Bloom.Downsample, 1, 8);
        int bw = Math.Max(w / div, 1), bh = Math.Max(h / div, 1);
        _pingA ??= new Framebuffer(bw, bh, InternalFormat.Rgba16f);
        _pingB ??= new Framebuffer(bw, bh, InternalFormat.Rgba16f);
        _pingA.Resize(bw, bh);
        _pingB.Resize(bw, bh);

        if (cfg.Bloom.Mode == BloomMode.Unreal)
        {
            _uHigh ??= new LuminosityHighPassShader();
            _uBlur ??= new UnrealBlurShader();
            _uComp ??= new UnrealCompositeShader();
            int rx = Math.Max((int)MathF.Round(w / 2f), 1), ry = Math.Max((int)MathF.Round(h / 2f), 1);
            (_uBright ??= new Framebuffer(rx, ry, InternalFormat.Rgba16f)).Resize(rx, ry);
            (_uComposite ??= new Framebuffer(rx, ry, InternalFormat.Rgba16f)).Resize(rx, ry);
            for (int i = 0; i < Mips; i++)
            {
                (_uH[i] ??= new Framebuffer(rx, ry, InternalFormat.Rgba16f)).Resize(rx, ry);
                (_uV[i] ??= new Framebuffer(rx, ry, InternalFormat.Rgba16f)).Resize(rx, ry);
                rx = Math.Max((int)MathF.Round(rx / 2f), 1);
                ry = Math.Max((int)MathF.Round(ry / 2f), 1);
            }
        }
    }

    public void Dispose()
    {
        _passA?.Dispose();
        _passB?.Dispose();
        _dispA?.Dispose();
        _dispB?.Dispose();
        _combine?.Dispose();
        _hdr?.Dispose();
        _pingA?.Dispose();
        _pingB?.Dispose();
        _bright?.Dispose();
        _blur?.Dispose();
        _uBright?.Dispose();
        _uComposite?.Dispose();
        for (int i = 0; i < Mips; i++)
        {
            _uH[i]?.Dispose();
            _uV[i]?.Dispose();
        }
        _uHigh?.Dispose();
        _uBlur?.Dispose();
        _uComp?.Dispose();
        _resolve?.Dispose();
        _pixOut?.Dispose();
        _outline?.Dispose();
        _bmOut?.Dispose();
        _bmLight?.Dispose();
        _bmShader?.Dispose();
        if (_vao != 0)
        {
            _gl.DeleteVertexArray(_vao);
            _vao = 0;
        }
    }
}

/// <summary>Shared vertex stage: a full-screen triangle from <c>gl_VertexID</c>, no buffers.</summary>
internal static class FullscreenVert
{
    public const string Source = @"#version 410 core
out vec2 v_uv;
void main() {
    // (0,0) (2,0) (0,2) in UV -> a triangle that covers the [0,1] screen and overhangs the rest.
    v_uv = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2);
    gl_Position = vec4(v_uv * 2.0 - 1.0, 0.0, 1.0);
}";
}

/// <summary>Keeps only what is brighter than the threshold, with a soft knee so highlights fade in
/// rather than switching on.</summary>
internal sealed class BrightPassShader : Shader
{
    public BrightPassShader() : base("postfx_bright") => Load(FullscreenVert.Source, Frag);

    private const string Frag = @"#version 410 core
in vec2 v_uv;
uniform sampler2D u_source;
uniform float u_threshold, u_knee;
out vec4 fragColor;

void main() {
    vec3 c = texture(u_source, v_uv).rgb;
    float luma = dot(c, vec3(0.2126, 0.7152, 0.0722));

    // Quadratic ramp across [threshold-knee, threshold+knee], flat 0 below and linear above.
    float soft = clamp(luma - u_threshold + u_knee, 0.0, 2.0 * u_knee);
    soft = soft * soft / (4.0 * u_knee);
    float contribution = max(soft, luma - u_threshold) / max(luma, 1e-5);

    fragColor = vec4(c * contribution, 1.0);
}";
}

/// <summary>One axis of a separable Gaussian. Run twice per iteration for a 2D blur.</summary>
internal sealed class BlurPassShader : Shader
{
    public BlurPassShader() : base("postfx_blur") => Load(FullscreenVert.Source, Frag);

    private const string Frag = @"#version 410 core
in vec2 v_uv;
uniform sampler2D u_source;
uniform vec2 u_texel, u_direction;
out vec4 fragColor;

// 9-tap Gaussian collapsed to 5 samples: linear filtering fetches two texels per sample when the
// coordinate sits between them, so the hardware does half the work for free.
const float OFFSETS[3] = float[](0.0, 1.3846153846, 3.2307692308);
const float WEIGHTS[3] = float[](0.2270270270, 0.3162162162, 0.0702702703);

void main() {
    vec2 step = u_texel * u_direction;
    vec3 sum = texture(u_source, v_uv).rgb * WEIGHTS[0];
    for (int i = 1; i < 3; i++) {
        vec2 o = step * OFFSETS[i];
        sum += texture(u_source, v_uv + o).rgb * WEIGHTS[i];
        sum += texture(u_source, v_uv - o).rgb * WEIGHTS[i];
    }
    fragColor = vec4(sum, 1.0);
}";
}

/// <summary>Scene + bloom, nothing else (the input of custom HDR passes).</summary>
internal sealed class CombineShader : Shader
{
    public CombineShader() : base("postfx_combine") => Load(FullscreenVert.Source, @"#version 410 core
in vec2 v_uv;
uniform sampler2D u_scene, u_bloom;
uniform float u_bloomIntensity;
out vec4 fragColor;
void main() {
    vec4 s = texture(u_scene, v_uv);
    fragColor = vec4(s.rgb + texture(u_bloom, v_uv).rgb * u_bloomIntensity, s.a);
}");
}

/// <summary>Combine scene + bloom, expose, tonemap, grade, vignette, gamma.</summary>
internal sealed class ResolveShader : Shader
{
    public ResolveShader() : base("postfx_resolve") => Load(FullscreenVert.Source, Frag);

    private const string Frag = @"#version 410 core
in vec2 v_uv;
uniform sampler2D u_scene, u_bloom;
uniform float u_exposure, u_bloomIntensity, u_contrast, u_saturation, u_vignette, u_gamma;
uniform int u_srgbOut;
uniform vec3  u_tint;
uniform int   u_tonemap;
uniform float u_grain, u_ca, u_flashEdge, u_time;
uniform vec3  u_vignetteColor;
uniform vec4  u_flash, u_fade;
uniform int   u_pixel;
uniform vec2  u_lowSize, u_screenArt, u_frac;
uniform float u_pxSat, u_pxVig;
uniform int u_keepAlpha;
out vec4 fragColor;
float hash(vec2 p) { return fract(sin(dot(p, vec2(12.9898, 78.233))) * 43758.5453); }

vec3 reinhard(vec3 x) { return x / (1.0 + x); }

// Narkowicz's ACES fit: a filmic S-curve in five constants. Holds colour in highlights, where a
// naive clamp would drive everything to white.
vec3 aces(vec3 x) {
    const float a = 2.51, b = 0.03, c = 2.43, d = 0.59, e = 0.14;
    return clamp((x * (a * x + b)) / (x * (c * x + d) + e), 0.0, 1.0);
}

// three.js ACESFilmicToneMapping (Stephen Hill's RRT+ODT fit with the ACES colour matrices).
vec3 RRTAndODTFit(vec3 v) {
    vec3 a = v * (v + 0.0245786) - 0.000090537;
    vec3 b = v * (0.983729 * v + 0.4329510) + 0.238081;
    return a / b;
}
vec3 acesFilmic(vec3 color) {
    const mat3 ACESInputMat = mat3(vec3(0.59719, 0.07600, 0.02840), vec3(0.35458, 0.90834, 0.13383), vec3(0.04823, 0.01566, 0.83777));
    const mat3 ACESOutputMat = mat3(vec3(1.60475, -0.10208, -0.00327), vec3(-0.53108, 1.10813, -0.07276), vec3(-0.07367, -0.00605, 1.07602));
    color /= 0.6;
    color = ACESInputMat * color;
    color = RRTAndODTFit(color);
    color = ACESOutputMat * color;
    return clamp(color, 0.0, 1.0);
}

// three.js CineonToneMapping (after exposure).
vec3 cineon(vec3 color) {
    color = max(vec3(0.0), color - 0.004);
    return pow((color * (6.2 * color + 0.5)) / (color * (6.2 * color + 1.7) + 0.06), vec3(2.2));
}

// three.js AgXToneMapping (after exposure).
vec3 agxContrast(vec3 x) {
    vec3 x2 = x * x; vec3 x4 = x2 * x2;
    return 15.5 * x4 * x2 - 40.14 * x4 * x + 31.96 * x4 - 6.868 * x2 * x + 0.4298 * x2 + 0.1191 * x - 0.00232;
}
vec3 agx(vec3 color) {
    const mat3 LINEAR_REC2020_TO_LINEAR_SRGB = mat3(vec3(1.6605, -0.1246, -0.0182), vec3(-0.5876, 1.1329, -0.1006), vec3(-0.0728, -0.0083, 1.1187));
    const mat3 LINEAR_SRGB_TO_LINEAR_REC2020 = mat3(vec3(0.6274, 0.0691, 0.0164), vec3(0.3293, 0.9195, 0.0880), vec3(0.0433, 0.0113, 0.8956));
    const mat3 AgXInsetMatrix = mat3(vec3(0.856627153315983, 0.137318972929847, 0.11189821299995),
                                     vec3(0.0951212405381588, 0.761241990602591, 0.0767994186031903),
                                     vec3(0.0482516061458583, 0.101439036467562, 0.811302368396859));
    const mat3 AgXOutsetMatrix = mat3(vec3(1.1271005818144368, -0.1413297634984383, -0.14132976349843826),
                                      vec3(-0.11060664309660323, 1.157823702216272, -0.11060664309660294),
                                      vec3(-0.016493938717834573, -0.016493938717834257, 1.2519364065950405));
    const float AgxMinEv = -12.47393, AgxMaxEv = 4.026069;
    color = LINEAR_SRGB_TO_LINEAR_REC2020 * color;
    color = AgXInsetMatrix * color;
    color = max(color, 1e-10);
    color = log2(color);
    color = (color - AgxMinEv) / (AgxMaxEv - AgxMinEv);
    color = clamp(color, 0.0, 1.0);
    color = agxContrast(color);
    color = AgXOutsetMatrix * color;
    color = pow(max(vec3(0.0), color), vec3(2.2));
    color = LINEAR_REC2020_TO_LINEAR_SRGB * color;
    return clamp(color, 0.0, 1.0);
}

// Khronos PBR Neutral (three.js NeutralToneMapping).
vec3 neutral(vec3 color) {
    const float StartCompression = 0.8 - 0.04;
    const float Desaturation = 0.15;
    float x = min(color.r, min(color.g, color.b));
    float offset = x < 0.08 ? x - 6.25 * x * x : 0.04;
    color -= offset;
    float peak = max(color.r, max(color.g, color.b));
    if (peak < StartCompression) return color;
    float d = 1.0 - StartCompression;
    float newPeak = 1.0 - d * d / (peak + d - StartCompression);
    color *= newPeak / peak;
    float g = 1.0 - 1.0 / (Desaturation * (peak - newPeak) + 1.0);
    return mix(color, vec3(newPeak), g);
}

void main() {
    vec3 color;
    // Pixel art: sample the art-resolution scene at whole art pixels, shifted by the camera's
    // sub-pixel remainder (1 px margin on each side of the art target).
    vec2 suv = v_uv;
    if (u_pixel == 1) suv = (floor(v_uv * u_screenArt + vec2(1.0) + u_frac) + 0.5) / u_lowSize;
    if (u_ca > 0.0) {
        vec2 d = (v_uv - 0.5) * u_ca * 2.0;
        color = vec3(texture(u_scene, suv + d).r, texture(u_scene, suv).g, texture(u_scene, suv - d).b);
    } else color = texture(u_scene, suv).rgb;
    color += texture(u_bloom, suv).rgb * u_bloomIntensity;
    if (u_pixel == 1) {   // pixel-art pass grade, pre-tonemap (three.js PixelRenderer output parity)
        float l601 = dot(color, vec3(0.299, 0.587, 0.114));
        color = max(mix(vec3(l601), color, u_pxSat), 0.0);
        vec2 q = v_uv - 0.5;
        color *= 1.0 - u_pxVig * dot(q, q) * 1.6;
    }

    color *= u_exposure;

    if      (u_tonemap == 1) color = reinhard(color);
    else if (u_tonemap == 2) color = aces(color);
    else if (u_tonemap == 3) color = acesFilmic(color);
    else if (u_tonemap == 4) color = clamp(neutral(color), 0.0, 1.0);
    else if (u_tonemap == 5) color = agx(color);
    else if (u_tonemap == 6) color = clamp(cineon(color), 0.0, 1.0);
    else                     color = clamp(color, 0.0, 1.0);

    // Grade in display space, after the tonemap: contrast pivots on mid-grey so it opens shadows
    // and highlights symmetrically instead of just scaling the image.
    color = (color - 0.5) * u_contrast + 0.5;
    float luma = dot(color, vec3(0.2126, 0.7152, 0.0722));
    color = mix(vec3(luma), color, u_saturation);
    color *= u_tint;

    if (u_vignette > 0.0) {
        vec2 d = v_uv - 0.5;
        // smoothstep on squared radius: cheap, and the falloff reads as a lens rather than a ring.
        float v = smoothstep(0.75, 0.25, dot(d, d) * 2.0);
        color = mix(u_vignetteColor, color, mix(1.0, v, u_vignette));
    }
    if (u_flash.a > 0.0) {
        vec2 d = v_uv - 0.5;
        float edge = mix(1.0, smoothstep(0.05, 0.55, dot(d, d) * 2.0), u_flashEdge);
        color = mix(color, u_flash.rgb, clamp(u_flash.a * edge, 0.0, 1.0));
    }
    if (u_grain > 0.0) color += (hash(v_uv * 1733.0 + fract(u_time * 7.13)) - 0.5) * u_grain;
    color = mix(color, u_fade.rgb, clamp(u_fade.a, 0.0, 1.0));

    color = max(color, 0.0);
    if (u_srgbOut == 1) {   // exact sRGB transfer (three.js linearToSRGB)
        vec3 lo = color * 12.92, hi = 1.055 * pow(color, vec3(1.0 / 2.4)) - 0.055;
        fragColor = vec4(mix(lo, hi, step(vec3(0.0031308), color)), 1.0);
    } else fragColor = vec4(pow(color, vec3(1.0 / u_gamma)), 1.0);
    if (u_keepAlpha != 0) fragColor.a = clamp(texture(u_scene, suv).a, 0.0, 1.0);   // transparent snapshots
}";
}

/// <summary>three.js LuminosityHighPassShader: full colour where luminance passes the threshold.</summary>
internal sealed class LuminosityHighPassShader : Shader
{
    public LuminosityHighPassShader() : base("postfx_unreal_high") => Load(FullscreenVert.Source, Frag);
    private const string Frag = @"#version 410 core
in vec2 v_uv;
uniform sampler2D u_source;
uniform float u_threshold, u_smoothWidth;
out vec4 fragColor;
void main() {
    vec4 texel = texture(u_source, v_uv);
    float v = dot(texel.rgb, vec3(0.2126, 0.7152, 0.0722));   // three r186 luminance(): linear-sRGB (Rec.709) weights
    float alpha = smoothstep(u_threshold, u_threshold + u_smoothWidth, v);
    fragColor = vec4(mix(vec3(0.0), texel.rgb, alpha), 1.0);
}";
}

/// <summary>three.js r186 UnrealBloomPass separable blur: Gaussian taps (sigma = radius/3), summed without
/// renormalization (three merges tap pairs into bilinear fetches — the same sum), radius up to 22.</summary>
internal sealed class UnrealBlurShader : Shader
{
    public const int MaxTaps = 22;
    public static readonly string[] CoeffNames = Enumerable.Range(0, MaxTaps).Select(i => $"u_coeff[{i}]").ToArray();
    public UnrealBlurShader() : base("postfx_unreal_blur") => Load(FullscreenVert.Source, Frag);
    private const string Frag = @"#version 410 core
in vec2 v_uv;
uniform sampler2D u_source;
uniform vec2 u_invSize, u_direction;
uniform int u_radius;
uniform float u_coeff[22];
out vec4 fragColor;
void main() {
    vec3 diffuseSum = texture(u_source, v_uv).rgb * u_coeff[0];
    for (int i = 1; i < 22; i++) {
        if (i >= u_radius) break;
        float w = u_coeff[i];
        vec2 uvOffset = u_direction * u_invSize * float(i);
        diffuseSum += (texture(u_source, v_uv + uvOffset).rgb + texture(u_source, v_uv - uvOffset).rgb) * w;
    }
    fragColor = vec4(diffuseSum, 1.0);
}";
}

/// <summary>three.js r186 UnrealBloomPass composite: 3 × strength × Σ lerp(factor, 1.2 − factor, radius) · mip.</summary>
internal sealed class UnrealCompositeShader : Shader
{
    public static readonly string[] TexNames = { "u_blur1", "u_blur2", "u_blur3", "u_blur4", "u_blur5" };
    public static readonly string[] FactorNames = Enumerable.Range(0, 5).Select(i => $"u_factor[{i}]").ToArray();
    public UnrealCompositeShader() : base("postfx_unreal_comp") => Load(FullscreenVert.Source, Frag);
    private const string Frag = @"#version 410 core
in vec2 v_uv;
uniform sampler2D u_blur1, u_blur2, u_blur3, u_blur4, u_blur5;
uniform float u_strength, u_radius;
uniform float u_factor[5];
out vec4 fragColor;
float lerpBloomFactor(float f) { return mix(f, 1.2 - f, u_radius); }
void main() {
    vec3 c = lerpBloomFactor(u_factor[0]) * texture(u_blur1, v_uv).rgb
           + lerpBloomFactor(u_factor[1]) * texture(u_blur2, v_uv).rgb
           + lerpBloomFactor(u_factor[2]) * texture(u_blur3, v_uv).rgb
           + lerpBloomFactor(u_factor[3]) * texture(u_blur4, v_uv).rgb
           + lerpBloomFactor(u_factor[4]) * texture(u_blur5, v_uv).rgb;
    fragColor = vec4(3.0 * u_strength * c, 1.0);   // r186: 3.0 for backwards compatibility with alpha-based intensity
}";
}

/// <summary>Pixel-art outline: darken the NEAR side of every depth discontinuity (a darker shade of
/// the pixel's own colour) and add a subtle highlight on convex creases, with view-space positions
/// reconstructed from the art-resolution depth texture (any projection).</summary>
internal sealed class PixelOutlineShader : Shader
{
    public PixelOutlineShader() : base("postfx_pixel_outline") => Load(FullscreenVert.Source, Frag);
    private const string Frag = @"#version 410 core
in vec2 v_uv;
uniform sampler2D u_color, u_depth;
uniform mat4 u_invProj;
uniform vec2 u_texel;
uniform float u_outline, u_highlight, u_dmin, u_dmax;
uniform vec3 u_shade, u_lightDir;
out vec4 fragColor;
vec3 vpos(vec2 uv) {
    float d = texture(u_depth, uv).r;
    vec4 p = u_invProj * vec4(uv * 2.0 - 1.0, d * 2.0 - 1.0, 1.0);
    return p.xyz / p.w;
}
void main() {
    vec4 c = texture(u_color, v_uv);
    if (texture(u_depth, v_uv).r >= 0.99999) { fragColor = c; return; }
    vec2 o[4] = vec2[](vec2(u_texel.x, 0.0), vec2(-u_texel.x, 0.0), vec2(0.0, u_texel.y), vec2(0.0, -u_texel.y));
    vec3 p = vpos(v_uv);
    float d = -p.z;
    vec3 pn[4];
    float dn[4];
    float edge = 0.0;
    for (int i = 0; i < 4; i++) {
        pn[i] = vpos(v_uv + o[i]);
        dn[i] = -pn[i].z;
        edge = max(edge, smoothstep(u_dmin, u_dmax, dn[i] - d));   // neighbour farther -> we are the silhouette
    }
    vec3 px = abs(dn[0] - d) < abs(dn[1] - d) ? pn[0] - p : p - pn[1];
    vec3 py = abs(dn[2] - d) < abs(dn[3] - d) ? pn[2] - p : p - pn[3];
    vec3 n = normalize(cross(px, py));
    float crease = 0.0;
    if (u_highlight > 0.0 && edge < 0.01) {
        for (int i = 0; i < 4; i++) {
            if (abs(dn[i] - d) > 0.3) continue;
            vec2 uv2 = v_uv + o[i];
            vec3 qx = vpos(uv2 + o[0]) - pn[i];
            vec3 qy = vpos(uv2 + o[2]) - pn[i];
            vec3 n2 = normalize(cross(qx, qy));
            float convex = step(d, dn[i] - 0.005);
            crease = max(crease, convex * smoothstep(0.25, 0.6, 1.0 - dot(n, n2)));
        }
        crease *= clamp(dot(n, normalize(u_lightDir)) * 0.8 + 0.4, 0.0, 1.0);
    }
    vec3 col = c.rgb;
    col = mix(col, col * u_shade, edge * u_outline);
    col += col * crease * u_highlight;
    fragColor = vec4(col, c.a);
}";
}
