using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine.Gui;

/// <summary>[malleus-hud] CSS <c>mix-blend-mode</c> of a composited box.</summary>
public enum UiBlend : byte
{
    Normal, Screen, Multiply, Add, Lighten, Darken
}

/// <summary>[malleus-hud] One step of a CSS <c>filter</c> list.</summary>
public struct UiFilterOp
{
    /// <summary>0 = colour matrix (<see cref="M"/>, <see cref="Off"/>), 1 = blur (σ = <see cref="A"/> px), 2 = drop-shadow
    /// (dx <see cref="A"/>, dy <see cref="B"/>, blur radius <see cref="C"/>, colour <see cref="Color"/>), 3 = opacity (<see cref="A"/>).</summary>
    public byte Kind;
    public float A, B, C;
    public Color Color;
    public Matrix4x4 M; public Vector4 Off;
}

/// <summary>
/// [malleus-hud] A parsed CSS <c>filter</c> / <c>backdrop-filter</c>: <c>blur()</c>, <c>drop-shadow()</c> (one or many, applied in
/// sequence as in CSS — a second shadow also shadows the first), <c>grayscale() sepia() saturate() brightness() contrast()
/// invert() hue-rotate() opacity()</c> (consecutive colour functions fold into one matrix, the CSS Filter Effects formulas,
/// on unpremultiplied sRGB values as browsers apply them).
/// </summary>
public sealed class UiFilter
{
    public readonly UiFilterOp[] Ops;
    public readonly string Source;
    private UiFilter(UiFilterOp[] ops, string src)
    {
        Ops = ops;
        Source = src;
    }
    public bool IsEmpty => Ops.Length == 0;
    /// <summary>Only colour-matrix steps (no blur / shadow): no extra passes needed.</summary>
    public bool MatrixOnly
    {
        get
        {
            foreach (var o in Ops)
            if (o.Kind is 1 or 2)
                return false;
            return true;
        }
    }
    /// <summary>How far the result can reach beyond the input (blur and shadow extents), in px.</summary>
    public float Extent
    {
        get
        {
            float e = 0;
            foreach (var o in Ops)
            {
                if (o.Kind == 1)
                    e += o.A * 3;
                else if (o.Kind == 2)
                    e += MathF.Max(MathF.Abs(o.A), MathF.Abs(o.B)) + o.C * 1.5f;
            }
            return MathF.Ceiling(e);
        }
    }
    /// <summary>A grayscale(1)-only filter (what the legacy <c>Grayscale</c> flag means).</summary>
    public bool IsPlainGrayscale => Ops.Length == 1 && Ops[0].Kind == 0 && Source.Trim().StartsWith("grayscale(1", StringComparison.Ordinal);

