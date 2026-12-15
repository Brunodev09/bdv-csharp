using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine.Dom.Paint;

/// <summary>
/// [dom-filter] Runs a <see cref="FilterChain"/>'s plan over a layer's content (its SourceGraphic) on the GPU: one draw per
/// pass into layer-sized RGBA8 targets from the layer pool; feTurbulence noise is kept per chain while its parameters and
/// geometry are unchanged; feComponentTransfer tables and Perlin lattices live in small textures. Nothing is allocated per
/// run in the steady state.
/// </summary>
internal static class FilterExec
{
    private static uint _vao;
    private static uint _blank;             // 1×1 transparent texture (an input that is missing)
    private static Layers.Rt?[] _rts = new Layers.Rt?[16];
    /// <summary>Per planned node, a low-res blur's result as its readers sample it: (scale x, scale y, width, height).</summary>
    private static Vector4[] _blurK = new Vector4[16];
    private static int _frame;
    /// <summary>Env BDV_DOM_FULLRESBLUR=1: every σ at full resolution (as Layers does).</summary>
    private static readonly bool _fullResBlur = Environment.GetEnvironmentVariable("BDV_DOM_FULLRESBLUR") == "1";
    /// <summary>Debug: BDV_DOM_TURB_FLOOR=1 samples feTurbulence at the floored user-space point (old Skia) instead of the
    /// pixel centre.</summary>
    internal static bool TurbulenceFloor = Environment.GetEnvironmentVariable("BDV_DOM_TURB_FLOOR") == "1";
    /// <summary>Skia's perlin shader samples <c>(coords + 0.5) · baseFrequency</c> with coords in user space (measured: Chrome's
    /// noise is the reference noise half a user unit further on — 34 px under the sigil's 68.75× viewBox, half a CSS px on an
    /// HTML element at dpr 1 and 2). BDV_DOM_TURB_SHIFT=0 turns it off for A/B.</summary>
    internal static readonly float TurbulenceShift = Environment.GetEnvironmentVariable("BDV_DOM_TURB_SHIFT") == "0" ? 0f : 0.5f;

    /// <summary>Magnified feImage rasters filtered separably (env BDV_DOM_FILTER_SEPARABLE=0: the 4 × 4 filter in one pass).</summary>
    private static readonly bool _separable = Environment.GetEnvironmentVariable("BDV_DOM_FILTER_SEPARABLE") != "0";

    /// <summary>Gaussian taps fetched in bilinear pairs (half the reads; env BDV_DOM_FILTER_BLURPAIRS=0: one fetch per tap).</summary>
    private static readonly bool _blurPairs = Environment.GetEnvironmentVariable("BDV_DOM_FILTER_BLURPAIRS") != "0";

    /// <summary>Passes drawn and chains run (diagnostics / the gate's per-frame cost).</summary>
    public static int PassesRun, ChainsRun;

    /// <summary>The chain applied to <paramref name="src"/> (the layer at device (<paramref name="lx"/>, <paramref name="ly"/>)):
    /// a new target the caller releases.</summary>
    public static Layers.Rt Run(GfxContext gl, Layers.Rt src, int lx, int ly, FilterChain chain)
    {
        long a0 = GC.GetAllocatedBytesForCurrentThread();
        try
        {
            return RunCore(gl, src, lx, ly, chain);
        }
        finally { AllocatedBytes += GC.GetAllocatedBytesForCurrentThread() - a0; }
    }

    /// <summary>Bytes allocated by the executor (chain refresh + passes) so far (the gate's "no per-frame garbage").</summary>
    public static long AllocatedBytes;

    /// <summary>Env BDV_DOM_FILTER_ALLOCLOG=1: print the passes that allocate (the first 40).</summary>
    private static readonly bool _allocLog = Environment.GetEnvironmentVariable("BDV_DOM_FILTER_ALLOCLOG") == "1";
    private static int _allocLogged;
    private static void AllocLog(FxPass ps, FilterPlan plan, ref long a1)
    {
        long a2 = GC.GetAllocatedBytesForCurrentThread();
        if (a2 != a1 && _frame > 120 && _allocLogged++ < 40)
            Console.WriteLine($"[dom filter alloc] {ps.Kind} pass of {plan.Kind[ps.Node]}: {a2 - a1} B");
        a1 = GC.GetAllocatedBytesForCurrentThread();
    }

    /// <summary>Debug: BDV_DOM_FILTER_SKIP=1 returns every layer unfiltered (what the rest of the frame costs).</summary>
    private static readonly bool _skip = Environment.GetEnvironmentVariable("BDV_DOM_FILTER_SKIP") == "1";

