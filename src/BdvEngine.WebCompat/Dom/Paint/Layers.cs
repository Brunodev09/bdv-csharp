using Silk.NET.OpenGL;

namespace BdvEngine.Dom.Paint;

/// <summary>What a composited layer does when it is put back into its parent (CSS order: filter → clip-path → opacity).</summary>
internal sealed class LayerEffect
{
    public float Opacity = 1;
    /// <summary>Blur / drop-shadow filter steps in order (device px): Sigma only = blur(); with a colour = drop-shadow().</summary>
    public readonly List<(float dx, float dy, float sigma, uint color, bool shadow)> Steps = new();
    /// <summary>clip-path: an alpha mask in device px covering (MaskX, MaskY, mask size).</summary>
    public Canvas2D? Mask;
    public float MaskX, MaskY;
    /// <summary>The layer root's transform animates: when the GPU accepts it (<see cref="DomGpu"/>.ResampleOk) the content is
    /// rastered in the root's own space and composited through <see cref="Xf"/> (its device transform) every frame.</summary>
    public bool Resample;
    public Css.Affine2 Xf;
    /// <summary>[blend] mix-blend-mode (<see cref="BlendModes"/>; 0 = normal): composited against a copy of the target under the
    /// layer (its backdrop: the isolated group it is in).</summary>
    public int Blend;
    /// <summary>[dom-filter] A filter list referencing an SVG filter (<c>url(#id)</c>): the whole list runs on the layer in order
    /// (<see cref="FilterExec"/>) instead of <see cref="Steps"/> and the folded colour matrices.</summary>
    public FilterChain? Chain;
}

/// <summary>[blend] CSS blend modes (Compositing and Blending Level 1) as the composite shader numbers them.</summary>
internal static class BlendModes
{
    public static int Of(string mode) => mode switch
    {
        "multiply" => 1,
        "screen" => 2,
        "overlay" => 3,
        "darken" => 4,
        "lighten" => 5,
        "color-dodge" => 6,
        "color-burn" => 7,
        "hard-light" => 8,
        "soft-light" => 9,
        "difference" => 10,
        "exclusion" => 11,
        "hue" => 12,
        "saturation" => 13,
        "color" => 14,
        "luminosity" => 15,
        "plus-lighter" => 16,
        "plus-darker" => 17,
        _ => 0,
    };
}

/// <summary>[backdrop] A backdrop-filter command's effect: Gaussian σ (device px), colour matrix (4×5, premultiplied space as
/// <see cref="Css.Filters.ColorMatrix"/>), and whether the backdrop is read from the target under the box's own layer.</summary>
internal sealed class BackdropEffect
{
    public float Sigma;
    public float[]? Matrix;
    public bool ReadParent;
}

/// <summary>Offscreen render targets for layers, Gaussian blur and the composite back into the parent target.</summary>
internal static class Layers
{
    internal sealed class Rt
    {
        public uint Fbo, Tex;
        public int W, H;
        public bool Hdr;   // RGBA16F (a static-run raster: no 8-bit rounding between its instances and the composite)
        public bool Busy;
        public int LastUse;
    }

    private static readonly List<Rt> _pool = new();
    private static int _frame;
    private static CompositeShader? _comp;
    private static BlurShader? _blur;
    private static ResampleShader? _resample;
    private static XfShader? _xf;
    private static uint _vao;

    /// <summary>Largest Gaussian σ (device px) blurred at full resolution. A larger σ is blurred like Skia does it (Chrome's
    /// SkBlurEngine / FilterResult::applyBlur: the algorithm's max σ is 4): the layer is rescaled to 4 / σ of its size
    /// (2× box halvings, the last step a bilinear resample by the remaining factor), blurred there with σ = 4 and scaled
    /// back up bilinearly when it is drawn — so a 30px drop-shadow glow costs a few small passes, not 2 × 181 taps per
    /// pixel, and comes out like Chrome's. Env BDV_DOM_FULLRESBLUR=1 blurs every σ at full resolution (comparisons).</summary>
    internal const float MaxFullResSigma = 4f;
    private static readonly bool _fullResBlur = Environment.GetEnvironmentVariable("BDV_DOM_FULLRESBLUR") == "1";