    private static readonly Dictionary<int, UiFilter> _blurs = new();
    /// <summary>A <c>blur(r px)</c> filter (cached per 0.05 px: transitions between blurs allocate nothing once warm).</summary>
    public static UiFilter Blur(float r)
    {
        int k = (int)MathF.Round(r * 20);
        lock (_blurs)
        {
            if (_blurs.TryGetValue(k, out var f))
                return f;
            f = new UiFilter(new[] { new UiFilterOp { Kind = 1, A = k / 20f } }, "blur(" + (k / 20f).ToString(System.Globalization.CultureInfo.InvariantCulture) + "px)");
            _blurs[k] = f;
            return f;
        }
    }
    private static readonly Dictionary<string, UiFilter?> _cache = new(StringComparer.Ordinal);
    public static UiFilter? Parse(string css)
    {
        css = css.Trim();
        if (css.Length == 0 || css.Equals("none", StringComparison.OrdinalIgnoreCase))
            return null;
        lock (_cache)
        if (_cache.TryGetValue(css, out var hit))
            return hit;
        var ops = new List<UiFilterOp>();
        int i = 0;
        string s = css.ToLowerInvariant();
        while (i < s.Length)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i]))
                i++;
            int open = s.IndexOf('(', i);
            if (open < 0)
                break;
            int depth = 0, close = open;
            for (; close < s.Length; close++)
            {
                if (s[close] == '(')
                    depth++;
                else if (s[close] == ')' && --depth == 0)
                    break;
            }
            string fn = s[i..open].Trim();
            string arg = css[(open + 1)..Math.Min(close, css.Length)].Trim();
            i = close + 1;
            float Amt(float dflt)
            {
                if (arg.Length == 0)
                    return dflt;
                var a = arg.Trim();
                return a.EndsWith('%') ? CssParser.ParseFloat(a[..^1]) / 100f : CssParser.ParseFloat(a);
            }
            switch (fn)
            {
                case "blur":
                    {
                        CssParser.TryParseLength(arg.Length == 0 ? "0" : arg, out var r);
                        ops.Add(new UiFilterOp { Kind = 1, A = r });
                        break;
                    }
                case "drop-shadow":
                    {
                        var sh = CssParser.ParseShadow(arg);
                        ops.Add(new UiFilterOp { Kind = 2, A = sh.X, B = sh.Y, C = sh.Blur, Color = sh.Color });
                        break;
                    }
                case "opacity":
                    ops.Add(Mat(Matrix4x4.Identity * 1, Vector4.Zero, alpha: Math.Clamp(Amt(1), 0, 1)));
                    break;
                case "grayscale":
                    {
                        float a = Math.Clamp(Amt(1), 0, 1);
                        ops.Add(Mat(Grayscale(a), Vector4.Zero));
                        break;
                    }
                case "sepia":
                    {
                        float a = Math.Clamp(Amt(1), 0, 1);
                        ops.Add(Mat(Sepia(a), Vector4.Zero));
                        break;
                    }
                case "saturate":
                    ops.Add(Mat(Saturate(Amt(1)), Vector4.Zero));
                    break;
                case "brightness":
                    {
                        float b = Amt(1);
                        ops.Add(Mat(Matrix4x4.CreateScale(b, b, b), Vector4.Zero));
                        break;
                    }
                case "contrast":
                    {
                        float c = Amt(1);
                        float o = 0.5f - 0.5f * c;
                        ops.Add(Mat(Matrix4x4.CreateScale(c, c, c), new Vector4(o, o, o, 0)));
                        break;
                    }
                case "invert":
                    {
                        float a = Math.Clamp(Amt(1), 0, 1);
                        float k = 1 - 2 * a;
                        ops.Add(Mat(Matrix4x4.CreateScale(k, k, k), new Vector4(a, a, a, 0)));
                        break;
                    }
                case "hue-rotate":
                    ops.Add(Mat(HueRotate(CssParser.ParseAngleDeg(arg.Length == 0 ? "0deg" : arg) * MathF.PI / 180f), Vector4.Zero));
                    break;
            }
        }
        // fold consecutive colour matrices: (M2, o2) ∘ (M1, o1) = (M2·M1, M2·o1 + o2)   (column vectors: c' = M c + o)
        var folded = new List<UiFilterOp>();
        foreach (var op in ops)
        {
            if (op.Kind == 0 && folded.Count > 0 && folded[^1].Kind == 0)
            {
                var prev = folded[^1];
                var m = op.M * prev.M;   // System.Numerics row-major: v·(A·B) = (v·A)·B → apply prev then op = prev.M * op.M with row vectors
                m = prev.M * op.M;
                var off = Vector4.Transform(prev.Off, op.M) + op.Off;
                folded[^1] = new UiFilterOp { Kind = 0, M = m, Off = off };
            }
            else
                folded.Add(op);
        }
        var f = folded.Count == 0 ? null : new UiFilter(folded.ToArray(), css);
        lock (_cache)
            _cache[css] = f;
        return f;
    }

    // colour matrices as row-vector transforms (System.Numerics: v' = v · M), alpha row/column identity unless opacity
    private static UiFilterOp Mat(Matrix4x4 m, Vector4 off, float alpha = 1)
    {
        m.M44 = alpha;
        return new UiFilterOp { Kind = 0, M = m, Off = off };
    }
    private static Matrix4x4 FromRows(float r0a, float r0b, float r0c, float r1a, float r1b, float r1c, float r2a, float r2b, float r2c)
        // CSS gives rows of out = R · in; with row vectors v' = v·Mᵀ: store the transpose
        => new(r0a, r1a, r2a, 0, r0b, r1b, r2b, 0, r0c, r1c, r2c, 0, 0, 0, 0, 1);
    private static Matrix4x4 Grayscale(float a)
    {
        float k = 1 - a;
        return FromRows(0.2126f + 0.7874f * k, 0.7152f - 0.7152f * k, 0.0722f - 0.0722f * k,
                        0.2126f - 0.2126f * k, 0.7152f + 0.2848f * k, 0.0722f - 0.0722f * k,
                        0.2126f - 0.2126f * k, 0.7152f - 0.7152f * k, 0.0722f + 0.9278f * k);
    }
    private static Matrix4x4 Sepia(float a)
    {
        float k = 1 - a;
        return FromRows(0.393f + 0.607f * k, 0.769f - 0.769f * k, 0.189f - 0.189f * k,
                        0.349f - 0.349f * k, 0.686f + 0.314f * k, 0.168f - 0.168f * k,
                        0.272f - 0.272f * k, 0.534f - 0.534f * k, 0.131f + 0.869f * k);
    }
    private static Matrix4x4 Saturate(float s)
        => FromRows(0.213f + 0.787f * s, 0.715f - 0.715f * s, 0.072f - 0.072f * s,
                    0.213f - 0.213f * s, 0.715f + 0.285f * s, 0.072f - 0.072f * s,
                    0.213f - 0.213f * s, 0.715f - 0.715f * s, 0.072f + 0.928f * s);
    private static Matrix4x4 HueRotate(float a)
    {
        float c = MathF.Cos(a), s = MathF.Sin(a);
        return FromRows(0.213f + c * 0.787f - s * 0.213f, 0.715f - c * 0.715f - s * 0.715f, 0.072f - c * 0.072f + s * 0.928f,
                        0.213f - c * 0.213f + s * 0.143f, 0.715f + c * 0.285f + s * 0.140f, 0.072f - c * 0.072f - s * 0.283f,
                        0.213f - c * 0.213f - s * 0.787f, 0.715f - c * 0.715f + s * 0.715f, 0.072f + c * 0.928f + s * 0.072f);
    }
}

/// <summary>[malleus-hud] A CSS <c>mask-image</c> with its <c>mask-size</c> / <c>mask-position</c> / <c>mask-repeat</c>: an image
/// (a registered texture: <c>url(name)</c>, or a <c>var(--…)</c> naming one) or a gradient (rasterised once into a ramp
/// texture). Only the mask's alpha is used, as CSS <c>mask-mode: alpha</c>.</summary>
public sealed class UiMask
{
    public string? TextureName;
    public Texture? Tex;
    public Paint Gradient;
    /// <summary>[wyrdmark-ui] The gradient's CSS when its stops depend on the box (px, calc()): re-rasterised per box size.</summary>
    public string? GradientCss;
    internal int RampW, RampH;
    /// <summary>Mask image size: percentages of the element (true) or px; NaN = auto (the image's own / 100%).</summary>
    public float SizeX = float.NaN, SizeY = float.NaN; public bool SizePctX = true, SizePctY = true;
    /// <summary>Position (CSS background-position: percentages place the image's matching point on the element's).</summary>
    public float PosX, PosY; public bool PosPctX = true, PosPctY = true;
    public bool RepeatX = true, RepeatY = true;
    internal Texture? Ramp;
    public UiMask Clone() => (UiMask)MemberwiseClone();
}