    private static unsafe Layers.Rt RunCore(GfxContext gl, Layers.Rt src, int lx, int ly, FilterChain chain)
    {
        if (_skip)
        {
            chain.Refresh();
            return src;
        }
        long a0 = _allocLog ? GC.GetAllocatedBytesForCurrentThread() : 0;
        chain.Refresh();
        if (_allocLog && GC.GetAllocatedBytesForCurrentThread() != a0 && _frame > 120 && _allocLogged++ < 40)
            Console.WriteLine($"[dom filter alloc] chain refresh: {GC.GetAllocatedBytesForCurrentThread() - a0} B");
        if (chain.Count == 0)
            return src;   // (every stage skipped: a missing / empty filter)
        var plan = chain.Plan ??= FilterPlan.For(chain);
        int lw = src.W, lh = src.H;
        chain.ComputeRegions(lx, ly, lw, lh);
        _frame++;
        ChainsRun++;
        if (_vao == 0)
            _vao = gl.GenVertexArray();
        if (_blank == 0)
        {
            _blank = gl.GenTexture();
            gl.ActiveTexture(TextureUnit.Texture15);
            gl.BindTexture(TextureTarget.Texture2D, _blank);
            uint zero = 0;
            gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, 1, 1, 0, PixelFormat.Rgba, PixelType.UnsignedByte, &zero);
            Nearest(gl);
        }
        gl.BindVertexArray(_vao);
        gl.Disable(EnableCap.Blend);
        if (_rts.Length < plan.Count)
        {
            _rts = new Layers.Rt?[Math.Max(plan.Count, _rts.Length * 2)];
            _blurK = new Vector4[_rts.Length];
        }
        Array.Clear(_rts, 0, plan.Count);
        var L = new Vector4(lx, ly, lw, lh);
        if (_prof)
        {
            gl.Finish();
            _profSw.Restart();
        }
        long a1 = _allocLog ? GC.GetAllocatedBytesForCurrentThread() : 0;
        for (int pi = 0; pi < plan.Passes.Length; pi++)
        {
            var ps = plan.Passes[pi];
            Layers.Rt? outRt = null;
            switch (ps.Kind)
            {
                case PassKind.Fused:
                    outRt = Fused(gl, plan, ps, chain, src, L);
                    break;
                case PassKind.Turb:
                    outRt = Turbulence(gl, plan, ps, chain, L);
                    break;
                case PassKind.Image:
                    outRt = ImageRaster(gl, plan, ps, chain, L);
                    break;
                default:
                    outRt = Special(gl, plan, ps, chain, src, lx, ly, lw, lh, L);
                    break;
            }
            _rts[ps.Node] = outRt;
            PassesRun++;
            if (_allocLog)
                AllocLog(ps, plan, ref a1);
            if (_prof)
                Profile(gl, plan, ps, pi, lw * lh);
            // release the textures nobody reads any more (the cached noise stays with its chain)
            for (int i = 0; i < plan.Count; i++)
                if (plan.LastUse[i] == pi && _rts[i] is { } r && i != plan.Out && plan.Kind[i] is not (FxKind.Turbulence or FxKind.Image))
                {
                    Layers.Release(r);
                    _rts[i] = null;
                }
        }
        var res = _rts[plan.Out] ?? Layers.Acquire(lw, lh);
        for (int i = 0; i < plan.Count; i++)
            if (i != plan.Out && _rts[i] is { } r && plan.Kind[i] is not (FxKind.Turbulence or FxKind.Image))
                Layers.Release(r);
        Array.Clear(_rts, 0, plan.Count);
        gl.Enable(EnableCap.Blend);
        gl.ActiveTexture(TextureUnit.Texture0);
        Sweep(gl);
        return res;
    }

    // ── profiling (BDV_DOM_FILTER_PROF=1: the GPU is waited for after every pass — slows everything, shows where time goes) ──

    private static readonly bool _prof = Environment.GetEnvironmentVariable("BDV_DOM_FILTER_PROF") == "1";
    private static readonly System.Diagnostics.Stopwatch _profSw = new();
    private static readonly Dictionary<string, (double ms, int n)> _profAcc = new();
    private static int _profRuns;

    private static void Profile(GfxContext gl, FilterPlan plan, FxPass ps, int pi, int px)
    {
        gl.Finish();
        double ms = _profSw.Elapsed.TotalMilliseconds;
        string key = $"{plan.GetHashCode() & 0xffff:x4} #{pi} {ps.Kind} {plan.Kind[ps.Node]} {px / 1000}k px";
        var (a, n) = _profAcc.TryGetValue(key, out var v) ? v : (0, 0);
        _profAcc[key] = (a + ms, n + 1);
        _profSw.Restart();
        if (pi == plan.Passes.Length - 1 && ++_profRuns % 240 == 0)
        {
            foreach (var (k, (t, c)) in _profAcc)
                Console.WriteLine($"[dom filter prof] {k}: {t / c:0.000} ms");
            _profAcc.Clear();
        }
    }

    // ── geometry helpers ─────────────────────────────────────────────────────────

    /// <summary>The device subregion of planned node <paramref name="p"/> (a planner conversion: its input's; the source:
    /// the first stage's filter region).</summary>
    private static Vector4 RegOf(FilterPlan plan, FilterChain c, int p)
    {
        while (p >= 0 && plan.Orig[p] < 0)
            p = plan.A[p];
        if (p < 0)
            return new Vector4(c.StageReg[0], c.StageReg[1], c.StageReg[2], c.StageReg[3]);
        int o = plan.Orig[p] * 4;
        return new Vector4(c.RegC[o], c.RegC[o + 1], c.RegC[o + 2], c.RegC[o + 3]);
    }

    /// <summary>The unclipped primitive subregion (where feImage is placed, feTile's period).</summary>
    private static Vector4 RawRegOf(FilterPlan plan, FilterChain c, int p)
    {
        while (p >= 0 && plan.Orig[p] < 0)
            p = plan.A[p];
        if (p < 0)
            return new Vector4(c.StageReg[0], c.StageReg[1], c.StageReg[2], c.StageReg[3]);
        int o = plan.Orig[p] * 4;
        return new Vector4(c.Reg[o], c.Reg[o + 1], c.Reg[o + 2], c.Reg[o + 3]);
    }

    /// <summary>Where node <paramref name="p"/>'s image ends for edge modes, lighting kernels and offset edges: its subregion;
    /// SourceGraphic's: what the element paints, within the first stage's filter region (Skia's image bounds).</summary>
    private static Vector4 BoundsOf(FilterPlan plan, FilterChain c, int p)
    {
        while (p >= 0 && plan.Orig[p] < 0)
            p = plan.A[p];
        if (p < 0)
            return new Vector4(MathF.Max(c.StageReg[0], c.SrcX0), MathF.Max(c.StageReg[1], c.SrcY0), MathF.Min(c.StageReg[2], c.SrcX1), MathF.Min(c.StageReg[3], c.SrcY1));
        int o = plan.Orig[p] * 4;
        return new Vector4(c.RegC[o], c.RegC[o + 1], c.RegC[o + 2], c.RegC[o + 3]);
    }

    /// <summary>A device rect as the GL texel rect of a layer at (lx, ly, lw, lh) (pixel centres inside; row 0 at the bottom).</summary>
    private static Vector4 TexelRect(Vector4 r, int lx, int ly, int lw, int lh)
    {
        float x0 = Math.Clamp(MathF.Ceiling(r.X - lx - 0.5f), 0, lw), x1 = Math.Clamp(MathF.Ceiling(r.Z - lx - 0.5f), 0, lw);
        float j0 = Math.Clamp(MathF.Ceiling(r.Y - ly - 0.5f), 0, lh), j1 = Math.Clamp(MathF.Ceiling(r.W - ly - 0.5f), 0, lh);
        return new Vector4(x0, lh - j1, x1, lh - j0);
    }

    private static Vector3 ToLinear(Vector3 c)
    {
        static float L(float v) => v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);
        return new Vector3(L(c.X), L(c.Y), L(c.Z));
    }

    private static Vector4 Premul(FxNode n, bool linear)
    {
        var c = new Vector3(n.P[0], n.P[1], n.P[2]);
        if (linear)
            c = ToLinear(c);
        float a = n.P[3];
        return new Vector4(c * a, a);
    }

    // ── fused passes ─────────────────────────────────────────────────────────────

    private static Layers.Rt Fused(GfxContext gl, FilterPlan plan, FxPass ps, FilterChain c, Layers.Rt src, Vector4 L)
    {
        var V = ps.V;
        V[0] = RegOf(plan, c, FxNode.Src);
        for (int k = 0; k < ps.SlotNodes.Length; k++)
        {
            int p = ps.SlotNodes[k], s = ps.Slots[k];
            V[s] = RegOf(plan, c, p);
            if (plan.Mat[p] && p != ps.Node)
            {
                // a materialised input: read (an image raster: + its origin)
                if (plan.Kind[p] == FxKind.Image)
                    V[s + 1] = RasterRect(V[s], L);
                else if (plan.Kind[p] == FxKind.Blur && plan.LowRes[p])
                    V[s + 1] = _blurK[p];
                continue;
            }
            int o = plan.Orig[p];
            var n = o >= 0 ? c.N[o] : null;
            switch (plan.Kind[p])
            {
                case FxKind.Flood:
                    V[s + 1] = Premul(n!, plan.Lin[p]);
                    break;
                case FxKind.Tint:
                    V[s + 1] = Premul(n!, plan.Lin[p]);
                    break;
                case FxKind.Image:
                    {
                        V[s + 1] = ImageRect(n!, RawRegOf(plan, c, p));
                        // magnified (cubic) or minified (mipmaps): device px per image px along the more shrunk axis
                        var img = n!.Img;
                        float mag = img is { Width: > 0, Height: > 0, Svg: null } ? MathF.Min(V[s + 1].Z / img.Width, V[s + 1].W / img.Height) : 1;
                        V[s + 2] = new Vector4(mag, 0, 0, 0);
                        break;
                    }
                case FxKind.Tile:
                    {
                        var r = RawRegOf(plan, c, plan.A[p]);
                        V[s + 1] = new Vector4(r.X, r.Y, r.Z - r.X, r.W - r.Y);
                        break;
                    }
                case FxKind.Offset:
                    V[s + 1] = new Vector4(c.Len(o, n!.P[0], 0), c.Len(o, n.P[1], 1), 0, 0);
                    V[s + 2] = BoundsOf(plan, c, plan.A[p]);
                    break;
                case FxKind.ColorMatrix:
                    {
                        var m = n!.P;
                        V[s + 1] = new Vector4(m[0], m[1], m[2], m[3]);
                        V[s + 2] = new Vector4(m[5], m[6], m[7], m[8]);
                        V[s + 3] = new Vector4(m[10], m[11], m[12], m[13]);
                        V[s + 4] = new Vector4(m[15], m[16], m[17], m[18]);
                        V[s + 5] = new Vector4(m[4], m[9], m[14], m[19]);
                        break;
                    }
                case FxKind.Composite:
                    if (plan.Mode[p] == 5)
                        V[s + 1] = new Vector4(n!.P[0], n.P[1], n.P[2], n.P[3]);
                    break;
                case FxKind.Displacement:
                    V[s + 1] = new Vector4(c.Len(o, n!.P[0], 0), c.Len(o, n.P[0], 1), 0, 0);
                    break;
            }
        }
        var outRt = Layers.Acquire((int)L.Z, (int)L.W);
        Target(gl, outRt);
        var sh = ps.Shader!;
        sh.Use();
        sh.SetUniform("u_L", L);
        sh.SetUniformArray("u_v[0]", V, ps.NumV);
        // resolve every texture first (a first upload binds on the active unit), then bind them all
        var tex = _passTex;
        for (int i = 0; i < ps.Tex.Length; i++)
        {
            var (_, kind, node) = ps.Tex[i];
            gl.ActiveTexture(TextureUnit.Texture15);
            tex[i] = kind == 2 ? ImageTexture(c.N[plan.Orig[node]], RawRegOf(plan, c, node)) : null;
            _passRaw[i] = kind switch
            {
                0 => src.Tex,
                1 => _rts[node]?.Tex ?? _blank,
                3 => Lut(gl, c.N[plan.Orig[node]]),
                _ => _blank
            };
        }
        for (int i = 0; i < ps.Tex.Length; i++)
        {
            int unit = ps.Tex[i].unit;
            if (tex[i] is { } image)
                image.Activate(unit);
            else
            {
                gl.ActiveTexture(TextureUnit.Texture0 + unit);
                gl.BindTexture(TextureTarget.Texture2D, _passRaw[i]);
            }
            sh.SetUniform(_texNames[unit], unit);
            tex[i] = null;
        }
        gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
        return outRt;
    }

    private static readonly Texture?[] _passTex = new Texture?[8];
    private static readonly uint[] _passRaw = new uint[8];
    private static readonly string[] _texNames = Enumerable.Range(0, 16).Select(i => "t" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();

    /// <summary>Bind a pass's output. Every pass writes every pixel: the clear only tells WebGPU not to load the old contents
    /// (a full-target read per pass otherwise).</summary>
    private static void Target(GfxContext gl, Layers.Rt rt) => Target(gl, rt, rt.W, rt.H);

    /// <summary>Draw into the bottom-left <paramref name="w"/> × <paramref name="h"/> of a (size-bucketed) target.</summary>
    private static void Target(GfxContext gl, Layers.Rt rt, int w, int h)
    {
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, rt.Fbo);
        gl.Viewport(0, 0, (uint)w, (uint)h);
        gl.ClearColor(0, 0, 0, 0);
        gl.Clear(ClearBufferMask.ColorBufferBit);
    }

    // ── feImage ──────────────────────────────────────────────────────────────────

    /// <summary>Where the image is drawn (device x, y, w, h): fitted into its subregion by preserveAspectRatio.</summary>
    private static Vector4 ImageRect(FxNode n, Vector4 reg)
    {
        var img = n.Img;
        float rw = reg.Z - reg.X, rh = reg.W - reg.Y;
        if (img == null || img.Failed || img.Width <= 0 || img.Height <= 0 || rw <= 0 || rh <= 0)
            return new Vector4(-1e9f, -1e9f, 1, 1);
        if (n.NoAspect)
            return new Vector4(reg.X, reg.Y, rw, rh);
        float sx = rw / img.Width, sy = rh / img.Height, s = n.Slice ? MathF.Max(sx, sy) : MathF.Min(sx, sy);
        float w = img.Width * s, h = img.Height * s;
        return new Vector4(reg.X + n.AlignX * (rw - w) / 2, reg.Y + n.AlignY * (rh - h) / 2, w, h);
    }

    private static Texture? ImageTexture(FxNode n, Vector4 reg)
    {
        var img = n.Img;
        if (img == null || img.Failed)
            return null;
        Canvas2D? cv = img.Svg == null ? img.Canvas : null;
        if (img.Svg != null)
        {
            var r = ImageRect(n, reg);
            cv = img.CanvasFor((int)MathF.Ceiling(r.Z), (int)MathF.Ceiling(r.W));
        }
        if (cv == null)
            return null;
        // minified: the mip chain (Chrome's high quality: trilinear); else level 0 only (cubic)
        var r2 = ImageRect(n, reg);
        bool minified = img.Svg == null && (r2.Z < cv.Width || r2.W < cv.Height);
        return TextureCache.For(cv, mips: minified);
    }

    // ── feComponentTransfer tables ───────────────────────────────────────────────

    private sealed class LutTex
    {
        public uint Tex; public int Ver = -1, Frame;
    }
    private static readonly Dictionary<FxNode, LutTex> _luts = new();

    private static unsafe uint Lut(GfxContext gl, FxNode n)
    {
        if (!_luts.TryGetValue(n, out var l))
        {
            l = new LutTex { Tex = gl.GenTexture() };
            _luts[n] = l;
        }
        l.Frame = _frame;
        if (l.Ver != n.LutVersion && n.Lut != null)
        {
            gl.ActiveTexture(TextureUnit.Texture15);
            gl.BindTexture(TextureTarget.Texture2D, l.Tex);
            fixed (byte* p = n.Lut)
                gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, 256, 1, 0, PixelFormat.Rgba, PixelType.UnsignedByte, p);
            Nearest(gl);
            l.Ver = n.LutVersion;
        }
        return l.Tex;
    }

    private static void Nearest(GfxContext gl)
    {
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
    }

    // ── special passes: blur, morphology, convolution, lighting ─────────────────────

    private static Layers.Rt Special(GfxContext gl, FilterPlan plan, FxPass ps, FilterChain c, Layers.Rt src, int lx, int ly, int lw, int lh, Vector4 L)
    {
        int p = ps.Node, o = plan.Orig[p];
        var n = c.N[o];
        int input = ps.Input;
        uint inTex = input == FxNode.Src || input == FxNode.SrcAlpha ? src.Tex : input >= 0 ? _rts[input]?.Tex ?? _blank : _blank;
        bool alphaOnly = input == FxNode.SrcAlpha;
        var bounds = input == FxNode.None ? Vector4.Zero : TexelRect(BoundsOf(plan, c, input), lx, ly, lw, lh);
        var reg = RegOf(plan, c, p);
        var clip = TexelRect(reg, lx, ly, lw, lh);
        var outRt = Layers.Acquire(lw, lh);
        switch (ps.Kind)
        {
            case PassKind.Blur:
                {
                    float sx = c.Len(o, n.P[0], 0), sy = c.Len(o, n.P[1], 1);
                    _blurK[p] = new Vector4(1, 1, lw, lh);
                    if (sx < 0 || sy < 0)
                    {
                        Clear(gl, outRt);
                        break;
                    }
                    if (Blur(gl, inTex, bounds, alphaOnly, sx, sy, outRt, clip, lw, lh, plan.LowRes[p], ref _blurK[p]) is { } low)
                    {
                        Layers.Release(outRt);
                        outRt = low;
                    }
                    break;
                }
            case PassKind.Morph:
                {
                    int rx = (int)MathF.Round(c.Len(o, n.P[0], 0)), ry = (int)MathF.Round(c.Len(o, n.P[1], 1));
                    if (n.P[0] < 0 || n.P[1] < 0)
                    {
                        Clear(gl, outRt);
                        break;
                    }
                    var tmp = Layers.Acquire(lw, lh);
                    var sh = FilterPlan.MorphShader();
                    Target(gl, tmp);
                    sh.Use();
                    BindIn(gl, sh, inTex, bounds, alphaOnly, lw, lh);
                    sh.SetUniform("u_dir", new Vector2(1, 0));
                    sh.SetUniform("u_r", Math.Min(Math.Max(rx, 0), 512));
                    sh.SetUniform("u_op", n.Mode);
                    sh.SetUniform("u_C", new Vector4(0, 0, lw, lh));
                    gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
                    Target(gl, outRt);
                    sh.Use();
                    BindIn(gl, sh, tmp.Tex, new Vector4(0, 0, lw, lh), false, lw, lh);
                    sh.SetUniform("u_dir", new Vector2(0, 1));
                    sh.SetUniform("u_r", Math.Min(Math.Max(ry, 0), 512));
                    sh.SetUniform("u_op", n.Mode);
                    sh.SetUniform("u_C", clip);
                    gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
                    Layers.Release(tmp);
                    break;
                }
            case PassKind.Convolve:
                {
                    if (n.P[6] == 0 || n.Kernel == null)
                    {
                        Clear(gl, outRt);
                        break;
                    }
                    var sh = FilterPlan.ConvolveShader();
                    // (Skia crops the input to the primitive's subregion with the edge mode as tiling: the edges are the subregion's)
                    Target(gl, outRt);
                    sh.Use();
                    BindIn(gl, sh, inTex, clip, alphaOnly, lw, lh);
                    var k = _kernel;
                    for (int i = 0; i < 64; i++)
                        k[i] = new Vector4(n.Kernel[i * 4], n.Kernel[i * 4 + 1], n.Kernel[i * 4 + 2], n.Kernel[i * 4 + 3]);
                    sh.SetUniformArray("u_k[0]", k, 64);
                    sh.SetUniform("u_p0", new Vector4(n.P[0], n.P[1], n.P[4], n.P[5]));
                    sh.SetUniform("u_p1", new Vector4(1 / n.P[2], n.P[3], n.Mode, n.Mode2));
                    sh.SetUniform("u_C", clip);
                    gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
                    break;
                }
            case PassKind.Light:
                {
                    var sh = FilterPlan.LightShader();
                    Target(gl, outRt);
                    sh.Use();
                    gl.ActiveTexture(TextureUnit.Texture8);
                    gl.BindTexture(TextureTarget.Texture2D, inTex);
                    sh.SetUniform("u_in", 8);
                    sh.SetUniform("u_L", L);
                    sh.SetUniform("u_B", bounds);
                    sh.SetUniform("u_R", reg);
                    var P = n.P;
                    bool spec = n.Kind == FxKind.SpecularLighting;
                    var col = new Vector3(P[3], P[4], P[5]);
                    if (plan.Lin[p])
                        col = ToLinear(col);
                    // (the surface depth is a length: Skia maps surfaceScale into layer space, so the bevel does not change with the
                    // device scale)
                    sh.SetUniform("u_l0", new Vector4(P[0] * c.S, P[1], P[2], n.Mode));
                    sh.SetUniform("u_l1", new Vector4(col, spec ? 1 : 0));
                    switch (n.Mode)
                    {
                        case 0:
                            {
                                float az = P[6] * MathF.PI / 180, el = P[7] * MathF.PI / 180;
                                sh.SetUniform("u_l2", new Vector4(MathF.Cos(az) * MathF.Cos(el), MathF.Sin(az) * MathF.Cos(el), MathF.Sin(el), 0));
                                break;
                            }
                        default:
                            {
                                var pos = new Vector3(c.Pos(o, P[6], 0), c.Pos(o, P[7], 1), c.Len(o, P[8], 2));
                                sh.SetUniform("u_l2", new Vector4(pos, 0));
                                if (n.Mode == 2)
                                {
                                    var at = new Vector3(c.Pos(o, P[9], 0), c.Pos(o, P[10], 1), c.Len(o, P[11], 2));
                                    var S = at - pos;
                                    S = S.LengthSquared() > 0 ? Vector3.Normalize(S) : Vector3.Zero;
                                    sh.SetUniform("u_l3", new Vector4(S, P[12]));
                                    bool cone = !float.IsNaN(P[13]);
                                    float cosOuter = cone ? MathF.Cos(MathF.Abs(P[13]) * MathF.PI / 180) : -1;
                                    sh.SetUniform("u_l4", new Vector4(cosOuter, cosOuter + 0.016f, cone ? 1 : 0, 0));
                                }
                                break;
                            }
                    }
                    gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
                    break;
                }
        }
        return outRt;
    }

    private static readonly Vector4[] _kernel = new Vector4[64];

    private static void Clear(GfxContext gl, Layers.Rt rt)
    {
        Target(gl, rt);
        gl.ClearColor(0, 0, 0, 0);
        gl.Clear(ClearBufferMask.ColorBufferBit);
    }

    private static void BindIn(GfxContext gl, Shader sh, uint tex, Vector4 bounds, bool alphaOnly, int w, int h)
    {
        gl.ActiveTexture(TextureUnit.Texture8);
        gl.BindTexture(TextureTarget.Texture2D, tex);
        sh.SetUniform("u_in", 8);
        sh.SetUniform("u_B", bounds);
        sh.SetUniform("u_alpha", alphaOnly ? 1 : 0);
        sh.SetUniform("u_size", new Vector2(w, h));
    }

    /// <summary>Gaussian blur (σ device px per axis) of the input's valid texels (transparent outside, like Skia's decal):
    /// two separable passes; a σ above 4 runs at reduced resolution like Skia's blur engine (halvings, then a bilinear
    /// step to 4 / σ), blurred there with σ = 4 and scaled back up bilinearly.</summary>
    /// <returns>With <paramref name="keepLow"/> and a downscaled blur: the small result (its readers sample it at
    /// <paramref name="k"/> = scale, size; <paramref name="outRt"/> is not drawn) — else null.</returns>
    private static Layers.Rt? Blur(GfxContext gl, uint inTex, Vector4 bounds, bool alphaOnly, float sx, float sy, Layers.Rt outRt, Vector4 clip, int lw, int lh,
                                   bool keepLow, ref Vector4 k)
    {
        var bs = FilterPlan.BlurShader();
        float wantX = sx > Layers.MaxFullResSigma && !_fullResBlur ? Layers.MaxFullResSigma / sx : 1;
        float wantY = sy > Layers.MaxFullResSigma && !_fullResBlur ? Layers.MaxFullResSigma / sy : 1;
        if (wantX >= 1 && wantY >= 1)
        {
            var tmp = Layers.Acquire(lw, lh);
            Pass(gl, bs, tmp, inTex, bounds, alphaOnly, 1, 0, sx, new Vector4(0, 0, lw, lh));
            Pass(gl, bs, outRt, tmp.Tex, new Vector4(0, 0, lw, lh), false, 0, 1, sy, clip);
            Layers.Release(tmp);
            return null;
        }
        // downscale (the first step reads only the valid texels)
        float kx = 1, ky = 1;
        uint cur = inTex;
        int cw = lw, ch = lh;
        Vector4 cb = bounds;
        bool ca = alphaOnly;
        Layers.Rt? prev = null;
        var ds = FilterPlan.DownShader();
        while (kx > wantX * 1.0001f || ky > wantY * 1.0001f)
        {
            float rx = kx * 0.5f >= wantX ? 0.5f : wantX / kx, ry = ky * 0.5f >= wantY ? 0.5f : wantY / ky;
            if (rx > 0.999f)
                rx = 1;
            if (ry > 0.999f)
                ry = 1;
            int nw = Math.Max(1, (int)MathF.Ceiling(cw * rx - 1e-3f)), nh = Math.Max(1, (int)MathF.Ceiling(ch * ry - 1e-3f));
            var d = Layers.Acquire(nw, nh);
            Target(gl, d);
            ds.Use();
            BindIn(gl, ds, cur, cb, ca, nw, nh);
            ds.SetUniform("u_r", new Vector2(rx, ry));
            gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
            if (prev != null)
                Layers.Release(prev);
            prev = d;
            cur = d.Tex;
            cw = nw;
            ch = nh;
            cb = new Vector4(0, 0, nw, nh);
            ca = false;
            kx *= rx;
            ky *= ry;
            if (rx == 1 && ry == 1)
                break;
        }
        var a = Layers.Acquire(cw, ch);
        var b = Layers.Acquire(cw, ch);
        Pass(gl, bs, a, cur, cb, false, 1, 0, sx * kx, new Vector4(0, 0, cw, ch));
        Pass(gl, bs, b, a.Tex, new Vector4(0, 0, cw, ch), false, 0, 1, sy * ky, new Vector4(0, 0, cw, ch));
        if (keepLow)
        {
            Layers.Release(a);
            if (prev != null)
                Layers.Release(prev);
            k = new Vector4(kx, ky, cw, ch);
            Prof.Count("gpu.blurPx", 2L * cw * ch);
            return b;
        }
        var us = FilterPlan.UpShader();
        Target(gl, outRt);
        us.Use();
        gl.ActiveTexture(TextureUnit.Texture8);
        gl.BindTexture(TextureTarget.Texture2D, b.Tex);
        us.SetUniform("u_in", 8);
        us.SetUniform("u_size", new Vector2(lw, lh));
        us.SetUniform("u_k", new Vector2(kx, ky));
        us.SetUniform("u_lo", new Vector2(cw, ch));
        us.SetUniform("u_C", clip);
        gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
        Prof.Count("gpu.blurPx", 2L * cw * ch);
        Layers.Release(a);
        Layers.Release(b);
        if (prev != null)
            Layers.Release(prev);
        return null;
    }

    private static readonly Vector4[] _kern = new Vector4[16];
    private static float _kernSigma = float.NaN;
    private static int _kernN;

    /// <summary>The normalised Gaussian (radius <paramref name="r"/> = ⌈3σ⌉, Skia's) as tap pairs in <see cref="_kern"/>; kept while σ
    /// repeats (the two passes of a blur, a filter run every frame).</summary>
    private static int Kernel(float sigma, int r)
    {
        if (sigma == _kernSigma)
            return _kernN;
        float k = sigma > 0 ? -0.5f / (sigma * sigma) : 0, sum = 0;
        for (int i = -r; i <= r; i++)
            sum += MathF.Exp(i * i * k);
        int n = 0, t = -r;
        for (; t + 1 <= r && n < 15; t += 2)
        {
            float w0 = MathF.Exp(t * t * k) / sum, w1 = MathF.Exp((t + 1) * (t + 1) * k) / sum;
            _kern[n++] = new Vector4(t, w0, w1, w1 / (w0 + w1));
        }
        if (t <= r)
            _kern[n++] = new Vector4(t, MathF.Exp(t * t * k) / sum, 0, 0);
        _kernSigma = sigma;
        _kernN = n;
        return n;
    }

    private static void Pass(GfxContext gl, FxShader bs, Layers.Rt dst, uint src, Vector4 bounds, bool alphaOnly, float dx, float dy, float sigma, Vector4 clip)
    {
        Target(gl, dst);
        bs.Use();
        BindIn(gl, bs, src, bounds, alphaOnly, dst.W, dst.H);
        bs.SetUniform("u_dir", new Vector2(dx, dy));
        int r = sigma > 0 ? Math.Min((int)MathF.Ceiling(sigma * 3), 30) : 0;
        int np = Kernel(sigma, r);
        bs.SetUniform("u_r", r);
        bs.SetUniform("u_np", np);
        bs.SetUniformArray("u_k[0]", _kern, np);
        bs.SetUniform("u_pairs", _blurPairs ? 1 : 0);
        bs.SetUniform("u_C", clip);
        gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
        Prof.Count("gpu.blurPx", (long)dst.W * dst.H);
    }

    // ── feImage rasters ──────────────────────────────────────────────────────────

    /// <summary>The device rect an feImage raster covers: its cropped subregion within the layer, whole pixels (x, y, w, h).</summary>
    private static Vector4 RasterRect(Vector4 reg, Vector4 L)
    {
        float x0 = MathF.Floor(MathF.Max(reg.X, L.X)), y0 = MathF.Floor(MathF.Max(reg.Y, L.Y));
        float x1 = MathF.Ceiling(MathF.Min(reg.Z, L.X + L.Z)), y1 = MathF.Ceiling(MathF.Min(reg.W, L.Y + L.W));
        return new Vector4(x0, y0, MathF.Max(1, x1 - x0), MathF.Max(1, y1 - y0));
    }

    private sealed class ImgEntry
    {
        public WeakReference<FilterChain> Chain = null!; public int Node; public Layers.Rt Rt = null!; public long Key; public int Frame, W, H;
    }

    /// <summary>Raster targets come in 256-px steps: a raster whose size changes every frame (MOTHLIGHT's scrolling warp tile
    /// corner) keeps its texture instead of creating one a frame.</summary>
    private static int Bucket(int v) => (v + 255) & ~255;
    private static readonly List<ImgEntry> _imgs = new();

    /// <summary>feImage drawn once into its cropped subregion (Mitchell cubic / mipmaps), kept per chain while the image and its
    /// placement are unchanged: fused passes read it with one fetch (MOTHLIGHT: the CRT's barrel map never re-rasters, the
    /// warp tile is its visible corner, the tear map re-rasters when it changes).</summary>
    private static Layers.Rt ImageRaster(GfxContext gl, FilterPlan plan, FxPass ps, FilterChain c, Vector4 L)
    {
        int p = ps.Node, o = plan.Orig[p];
        var n = c.N[o];
        var rr = RasterRect(RegOf(plan, c, p), L);
        var place = ImageRect(n, RawRegOf(plan, c, p));
        var img = n.Img;
        float mag = img is { Width: > 0, Height: > 0, Svg: null } ? MathF.Min(place.Z / img.Width, place.W / img.Height) : 1;
        gl.ActiveTexture(TextureUnit.Texture15);
        var tex = ImageTexture(n, RawRegOf(plan, c, p));
        long key = HashCode.Combine(rr, place, mag, tex?.GetHashCode() ?? 0, tex != null ? TextureCache.StampOf(tex) : 0);
        // the target: sized for the whole subregion (within the layer), so a scrolling corner of it keeps one texture
        var raw = RawRegOf(plan, c, p);
        int w = (int)rr.Z, h = (int)rr.W;
        int bw = Math.Max(Bucket(w), Bucket((int)MathF.Min(MathF.Ceiling(raw.Z - raw.X) + 1, L.Z)));
        int bh = Math.Max(Bucket(h), Bucket((int)MathF.Min(MathF.Ceiling(raw.W - raw.Y) + 1, L.W)));
        ImgEntry? e = null;
        foreach (var t in _imgs)
        if (t.Node == p && t.Chain.TryGetTarget(out var tc) && ReferenceEquals(tc, c))
        {
            e = t;
            break;
        }
        if (e != null && e.Key == key && e.W == w && e.H == h)
        {
            e.Frame = _frame;
            return e.Rt;
        }
        if (e != null && (e.Rt.W != bw || e.Rt.H != bh))
        {
            Layers.Release(e.Rt);
            e.Rt = Layers.Acquire(bw, bh);
        }
        if (e == null)
        {
            e = new ImgEntry { Chain = new WeakReference<FilterChain>(c), Node = p, Rt = Layers.Acquire(bw, bh) };
            _imgs.Add(e);
        }
        e.Key = key;
        e.Frame = _frame;
        e.W = w;
        e.H = h;
        var sh = ps.Shader!;
        Target(gl, e.Rt, w, h);
        if (tex == null)
        {
            Clear(gl, e.Rt);
            return e.Rt;
        }
        if (mag > 1.001f && _separable && img is { Svg: null, Height: > 0 })
        {
            // magnified: the Mitchell filter separably (4 + 4 reads a pixel instead of 16), only the image rows the raster needs
            int ih = img.Height;
            int r0 = Math.Clamp((int)MathF.Floor((rr.Y - place.Y) / place.W * ih - 0.5f) - 1, 0, ih - 1);
            int r1 = Math.Clamp((int)MathF.Floor((rr.Y + rr.W - place.Y) / place.W * ih - 0.5f) + 2, 0, ih - 1);
            int rows = r1 - r0 + 1;
            var mid = Layers.Acquire(bw, Bucket(ih), hdr: true);   // (rows ≤ the image's height: one size per image)
            var hs = FilterPlan.ImageH();
            Target(gl, mid, w, rows);
            hs.Use();
            tex.Activate(8);
            hs.SetUniform("u_img", 8);
            hs.SetUniform("u_size", new Vector2(w, rows));
            hs.SetUniform("u_r", place);
            hs.SetUniform("u_x0", new Vector2(rr.X, r0));
            gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
            var vs = FilterPlan.ImageV();
            Target(gl, e.Rt, w, h);
            vs.Use();
            gl.ActiveTexture(TextureUnit.Texture8);
            gl.BindTexture(TextureTarget.Texture2D, mid.Tex);
            vs.SetUniform("u_h", 8);
            vs.SetUniform("u_L", rr);
            vs.SetUniform("u_r", place);
            vs.SetUniform("u_rows", new Vector3(r0, rows, ih));
            gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
            Layers.Release(mid);
            return e.Rt;
        }
        sh.Use();
        tex.Activate(8);
        sh.SetUniform("u_img", 8);
        sh.SetUniform("u_L", rr);
        sh.SetUniform("u_r", place);
        sh.SetUniform("u_mag", mag);
        gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
        return e.Rt;
    }

    // ── feTurbulence ─────────────────────────────────────────────────────────────

    private sealed class TurbEntry
    {
        public WeakReference<FilterChain> Chain = null!; public int Node; public Layers.Rt Rt = null!; public long Key; public int Frame;
    }
    private static readonly List<TurbEntry> _turb = new();

    private static Layers.Rt Turbulence(GfxContext gl, FilterPlan plan, FxPass ps, FilterChain c, Vector4 L)
    {
        int p = ps.Node, o = plan.Orig[p];
        var n = c.N[o];
        var reg = RegOf(plan, c, p);
        // user space of the stage: device = Ref + user · S (primitive units objectBoundingBox scale the noise space too)
        float bfx = n.P[0], bfy = n.P[1];
        int oct = Math.Clamp((int)n.P[2], 0, 24);
        int seed = (int)MathF.Truncate(n.P[3]);
        bool stitch = n.Mode2 == 1, fractal = n.Mode == 1;
        long key = HashCode.Combine(bfx, bfy, oct, seed, stitch, fractal, HashCode.Combine(reg, L, c.RefX, c.RefY, c.S, TurbulenceFloor, TurbulenceShift));
        TurbEntry? e = null;
        foreach (var t in _turb)
        if (t.Node == p && t.Chain.TryGetTarget(out var tc) && ReferenceEquals(tc, c))
        {
            e = t;
            break;
        }
        if (e != null && e.Key == key && e.Rt.W == (int)L.Z && e.Rt.H == (int)L.W)
        {
            e.Frame = _frame;
            return e.Rt;
        }
        if (e != null && (e.Rt.W != (int)L.Z || e.Rt.H != (int)L.W))
        {
            Layers.Release(e.Rt);
            _turb.Remove(e);
            e = null;
        }
        if (e == null)
        {
            e = new TurbEntry { Chain = new WeakReference<FilterChain>(c), Node = p, Rt = Layers.Acquire((int)L.Z, (int)L.W) };
            _turb.Add(e);
        }
        e.Key = key;
        e.Frame = _frame;
        var sh = ps.Shader!;
        uint lat = Lattice(gl, seed);
        Target(gl, e.Rt);
        sh.Use();
        gl.ActiveTexture(TextureUnit.Texture8);
        gl.BindTexture(TextureTarget.Texture2D, lat);
        sh.SetUniform("u_lat", 8);
        sh.SetUniform("u_L", L);
        sh.SetUniform("u_R", reg);
        sh.SetUniform("u_xf", new Vector4(c.RefX, c.RefY, 1 / c.S, 1 / c.S));
        // stitching: the tile is the primitive subregion in user space; the frequencies snap to whole periods
        float tx = (reg.X - c.RefX) / c.S, ty = (reg.Y - c.RefY) / c.S, tw = (reg.Z - reg.X) / c.S, th = (reg.W - reg.Y) / c.S;
        double fx = bfx, fy = bfy;
        int sw = 0, shh = 0, wx = 0, wy = 0;
        if (stitch)
        {
            if (fx != 0)
            {
                double lo = Math.Floor(tw * fx) / tw, hi = Math.Ceiling(tw * fx) / tw;
                fx = fx / lo < hi / fx ? lo : hi;
            }
            if (fy != 0)
            {
                double lo = Math.Floor(th * fy) / th, hi = Math.Ceiling(th * fy) / th;
                fy = fy / lo < hi / fy ? lo : hi;
            }
            sw = (int)(tw * fx + 0.5);
            wx = (int)(tx * fx + 4096 + sw);
            shh = (int)(th * fy + 0.5);
            wy = (int)(ty * fy + 4096 + shh);
        }
        sh.SetUniform("u_t0", new Vector4((float)fx, (float)fy, oct, fractal ? 1 : 0));
        sh.SetUniform("u_t1", new Vector4(stitch ? 1 : 0, TurbulenceFloor ? 1 : 0, TurbulenceShift, 0));
        sh.SetUniform("u_t2", new Vector4(sw, shh, wx, wy));
        gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
        return e.Rt;
    }

    private static readonly Dictionary<int, (uint tex, int frame)> _lattices = new();

    /// <summary>The Filter Effects reference lattice for <paramref name="seed"/> (514 × 5 RGBA32F: gradients per channel, the
    /// selector).</summary>
    private static unsafe uint Lattice(GfxContext gl, int seed)
    {
        if (_lattices.TryGetValue(seed, out var l))
        {
            _lattices[seed] = (l.tex, _frame);
            return l.tex;
        }
        const int BSize = 0x100, Len = BSize + BSize + 2;
        var sel = new int[Len];
        var grad = new double[4, Len, 2];
        static long Rand(long s)
        {
            const long m = 2147483647, a = 16807, q = 127773, r = 2836;
            long x = a * (s % q) - r * (s / q);
            if (x <= 0)
                x += m;
            return x;
        }
        long s = seed;
        if (s <= 0)
            s = -(s % (2147483647 - 1)) + 1;
        if (s > 2147483647 - 1)
            s = 2147483647 - 1;
        for (int k = 0; k < 4; k++)
            for (int i = 0; i < BSize; i++)
            {
                sel[i] = i;
                for (int j = 0; j < 2; j++)
                    grad[k, i, j] = (double)(((s = Rand(s)) % (BSize + BSize)) - BSize) / BSize;
                double len = Math.Sqrt(grad[k, i, 0] * grad[k, i, 0] + grad[k, i, 1] * grad[k, i, 1]);
                grad[k, i, 0] /= len;
                grad[k, i, 1] /= len;
            }
        for (int i = BSize - 1; i > 0; i--)
        {
            int k = sel[i], j = (int)((s = Rand(s)) % BSize);
            sel[i] = sel[j];
            sel[j] = k;
        }
        for (int i = 0; i < BSize + 2; i++)
        {
            sel[BSize + i] = sel[i];
            for (int k = 0; k < 4; k++)
            for (int j = 0; j < 2; j++)
                grad[k, BSize + i, j] = grad[k, i, j];
        }
        var data = new float[Len * 5 * 4];
        for (int k = 0; k < 4; k++)
            for (int i = 0; i < Len; i++)
            {
                int q = (k * Len + i) * 4;
                data[q] = (float)grad[k, i, 0];
                data[q + 1] = (float)grad[k, i, 1];
            }
        for (int i = 0; i < Len; i++)
            data[(4 * Len + i) * 4] = sel[i];
        uint tex = gl.GenTexture();
        gl.ActiveTexture(TextureUnit.Texture15);
        gl.BindTexture(TextureTarget.Texture2D, tex);
        fixed (float* p = data)
            gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba32f, (uint)Len, 5, 0, PixelFormat.Rgba, PixelType.Float, p);
        Nearest(gl);
        _lattices[seed] = (tex, _frame);
        return tex;
    }

    // ── housekeeping ─────────────────────────────────────────────────────────────

    private static void Sweep(GfxContext gl)
    {
        if ((_frame & 63) != 0)
            return;
        for (int i = _turb.Count - 1; i >= 0; i--)
        {
            var t = _turb[i];
            if (!t.Chain.TryGetTarget(out _) || _frame - t.Frame > 600)
            {
                Layers.Release(t.Rt);
                _turb.RemoveAt(i);
            }
        }
        for (int i = _imgs.Count - 1; i >= 0; i--)
        {
            var t = _imgs[i];
            if (!t.Chain.TryGetTarget(out _) || _frame - t.Frame > 600)
            {
                Layers.Release(t.Rt);
                _imgs.RemoveAt(i);
            }
        }
        if (_luts.Count > 0)
            foreach (var k in _luts.Where(kv => _frame - kv.Value.Frame > 600).Select(kv => kv.Key).ToList())
            {
                gl.DeleteTexture(_luts[k].Tex);
                _luts.Remove(k);
            }
        if (_lattices.Count > 8)
            foreach (var k in _lattices.Where(kv => _frame - kv.Value.frame > 600).Select(kv => kv.Key).ToList())
            {
                gl.DeleteTexture(_lattices[k].tex);
                _lattices.Remove(k);
            }
    }
}

/// <summary>[dom-filter] Counters of the SVG filter executor (tests and profiling): chains run, GPU passes drawn, distinct
/// generated programs.</summary>
public static class DomFilterStats
{
    public static int ChainsRun => FilterExec.ChainsRun;
    public static int PassesRun => FilterExec.PassesRun;
    public static int Programs => FilterPlan.Programs;
    public static long AllocatedBytes => FilterExec.AllocatedBytes;
}