    public static unsafe Rt Acquire(int w, int h, bool hdr = false)
    {
        foreach (var r in _pool)
            if (!r.Busy && r.W == w && r.H == h && r.Hdr == hdr)
            {
                r.Busy = true;
                r.LastUse = _frame;
                return r;
            }
        var gl = Gfx.Ctx;
        var rt = new Rt { W = w, H = h, Busy = true, LastUse = _frame, Hdr = hdr };
        rt.Tex = gl.GenTexture();
        gl.ActiveTexture(TextureUnit.Texture15);   // scratch unit: never disturb the units a draw has bound
        gl.BindTexture(TextureTarget.Texture2D, rt.Tex);
        if (hdr)
            gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba16f, (uint)w, (uint)h, 0, PixelFormat.Rgba, PixelType.HalfFloat, null);
        else
            gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, (uint)w, (uint)h, 0, PixelFormat.Rgba, PixelType.UnsignedByte, null);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        rt.Fbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, rt.Fbo);
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, rt.Tex, 0);
        _pool.Add(rt);
        return rt;
    }

    public static void Release(Rt rt) => rt.Busy = false;

    /// <summary>End of a submit: free targets unused for a while.</summary>
    public static void Trim()
    {
        _frame++;
        var gl = Gfx.Ctx;
        for (int i = _pool.Count - 1; i >= 0; i--)
        {
            var r = _pool[i];
            if (r.Busy || _frame - r.LastUse < 120)
                continue;
            gl.DeleteFramebuffer(r.Fbo);
            gl.DeleteTexture(r.Tex);
            _pool.RemoveAt(i);
        }
    }

    private static void Ensure()
    {
        if (_comp != null)
            return;
        _comp = new CompositeShader();
        _blur = new BlurShader();
        _resample = new ResampleShader();
        _xf = new XfShader();
        _vao = Gfx.Ctx.GenVertexArray();
    }

    /// <summary>Apply the layer's filters, then draw it (clip-path mask, opacity, the end instance's clip) into the target
    /// <paramref name="fbo"/> (<paramref name="tw"/>×<paramref name="th"/>, device origin (<paramref name="tox"/>,
    /// <paramref name="toy"/>), GL viewport rect vx..vh).</summary>
    public static void Composite(GfxContext gl, Rt src, int lx, int ly, in DomGpu.Inst end, LayerEffect? fx, uint fbo, int tw, int th, int tox, int toy,
                                 int vx, int vy, int vw, int vh)
    {
        var cur = Filter(gl, src, lx, ly, fx);
        Present(gl, cur, lx, ly, end, fx, fbo, tw, th, tox, toy, vx, vy, vw, vh);
        if (cur != src)
            Release(cur);
    }

    private static readonly List<Rt> _temps = new();

    /// <summary>The layer content <paramref name="src"/> with its blur / drop-shadow steps applied: <paramref name="src"/>
    /// itself when there are none, else a target of the same size the caller releases (or keeps, see the layer cache).</summary>
    public static Rt Filter(GfxContext gl, Rt src, int lx, int ly, LayerEffect? fx)
    {
        if (fx?.Chain is { } chain)
            return FilterExec.Run(gl, src, lx, ly, chain);   // [dom-filter]
        Ensure();
        gl.BindVertexArray(_vao);
        var cur = src;
        var temps = _temps;
        temps.Clear();
        if (fx != null)
            foreach (var step in fx.Steps)
            {
                if (step.sigma >= 0.3f)
                {
                    // the blurred image: full resolution for σ ≤ 4, else at scale k = 4 / σ (texel = 1 / k device px, anchored
                    // at the layer's bottom-left — GL row 0)
                    float k = 1;
                    var lo = cur;
                    if (step.sigma > MaxFullResSigma && !_fullResBlur)
                    {
                        float want = MaxFullResSigma / step.sigma;
                        while (lo.W > 1 || lo.H > 1)
                        {
                            float r = want / k < 0.5f ? 0.5f : want / k;   // halve while more than 2× remains, then the rest
                            if (r > 0.999f)
                                break;
                            int nw = Math.Max(1, (int)MathF.Ceiling(lo.W * r - 1e-3f)), nh = Math.Max(1, (int)MathF.Ceiling(lo.H * r - 1e-3f));
                            var h = Acquire(nw, nh);
                            temps.Add(h);
                            Resample(gl, lo, h, r);
                            lo = h;
                            k *= r;
                            if (r < 0.5f + 1e-6f)
                                continue;
                            break;
                        }
                    }
                    float sg = step.sigma * k;
                    var a = Acquire(lo.W, lo.H);
                    temps.Add(a);
                    var b = Acquire(lo.W, lo.H);
                    temps.Add(b);
                    BlurPass(gl, lo, a, 1, 0, sg);
                    BlurPass(gl, a, b, 0, 1, sg);
                    Prof.Count("gpu.blurPx", 2L * lo.W * lo.H);
                    if (!step.shadow && k == 1)
                    {
                        cur = b;
                        continue;
                    }
                    // blur(): scaled back up; drop-shadow(): the blurred alpha, tinted and offset, under the (unblurred) content
                    var c = Acquire(src.W, src.H);
                    temps.Add(c);
                    gl.BindFramebuffer(FramebufferTarget.Framebuffer, c.Fbo);
                    gl.Viewport(0, 0, (uint)c.W, (uint)c.H);
                    gl.ClearColor(0, 0, 0, 0);
                    gl.Clear(ClearBufferMask.ColorBufferBit);
                    if (!step.shadow)
                        Draw(gl, b, lx, ly, c.W, c.H, lx, ly, mode: 0, 0, 0, 0, 1, null, 0, 0, -1e9f, -1e9f, 1e9f, 1e9f, 0, 1 / k, src.H);
                    else
                    {
                        Draw(gl, b, lx, ly, c.W, c.H, lx, ly, mode: 1, step.color, step.dx, step.dy, 1, null, 0, 0, -1e9f, -1e9f, 1e9f, 1e9f, 0, 1 / k, src.H);
                        Draw(gl, cur, lx, ly, c.W, c.H, lx, ly, mode: 0, 0, 0, 0, 1, null, 0, 0, -1e9f, -1e9f, 1e9f, 1e9f, 0);
                    }
                    cur = c;
                }
                else if (step.shadow)
                {
                    var c = Acquire(src.W, src.H);
                    temps.Add(c);
                    gl.BindFramebuffer(FramebufferTarget.Framebuffer, c.Fbo);
                    gl.Viewport(0, 0, (uint)c.W, (uint)c.H);
                    gl.ClearColor(0, 0, 0, 0);
                    gl.Clear(ClearBufferMask.ColorBufferBit);
                    Draw(gl, cur, lx, ly, c.W, c.H, lx, ly, mode: 1, step.color, step.dx, step.dy, 1, null, 0, 0, -1e9f, -1e9f, 1e9f, 1e9f, 0);
                    Draw(gl, cur, lx, ly, c.W, c.H, lx, ly, mode: 0, 0, 0, 0, 1, null, 0, 0, -1e9f, -1e9f, 1e9f, 1e9f, 0);
                    cur = c;
                }
            }
        foreach (var t in temps)
        if (t != cur)
            Release(t);
        temps.Clear();
        return cur;
    }

    /// <summary>Draw a (filtered) layer into the target <paramref name="fbo"/>: clip-path mask, opacity, the end instance's
    /// clip.</summary>
    public static void Present(GfxContext gl, Rt cur, int lx, int ly, in DomGpu.Inst end, LayerEffect? fx, uint fbo, int tw, int th, int tox, int toy,
                               int vx, int vy, int vw, int vh, bool fetch = false)
    {
        Ensure();
        gl.BindVertexArray(_vao);
        cur.LastUse = _frame;
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
        gl.Viewport(vx, vy, (uint)vw, (uint)vh);
        // [mask] (re)uploading the mask texture binds it on the active unit: use the scratch unit, never unit 0 (the glyph
        // atlas the frame bound once — clobbering it drew every later glyph from the mask: boxes or nothing)
        gl.ActiveTexture(TextureUnit.Texture15);
        Texture? mask = fx?.Mask != null ? TextureCache.For(fx.Mask) : null;
        gl.ActiveTexture(TextureUnit.Texture0);
        Rt? bd = null;
        if (fx is { Blend: > 0 })
        {
            // [blend] the backdrop: the target's pixels under the layer (∩ the target), copied so the shader can read them
            int x0 = Math.Max(lx, tox), y0 = Math.Max(ly, toy), x1 = Math.Min(lx + cur.W, tox + tw), y1 = Math.Min(ly + cur.H, toy + th);
            if (x1 > x0 && y1 > y0)
            {
                bd = Acquire(x1 - x0, y1 - y0);
                int gx0 = vx + x0 - tox, gy0 = vy + th - (y1 - toy);
                gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, fbo);
                gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, bd.Fbo);
                gl.Disable(EnableCap.ScissorTest);
                gl.BlitFramebuffer(gx0, gy0, gx0 + bd.W, gy0 + bd.H, 0, 0, bd.W, bd.H, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
                gl.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
                gl.Viewport(vx, vy, (uint)vw, (uint)vh);
                DomGpu.ScissorRestore(gl);   // [perf-dom] a damaged frame's scissor (the blit needed it off)
                _bd = bd;
                _bdX = x0;
                _bdY = y0;
                _blend = fx.Blend;
            }
        }
        Draw(gl, cur, lx, ly, tw, th, tox, toy, mode: 0, 0, 0, 0, end.Alpha, mask, fx?.MaskX ?? 0, fx?.MaskY ?? 0,
             end.K0, end.K1, end.K2, end.K3, end.Extra, fetch: fetch);
        _bd = null;
        _blend = 0;
        if (bd != null)
            Release(bd);
    }

    // [blend] the backdrop of the next Draw (a blend-mode layer's composite)
    private static Rt? _bd;
    private static int _bdX, _bdY, _blend;

    /// <summary>Draw <paramref name="src"/> (a layer's device rect at (<paramref name="sx"/>, <paramref name="sy"/>)) into the
    /// bound target. <paramref name="scale"/> &gt; 1: <paramref name="src"/> is that layer at 1 / scale resolution (each
    /// texel = scale × scale device px; GL rows count from the bottom, so the rect is anchored at the layer's bottom edge,
    /// <paramref name="fullH"/> device px below its top) and is scaled up bilinearly.</summary>
    /// <summary>[backdrop] backdrop-filter: copy the source target's pixels under the box (+ the blur's reach) into a scratch
    /// target, blur them, and draw them into the destination target clipped to the box (its device rect ∩ clip, the largest
    /// corner radius) with the filter's colour matrix. A target is (fbo, device origin ox / oy, size w / h, GL viewport
    /// origin vx / vy): device (x, y) is GL pixel (vx + x − ox, vy + h − (y − oy)).</summary>
    public static void Backdrop(GfxContext gl, in DomGpu.Inst it, BackdropEffect fx,
                                uint dstFbo, int dw, int dh, int dox, int doy, int dvx, int dvy,
                                uint srcFbo, int sw, int sh, int sox, int soy, int svx, int svy)
    {
        Ensure();
        float bx0 = MathF.Max(it.P0, it.K0), by0 = MathF.Max(it.P1, it.K1), bx1 = MathF.Min(it.P0 + it.P2, it.K2), by1 = MathF.Min(it.P1 + it.P3, it.K3);
        if (bx1 <= bx0 || by1 <= by0)
            return;
        int m = (int)MathF.Ceiling(fx.Sigma * 3) + 1;
        int x0 = (int)MathF.Floor(MathF.Max(bx0 - m, sox)), y0 = (int)MathF.Floor(MathF.Max(by0 - m, soy));
        int x1 = (int)MathF.Ceiling(MathF.Min(bx1 + m, sox + sw)), y1 = (int)MathF.Ceiling(MathF.Min(by1 + m, soy + sh));
        int rw = x1 - x0, rh = y1 - y0;
        if (rw <= 0 || rh <= 0)
            return;
        var tmp = Acquire(rw, rh);
        int gx0 = svx + x0 - sox, gy0 = svy + sh - (y1 - soy);
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, srcFbo);
        gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, tmp.Fbo);
        gl.Disable(EnableCap.ScissorTest);
        gl.BlitFramebuffer(gx0, gy0, gx0 + rw, gy0 + rh, 0, 0, rw, rh, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
        var fxl = new LayerEffect();
        if (fx.Sigma >= 0.3f)
            fxl.Steps.Add((0, 0, fx.Sigma, 0, false));
        var res = Filter(gl, tmp, x0, y0, fxl);
        gl.BindVertexArray(_vao);
        res.LastUse = _frame;
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, dstFbo);
        gl.Viewport(dvx, dvy, (uint)dw, (uint)dh);
        DomGpu.ScissorRestore(gl);   // [perf-dom] a damaged frame's scissor (the blit / blur needed it off)
        _cm = fx.Matrix;
        Draw(gl, res, x0, y0, dw, dh, dox, doy, mode: 0, 0, 0, 0, 1, null, 0, 0, bx0, by0, bx1, by1, it.Q0);
        _cm = null;
        if (res != tmp)
            Release(res);
        Release(tmp);
    }
    /// <summary>[backdrop] The colour matrix of the next <see cref="Draw"/> (4×5 row-major, premultiplied), or null.</summary>
    private static float[]? _cm;

    private static void Draw(GfxContext gl, Rt src, int sx, int sy, int tw, int th, int tox, int toy, int mode, uint color, float dx, float dy,
                             float alpha, Texture? mask, float mx, float my, float c0, float c1, float c2, float c3, float cr, float scale = 1, int fullH = 0,
                             bool fetch = false)
    {
        var sh = _comp!;
        sh.Use();
        sh.SetUniform("u_hasCm", _cm != null ? 1 : 0);
        if (_cm is { } m)
        {
            sh.SetUniform("u_cm", new System.Numerics.Matrix4x4(m[0], m[5], m[10], m[15], m[1], m[6], m[11], m[16], m[2], m[7], m[12], m[17], m[3], m[8], m[13], m[18]));
            sh.SetUniform("u_co", new System.Numerics.Vector4(m[4], m[9], m[14], m[19]));
        }
        gl.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
        gl.ActiveTexture(TextureUnit.Texture8);
        gl.BindTexture(TextureTarget.Texture2D, src.Tex);
        sh.SetUniform("u_src", 8);
        if (mask != null)
        {
            mask.Activate(9);
            sh.SetUniform("u_mask", 9);
        }
        sh.SetUniform("u_hasMask", mask != null ? 1 : 0);
        if (mask != null)
            sh.SetUniform("u_maskRect", new System.Numerics.Vector4(mx, my, mask.Width, mask.Height));
        sh.SetUniform("u_viewport", new System.Numerics.Vector2(tw, th));
        sh.SetUniform("u_origin", new System.Numerics.Vector2(tox, toy));
        float rw = src.W * scale, rh = src.H * scale;
        float ry = scale == 1 ? sy : sy + fullH - rh;
        // the quad: the source rect moved by the shadow offset
        sh.SetUniform("u_rect", new System.Numerics.Vector4(sx + dx, ry + dy, rw, rh));
        sh.SetUniform("u_srcRect", new System.Numerics.Vector4(sx, ry, rw, rh));
        sh.SetUniform("u_offset", new System.Numerics.Vector2(dx, dy));
        sh.SetUniform("u_mode", mode);
        sh.SetUniform("u_color", new System.Numerics.Vector4((color & 0xff) / 255f, ((color >> 8) & 0xff) / 255f, ((color >> 16) & 0xff) / 255f, (color >> 24) / 255f));
        sh.SetUniform("u_alpha", alpha);
        sh.SetUniform("u_clip", new System.Numerics.Vector4(c0, c1, c2, c3));
        sh.SetUniform("u_clipR", cr);
        sh.SetUniform("u_fetch", fetch ? 1 : 0);
        sh.SetUniform("u_blend", _bd != null ? _blend : 0);
        if (_bd != null)
        {
            gl.ActiveTexture(TextureUnit.Texture11);   // (unit 10 holds the DOM shader's text gamma table)
            gl.BindTexture(TextureTarget.Texture2D, _bd.Tex);
            sh.SetUniform("u_bd", 11);
            sh.SetUniform("u_bdRect", new System.Numerics.Vector4(_bdX, _bdY, _bd.W, _bd.H));
        }
        gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
        gl.ActiveTexture(TextureUnit.Texture0);
    }

    /// <summary>Draw a resampled layer's raster through <paramref name="d"/> (raster px → target device px) into
    /// <paramref name="fbo"/>: bilinear, times <paramref name="alpha"/>, clipped to the clip rect (rounded by
    /// <paramref name="clipR"/>).</summary>
    public static void PresentXf(GfxContext gl, Rt src, in Css.Affine2 d, float alpha, float c0, float c1, float c2, float c3, float clipR,
                                 uint fbo, int tw, int th, int tox, int toy, int vx, int vy, int vw, int vh)
    {
        Ensure();
        gl.BindVertexArray(_vao);
        src.LastUse = _frame;
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
        gl.Viewport(vx, vy, (uint)vw, (uint)vh);
        var sh = _xf!;
        sh.Use();
        gl.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
        gl.ActiveTexture(TextureUnit.Texture8);
        gl.BindTexture(TextureTarget.Texture2D, src.Tex);
        sh.SetUniform("u_src", 8);
        sh.SetUniform("u_xf", new System.Numerics.Vector4(d.A, d.B, d.C, d.D));
        sh.SetUniform("u_xft", new System.Numerics.Vector2(d.E, d.F));
        sh.SetUniform("u_size", new System.Numerics.Vector2(src.W, src.H));
        sh.SetUniform("u_viewport", new System.Numerics.Vector2(tw, th));
        sh.SetUniform("u_origin", new System.Numerics.Vector2(tox, toy));
        sh.SetUniform("u_alpha", alpha);
        sh.SetUniform("u_clip", new System.Numerics.Vector4(c0, c1, c2, c3));
        sh.SetUniform("u_clipR", clipR);
        gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
        gl.ActiveTexture(TextureUnit.Texture0);
    }

    /// <summary>Downscale <paramref name="src"/> by <paramref name="r"/> (0.5 ≤ r &lt; 1) into <paramref name="dst"/> with one
    /// bilinear tap per texel at the matching source position: r = ½ is the 2×2 box (the tap sits on the shared corner);
    /// past the edge the edge texel repeats (like the clamped full-resolution taps).</summary>
    private static void Resample(GfxContext gl, Rt src, Rt dst, float r)
    {
        var sh = _resample!;
        sh.Use();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, dst.Fbo);
        gl.Viewport(0, 0, (uint)dst.W, (uint)dst.H);
        gl.Disable(EnableCap.Blend);
        gl.ActiveTexture(TextureUnit.Texture8);
        gl.BindTexture(TextureTarget.Texture2D, src.Tex);
        sh.SetUniform("u_src", 8);
        sh.SetUniform("u_uvScale", new System.Numerics.Vector2(dst.W / (r * src.W), dst.H / (r * src.H)));
        gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
        gl.Enable(EnableCap.Blend);
        gl.ActiveTexture(TextureUnit.Texture0);
    }

    private static void BlurPass(GfxContext gl, Rt src, Rt dst, float dirX, float dirY, float sigma)
    {
        var sh = _blur!;
        sh.Use();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, dst.Fbo);
        gl.Viewport(0, 0, (uint)dst.W, (uint)dst.H);
        gl.Disable(EnableCap.Blend);
        gl.ActiveTexture(TextureUnit.Texture8);
        gl.BindTexture(TextureTarget.Texture2D, src.Tex);
        sh.SetUniform("u_src", 8);
        sh.SetUniform("u_texel", new System.Numerics.Vector2(1f / src.W, 1f / src.H));
        sh.SetUniform("u_dir", new System.Numerics.Vector2(dirX, dirY));
        sh.SetUniform("u_sigma", sigma);
        gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
        gl.Enable(EnableCap.Blend);
        gl.ActiveTexture(TextureUnit.Texture0);
    }

    private sealed class CompositeShader : Shader
    {
        public CompositeShader() : base("dom_composite") { Load(Vert, Frag); }
        private const string Vert = @"#version 410 core
uniform vec4 u_rect;
uniform vec2 u_viewport;
uniform vec2 u_origin;
out vec2 v_dev;
void main(){
    vec2 c = vec2(float(gl_VertexID & 1), float((gl_VertexID >> 1) & 1));
    vec2 dev = u_rect.xy + c * u_rect.zw;
    v_dev = dev;
    vec2 p = dev - u_origin;
    gl_Position = vec4(p.x / u_viewport.x * 2.0 - 1.0, 1.0 - p.y / u_viewport.y * 2.0, 0.0, 1.0);
}";
        private const string Frag = @"#version 410 core
in vec2 v_dev;
uniform sampler2D u_src;
uniform vec4 u_srcRect;
uniform vec2 u_offset;
uniform int u_mode;
uniform vec4 u_color;
uniform float u_alpha;
uniform sampler2D u_mask;
uniform vec4 u_maskRect;
uniform int u_hasMask;
uniform vec4 u_clip;
uniform float u_clipR;
uniform int u_fetch;
uniform int u_hasCm;
uniform mat4 u_cm;
uniform vec4 u_co;
uniform int u_blend;
uniform sampler2D u_bd;
uniform vec4 u_bdRect;
out vec4 o;
// [blend] CSS Compositing and Blending Level 1: B(Cb, Cs) on unpremultiplied colours
float lum(vec3 c) { return dot(c, vec3(0.3, 0.59, 0.11)); }
vec3 clipColor(vec3 c) {
    float l = lum(c), n = min(min(c.r, c.g), c.b), x = max(max(c.r, c.g), c.b);
    if (n < 0.0) c = l + (c - l) * l / (l - n);
    if (x > 1.0) c = l + (c - l) * (1.0 - l) / (x - l);
    return c;
}
vec3 setLum(vec3 c, float l) { return clipColor(c + (l - lum(c))); }
float sat(vec3 c) { return max(max(c.r, c.g), c.b) - min(min(c.r, c.g), c.b); }
vec3 setSat(vec3 c, float s) {
    float mx = max(max(c.r, c.g), c.b), mn = min(min(c.r, c.g), c.b);
    return mx > mn ? (c - mn) * s / (mx - mn) : vec3(0.0);
}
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
// [radii] ClipRadii.Pack: r >= 0 → every corner r; else −(code + 1), code = tl | tr << 5 | br << 10 | bl << 15 | e << 20
vec4 clipRadii(float e){
    if (e >= 0.0) return vec4(e);
    float c = -e - 1.0;
    float ex = floor(c / 1048576.0);
    float rest = c - ex * 1048576.0;
    return vec4(mod(rest, 32.0), mod(floor(rest / 32.0), 32.0), mod(floor(rest / 1024.0), 32.0), floor(rest / 32768.0)) * exp2(ex);
}
void main(){
    if (v_dev.x < u_clip.x || v_dev.y < u_clip.y || v_dev.x >= u_clip.z || v_dev.y >= u_clip.w) discard;
    vec2 q = (v_dev - u_offset - u_srcRect.xy) / u_srcRect.zw;
    // u_fetch: a 1:1 raster, texel for pixel (row 0 of the texture is the bottom of the rect)
    vec2 tp = floor(v_dev - u_offset - u_srcRect.xy);
    vec4 s = u_fetch == 1 ? texelFetch(u_src, ivec2(int(tp.x), int(u_srcRect.w) - 1 - int(tp.y)), 0) : texture(u_src, vec2(q.x, 1.0 - q.y));
    vec4 col = u_mode == 1 ? vec4(u_color.rgb * u_color.a, u_color.a) * s.a : s;
    if (u_hasCm == 1) {
        // [backdrop] filter colour matrix on unpremultiplied colour (as the DOM shader's filters)
        vec4 sc = vec4(col.a > 0.0 ? col.rgb / col.a : vec3(0.0), col.a);
        vec4 r = clamp(u_cm * sc + u_co, 0.0, 1.0);
        col = vec4(r.rgb * r.a, r.a);
    }
    if (u_hasMask == 1) {
        vec2 m = (v_dev - u_maskRect.xy) / u_maskRect.zw;
        col *= (m.x < 0.0 || m.y < 0.0 || m.x > 1.0 || m.y > 1.0) ? 0.0 : texture(u_mask, m).a;
    }
    if (u_clipR != 0.0) {
        // the rounded clip: one radius (>= 0) or ClipRadii's packed four (tl, tr, br, bl), the corner this pixel is nearest
        vec2 ch = (u_clip.zw - u_clip.xy) * 0.5;
        vec2 pc = v_dev - (u_clip.xy + ch);
        vec4 cr = clipRadii(u_clipR);
        float rr = pc.x < 0.0 ? (pc.y < 0.0 ? cr.x : cr.w) : (pc.y < 0.0 ? cr.y : cr.z);
        vec2 p = abs(pc) - ch + rr;
        float d = length(max(p, 0.0)) + min(max(p.x, p.y), 0.0) - rr;
        col *= clamp(0.5 - d, 0.0, 1.0);
    }
    col *= u_alpha;
    if (u_blend > 0) {
        // [blend] against the backdrop (premultiplied): co = cs·(1 − ab) + as·ab·B(Cb, Cs); the fixed blend adds cb·(1 − as)
        vec2 bq = (v_dev - u_bdRect.xy) / u_bdRect.zw;
        vec4 cb = (bq.x < 0.0 || bq.y < 0.0 || bq.x > 1.0 || bq.y > 1.0) ? vec4(0.0) : texture(u_bd, vec2(bq.x, 1.0 - bq.y));
        if (u_blend == 16) { o = vec4(min(col.rgb + cb.rgb, vec3(1.0)) - cb.rgb * (1.0 - col.a), col.a); return; }   // plus-lighter
        float as_ = col.a, ab = cb.a;
        if (as_ > 0.0 && ab > 0.0) {
            vec3 Cs = col.rgb / as_, Cb = cb.rgb / ab;
            vec3 B = u_blend == 17 ? vec3(0.0) : blendFn(Cb, Cs, u_blend);
            col.rgb = col.rgb * (1.0 - ab) + as_ * ab * clamp(B, 0.0, 1.0);
        }
    }
    o = col;
}";
    }

    private sealed class XfShader : Shader
    {
        public XfShader() : base("dom_layer_xf") { Load(Vert, Frag); }
        private const string Vert = @"#version 410 core
uniform vec4 u_xf;
uniform vec2 u_xft;
uniform vec2 u_size;
uniform vec2 u_viewport;
uniform vec2 u_origin;
out vec2 v_dev;
out vec2 v_uv;
void main(){
    vec2 c = vec2(float(gl_VertexID & 1), float((gl_VertexID >> 1) & 1));
    vec2 p = c * u_size;
    vec2 dev = vec2(u_xf.x * p.x + u_xf.z * p.y + u_xft.x, u_xf.y * p.x + u_xf.w * p.y + u_xft.y);
    v_dev = dev;
    v_uv = vec2(c.x, 1.0 - c.y);
    vec2 q = dev - u_origin;
    gl_Position = vec4(q.x / u_viewport.x * 2.0 - 1.0, 1.0 - q.y / u_viewport.y * 2.0, 0.0, 1.0);
}";
        private const string Frag = @"#version 410 core
in vec2 v_dev;
in vec2 v_uv;
uniform sampler2D u_src;
uniform float u_alpha;
uniform vec4 u_clip;
uniform float u_clipR;
out vec4 o;
// [radii] ClipRadii.Pack: r >= 0 → every corner r; else −(code + 1), code = tl | tr << 5 | br << 10 | bl << 15 | e << 20
vec4 clipRadii(float e){
    if (e >= 0.0) return vec4(e);
    float c = -e - 1.0;
    float ex = floor(c / 1048576.0);
    float rest = c - ex * 1048576.0;
    return vec4(mod(rest, 32.0), mod(floor(rest / 32.0), 32.0), mod(floor(rest / 1024.0), 32.0), floor(rest / 32768.0)) * exp2(ex);
}
void main(){
    if (v_dev.x < u_clip.x || v_dev.y < u_clip.y || v_dev.x >= u_clip.z || v_dev.y >= u_clip.w) discard;
    vec4 col = texture(u_src, v_uv);
    if (u_clipR != 0.0) {
        // the rounded clip: one radius (>= 0) or ClipRadii's packed four (tl, tr, br, bl), the corner this pixel is nearest
        vec2 ch = (u_clip.zw - u_clip.xy) * 0.5;
        vec2 pc = v_dev - (u_clip.xy + ch);
        vec4 cr = clipRadii(u_clipR);
        float rr = pc.x < 0.0 ? (pc.y < 0.0 ? cr.x : cr.w) : (pc.y < 0.0 ? cr.y : cr.z);
        vec2 p = abs(pc) - ch + rr;
        float d = length(max(p, 0.0)) + min(max(p.x, p.y), 0.0) - rr;
        col *= clamp(0.5 - d, 0.0, 1.0);
    }
    o = col * u_alpha;
}";
    }

    private sealed class ResampleShader : Shader
    {
        public ResampleShader() : base("dom_resample") { Load(Vert, Frag); }
        private const string Vert = @"#version 410 core
out vec2 v_uv;
void main(){
    vec2 c = vec2(float(gl_VertexID & 1), float((gl_VertexID >> 1) & 1));
    v_uv = c;
    gl_Position = vec4(c * 2.0 - 1.0, 0.0, 1.0);
}";
        private const string Frag = @"#version 410 core
in vec2 v_uv;
uniform sampler2D u_src;
uniform vec2 u_uvScale;
out vec4 o;
void main(){ o = texture(u_src, v_uv * u_uvScale); }";
    }

    private sealed class BlurShader : Shader
    {
        public BlurShader() : base("dom_blur") { Load(Vert, Frag); }
        private const string Vert = @"#version 410 core
out vec2 v_uv;
void main(){
    vec2 c = vec2(float(gl_VertexID & 1), float((gl_VertexID >> 1) & 1));
    v_uv = c;
    gl_Position = vec4(c * 2.0 - 1.0, 0.0, 1.0);
}";
        private const string Frag = @"#version 410 core
in vec2 v_uv;
uniform sampler2D u_src;
uniform vec2 u_texel;
uniform vec2 u_dir;
uniform float u_sigma;
out vec4 o;
void main(){
    int r = int(ceil(u_sigma * 3.0));
    float k = -0.5 / (u_sigma * u_sigma);
    vec4 acc = vec4(0.0); float wsum = 0.0;
    for (int i = -r; i <= r; i++) {
        float w = exp(float(i * i) * k);
        acc += texture(u_src, v_uv + u_dir * u_texel * float(i)) * w;
        wsum += w;
    }
    o = acc / wsum;
}";
    }
}