/// <summary>
/// [malleus-hud] Offscreen compositing for the styled UI — what a browser does for <c>filter</c>, <c>mask-image</c>,
/// <c>mix-blend-mode</c>, <c>backdrop-filter</c> and transforms that rotate / mirror a whole subtree: the box and its children are
/// drawn into a pooled render texture (sized to their ink bounds, at device resolution), the filter chain runs on it
/// (separable Gaussian blurs — downsampled for wide radii — and drop shadows of the blurred alpha), and the result is
/// composited back with its colour matrix, mask, opacity, blend mode and affine transform, clipped to the current clip.
/// Leaf images with a filter take a cached path: their filtered result is kept per (texture contents, size, filter) and
/// drawn as a plain image instance afterwards (no per-frame passes, still batched).
/// </summary>
public static partial class UiCompositor
{
    /// <summary>Layers drawn since <see cref="UiDraw.ResetStats"/>-time (stats; the gate reads them).</summary>
    public static int LayersThisFrame, PassesThisFrame, CacheHits;
    /// <summary>[wyrdmark-perf-ui] Layers composited through the compositing shader (a draw into the current target).</summary>
    public static int CompositesThisFrame;

    internal sealed class Layer
    {
        public RenderTexture Rt = null!;
        public UiRect Screen;       // the layer's rect in the target's logical coordinates
        public int Pw, Ph;          // device pixels
        public float Dpr;
        public PassState Saved;
        public UiDraw.State UiSaved;
        // [wyrdmark-perf-ui] a retained layer (UiCompositor.Retain.cs): recorded, not drawn; Rw × Rh = the pooled target's size
        public UiLayerCache? Cache;
        public UiDraw.UiRecording? ParentRec;
        public int Rw, Rh;
    }

    // ── render-texture pool ──
    // [wyrdmark-perf-ui] each pooled target remembers the frame it was last handed out (idle ones are freed: NewFrame)
    private static readonly List<(RenderTexture Rt, bool Busy, int Used)> _pool = new();
    private static int _rtSerial;
    /// <summary>A pooled target rounded up to 64 px (layers: sizes drift a little frame to frame).</summary>
    private static RenderTexture Acquire(int w, int h) => AcquireExact((w + 63) & ~63, (h + 63) & ~63);
    /// <summary>A pooled target of exactly this size (filter intermediates map whole-to-whole onto their source).</summary>
    private static RenderTexture AcquireExact(int bw, int bh)
    {
        for (int i = 0; i < _pool.Count; i++)
        {
            var (rt, busy, _) = _pool[i];
            if (!busy && rt.Width == bw && rt.Height == bh)
            {
                _pool[i] = (rt, true, _frame);
                return rt;
            }
        }
        var n = new RenderTexture("ui.layer." + _rtSerial++, bw, bh, RenderTextureFormat.Rgba8);
        _pool.Add((n, true, _frame));
        return n;
    }
    private static void Release(RenderTexture rt)
    {
        for (int i = 0; i < _pool.Count; i++)
        if (ReferenceEquals(_pool[i].Rt, rt))
        {
            _pool[i] = (rt, false, _frame);
            return;
        }
    }

    /// <summary>Start drawing into a layer covering <paramref name="logical"/> (current logical coordinates, before the
    /// current transform) grown by <paramref name="pad"/> px. Returns null when there is no GPU (headless): draw directly.</summary>
    internal static Layer? Begin(in UiRect logical, float pad, UiLayerCache? cache = null)
    {
        var gl = Gfx.Ctx;
        if (gl == null)
            return null;
        if (cache != null && Retain && !cache.Open && (UiDraw.Rec != null || cache.Recordable()))
            return BeginRetained(logical, pad, cache);   // [wyrdmark-perf-ui]
        if (UiDraw.Rec != null)
            return BeginRetained(logical, pad, cache ?? new UiLayerCache(null, 9));   // (inside a recording every layer records)
        UiDraw.Flush();
        var scr = UiDraw.ToScreen(logical).Expand(pad);
        float dpr = UiDraw.PixelRatio;
        int pw = Math.Clamp((int)MathF.Ceiling(scr.W * dpr), 1, 8192), ph = Math.Clamp((int)MathF.Ceiling(scr.H * dpr), 1, 8192);
        // [malleus-perf2] layer records are pooled (End gives them back): a HUD with a filtered / masked element made one per frame
        var L = _freeLayers.Count > 0 ? _freeLayers.Pop() : new Layer();
        L.Screen = scr;
        L.Pw = pw;
        L.Ph = ph;
        L.Dpr = dpr;
        L.Saved = PassState.Save(gl);
        L.UiSaved = UiDraw.Save();
        L.Rt = Acquire(pw, ph);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, L.Rt.Fbo);
        gl.Viewport(0, 0, (uint)L.Rt.Width, (uint)L.Rt.Height);
        gl.Disable(EnableCap.ScissorTest);
        gl.ClearColor(0, 0, 0, 0);
        gl.Clear((uint)ClearBufferMask.ColorBufferBit);
        // the layer's own logical space: the RT's top-left = the layer's screen corner (UI y-down, the RT viewport covers
        // RT.Width / dpr logical px so the pooled size padding stays unused at the right / bottom)
        UiDraw.EnterLayer(L.Rt.Width / dpr, L.Rt.Height / dpr, dpr, scr.X, scr.Y);
        LayersThisFrame++;
        LayersRendered++;
        PassesThisFrame++;   // [wyrdmark-perf-ui] the layer's own target pass counts as one
        return L;
    }

    /// <summary>Finish a layer: run its filter chain and composite it into the target it interrupted.</summary>
    internal static void End(Layer L, UiFilter? filter, UiMask? mask, in UiRect maskBox, float opacity, UiBlend blend, in Matrix3x2 affine, bool hasAffine)
    {
        if (L.Cache != null)
        {
            EndRetained(L, filter, mask, maskBox, opacity, blend, affine, hasAffine);
            return;
        }   // [wyrdmark-perf-ui]
        var gl = Gfx.Ctx!;
        UiDraw.Flush();
        UiDraw.Restore(L.UiSaved);
        L.Saved.Restore(gl);
        var src = L.Rt;
        Matrix4x4 cm = Matrix4x4.Identity;
        Vector4 co = Vector4.Zero;
        bool anyMatrix = false;
        RenderTexture? owned = null;
        if (filter != null)
        {
            foreach (var op in filter.Ops)
            {
                if (op.Kind == 0)
                {
                    if (anyMatrix)
                    {
                        var m = cm * op.M;
                        co = Vector4.Transform(co, op.M) + op.Off;
                        cm = m;
                    }
                    else
                    {
                        cm = op.M;
                        co = op.Off;
                        anyMatrix = true;
                    }
                    continue;
                }
                // a blur / shadow step consumes what came before: bake the pending colour matrix first
                if (anyMatrix)
                {
                    var t = ApplyMatrix(src, cm, co, L);
                    Swap(ref src, ref owned, t, L);
                    anyMatrix = false;
                    cm = Matrix4x4.Identity;
                    co = Vector4.Zero;
                }
                if (op.Kind == 1)
                {
                    var t = Blur(src, op.A * L.Dpr, alphaOnly: false);
                    Swap(ref src, ref owned, t, L);
                }
                else if (op.Kind == 2)
                {
                    var t = DropShadow(src, op, L.Dpr);
                    Swap(ref src, ref owned, t, L);
                }
            }
        }
        Composite(src, L, cm, co, anyMatrix, mask, maskBox, opacity, blend, affine, hasAffine);
        if (owned != null)
            Release(owned);
        Release(L.Rt);
        L.Rt = null!;
        _freeLayers.Push(L);   // [malleus-perf2]
    }
    private static readonly Stack<Layer> _freeLayers = new();

    private static void Swap(ref RenderTexture src, ref RenderTexture? owned, RenderTexture next, Layer L)
    {
        if (owned != null && !ReferenceEquals(owned, next))
            Release(owned);
        src = next;
        owned = ReferenceEquals(next, L.Rt) ? null : next;
    }

    // ── passes ──
    private static FullscreenPass? _blurPass, _shadowPass, _matrixPass, _downPass;
    private const string BlurFrag = @"#version 410 core
in vec2 v_uv;
out vec4 fragColor;
uniform sampler2D u_src;
uniform vec2 u_dir;      // texel step × direction
uniform float u_sigma;   // texels
uniform vec4 u_uvMax;    // the valid region of the source (pooled RTs are padded): clamp taps inside it
uniform float u_alphaOnly;
void main(){
    int r = int(min(ceil(u_sigma * 3.0), 96.0));
    float k = -0.5 / max(u_sigma * u_sigma, 1e-4);
    bool aOnly = u_alphaOnly > 0.5;
    vec4 c0 = texture(u_src, clamp(v_uv, u_uvMax.xy, u_uvMax.zw));
    vec4 acc = aOnly ? vec4(c0.a) : c0;
    float wsum = 1.0;
    // [perf] dynamic loop + hardware bilinear tap pairing: 2x fewer texture fetches and no dead iterations beyond r
    for (int i = 1; i <= r; i += 2) {
        float w1 = exp(float(i * i) * k);
        float w, off;
        if (i + 1 <= r) {
            float w2 = exp(float((i + 1) * (i + 1)) * k);
            w = w1 + w2;
            off = float(i) + w2 / w;
        } else {
            w = w1;
            off = float(i);
        }
        vec2 stepOff = u_dir * off;
        vec4 cp = texture(u_src, clamp(v_uv + stepOff, u_uvMax.xy, u_uvMax.zw));
        vec4 cm = texture(u_src, clamp(v_uv - stepOff, u_uvMax.xy, u_uvMax.zw));
        acc += (aOnly ? vec4(cp.a + cm.a) : (cp + cm)) * w;
        wsum += 2.0 * w;
    }
    fragColor = acc / max(wsum, 1e-5);
}";
    private const string ShadowFrag = @"#version 410 core
in vec2 v_uv;
out vec4 fragColor;
uniform sampler2D u_src;      // the content so far (premultiplied)
uniform sampler2D u_blur;     // its blurred alpha (in .a)
uniform vec2 u_offset;        // shadow offset in uv
uniform vec4 u_color;         // shadow colour (straight alpha)
void main(){
    vec4 c = texture(u_src, v_uv);
    float a = texture(u_blur, v_uv - u_offset).a;
    vec4 sh = vec4(u_color.rgb * u_color.a, u_color.a) * a;
    fragColor = c + sh * (1.0 - c.a);
}";
    private const string MatrixFrag = @"#version 410 core
in vec2 v_uv;
out vec4 fragColor;
uniform sampler2D u_src;
uniform vec4 u_r0, u_r1, u_r2, u_r3; uniform vec4 u_o;
void main(){
    vec4 c = texture(u_src, v_uv);
    if (c.a <= 0.0) { fragColor = vec4(0.0); return; }
    vec4 s = vec4(c.rgb / c.a, c.a);
    s = clamp(vec4(dot(u_r0, s), dot(u_r1, s), dot(u_r2, s), dot(u_r3, s)) + u_o, 0.0, 1.0);
    fragColor = vec4(s.rgb * s.a, s.a);
}";
    private const string DownFrag = @"#version 410 core
in vec2 v_uv;
out vec4 fragColor;
uniform sampler2D u_src; uniform vec2 u_texel;
void main(){
    vec2 o = u_texel * 0.5;
    fragColor = 0.25 * (texture(u_src, v_uv + vec2(-o.x, -o.y)) + texture(u_src, v_uv + vec2(o.x, -o.y)) + texture(u_src, v_uv + vec2(-o.x, o.y)) + texture(u_src, v_uv + vec2(o.x, o.y)));
}";

    private static RenderTexture ApplyMatrix(RenderTexture src, in Matrix4x4 m, in Vector4 o, Layer L)
    {
        _matrixPass ??= new FullscreenPass("ui.filter.matrix", MatrixFrag);
        var dst = AcquireExact(src.Width, src.Height);
        // System.Numerics row-vector matrix → GLSL column-major mat4 with u_m * v: upload the transpose
        _matrixPass.SetTexture("u_src", src).Set("u_o", o);
        SetMat(_matrixPass, m);
        _matrixPass.Draw(dst);
        PassesThisFrame++;
        return dst;
    }
    /// <summary>The colour matrix as four vec4 rows: out = (dot(r0, c), dot(r1, c), dot(r2, c), dot(r3, c)) + o, where the
    /// System.Numerics row-vector form is c' = c · M (so row k of the GLSL form is column k of M).</summary>
    private static void SetMat(FullscreenPass p, in Matrix4x4 m)
    {
        p.Set("u_r0", m.M11, m.M21, m.M31, m.M41).Set("u_r1", m.M12, m.M22, m.M32, m.M42)
         .Set("u_r2", m.M13, m.M23, m.M33, m.M43).Set("u_r3", m.M14, m.M24, m.M34, m.M44);
    }

    /// <summary>Gaussian blur of a whole render texture (σ in device px). Wide blurs run at half / quarter resolution.</summary>
    private static RenderTexture Blur(RenderTexture src, float sigmaPx, bool alphaOnly)
    {
        _blurPass ??= new FullscreenPass("ui.filter.blur", BlurFrag);
        if (sigmaPx < 0.3f)
        {
            var cp = AcquireExact(src.Width, src.Height);
            CopyInto(src, cp);
            return cp;
        }
        int down = sigmaPx > 24 ? 4 : sigmaPx > 8 ? 2 : 1;
        var work = src;
        RenderTexture? half = null;
        if (down > 1)
        {
            _downPass ??= new FullscreenPass("ui.filter.down", DownFrag);
            half = AcquireExact(Math.Max(1, src.Width / down), Math.Max(1, src.Height / down));
            _downPass.SetTexture("u_src", src).Set("u_texel", 1f / src.Width * (down / 2f), 1f / src.Height * (down / 2f));
            src.Texture.Activate(0);
            _downPass.Draw(half);
            PassesThisFrame++;
            work = half;
        }
        float s = sigmaPx / down;
        var a = AcquireExact(work.Width, work.Height);
        var b = AcquireExact(work.Width, work.Height);
        _blurPass.SetTexture("u_src", work).Set("u_dir", 1f / work.Width, 0).Set("u_sigma", s).Set("u_uvMax", 0, 0, 1, 1).Set("u_alphaOnly", alphaOnly ? 1f : 0f);
        _blurPass.Draw(a);
        PassesThisFrame++;
        _blurPass.SetTexture("u_src", a).Set("u_dir", 0, 1f / work.Height).Set("u_alphaOnly", 0f);
        _blurPass.Draw(b);
        PassesThisFrame++;
        Release(a);
        if (half != null)
            Release(half);
        if (down == 1)
            return b;
        // back to full size (bilinear upsample happens when sampled: copy through the down pass at scale 1)
        var full = AcquireExact(src.Width, src.Height);
        _downPass!.SetTexture("u_src", b).Set("u_texel", 0f, 0f);
        _downPass.Draw(full);
        PassesThisFrame++;
        Release(b);
        return full;
    }

    private static void CopyInto(RenderTexture src, RenderTexture dst)
    {
        _downPass ??= new FullscreenPass("ui.filter.down", DownFrag);
        _downPass.SetTexture("u_src", src).Set("u_texel", 0f, 0f);
        _downPass.Draw(dst);
        PassesThisFrame++;
    }

    private static RenderTexture DropShadow(RenderTexture src, in UiFilterOp op, float dpr)
    {
        _shadowPass ??= new FullscreenPass("ui.filter.shadow", ShadowFrag);
        var blurred = Blur(src, op.C * 0.5f * dpr, alphaOnly: true);   // a drop-shadow's blur radius is 2σ (as box-shadow)
        var dst = AcquireExact(src.Width, src.Height);
        var c = op.Color;
        _shadowPass.SetTexture("u_src", src).SetTexture("u_blur", blurred)
            .Set("u_offset", op.A * dpr / src.Width, -op.B * dpr / src.Height)   // RT v grows upward
            .Set("u_color", c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f);
        _shadowPass.Draw(dst);
        PassesThisFrame++;
        Release(blurred);
        return dst;
    }

    // ── composite ──
    private static CompositeShader? _comp;
    private static uint _vao;

    private static void Composite(RenderTexture src, Layer L, in Matrix4x4 cm, in Vector4 co, bool matrix, UiMask? mask, in UiRect maskBox,
                                  float opacity, UiBlend blend, in Matrix3x2 affine, bool hasAffine)
    {
        var gl = Gfx.Ctx!;
        _comp ??= new CompositeShader();
        if (_vao == 0)
            _vao = gl.GenVertexArray();
        var sh = _comp;
        sh.Use();
        var r = L.Screen;
        Vector2 p0 = new(r.X, r.Y), p1 = new(r.Right, r.Y), p2 = new(r.X, r.Bottom), p3 = new(r.Right, r.Bottom);
        if (hasAffine)
        {
            // [malleus-hud] the box's transform is in layout space; the layer rect is in the space being drawn into (another layer,
            // or a scaled modal): conjugate it into that space (a mirrored corner inside a rotated page landed 2 × the page's
            // offset away)
            var st = UiDraw.Save();
            var A = affine;
            if (st.Xox != 0 || st.Xoy != 0 || st.Xs != 1)
                A = Matrix3x2.CreateTranslation(-st.Xox, -st.Xoy) * Matrix3x2.CreateScale(1 / st.Xs) * affine * Matrix3x2.CreateScale(st.Xs) * Matrix3x2.CreateTranslation(st.Xox, st.Xoy);
            p0 = Vector2.Transform(p0, A);
            p1 = Vector2.Transform(p1, A);
            p2 = Vector2.Transform(p2, A);
            p3 = Vector2.Transform(p3, A);
        }
        var (vw, vh) = (UiDraw.ViewWidth, UiDraw.ViewHeight);
        sh.SetUniform("u_viewport", new Vector2(vw, vh));
        sh.SetUniform("u_p0", p0);
        sh.SetUniform("u_p1", p1);
        sh.SetUniform("u_p2", p2);
        sh.SetUniform("u_p3", p3);
        // the content's UV extent inside the (padded, pooled) RT; rows grow upward in the RT
        float uMax = r.W * L.Dpr / src.Width, vMax = r.H * L.Dpr / src.Height;
        sh.SetUniform("u_uvScale", new Vector2(uMax, vMax));
        sh.SetUniform("u_opacity", opacity);
        sh.SetUniform("u_matrix", matrix ? 1f : 0f);
        sh.SetUniform("u_m", cm);
        sh.SetUniform("u_o", co);   // row-vector c·M == GLSL u_m * c (no transpose)
        var clip = UiDraw.CurrentClip;
        sh.SetUniform("u_clip", new Vector4(clip.X, clip.Y, clip.Right, clip.Bottom));
        src.Texture.Activate(0);
        sh.SetUniform("u_tex", 0);
        // mask: the mask image's box in the layer's UV space (0..1 across the layer rect)
        if (mask != null && ResolveMask(mask, maskBox) is { } mt)
        {
            mt.Activate(1);
            sh.SetUniform("u_mask", 1);
            sh.SetUniform("u_maskOn", 1f);
            var mb = UiDraw.ToScreen(maskBox);   // [malleus-hud] the box in the space drawn into (a layer inside a layer)
            var (mx, my, mw, mh) = MaskRect(mask, mb, mt);
            sh.SetUniform("u_maskRect", new Vector4((mx - r.X) / r.W, (my - r.Y) / r.H, mw / r.W, mh / r.H));
            sh.SetUniform("u_maskClip", new Vector4((mb.X - r.X) / r.W, (mb.Y - r.Y) / r.H, (mb.Right - r.X) / r.W, (mb.Bottom - r.Y) / r.H));
            sh.SetUniform("u_maskRepeat", new Vector2(mask.RepeatX ? 1 : 0, mask.RepeatY ? 1 : 0));
        }
        else
        {
            gl.ActiveTexture(TextureUnit.Texture1);
            src.Texture.Activate(1);
            sh.SetUniform("u_mask", 1);
            sh.SetUniform("u_maskOn", 0f);
        }
        if (Gfx.IsRhi)
            sh.SetUniform("u_nudge", BdvEngine.RasterNudge.Logical(vh));   // (GL drops the unused uniform: setting it there threw)
        bool depth = gl.IsEnabled(EnableCap.DepthTest), cull = gl.IsEnabled(EnableCap.CullFace);
        if (depth)
            gl.Disable(EnableCap.DepthTest);
        if (cull)
            gl.Disable(EnableCap.CullFace);
        gl.Enable(EnableCap.Blend);
        switch (blend)
        {
            case UiBlend.Screen:
                gl.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.OneMinusSrcColor, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
                break;
            case UiBlend.Multiply:
                gl.BlendFuncSeparate(BlendingFactor.DstColor, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
                break;
            case UiBlend.Add:
                gl.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.One, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
                break;
            default:
                gl.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
                break;
        }
        gl.BindVertexArray(_vao);
        gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
        GLStats.IncDrawCalls(4);
        gl.BindVertexArray(0);
        gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        if (depth)
            gl.Enable(EnableCap.DepthTest);
        if (cull)
            gl.Enable(EnableCap.CullFace);
        gl.ActiveTexture(TextureUnit.Texture0);
        Shader.InvalidateCurrentProgram();
        CompositesThisFrame++;   // [wyrdmark-perf-ui] a draw in the target, not a pass of its own (counted apart)
    }

    /// <summary>The mask's texture (its named texture, or its gradient rasterised once into a 256 × 1 ramp).</summary>
    private static readonly Dictionary<(string Css, int W, int H), Texture> _sizedMasks = new();
    private static Texture? ResolveMask(UiMask m, in UiRect box)
    {
        if (m.Tex != null)
            return m.Tex;
        if (m.TextureName != null)
        {
            m.Tex = UiLoader.ResolveTexture(m.TextureName);
            return m.Tex;
        }
        if (m.GradientCss != null)
        {
            // [wyrdmark-ui] stops in px / calc(): resolved against the box, rasterised at its size (shared by size: masks are cloned per box)
            int w = Math.Clamp((int)MathF.Round(box.W), 1, 2048), h = Math.Clamp((int)MathF.Round(box.H), 1, 2048);
            if (m.Ramp != null && m.RampW == w && m.RampH == h)
                return m.Ramp;
            if (!_sizedMasks.TryGetValue((m.GradientCss, w, h), out var t))
                _sizedMasks[(m.GradientCss, w, h)] = t = RasterizeGradient(CssParser.ParsePaint(UiFx.SizedGradient(m.GradientCss, w, h)), w, h);
            m.Ramp = t;
            m.RampW = w;
            m.RampH = h;
            return t;
        }
        if (m.Gradient.IsGradient)
        {
            if (m.Ramp != null)
                return m.Ramp;
            m.Ramp = RasterizeGradient(m.Gradient, 256, 256);
            return m.Ramp;
        }
        return null;
    }
    private static (float X, float Y, float W, float H) MaskRect(UiMask m, in UiRect box, Texture t)
    {
        float w = float.IsNaN(m.SizeX) ? box.W : m.SizePctX ? box.W * m.SizeX / 100f : m.SizeX;
        float h = float.IsNaN(m.SizeY) ? box.H : m.SizePctY ? box.H * m.SizeY / 100f : m.SizeY;
        float x = m.PosPctX ? box.X + (box.W - w) * m.PosX / 100f : box.X + m.PosX;
        float y = m.PosPctY ? box.Y + (box.H - h) * m.PosY / 100f : box.Y + m.PosY;
        return (x, y, w, h);
    }
    /// <summary>A gradient paint drawn into a texture (masks; any number of stops as the paint holds).</summary>
    internal static Texture RasterizeGradient(in Paint p, int w, int h)
    {
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var c = p.Evaluate((x + 0.5f) / w, (y + 0.5f) / h, w, h);
                int i = (y * w + x) * 4;
                px[i] = c.R;
                px[i + 1] = c.G;
                px[i + 2] = c.B;
                px[i + 3] = c.A;
            }
        return Texture.Create("ui.mask.ramp." + Guid.NewGuid().ToString("N")[..8], w, h, px, new TextureOptions { Srgb = false, Wrap = TextureWrap.Clamp, Mipmaps = false }, register: false);
    }

    // ── backdrop-filter ──
    /// <summary>Filter what is already drawn under <paramref name="logical"/> (CSS <c>backdrop-filter</c>) and put it back,
    /// clipped to the box's rounded rect, before the box itself draws.</summary>
    internal static void Backdrop(in UiRect logical, CornerRadii radii, UiFilter filter)
    {
        var gl = Gfx.Ctx;
        if (gl == null)
            return;
        UiDraw.Flush();
        var scr = UiDraw.ToScreen(logical);
        float dpr = UiDraw.PixelRatio;
        var saved = PassState.Save(gl);
        int pw = Math.Clamp((int)MathF.Ceiling(scr.W * dpr), 1, 8192), ph = Math.Clamp((int)MathF.Ceiling(scr.H * dpr), 1, 8192);
        var rt = Acquire(pw, ph);
        // copy the backdrop: the target's pixels under the box (GL y-up within the current viewport)
        int sx0 = saved.Vx + (int)MathF.Round(scr.X * dpr), sy1 = saved.Vy + saved.Vh - (int)MathF.Round(scr.Y * dpr);
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, (uint)saved.Fbo);
        gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, rt.Fbo);
        gl.BlitFramebuffer(sx0, sy1 - ph, sx0 + pw, sy1, 0, rt.Height - ph, pw, rt.Height, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
        saved.Restore(gl);
        var L = new Layer { Rt = rt, Screen = new UiRect(scr.X, scr.Y, pw / dpr, ph / dpr), Pw = pw, Ph = ph, Dpr = dpr, Saved = saved };
        // the blit landed at the top of the RT (rows grow upward): composite expects the content at the bottom-left origin
        var src = rt;
        RenderTexture? owned = null;
        Matrix4x4 cm = Matrix4x4.Identity;
        Vector4 co = Vector4.Zero;
        bool anyMatrix = false;
        foreach (var op in filter.Ops)
        {
            if (op.Kind == 0)
            {
                if (anyMatrix)
                {
                    cm = cm * op.M;
                    co = Vector4.Transform(co, op.M) + op.Off;
                }
                else
                {
                    cm = op.M;
                    co = op.Off;
                    anyMatrix = true;
                }
                continue;
            }
            if (anyMatrix)
            {
                var t0 = ApplyMatrix(src, cm, co, L);
                Swap(ref src, ref owned, t0, L);
                anyMatrix = false;
            }
            if (op.Kind == 1)
            {
                var t = Blur(src, op.A * dpr, false);
                Swap(ref src, ref owned, t, L);
            }
        }
        Composite(src, L, cm, co, anyMatrix, null, default, 1, UiBlend.Normal, default, false);
        if (owned != null)
            Release(owned);
        Release(rt);
    }

    // ── cached leaf images ──
    private sealed class CacheEntry
    {
        public RenderTexture Rt = null!; public int Version; public int W, H; public string Filter = ""; public int Used; public UiRect Ink;
    }
    // [malleus-perf2] keyed by value (the filter's source string is the filter's own, the uv rectangle by its floats): the key
    // was a string concatenated per draw — garbage every frame for every filtered image on screen
    private static readonly Dictionary<(Texture, int, int, string, float, float, float, float), CacheEntry> _imgCache = new();
    private static int _frame;
    internal static void NewFrame()
    {
        _last = (LayersThisFrame, LayersRendered, CacheHits, LayersInBatch, PassesThisFrame, CompositesThisFrame);   // [wyrdmark-perf-ui] (the census reports the last frame)
        _frame++;
        LayersThisFrame = 0;
        PassesThisFrame = 0;
        CacheHits = 0;
        LayersRendered = 0;
        LayersInBatch = 0;
        CompositesThisFrame = 0;
        if ((_frame & 127) == 0)
        {
            // forget filtered images not drawn for a while
            List<(Texture, int, int, string, float, float, float, float)>? dead = null;
            foreach (var (k, e) in _imgCache)
            if (_frame - e.Used > 600)
                (dead ??= new()).Add(k);
            if (dead != null)
            foreach (var k in dead)
            {
                _rtVer.Remove(_imgCache[k].Rt.Texture);
                _imgCache[k].Rt.Dispose();
                _imgCache.Remove(k);
            }
        }
        RetainedNewFrame();   // [wyrdmark-perf-ui]
    }

    /// <summary>Draw <paramref name="tex"/> into <paramref name="r"/> through <paramref name="filter"/>, from a cache keyed by the
    /// texture's contents, the device size and the filter (rebuilt only when one of them changes).</summary>
    internal static bool FilteredImage(Texture tex, in UiRect r, UvRect uv, Color tint, UiFilter filter, CornerRadii radii)
    {
        var gl = Gfx.Ctx;
        if (gl == null)
            return false;
        float dpr = UiDraw.PixelRatio * UiDraw.CurrentScale;
        int w = Math.Max(1, (int)MathF.Ceiling(r.W * dpr)), h = Math.Max(1, (int)MathF.Ceiling(r.H * dpr));
        float ext = filter.Extent;
        int pad = (int)MathF.Ceiling(ext * dpr);
        var key = (tex, w, h, filter.Source, uv.U0, uv.V0, uv.U1, uv.V1);
        if (!_imgCache.TryGetValue(key, out var e) || e.Version != tex.ContentVersion)
        {
            UiDraw.Flush();
            var rec = UiDraw.Rec;
            UiDraw.Rec = null;   // [wyrdmark-perf-ui] the cache is built now, even inside a retained layer's recording
            var saved = PassState.Save(gl);
            var ui = UiDraw.Save();
            var src = e?.Rt ?? new RenderTexture("ui.fimg." + _imgCache.Count, w + pad * 2, h + pad * 2, RenderTextureFormat.Rgba8);
            src.Resize(w + pad * 2, h + pad * 2);
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, src.Fbo);
            gl.Viewport(0, 0, (uint)src.Width, (uint)src.Height);
            gl.Disable(EnableCap.ScissorTest);
            gl.ClearColor(0, 0, 0, 0);
            gl.Clear((uint)ClearBufferMask.ColorBufferBit);
            UiDraw.EnterTarget(src.Width, src.Height, 1);   // (inside another layer the current transform is that layer's)
            UiDraw.Image(tex, new UiRect(pad, pad, w, h), uv, Color.White, radii.Scale(dpr));
            UiDraw.Flush();
            UiDraw.Restore(ui);
            saved.Restore(gl);
            // the filter chain at device scale (blur radii × dpr)
            var L = new Layer { Rt = src, Dpr = dpr, Pw = src.Width, Ph = src.Height };
            RenderTexture cur = src;
            RenderTexture? owned = null;
            Matrix4x4 cm = Matrix4x4.Identity;
            Vector4 co = Vector4.Zero;
            bool anyMatrix = false;
            foreach (var op in filter.Ops)
            {
                if (op.Kind == 0)
                {
                    if (anyMatrix)
                    {
                        cm = cm * op.M;
                        co = Vector4.Transform(co, op.M) + op.Off;
                    }
                    else
                    {
                        cm = op.M;
                        co = op.Off;
                        anyMatrix = true;
                    }
                    continue;
                }
                if (anyMatrix)
                {
                    var t0 = ApplyMatrix(cur, cm, co, L);
                    Swap(ref cur, ref owned, t0, L);
                    anyMatrix = false;
                    cm = Matrix4x4.Identity;
                    co = Vector4.Zero;
                }
                if (op.Kind == 1)
                {
                    var t = Blur(cur, op.A * dpr, false);
                    Swap(ref cur, ref owned, t, L);
                }
                else if (op.Kind == 2)
                {
                    var t = DropShadow(cur, op, dpr);
                    Swap(ref cur, ref owned, t, L);
                }
            }
            if (anyMatrix)
            {
                var t0 = ApplyMatrix(cur, cm, co, L);
                Swap(ref cur, ref owned, t0, L);
            }
            if (!ReferenceEquals(cur, src))
            {
                CopyInto(cur, src);
                if (owned != null)
                    Release(owned);
            }
            e ??= new CacheEntry { Rt = src };
            e.Version = tex.ContentVersion;
            e.W = w;
            e.H = h;
            e.Filter = filter.Source;
            _imgCache[key] = e;
            _rtVer[e.Rt.Texture] = ++_verSeq;   // [wyrdmark-perf-ui] a retained layer that shows it sees the rebuild
            UiDraw.Rec = rec;
        }
        else
            CacheHits++;
        e.Used = _frame;
        float padL = pad / dpr;
        var dst = new UiRect(r.X - padL, r.Y - padL, r.W + padL * 2, r.H + padL * 2);
        UiDraw.Image(e.Rt.Texture, dst, UvRect.FlipY, tint);
        return true;
    }

    /// <summary>The compositing shader: a quad at four target corners (an affine image of the layer rect), the layer's
    /// pixels through an optional colour matrix and alpha mask, times opacity, discarded outside the clip rect.</summary>
    private sealed class CompositeShader : Shader
    {
        public CompositeShader() : base("ui_composite") { Load(Vert, Frag); }
        private const string Vert = @"#version 410 core
uniform vec2 u_viewport;
uniform vec2 u_p0; uniform vec2 u_p1; uniform vec2 u_p2; uniform vec2 u_p3;
uniform vec2 u_nudge;
out vec2 v_uv; out vec2 v_pos;
void main(){
    vec2 c = vec2(float(gl_VertexID & 1), float((gl_VertexID >> 1) & 1));
    vec2 pos = gl_VertexID == 0 ? u_p0 : gl_VertexID == 1 ? u_p1 : gl_VertexID == 2 ? u_p2 : u_p3;
    v_uv = c; v_pos = pos;
    gl_Position = vec4(pos.x / u_viewport.x * 2.0 - 1.0, 1.0 - pos.y / u_viewport.y * 2.0, 0.0, 1.0);
}";
        private const string Frag = @"#version 410 core
in vec2 v_uv; in vec2 v_pos;
out vec4 o;
uniform sampler2D u_tex; uniform sampler2D u_mask;
uniform vec2 u_uvScale;
uniform float u_opacity, u_matrix, u_maskOn;
uniform mat4 u_m; uniform vec4 u_o;
uniform vec4 u_clip;
uniform vec4 u_maskRect; uniform vec4 u_maskClip; uniform vec2 u_maskRepeat;
void main(){
    // the RT holds the layer bottom-up (GL rows): v_uv.y = 0 at the layer's top
    vec2 uv = vec2(v_uv.x * u_uvScale.x, 1.0 - v_uv.y * u_uvScale.y);
    vec4 c = texture(u_tex, uv);
    if (u_matrix > 0.5 && c.a > 0.0) { vec4 s = vec4(c.rgb / c.a, c.a); s = clamp(u_m * s + u_o, 0.0, 1.0); c = vec4(s.rgb * s.a, s.a); }
    if (u_maskOn > 0.5) {
        float m = 0.0;
        if (v_uv.x >= u_maskClip.x && v_uv.y >= u_maskClip.y && v_uv.x <= u_maskClip.z && v_uv.y <= u_maskClip.w) {
            vec2 mu = (v_uv - u_maskRect.xy) / max(u_maskRect.zw, vec2(1e-5));
            bool inside = (u_maskRepeat.x > 0.5 || (mu.x >= 0.0 && mu.x <= 1.0)) && (u_maskRepeat.y > 0.5 || (mu.y >= 0.0 && mu.y <= 1.0));
            if (inside) m = texture(u_mask, fract(mu)).a;
        }
        c *= m;
    }
    c *= u_opacity;
    if (v_pos.x < u_clip.x || v_pos.y < u_clip.y || v_pos.x > u_clip.z || v_pos.y > u_clip.w) discard;
    o = c;
}";
    }
}
