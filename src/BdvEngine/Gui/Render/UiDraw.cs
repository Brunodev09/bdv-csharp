using System.Runtime.InteropServices;
using Silk.NET.OpenGL;

namespace BdvEngine.Gui;

/// <summary>
/// The UI renderer. Every styled box, shadow, glow, image, glyph and cooldown wedge is ONE
/// instance of a single signed-distance-field quad shader, queued in strict painter's order and
/// drawn with one instanced call per batch. A batch breaks only when more than 8 distinct textures
/// are in flight (or a legacy SpriteBatcher widget has to draw in between) — a full HUD plus an
/// inventory is typically 2–4 draw calls.
///
/// <para>Coordinates are logical UI pixels (top-left origin), independent of the camera. Edges are
/// anti-aliased in the shader with <c>fwidth</c>, so everything is crisp at any DPI, and 1px
/// borders are snapped to physical pixels.</para>
///
/// <para>Widgets call this from <c>Render</c>; game code can too (between <c>Root.Render</c>
/// calls, or in a custom element) — e.g. <c>UiDraw.Rect(x, y, w, h, color, radius: 6)</c>.</para>
/// </summary>
public static partial class UiDraw
{
    /// <summary>[malleus-kernel] Coverage exponent for LIGHT text from coverage (pre-rendered / browser-exported) atlases:
    /// coverage^mix(1, TextGamma, luminance(colour)). The atlases are white-on-transparent masks; the browser draws light
    /// text on a page with a contrast boost (Skia's luminance preblend), so at 1 light text looked thinner than in Chrome.
    /// Dark text is unchanged. 1 = off (the default; Malleus sets 0.75 with TextDilate 0.4 to match Chrome on macOS).</summary>
    public static float TextGamma = 1f;
    /// <summary>[malleus-kernel] Horizontal stroke dilation (device px) of coverage-atlas text, the browser's default macOS font
    /// smoothing (CoreText emboldens; the exported atlases are thin 'antialiased' masks). Scaled by the text luminance. 0 = off (the default).</summary>
    public static float TextDilate;

    // ── shape kinds (must match the shader) ────────────────────────────────────
    internal const float KindBox = 0, KindShadow = 1, KindInset = 2, KindImage = 3, KindGlyph = 4, KindSector = 5, KindArc = 6;   // [malleus-hud] arc

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct Instance
    {
        public float X, Y, W, H;          // shape rect
        public float U0, V0, U1, V1;      // texture rect
        public uint C0, C1, C2, C3;       // colours (RGBA8)
        public float R0, R1, R2, R3;      // corner radii tl,tr,br,bl
        public float P0, P1, P2, P3;      // kind params; P2 = outset pad
        public float Q0, Q1, Q2, Q3;      // gradient / shadow / sector geometry
        public float S0, S1, S2, S3;      // rotation, mid-stop, dither, -
        public float K0, K1, K2, K3;      // clip rect x0,y0,x1,y1
        public float Kind, Tex, Flags, Unused;
        public float Y0, Y1, Y2, Y3;      // [malleus-hud] vertical radii of elliptical corners tl,tr,br,bl (0 = circular)
    }
    private const int InstanceSize = 160;

    internal struct TexRef
    {
        public Texture? Tex;
        public FontFace? Font;
        public AtlasPage? Page;
        public uint Raw;
        /// <summary>[wyrdmark-perf-ui] A raw handle the engine owns and keeps consistent with the draws that sample it (the glyph
        /// cache's pages): a retained layer may trust it (UiDraw.Record.cs).</summary>
        public bool Glyphs;
        public bool Same(in TexRef o) => Tex == o.Tex && Font == o.Font && Page == o.Page && Raw == o.Raw;
    }

    private const int MaxSlots = 8;
    private static Instance[] _buf = new Instance[2048];
    private static int _count;
    private static readonly TexRef[] _slots = new TexRef[MaxSlots];
    private static int _slotCount;

    // clip + transform stacks (no allocation: fixed-size arrays)
    private static readonly UiRect[] _clipStack = new UiRect[64];
    private static int _clipDepth;
    private static float _cx0 = -1e6f, _cy0 = -1e6f, _cx1 = 1e6f, _cy1 = 1e6f;
    private static readonly (float S, float Ox, float Oy)[] _xfStack = new (float, float, float)[64];
    private static int _xfDepth;
    private static float _xs = 1f, _xox, _xoy;

    private static float _viewW = 1600, _viewH = 900, _dpr = 1f;

    // interop with the legacy SpriteBatcher path (see BeforeLegacy / BeforeNative)
    private static bool _legacyDirty;

    // GL
    private static uint _white;
    private static UiShader? _shader;
    /// <summary>[webgpu] The instance stream: one VAO + buffer per flush within a submission on WebGPU, one on GL.</summary>
    private sealed class Stream
    {
        public uint Vao, Vbo;
    }
    private static StreamSlots<Stream>? _streams;
    private static bool _glReady;

    // ── stats ────────────────────────────────────────────────────────────────
    /// <summary>Instanced draw calls issued by the UI renderer since <see cref="ResetStats"/>.</summary>
    public static int DrawCalls
    {
        get; private set;
    }
    /// <summary>Shape instances drawn since <see cref="ResetStats"/>.</summary>
    public static int Instances
    {
        get; private set;
    }
    public static void ResetStats()
    {
        DrawCalls = 0;
        Instances = 0;
    }

    /// <summary>When set, every flushed instance is also appended to <see cref="Captured"/> —
    /// gates use it to assert on geometry (nine-slice corners, glyph positions) without pixels.</summary>
    public static bool CaptureEnabled;
    internal static readonly List<Instance> Captured = new();

    /// <summary>(shape kind, x, y) of every captured instance in draw order — 0 box, 1 shadow, 2 inset,
    /// 3 image, 4 glyph, 5 sector. For gates asserting paint order.</summary>
    public static IEnumerable<(float Kind, float X, float Y)> CapturedRects()
    {
        foreach (var i in Captured)
            yield return (i.Kind, i.X, i.Y);
    }
    /// <summary>[malleus-fonts] Every captured glyph instance in draw order: its rect (screen logical px, after the transform),
    /// texture rect and encoding (<see cref="GlyphEncoding"/>) — gates checking that exact-size masks land 1:1 on device pixels.</summary>
    public static IEnumerable<(float X, float Y, float W, float H, float U0, float V0, float U1, float V1, GlyphEncoding Encoding)> CapturedGlyphs()
    {
        foreach (var i in Captured)
        if (i.Kind == KindGlyph)
            yield return (i.X, i.Y, i.W, i.H, i.U0, i.V0, i.U1, i.V1, (GlyphEncoding)(int)i.Flags);
    }

    /// <summary>Forget captured instances.</summary>
    public static void ClearCaptured() => Captured.Clear();

    /// <summary>Logical UI viewport size (set by <see cref="Root"/> each render).</summary>
    public static float ViewWidth => _viewW;
    public static float ViewHeight => _viewH;
    /// <summary>Physical pixels per logical UI pixel (2 on a retina display at 1x UI scale).</summary>
    public static float PixelRatio => _dpr;

    /// <summary>Set the logical viewport the UI draws into. Root calls this; call it yourself if you
    /// use UiDraw without a Root.</summary>
    public static void SetViewport(float logicalW, float logicalH, float pixelRatio)
    {
        if (_count > 0 && (logicalW != _viewW || logicalH != _viewH))
            Flush();
        _viewW = MathF.Max(1, logicalW);
        _viewH = MathF.Max(1, logicalH);
        _dpr = pixelRatio > 0 ? pixelRatio : 1f;
    }

    // ── legacy interop ───────────────────────────────────────────────────────

    /// <summary>Called before a legacy (SpriteBatcher-drawn) widget renders: anything the native
    /// renderer has queued must hit the screen first, or the widget would draw underneath it.</summary>
    public static void BeforeLegacy()
    {
        if (_count > 0)
            Flush();
        _legacyDirty = true;
        if (Rec != null)
            LegacyWhileRecording();   // [wyrdmark-perf-ui]
    }

    /// <summary>Mark that legacy content may be pending (Root does this at the start of a render).</summary>
    public static void MarkLegacyPending() => _legacyDirty = true;

    private static void BeforeNative()
    {
        if (!_legacyDirty)
            return;
        _legacyDirty = false;
        if (Gfx.Ctx != null)
            SpriteBatcher.Flush();
    }

    // ── clip & transform ─────────────────────────────────────────────────────

    /// <summary>Clip everything drawn until the matching <see cref="PopClip"/> to a rectangle
    /// (intersected with the current clip). Free: it is a per-instance shader test, not a GL
    /// scissor, so it never breaks a batch.</summary>
    public static void PushClip(float x, float y, float w, float h)
    {
        if (_clipDepth < _clipStack.Length)
            _clipStack[_clipDepth] = new UiRect(_cx0, _cy0, _cx1 - _cx0, _cy1 - _cy0);
        _clipDepth++;
        float x0 = x * _xs + _xox, y0 = y * _xs + _xoy;
        float x1 = (x + w) * _xs + _xox, y1 = (y + h) * _xs + _xoy;
        _cx0 = MathF.Max(_cx0, x0);
        _cy0 = MathF.Max(_cy0, y0);
        _cx1 = MathF.Min(_cx1, x1);
        _cy1 = MathF.Min(_cy1, y1);
    }
    public static void PushClip(in UiRect r) => PushClip(r.X, r.Y, r.W, r.H);

    public static void PopClip()
    {
        if (_clipDepth == 0)
            return;
        _clipDepth--;
        if (_clipDepth < _clipStack.Length)
        {
            var r = _clipStack[_clipDepth];
            _cx0 = r.X;
            _cy0 = r.Y;
            _cx1 = r.X + r.W;
            _cy1 = r.Y + r.H;
        }
    }

    // ── [malleus-hud] layers (UiCompositor) ──
    /// <summary>[malleus-hud] The renderer's coordinate state (viewport, transform, clip), saved around an offscreen layer.</summary>
    internal struct State
    {
        public float ViewW, ViewH, Dpr, Xs, Xox, Xoy, Cx0, Cy0, Cx1, Cy1;
        public int ClipDepth, XfDepth;
        public UiBlend Blend;
    }
    internal static State Save() => new()
    {
        ViewW = _viewW,
        ViewH = _viewH,
        Dpr = _dpr,
        Xs = _xs,
        Xox = _xox,
        Xoy = _xoy,
        Cx0 = _cx0,
        Cy0 = _cy0,
        Cx1 = _cx1,
        Cy1 = _cy1,
        ClipDepth = _clipDepth,
        XfDepth = _xfDepth,
        Blend = _blend,
    };
    internal static void Restore(in State s)
    {
        _viewW = s.ViewW;
        _viewH = s.ViewH;
        _dpr = s.Dpr;
        _xs = s.Xs;
        _xox = s.Xox;
        _xoy = s.Xoy;
        _cx0 = s.Cx0;
        _cy0 = s.Cy0;
        _cx1 = s.Cx1;
        _cy1 = s.Cy1;
        _clipDepth = s.ClipDepth;
        _xfDepth = s.XfDepth;
        _blend = s.Blend;
    }
    private static UiBlend _blend = UiBlend.Normal;
    internal static UiBlend CurrentBlend => _blend;
    /// <summary>[perf] Switch hardware blend mode for direct leaf-box blending (Screen / Multiply / Add without an offscreen RT).</summary>
    internal static void SetBlend(UiBlend b)
    {
        if (b != _blend)
        {
            Flush();
            _blend = b;
        }
    }
    /// <summary>[malleus-hud] Draw into an offscreen target of <paramref name="w"/> × <paramref name="h"/> logical px whose top-left is
    /// the current screen point (<paramref name="ox"/>, <paramref name="oy"/>): the transform keeps its scale, shifted by
    /// −origin; the clip is lifted (the composite clips).</summary>
    internal static void EnterLayer(float w, float h, float dpr, float ox, float oy)
    {
        _viewW = MathF.Max(1, w);
        _viewH = MathF.Max(1, h);
        _dpr = dpr > 0 ? dpr : 1;
        _xox -= ox;
        _xoy -= oy;
        _cx0 = -1e6f;
        _cy0 = -1e6f;
        _cx1 = 1e6f;
        _cy1 = 1e6f;
        _blend = UiBlend.Normal;
    }
    /// <summary>[malleus-hud] Draw into a w × h target with no transform at all (a cache image: what was being drawn — another
    /// layer, a scaled modal — must not offset it).</summary>
    internal static void EnterTarget(float w, float h, float dpr)
    {
        _viewW = MathF.Max(1, w);
        _viewH = MathF.Max(1, h);
        _dpr = dpr > 0 ? dpr : 1;
        _xs = 1;
        _xox = 0;
        _xoy = 0;
        _cx0 = -1e6f;
        _cy0 = -1e6f;
        _cx1 = 1e6f;
        _cy1 = 1e6f;
        _blend = UiBlend.Normal;
    }
    /// <summary>[malleus-hud] A logical rect through the current transform (screen-space logical px).</summary>
    public static UiRect ToScreen(in UiRect r) => new(r.X * _xs + _xox, r.Y * _xs + _xoy, r.W * _xs, r.H * _xs);
    /// <summary>[malleus-hud] The current clip rect (screen-space logical px; huge when unclipped).</summary>
    public static UiRect CurrentClip => new(_cx0, _cy0, _cx1 - _cx0, _cy1 - _cy0);

    /// <summary>True when (x,y) in logical px is inside the current clip.</summary>
    public static bool InClip(float x, float y) => x >= _cx0 && x <= _cx1 && y >= _cy0 && y <= _cy1;

    /// <summary>Scale everything drawn until <see cref="PopTransform"/> by <paramref name="scale"/>
    /// around (<paramref name="originX"/>, <paramref name="originY"/>), then shift it. This is how a
    /// modal scales in as a whole — children, text and borders included.</summary>
    public static void PushTransform(float scale, float originX, float originY, float dx = 0, float dy = 0)
    {
        if (_xfDepth < _xfStack.Length)
            _xfStack[_xfDepth] = (_xs, _xox, _xoy);
        _xfDepth++;
        // new(x) = old(origin + (x - origin) * scale + d)
        float ox = originX + dx - originX * scale;
        float oy = originY + dy - originY * scale;
        _xox = _xox + _xs * ox;
        _xoy = _xoy + _xs * oy;
        _xs *= scale;
    }

    public static void PopTransform()
    {
        if (_xfDepth == 0)
            return;
        _xfDepth--;
        if (_xfDepth < _xfStack.Length)
            (_xs, _xox, _xoy) = _xfStack[_xfDepth];
    }

    /// <summary>Current transform scale (1 unless inside <see cref="PushTransform"/>).</summary>
    public static float CurrentScale => _xs;

    internal static void ResetStacks()
    {
        _clipDepth = 0;
        _cx0 = -1e6f;
        _cy0 = -1e6f;
        _cx1 = 1e6f;
        _cy1 = 1e6f;
        _xfDepth = 0;
        _xs = 1f;
        _xox = 0;
        _xoy = 0;
        _blend = UiBlend.Normal;
    }

    /// <summary>Round a logical coordinate to the nearest physical pixel — keeps 1px borders crisp.</summary>
    public static float Snap(float v) => MathF.Round(v * _dpr) / _dpr;

    // ── public drawing API ───────────────────────────────────────────────────

    /// <summary>Solid (optionally rounded) rectangle.</summary>
    public static void Rect(float x, float y, float w, float h, Color color, float radius = 0)
        => Box(new UiRect(x, y, w, h), Paint.Solid(color), radius, 0, default);

    /// <summary>Rectangle outline of <paramref name="width"/> px drawn inside the rect.</summary>
    public static void RectOutline(float x, float y, float w, float h, Color color, float width = 1, float radius = 0)
        => Box(new UiRect(x, y, w, h), Paint.None, radius, width, color);

    /// <summary>A CSS box: fill (solid or gradient), corner radii and an inside border, in one
    /// instance. <paramref name="rotation"/> is in radians around the centre.</summary>
    public static void Box(in UiRect r, in Paint fill, CornerRadii radii, float borderWidth, Color border, float rotation = 0f)
        => Box(r, fill, radii, borderWidth, border, rotation, 0);
    /// <summary>[malleus-hud] <see cref="Box(in UiRect, in Paint, CornerRadii, float, Color, float)"/> with a border style:
    /// <paramref name="dash"/> 0 solid, 1 dashed (Chrome: dashes 3 × the width), 2 dotted (round dots of the width); each side's
    /// gap is fitted so it starts and ends on a dash.</summary>
    public static void Box(in UiRect r, in Paint fill, CornerRadii radii, float borderWidth, Color border, float rotation, float dash)
    {
        bool hasFill = fill.IsVisible;
        bool hasBorder = borderWidth > 0 && border.A > 0;
        if (!hasFill && !hasBorder)
            return;
        if (r.W <= 0 || r.H <= 0)
            return;
        ref var i = ref Next(KindBox, out var ok);
        if (!ok)
            return;
        SetRect(ref i, r, snap: rotation == 0f);
        var rr = radii.ClampTo(r.W, r.H).Scale(_xs);
        i.R0 = rr.TopLeft;
        i.R1 = rr.TopRight;
        i.R2 = rr.BottomRight;
        i.R3 = rr.BottomLeft;
        if (rr.Elliptic)
        {
            i.Y0 = rr.TopLeftY;
            i.Y1 = rr.TopRightY;
            i.Y2 = rr.BottomRightY;
            i.Y3 = rr.BottomLeftY;
        }   // [malleus-hud]
        i.P0 = hasBorder ? borderWidth * _xs : 0;
        i.P1 = hasBorder ? dash : 0;   // [malleus-hud]
        i.C2 = UiColor.Pack(border);
        if (rotation != 0f)
        {
            i.S0 = rotation;
            float c = MathF.Abs(MathF.Cos(rotation)), s = MathF.Abs(MathF.Sin(rotation));
            float bw = i.W * c + i.H * s, bh = i.W * s + i.H * c;
            i.P2 = MathF.Max(bw - i.W, bh - i.H) * 0.5f + 1f;
        }
        else
            i.P2 = 1f;
        ApplyPaint(ref i, hasFill ? fill : Paint.Solid(UiColor.Transparent));
    }

    /// <summary>Blurred drop shadow / outer glow of a rounded rect (CSS <c>box-shadow</c>).
    /// <paramref name="r"/> is the ELEMENT rect; offset and spread are applied here.
    /// <paramref name="cutout"/> skips the part under the element, so a translucent panel isn't
    /// darkened by its own shadow (what CSS does).</summary>
    public static void Shadow(in UiRect r, CornerRadii radii, float offsetX, float offsetY, float blur, float spread,
                              Color color, bool cutout = true)
    {
        if (color.A == 0 || r.W <= 0 || r.H <= 0)
            return;
        var sr = new UiRect(r.X + offsetX - spread, r.Y + offsetY - spread, r.W + 2 * spread, r.H + 2 * spread);
        if (sr.W <= 0 || sr.H <= 0)
            return;
        ref var i = ref Next(KindShadow, out var ok);
        if (!ok)
            return;
        SetRect(ref i, sr, snap: false);
        var rr = radii.ClampTo(r.W, r.H).Grow(spread).Scale(_xs);
        i.R0 = rr.TopLeft;
        i.R1 = rr.TopRight;
        i.R2 = rr.BottomRight;
        i.R3 = rr.BottomLeft;
        if (rr.Elliptic)
        {
            i.Y0 = rr.TopLeftY;
            i.Y1 = rr.TopRightY;
            i.Y2 = rr.BottomRightY;
            i.Y3 = rr.BottomLeftY;
        }   // [malleus-hud]
        i.C0 = UiColor.Pack(color);
        i.P0 = MathF.Max(0, blur) * _xs;
        i.P1 = cutout ? 1 : 0;
        i.P2 = i.P0 * 1.6f + 2f;
        i.Q0 = offsetX * _xs;
        i.Q1 = offsetY * _xs;
        i.Q2 = spread * _xs;
    }

    /// <summary>Inner shadow / inner glow (CSS <c>box-shadow: inset ...</c>), clipped to the box.</summary>
    public static void InsetShadow(in UiRect r, CornerRadii radii, float offsetX, float offsetY, float blur, float spread, Color color)
    {
        if (color.A == 0 || r.W <= 0 || r.H <= 0)
            return;
        ref var i = ref Next(KindInset, out var ok);
        if (!ok)
            return;
        SetRect(ref i, r, snap: true);
        var rr = radii.ClampTo(r.W, r.H).Scale(_xs);
        i.R0 = rr.TopLeft;
        i.R1 = rr.TopRight;
        i.R2 = rr.BottomRight;
        i.R3 = rr.BottomLeft;
        if (rr.Elliptic)
        {
            i.Y0 = rr.TopLeftY;
            i.Y1 = rr.TopRightY;
            i.Y2 = rr.BottomRightY;
            i.Y3 = rr.BottomLeftY;
        }   // [malleus-hud]
        i.C0 = UiColor.Pack(color);
        i.P0 = MathF.Max(0, blur) * _xs;
        i.P2 = 0;
        i.Q0 = offsetX * _xs;
        i.Q1 = offsetY * _xs;
        i.Q2 = spread * _xs;
    }

    /// <summary>Textured quad from any engine <see cref="Texture"/> (loaded, generated, or an icon
    /// you rendered). <paramref name="tint"/> multiplies, <paramref name="add"/> adds inside the
    /// texture's alpha (hit flashes), <paramref name="radii"/> rounds the corners.</summary>
    public static void Image(Texture texture, in UiRect r, UvRect uv, Color tint, CornerRadii radii = default,
                             bool grayscale = false, Color add = default)
    {
        if (texture == null)
            return;
        ImageCore(new TexRef { Tex = texture }, r, uv, tint, radii, grayscale, add);
    }

    /// <summary>Textured quad from a raw GL texture handle (e.g. <see cref="Framebuffer.ColorTex"/>;
    /// pass <see cref="UvRect.FlipY"/> since render targets are stored bottom-up).</summary>
    public static void Image(uint glTexture, in UiRect r, UvRect uv, Color tint, CornerRadii radii = default,
                             bool grayscale = false, Color add = default)
    {
        if (glTexture == 0)
            return;
        ImageCore(new TexRef { Raw = glTexture }, r, uv, tint, radii, grayscale, add);
    }

    private static void ImageCore(TexRef tex, in UiRect r, UvRect uv, Color tint, CornerRadii radii, bool grayscale, Color add)
    {
        if (tint.A == 0 || r.W <= 0 || r.H <= 0)
            return;
        int slot = SlotFor(tex);
        ref var i = ref Next(KindImage, out var ok);
        if (!ok)
            return;
        SetRect(ref i, r, snap: false);
        i.U0 = uv.U0;
        i.V0 = uv.V0;
        i.U1 = uv.U1;
        i.V1 = uv.V1;
        var rr = radii.ClampTo(r.W, r.H).Scale(_xs);
        i.R0 = rr.TopLeft;
        i.R1 = rr.TopRight;
        i.R2 = rr.BottomRight;
        i.R3 = rr.BottomLeft;
        if (rr.Elliptic)
        {
            i.Y0 = rr.TopLeftY;
            i.Y1 = rr.TopRightY;
            i.Y2 = rr.BottomRightY;
            i.Y3 = rr.BottomLeftY;
        }   // [malleus-hud]
        i.C0 = UiColor.Pack(tint);
        i.C1 = UiColor.Pack(add);
        i.P0 = grayscale ? 1 : 0;
        // [dom] sRGB textures are linearised by the sampler; the UI composites in sRGB, so re-encode them (else they show
        // too dark: #1c1b21 → (3,3,4)). Linear (data / non-sRGB) textures are drawn as stored, as before.
        i.P1 = tex.Tex is { IsSrgb: true } ? 1 : 0;
        i.P2 = 0;
        i.Tex = slot;
    }

    /// <summary>Nine-slice a texture into <paramref name="r"/>. <paramref name="slice"/> is in
    /// SOURCE pixels; corners are drawn at <c>slice × scale</c> logical px and never stretch, edges
    /// stretch along one axis, the centre along both (CSS <c>border-image</c>).</summary>
    public static void NineSlice(Texture texture, in UiRect r, Insets slice, Color tint, float scale = 1f,
                                 UvRect? source = null, bool drawCenter = true)
    {
        if (texture == null || r.W <= 0 || r.H <= 0)
            return;
        var uv = source ?? UvRect.Full;
        Span<NineSliceQuad> quads = stackalloc NineSliceQuad[9];
        int n = Gui.NineSlice.Compute(r, texture.Width, texture.Height, uv, slice, scale, drawCenter, quads);
        for (int k = 0; k < n; k++)
            Image(texture, quads[k].Dest, quads[k].Uv, tint);
    }

    /// <summary>A pie / ring wedge clipped to a rounded rect — radial cooldowns, circular progress.
    /// Angles in degrees, 0 = 12 o'clock, clockwise. <paramref name="innerRadius"/> &gt; 0 makes a
    /// ring.</summary>
    public static void Sector(in UiRect r, CornerRadii radii, float startDeg, float sweepDeg, Color color, float innerRadius = 0)
    {
        if (color.A == 0 || sweepDeg <= 0 || r.W <= 0 || r.H <= 0)
            return;
        ref var i = ref Next(KindSector, out var ok);
        if (!ok)
            return;
        SetRect(ref i, r, snap: true);
        var rr = radii.ClampTo(r.W, r.H).Scale(_xs);
        i.R0 = rr.TopLeft;
        i.R1 = rr.TopRight;
        i.R2 = rr.BottomRight;
        i.R3 = rr.BottomLeft;
        if (rr.Elliptic)
        {
            i.Y0 = rr.TopLeftY;
            i.Y1 = rr.TopRightY;
            i.Y2 = rr.BottomRightY;
            i.Y3 = rr.BottomLeftY;
        }   // [malleus-hud]
        i.C0 = UiColor.Pack(color);
        i.P2 = 1;
        i.Q0 = startDeg * MathF.PI / 180f;
        i.Q1 = MathF.Min(sweepDeg, 360f) * MathF.PI / 180f;
        i.Q2 = innerRadius * _xs;
    }

    /// <summary>[malleus-hud] A stroked circular arc with round caps (SVG <c>&lt;circle&gt;</c> with <c>stroke-dasharray</c> /
    /// <c>stroke-linecap: round</c>): centre (<paramref name="cx"/>, <paramref name="cy"/>), radius to the stroke's middle,
    /// stroke <paramref name="width"/>, from <paramref name="startRad"/> (0 = 12 o'clock) clockwise over <paramref name="sweepRad"/>
    /// (≥ 2π = a full ring). <paramref name="blur"/> &gt; 0 softens it into a glow (a Gaussian of that radius, as a
    /// <c>drop-shadow(0 0 blur)</c> of the stroke).</summary>
    public static void Arc(float cx, float cy, float radius, float width, float startRad, float sweepRad, Color color, float blur = 0, bool roundCaps = true)
    {
        if (color.A == 0 || sweepRad <= 0 || radius <= 0 || width <= 0)
            return;
        float ext = radius + width * 0.5f;
        ref var i = ref Next(KindArc, out var ok);
        if (!ok)
            return;
        SetRect(ref i, new UiRect(cx - ext, cy - ext, ext * 2, ext * 2), snap: false);
        i.C0 = UiColor.Pack(color);
        i.P0 = width * _xs;
        i.P1 = MathF.Max(0, blur) * _xs;
        i.P3 = roundCaps ? 1 : 0;
        i.P2 = MathF.Max(1f, blur * _xs * 1.6f + 2f);
        i.Q0 = startRad;
        i.Q1 = MathF.Min(sweepRad, MathF.Tau);
        i.Q2 = radius * _xs;
    }

    /// <summary>Thick anti-aliased line with round caps.</summary>
    public static void Line(float x0, float y0, float x1, float y1, float width, Color color)
    {
        float dx = x1 - x0, dy = y1 - y0;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 0.001f || color.A == 0)
            return;
        float cx = (x0 + x1) * 0.5f, cy = (y0 + y1) * 0.5f;
        float w = len + width;
        Box(new UiRect(cx - w * 0.5f, cy - width * 0.5f, w, width), Paint.Solid(color), width * 0.5f, 0, default,
            MathF.Atan2(dy, dx));
    }

    /// <summary>Filled circle.</summary>
    public static void Circle(float cx, float cy, float radius, Color color)
        => Box(new UiRect(cx - radius, cy - radius, radius * 2, radius * 2), Paint.Solid(color), radius, 0, default);

    /// <summary>Diamond (a square rotated 45°) — map markers, compass pips.</summary>
    public static void Diamond(float cx, float cy, float size, Color fill, float borderWidth = 0, Color border = default)
    {
        float s = size / 1.41421356f;
        Box(new UiRect(cx - s * 0.5f, cy - s * 0.5f, s, s), Paint.Solid(fill), 1f, borderWidth, border, MathF.PI * 0.25f);
    }

    // ── glyphs (used by UiText) ──────────────────────────────────────────────

    /// <summary>One SDF glyph. Outline / softness / bias are in SDF units (see FontFace.SdfUnitsPerPixel).</summary>
    internal static void Glyph(FontFace font, float x, float y, float w, float h,
                               float u0, float v0, float u1, float v1,
                               Color fill, Color outline, float outlineSdf, float softnessSdf, float biasSdf)
        => Glyph(font, null, GlyphEncoding.Sdf, x, y, w, h, u0, v0, u1, v1, fill, outline, outlineSdf, softnessSdf, biasSdf);

    /// <summary>One glyph from a face's own atlas (<paramref name="page"/> null) or an atlas page, drawn as
    /// <paramref name="encoding"/> (SDF threshold, MSDF median, or plain coverage).</summary>
    internal static void Glyph(FontFace font, AtlasPage? page, GlyphEncoding encoding, float x, float y, float w, float h,
                               float u0, float v0, float u1, float v1,
                               Color fill, Color outline, float outlineSdf, float softnessSdf, float biasSdf)
    {
        if (w <= 0 || h <= 0)
            return;
        int slot = SlotFor(page != null ? new TexRef { Page = page } : new TexRef { Font = font });
        ref var i = ref Next(KindGlyph, out var ok);
        if (!ok)
            return;
        i.Flags = (float)encoding;
        float X = x * _xs + _xox, Y = y * _xs + _xoy;
        i.X = X;
        i.Y = Y;
        i.W = w * _xs;
        i.H = h * _xs;
        i.U0 = u0;
        i.V0 = v0;
        i.U1 = u1;
        i.V1 = v1;
        i.C0 = UiColor.Pack(fill);
        i.C1 = UiColor.Pack(outline);
        i.P0 = outlineSdf;
        i.P1 = softnessSdf;
        i.P2 = 0;
        i.P3 = biasSdf;
        i.Tex = slot;
    }

    /// <summary>[malleus-fonts] A logical x / y through the current transform, in device pixels.</summary>
    public static double DeviceX(float x) => ((double)x * _xs + _xox) * _dpr;
    public static double DeviceY(float y) => ((double)y * _xs + _xoy) * _dpr;

    /// <summary>[malleus-fonts] One exact-size glyph mask (<see cref="GlyphCache"/>) placed in DEVICE pixels (already through the
    /// transform), so it lands 1:1 on the pixel grid; <paramref name="level"/> 1–3 = Skia's luminance pre-blend table for the
    /// text colour (0 = raw coverage).</summary>
    internal static void GlyphMask(uint tex, float devX, float devY, float devW, float devH, float u0, float v0, float u1, float v1,
                                   Color fill, int level, float invPage)
    {
        if (devW <= 0 || devH <= 0 || tex == 0 && Gfx.Ctx != null)
            return;
        int slot = SlotFor(new TexRef { Raw = tex, Glyphs = true });   // [wyrdmark-perf-ui] trusted by retained layers
        ref var i = ref Next(KindGlyph, out var ok);
        if (!ok)
            return;
        i.Flags = (float)GlyphEncoding.Mask;
        float inv = 1f / _dpr;
        i.X = devX * inv;
        i.Y = devY * inv;
        i.W = devW * inv;
        i.H = devH * inv;
        i.U0 = u0;
        i.V0 = v0;
        i.U1 = u1;
        i.V1 = v1;
        i.C0 = UiColor.Pack(fill);
        i.P0 = invPage;
        i.P1 = invPage;
        i.P2 = 0;
        i.P3 = level;
        i.Tex = slot;
    }

    // ── internals ────────────────────────────────────────────────────────────

    private static void SetRect(ref Instance i, in UiRect r, bool snap)
    {
        float x0 = r.X * _xs + _xox, y0 = r.Y * _xs + _xoy;
        float x1 = (r.X + r.W) * _xs + _xox, y1 = (r.Y + r.H) * _xs + _xoy;
        if (snap)
        {
            x0 = Snap(x0);
            y0 = Snap(y0);
            x1 = Snap(x1);
            y1 = Snap(y1);
            if (x1 - x0 < 1f / _dpr)
                x1 = x0 + 1f / _dpr;
            if (y1 - y0 < 1f / _dpr)
                y1 = y0 + 1f / _dpr;
        }
        i.X = x0;
        i.Y = y0;
        i.W = x1 - x0;
        i.H = y1 - y0;
    }

    private static void ApplyPaint(ref Instance i, in Paint p)
    {
        i.C0 = UiColor.Pack(p.A);
        if (p.Stops != null && p.Kind is PaintKind.Linear or PaintKind.Radial)
        {
            // [malleus-hud] full gradients through the shared ramp texture: P3 = 3 (linear) / 4 (radial); Tex = its slot;
            // S3 = ramp row; S1 = the stop span (first, last) packed in Q3 / S1 for linear, Q0..Q3 = geometry
            float v = UiGradientRamps.RowV(p);
            int slot = SlotFor(new TexRef { Tex = UiGradientRamps.Texture });
            i.Tex = slot;
            i.S3 = v;
            i.S2 = 1;
            i.C1 = UiColor.Pack(p.StopTint);   // the stops' multiplier (modulate × opacity)
            var st = p.Stops;
            float first = st[0].At, last = st[^1].At;
            if (p.Kind == PaintKind.Linear)
            {
                i.P3 = 3;
                i.Q0 = p.Angle * MathF.PI / 180f;
                i.Q1 = first;
                i.Q2 = last;
                i.Q3 = (p.Repeating ? 1 : 0) + (p.PxStops ? 2 : 0);
                i.S1 = _xs;   // px positions scale with the transform
            }
            else
            {
                i.P3 = 4 + p.Shape * 0.25f;   // 4 ellipse, 4.25 circle farthest-corner, 4.5 circle closest-side
                i.Q0 = p.Cx;
                i.Q1 = p.Cy;
                i.Q2 = p.Rx;
                i.Q3 = p.Ry;
                i.S1 = first;
                i.Unused = last;
            }
            return;
        }
        switch (p.Kind)
        {
            case PaintKind.Linear:
                i.C1 = UiColor.Pack(p.B);
                i.C3 = UiColor.Pack(p.Mid);
                i.P3 = 1;
                i.Q0 = p.Angle * MathF.PI / 180f;
                i.S1 = p.MidAt;
                i.S2 = 1;
                break;
            case PaintKind.Radial:
                i.C1 = UiColor.Pack(p.B);
                i.C3 = UiColor.Pack(p.Mid);
                i.P3 = 2;
                i.Q0 = p.Cx;
                i.Q1 = p.Cy;
                i.Q2 = p.Rx;
                i.Q3 = p.Ry;
                i.S1 = p.MidAt;
                i.S2 = 1;
                break;
            default:
                i.P3 = 0;
                i.S1 = -1;
                break;
        }
    }

    private static ref Instance Next(float kind, out bool ok)
    {
        BeforeNative();
        if (_cx1 <= _cx0 || _cy1 <= _cy0)
        {
            ok = false;
            return ref _buf[0];
        }   // fully clipped away
        if (_count >= _buf.Length)
            Array.Resize(ref _buf, _buf.Length * 2);
        ref var i = ref _buf[_count];
        i = default;
        i.Kind = kind;
        i.K0 = _cx0;
        i.K1 = _cy0;
        i.K2 = _cx1;
        i.K3 = _cy1;
        i.S1 = -1;
        _count++;
        ok = true;
        return ref i;
    }

    private static int SlotFor(TexRef t)
    {
        for (int s = 0; s < _slotCount; s++)
            if (_slots[s].Same(t))
                return s;
        // Out of texture units: draw everything queued so far, then start a fresh batch. Order is
        // preserved because the flush covers exactly the instances that came before this one.
        if (_slotCount >= MaxSlots)
            Flush();
        _slots[_slotCount] = t;
        return _slotCount++;
    }

    /// <summary>Draw everything queued so far. Root calls this at layer boundaries; call it yourself
    /// only when mixing UiDraw with your own raw GL in between.</summary>
    public static unsafe void Flush()
    {
        if (_count == 0)
        {
            _slotCount = 0;
            return;
        }
        Instances += _count;
        if (CaptureEnabled)
            for (int k = 0; k < _count; k++)
                Captured.Add(_buf[k]);
        if (Rec != null)
        {
            RecordBatch(Rec);
            return;
        }   // [wyrdmark-perf-ui] a retained layer records its batches (UiDraw.Record.cs)

        var gl = Gfx.Ctx;
        if (gl == null)
        {
            // Headless (tests): count the would-be draw, drop the data.
            DrawCalls++;
            _count = 0;
            _slotCount = 0;
            return;
        }
        FlushGpu(gl);
    }

    /// <summary>The GPU half of <see cref="Flush"/>: draw the queued instances with the bound slots (also a retained layer's replay).</summary>
    private static unsafe void FlushGpu(GfxContext gl)
    {
        EnsureGl();
        var shader = _shader!;
        shader.Use();
        shader.SetUniform("u_viewport", new System.Numerics.Vector2(_viewW, _viewH));
        shader.SetUniform("u_textGamma", TextGamma);   // [malleus-kernel]
        // [webgpu] edges exactly on pixel centres resolve as on GL (RasterNudge): such a corner moves up and the vertex stage
        // evaluates every varying at the moved corner, so the pixels keep their values (GL: the uniform stays 0, no-op)
        if (Gfx.IsRhi)
            shader.SetUniform("u_nudge", BdvEngine.RasterNudge.Logical(_viewH));
        for (int s = 0; s < _slotCount; s++)
        {
            ref var t = ref _slots[s];
            if (t.Tex != null)
                t.Tex.Activate(s);
            else if (t.Page != null)
                t.Page.Bind(s);
            else if (t.Font != null)
                t.Font.BindAtlas(s);
            else
            {
                gl.ActiveTexture(TextureUnit.Texture0 + s);
                gl.BindTexture(TextureTarget.Texture2D, t.Raw);
            }
        }
        // Unused units get a 1×1 white texture: an "unloadable" leftover from another pass bound
        // to a sampler the shader declares makes some drivers warn (and validate) every draw.
        for (int s = _slotCount; s < MaxSlots; s++)
        {
            gl.ActiveTexture(TextureUnit.Texture0 + s);
            gl.BindTexture(TextureTarget.Texture2D, _white);
        }
        gl.ActiveTexture(TextureUnit.Texture0);

        bool depth = gl.IsEnabled(EnableCap.DepthTest);
        bool cull = gl.IsEnabled(EnableCap.CullFace);
        if (depth)
            gl.Disable(EnableCap.DepthTest);
        if (cull)
            gl.Disable(EnableCap.CullFace);
        gl.Enable(EnableCap.Blend);
        switch (_blend)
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

        var stream = _streams!.Next();
        gl.BindVertexArray(stream.Vao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, stream.Vbo);
        fixed (Instance* p = _buf)
            gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(_count * InstanceSize), p, BufferUsageARB.StreamDraw);
        gl.DrawArraysInstanced(PrimitiveType.TriangleStrip, 0, 4, (uint)_count);
        GLStats.IncDrawCalls(_count * 4);
        DrawCalls++;
        gl.BindVertexArray(0);

        gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        if (depth)
            gl.Enable(EnableCap.DepthTest);
        if (cull)
            gl.Enable(EnableCap.CullFace);

        _count = 0;
        _slotCount = 0;
    }

    /// <summary>Discard anything queued without drawing (headless tests between scenarios).</summary>
    public static void Clear()
    {
        _count = 0;
        _slotCount = 0;
        ResetStacks();
    }

    private static unsafe void EnsureGl()
    {
        if (_glReady)
            return;
        _glReady = true;
        var gl = Gfx.Ctx;
        _shader = new UiShader();
        _streams = new StreamSlots<Stream>(CreateStream, st => st.Vbo);
        _streams.Next();
        _white = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, _white);
        Span<byte> px = stackalloc byte[] { 255, 255, 255, 255 };
        fixed (byte* p = px)
            gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, 1, 1, 0, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        _shader.Use();
        for (int s = 0; s < MaxSlots; s++)
            _shader.SetUniform("u_t" + s, s);
    }

    private static unsafe Stream CreateStream()
    {
        var gl = Gfx.Ctx;
        var st = new Stream { Vao = gl.GenVertexArray(), Vbo = gl.GenBuffer() };
        gl.BindVertexArray(st.Vao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, st.Vbo);
        uint stride = InstanceSize;
        int off = 0;
        for (uint loc = 0; loc < 13; loc++)   // [malleus-hud] 13: the elliptical corners' vertical radii
        {
            gl.EnableVertexAttribArray(loc);
            bool isColor = loc is 2 or 3 or 4 or 5;
            if (isColor)
            {
                gl.VertexAttribPointer(loc, 4, VertexAttribPointerType.UnsignedByte, true, stride, (void*)off);
                off += 4;
            }
            else
            {
                gl.VertexAttribPointer(loc, 4, VertexAttribPointerType.Float, false, stride, (void*)off);
                off += 16;
            }
            gl.VertexAttribDivisor(loc, 1);
        }
        gl.BindVertexArray(0);
        return st;
    }

    private sealed class UiShader : Shader
    {
        public UiShader() : base("ui_sdf") { Load(Vert, Frag); }

        private const string Vert = @"#version 410 core
layout(location=0) in vec4 a_rect;
layout(location=1) in vec4 a_uv;
layout(location=2) in vec4 a_c0;
layout(location=3) in vec4 a_c1;
layout(location=4) in vec4 a_c2;
layout(location=5) in vec4 a_c3;
layout(location=6) in vec4 a_radii;
layout(location=7) in vec4 a_p;
layout(location=8) in vec4 a_q;
layout(location=9) in vec4 a_s;
layout(location=10) in vec4 a_clip;
layout(location=11) in vec4 a_mode;
layout(location=12) in vec4 a_ry;   // [malleus-hud] elliptical corners: vertical radii (0 = circular)
uniform vec2 u_viewport;
uniform vec2 u_nudge;   // [webgpu] RasterNudge.Logical: (move, physical px per unit); 0 on GL
out vec4 v_localuv;
out vec4 v_possize;
flat out vec4 v_c0; flat out vec4 v_c1; flat out vec4 v_c2; flat out vec4 v_c3;
flat out vec4 v_radii; flat out vec4 v_p; flat out vec4 v_q; flat out vec4 v_s;
flat out vec4 v_clip; flat out vec4 v_mode; flat out vec4 v_ry;
void main(){
    vec2 corner = vec2(float(gl_VertexID & 1), float((gl_VertexID >> 1) & 1));
    float pad = a_p.z;
    vec2 local = corner * (a_rect.zw + 2.0 * pad) - pad;
    if (u_nudge.x != 0.0 && abs(fract((a_rect.y + local.y) * u_nudge.y) - 0.5) < 1.0 / 256.0) local.y -= u_nudge.x;
    vec2 pos = a_rect.xy + local;
    gl_Position = vec4(pos.x / u_viewport.x * 2.0 - 1.0, 1.0 - pos.y / u_viewport.y * 2.0, 0.0, 1.0);
    vec2 t = local / max(a_rect.zw, vec2(1e-5));
    v_localuv = vec4(local, mix(a_uv.xy, a_uv.zw, t));
    v_possize = vec4(pos, a_rect.zw);
    v_c0 = a_c0; v_c1 = a_c1; v_c2 = a_c2; v_c3 = a_c3;
    v_radii = a_radii; v_p = a_p; v_q = a_q; v_s = a_s; v_clip = a_clip; v_mode = a_mode; v_ry = a_ry;
}";

        private const string Frag = @"#version 410 core
in vec4 v_localuv;
in vec4 v_possize;
flat in vec4 v_c0; flat in vec4 v_c1; flat in vec4 v_c2; flat in vec4 v_c3;
flat in vec4 v_radii; flat in vec4 v_p; flat in vec4 v_q; flat in vec4 v_s;
flat in vec4 v_clip; flat in vec4 v_mode; flat in vec4 v_ry;
uniform float u_textGamma;   // [malleus-kernel] coverage exponent for light text (UiDraw.TextGamma)
uniform sampler2D u_t0; uniform sampler2D u_t1; uniform sampler2D u_t2; uniform sampler2D u_t3;
uniform sampler2D u_t4; uniform sampler2D u_t5; uniform sampler2D u_t6; uniform sampler2D u_t7;
out vec4 o;

vec4 texAt(int s, vec2 uv){
    if (s == 0) return texture(u_t0, uv);
    if (s == 1) return texture(u_t1, uv);
    if (s == 2) return texture(u_t2, uv);
    if (s == 3) return texture(u_t3, uv);
    if (s == 4) return texture(u_t4, uv);
    if (s == 5) return texture(u_t5, uv);
    if (s == 6) return texture(u_t6, uv);
    return texture(u_t7, uv);
}
vec4 pm(vec4 c){ return vec4(c.rgb * c.a, c.a); }
vec3 toSrgb(vec3 l){ l = clamp(l, 0.0, 1.0); return mix(l * 12.92, 1.055 * pow(l, vec3(1.0 / 2.4)) - 0.055, step(vec3(0.0031308), l)); }
// [malleus-hud] per corner: vertical / horizontal radius (1 = circular), from v_ry at the start of main; radii grown or
// shrunk for spreads and borders keep their corner's aspect
vec4 g_rk = vec4(1.0);
float sdBox(vec2 p, vec2 b, vec4 r){
    float rr = (p.x < 0.0) ? ((p.y < 0.0) ? r.x : r.w) : ((p.y < 0.0) ? r.y : r.z);
    float k = (p.x < 0.0) ? ((p.y < 0.0) ? g_rk.x : g_rk.w) : ((p.y < 0.0) ? g_rk.y : g_rk.z);
    if (k == 1.0 || rr <= 0.0) {
        vec2 q = abs(p) - b + rr;
        return min(max(q.x, q.y), 0.0) + length(max(q, 0.0)) - rr;
    }
    // elliptical corner (CSS border-radius: a / b): the ellipse's distance, approximated by its gradient (exact on the axes)
    vec2 rv = min(vec2(rr, rr * k), b);
    vec2 q = abs(p) - b + rv;
    if (q.x > 0.0 && q.y > 0.0) { float k0 = length(q / rv), k1 = length(q / (rv * rv)); return k0 * (k0 - 1.0) / max(k1, 1e-6); }
    vec2 a = abs(p) - b;
    return min(max(a.x, a.y), 0.0) + length(max(a, 0.0));
}
float cov(float d){ float w = max(fwidth(d), 1e-4); return clamp(0.5 - d / w, 0.0, 1.0); }
float erfa(float x){ float s = sign(x), a = abs(x); float t = 1.0 + (0.278393 + (0.230389 + 0.078108 * (a * a)) * a) * a; t *= t; return s - s / (t * t); }
float blurCov(float d, float blur){
    if (blur < 0.5) return cov(d);
    float sigma = blur * 0.5;
    return 0.5 - 0.5 * erfa(d / (sigma * 1.41421356));
}
float ign(){ return fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715)))); }
vec4 paint(vec2 local, vec2 size){
    int gt = int(v_p.w + 0.01);
    if (gt == 0) return pm(v_c0);
    if (gt >= 3) {
        // [malleus-hud] full CSS gradients from the ramp texture (row v_s.w); stops span [first, last]
        float t; float first, last;
        if (gt == 3) {
            float a = v_q.x; vec2 dir = vec2(sin(a), -cos(a));
            float L = abs(size.x * dir.x) + abs(size.y * dir.y);
            t = dot(local - size * 0.5, dir) / max(L, 1e-4) + 0.5;
            int fl = int(v_q.w + 0.5);
            first = v_q.y; last = v_q.z;
            if ((fl & 2) != 0) { t *= L / max(v_s.y, 1e-4); }     // px stops (in unscaled px)
            if ((fl & 1) != 0) { float per = max(last - first, 1e-5); t = first + mod(t - first, per); }
        } else {
            vec2 c = v_q.xy * size; vec2 d = local - c;
            float shape = fract(v_p.w) * 4.0;
            if (shape > 0.5) {
                float r = shape < 1.5 ? length(v_q.zw * size) : min(v_q.z * size.x, v_q.w * size.y);
                t = length(d) / max(r, 1e-4);
            } else t = length(d / max(v_q.zw * size, vec2(1e-4)));
            first = v_s.y; last = v_mode.w;
        }
        float u = clamp((t - first) / max(last - first, 1e-6), 0.0, 1.0);
        u = (u * 511.0 + 0.5) / 512.0;
        vec4 c = texAt(int(v_mode.y + 0.5), vec2(u, v_s.w));
        c = vec4(c.rgb * v_c1.rgb * v_c1.a, c.a * v_c1.a);   // [malleus-hud] the paint's stop tint (premultiplied)
        c.rgb += (ign() - 0.5) / 255.0 * v_s.z * c.a;
        return c;
    }
    float t;
    if (gt == 1) {
        float a = v_q.x; vec2 dir = vec2(sin(a), -cos(a));
        float L = abs(size.x * dir.x) + abs(size.y * dir.y);
        t = dot(local - size * 0.5, dir) / max(L, 1e-4) + 0.5;
    } else {
        vec2 uv = local / max(size, vec2(1e-4));
        t = length((uv - v_q.xy) / max(v_q.zw, vec2(1e-4)));
    }
    t = clamp(t, 0.0, 1.0);
    float m = v_s.y;
    vec4 c;
    if (m > 0.0 && m < 1.0) c = t < m ? mix(pm(v_c0), pm(v_c3), t / m) : mix(pm(v_c3), pm(v_c1), (t - m) / (1.0 - m));
    else c = mix(pm(v_c0), pm(v_c1), t);
    c.rgb += (ign() - 0.5) / 255.0 * v_s.z * c.a;
    return c;
}
void main(){
    vec2 pos = v_possize.xy;
    g_rk = vec4(v_ry.x > 0.0 ? v_ry.x / max(v_radii.x, 1e-4) : 1.0, v_ry.y > 0.0 ? v_ry.y / max(v_radii.y, 1e-4) : 1.0,
                v_ry.z > 0.0 ? v_ry.z / max(v_radii.z, 1e-4) : 1.0, v_ry.w > 0.0 ? v_ry.w / max(v_radii.w, 1e-4) : 1.0);   // [malleus-hud]
    // [wave 3] the clip test discards at the END: a fragment discarded before the texture lookups / fwidth() below leaves its
    // 2x2 neighbours with undefined derivatives on Apple's GL (a textured edge next to a clip rect lost its last row there;
    // WebGPU demotes discarded fragments to helpers, so derivatives stay defined — this makes GL do the same)
    bool clipped = pos.x < v_clip.x || pos.y < v_clip.y || pos.x > v_clip.z || pos.y > v_clip.w;
    int kind = int(v_mode.x + 0.5);
    vec2 size = v_possize.zw;
    vec2 local = v_localuv.xy;
    vec2 p = local - size * 0.5;
    vec4 col;
    if (kind == 0) {
        if (v_s.x != 0.0) { float c = cos(v_s.x), s = sin(v_s.x); p = vec2(c * p.x + s * p.y, -s * p.x + c * p.y); }
        float d = sdBox(p, size * 0.5, v_radii);
        vec4 fill = paint(local, size);
        float bw = v_p.x;
        if (bw > 0.0) {
            float inner = cov(d + bw);
            vec4 bcol = pm(v_c2);
            if (v_p.y > 0.5) {
                // [malleus-hud] dashed / dotted: along the nearer side; each side starts and ends on a dash (Chrome fits the gap)
                vec2 hs = size * 0.5;
                float ex = hs.x - abs(p.x), ey = hs.y - abs(p.y);
                bool horiz = ey < ex;
                float L = horiz ? size.x : size.y, t = horiz ? p.x + hs.x : p.y + hs.y, across = horiz ? ey : ex;
                bool dotted = v_p.y > 1.5;
                float dash = dotted ? bw : bw * 3.0;
                float n = max(1.0, floor((L + dash) / (2.0 * dash) + 0.5));
                float gap = n > 1.0 ? (L - n * dash) / (n - 1.0) : 0.0;
                float u = mod(t, dash + gap);
                float on = dotted ? clamp(bw * 0.5 - length(vec2(u - bw * 0.5, across - bw * 0.5)) + 0.5, 0.0, 1.0)
                                  : clamp(dash - u + 0.5, 0.0, 1.0) * clamp(u + 0.5, 0.0, 1.0);
                bcol = mix(fill, bcol, on);
            }
            fill = mix(bcol, fill, inner);
        }
        col = fill * cov(d);
    } else if (kind == 1) {
        float d = sdBox(p, size * 0.5, v_radii);
        float a = blurCov(d, v_p.x);
        if (v_p.y > 0.5) {
            vec2 pe = p + v_q.xy;
            float sp = v_q.z;
            vec2 he = size * 0.5 - sp;
            float de = sdBox(pe, max(he, vec2(0.0)), max(v_radii - sp, vec4(0.0)));
            a *= 1.0 - cov(de);
        }
        col = pm(v_c0) * a;
    } else if (kind == 2) {
        float d = sdBox(p, size * 0.5, v_radii);
        vec2 ph = p - v_q.xy;
        float sp = v_q.z;
        float dh = sdBox(ph, max(size * 0.5 - sp, vec2(0.0)), max(v_radii - sp, vec4(0.0)));
        float a = 1.0 - blurCov(dh, v_p.x);
        col = pm(v_c0) * a * cov(d);
    } else if (kind == 3) {
        vec4 t = texAt(int(v_mode.y + 0.5), v_localuv.zw);
        if (v_p.y > 0.5) t.rgb = toSrgb(t.rgb);
        if (v_q.x < 0.5) t.rgb *= t.a;   // [wyrdmark-perf-ui] q.x 1 = a premultiplied source (a retained layer drawn in the batch)
        if (v_p.x > 0.5) { float g = dot(t.rgb, vec3(0.299, 0.587, 0.114)); t.rgb = vec3(g) * 0.85; }
        col = vec4(t.rgb * v_c0.rgb, t.a) * v_c0.a;
        col += pm(v_c1) * t.a * v_c0.a;
        if (v_radii.x + v_radii.y + v_radii.z + v_radii.w > 0.0) col *= cov(sdBox(p, size * 0.5, v_radii));
    } else if (kind == 4 && v_mode.z > 2.5) {
        // [malleus-fonts] exact-size outline mask (R8), 1:1 on device pixels; Skia's luminance pre-blend for the text colour
        // from the table in the page's first rows (level v_p.w, 0 = the raw coverage)
        int ts = int(v_mode.y + 0.5);
        float a = texAt(ts, v_localuv.zw).r;
        if (v_p.w > 0.5) a = texAt(ts, vec2((a * 255.0 + 0.5) * v_p.x, (v_p.w - 0.5) * v_p.y)).r;
        col = pm(v_c0) * a;
    } else if (kind == 4 && v_mode.z > 1.5) {
        // coverage atlas (BMFont / pre-rendered / pixel fonts): ink in alpha, the texel colour tints it
        // (white texels = plain coverage; pre-rendered browser atlases keep their edge weighting)
        vec4 t = texAt(int(v_mode.y + 0.5), v_localuv.zw);
        // [malleus-kernel] the browser's text contrast: Skia raises the coverage of LIGHT text drawn on a page (its luminance
        // preblend); the atlases hold the mask of white text on transparent, so light text came out thinner than in Chrome
        t.a = pow(t.a, mix(1.0, u_textGamma, clamp(dot(v_c0.rgb, vec3(0.2126, 0.7152, 0.0722)), 0.0, 1.0)));
        t.rgb *= t.a;
        col = vec4(t.rgb * v_c0.rgb, t.a) * v_c0.a;
    } else if (kind == 4) {
        vec4 gt = texAt(int(v_mode.y + 0.5), v_localuv.zw);
        float dist = v_mode.z > 0.5 ? max(min(gt.r, gt.g), min(max(gt.r, gt.g), gt.b)) : gt.r;
        float edge = 0.5 - v_p.w;
        float soft = v_p.y;
        float ow = v_p.x;
        float fillA, outA;
        if (soft > 0.0) {
            fillA = smoothstep(edge - ow - soft, edge - ow + soft, dist);
            col = pm(v_c0) * fillA;
        } else {
            float w = max(fwidth(dist), 1e-4);
            fillA = clamp((dist - edge) / w + 0.5, 0.0, 1.0);
            if (ow > 0.0) {
                outA = clamp((dist - (edge - ow)) / w + 0.5, 0.0, 1.0);
                col = mix(pm(v_c1), pm(v_c0), fillA) * outA;
            } else col = pm(v_c0) * fillA;
        }
    } else if (kind == 6) {
        // [malleus-hud] stroked arc with round caps: 0 = 12 o'clock, clockwise
        float R = v_q.z, hw = v_p.x * 0.5, sw = v_q.y;
        float th = atan(p.x, -p.y); if (th < 0.0) th += 6.28318530718;
        float ph = mod(th - v_q.x + 12.5663706144, 6.28318530718);
        float d;
        if (sw >= 6.2831 || ph <= sw) d = abs(length(p) - R) - hw;
        else if (v_p.w > 0.5) {
            vec2 c0 = R * vec2(sin(v_q.x), -cos(v_q.x)), c1 = R * vec2(sin(v_q.x + sw), -cos(v_q.x + sw));
            d = min(length(p - c0), length(p - c1)) - hw;
        } else {
            // [wyrdmark-fp-ui] butt caps: past the sweep, the distance to the nearer end ray (half-line from the centre) — a continuous
            // field; the old flat 1e4 made fwidth huge along the end rays: half-covered lines from the centre out to the quad's edge
            vec2 e0 = vec2(sin(v_q.x), -cos(v_q.x)), e1 = vec2(sin(v_q.x + sw), -cos(v_q.x + sw));
            float r0 = dot(p, e0) < 0.0 ? length(p) : abs(e0.x * p.y - e0.y * p.x);
            float r1 = dot(p, e1) < 0.0 ? length(p) : abs(e1.x * p.y - e1.y * p.x);
            d = max(abs(length(p) - R) - hw, min(r0, r1));
        }
        col = pm(v_c0) * blurCov(d, v_p.y);
    } else {
        float d = sdBox(p, size * 0.5, v_radii);
        if (v_q.z > 0.0) d = max(d, v_q.z - length(p));
        float sweep = v_q.y;
        if (sweep < 6.2831) {
            float a0 = v_q.x, a1 = v_q.x + sweep;
            vec2 s0 = vec2(sin(a0), -cos(a0));
            vec2 s1 = vec2(sin(a1), -cos(a1));
            float dS = s0.x * p.y - s0.y * p.x;
            float dE = -(s1.x * p.y - s1.y * p.x);
            float da = sweep <= 3.14159265 ? -min(dS, dE) : -max(dS, dE);
            d = max(d, da);
        }
        col = pm(v_c0) * cov(d);
    }
    if (clipped) discard;
    o = col;
}";
    }
}

/// <summary>One quad of a nine-slice: destination rect + source UVs.</summary>
public readonly struct NineSliceQuad
{
    public readonly UiRect Dest;
    public readonly UvRect Uv;
    public NineSliceQuad(UiRect dest, UvRect uv)
    {
        Dest = dest;
        Uv = uv;
    }
}

/// <summary>Pure nine-slice geometry (no GL) so it can be tested headless.</summary>
public static class NineSlice
{
    /// <summary>Fill <paramref name="output"/> (≥9 long) with the slices for drawing a
    /// texW×texH texture region <paramref name="source"/> into <paramref name="dest"/>.
    /// Corners keep <c>slice × scale</c> size (shrunk proportionally only when the destination is
    /// smaller than both corners together). Returns the quad count.</summary>
    public static int Compute(in UiRect dest, int texW, int texH, UvRect source, Insets slice, float scale,
                              bool drawCenter, Span<NineSliceQuad> output)
    {
        float srcX = source.U0 * texW, srcY = source.V0 * texH;
        float srcW = (source.U1 - source.U0) * texW, srcH = (source.V1 - source.V0) * texH;
        float l = MathF.Min(slice.Left, MathF.Abs(srcW) * 0.5f), r = MathF.Min(slice.Right, MathF.Abs(srcW) * 0.5f);
        float t = MathF.Min(slice.Top, MathF.Abs(srcH) * 0.5f), b = MathF.Min(slice.Bottom, MathF.Abs(srcH) * 0.5f);

        float dl = l * scale, dr = r * scale, dt = t * scale, db = b * scale;
        if (dl + dr > dest.W && dl + dr > 0)
        {
            float k = dest.W / (dl + dr);
            dl *= k;
            dr *= k;
        }
        if (dt + db > dest.H && dt + db > 0)
        {
            float k = dest.H / (dt + db);
            dt *= k;
            db *= k;
        }

        float u0 = srcX / texW, u1 = (srcX + l) / texW, u2 = (srcX + srcW - r) / texW, u3 = (srcX + srcW) / texW;
        float v0 = srcY / texH, v1 = (srcY + t) / texH, v2 = (srcY + srcH - b) / texH, v3 = (srcY + srcH) / texH;
        float x0 = dest.X, x1 = dest.X + dl, x2 = dest.Right - dr, x3 = dest.Right;
        float y0 = dest.Y, y1 = dest.Y + dt, y2 = dest.Bottom - db, y3 = dest.Bottom;

        int n = 0;
        Add(ref n, output, x0, y0, x1, y1, u0, v0, u1, v1);
        Add(ref n, output, x1, y0, x2, y1, u1, v0, u2, v1);
        Add(ref n, output, x2, y0, x3, y1, u2, v0, u3, v1);
        Add(ref n, output, x0, y1, x1, y2, u0, v1, u1, v2);
        if (drawCenter)
            Add(ref n, output, x1, y1, x2, y2, u1, v1, u2, v2);
        Add(ref n, output, x2, y1, x3, y2, u2, v1, u3, v2);
        Add(ref n, output, x0, y2, x1, y3, u0, v2, u1, v3);
        Add(ref n, output, x1, y2, x2, y3, u1, v2, u2, v3);
        Add(ref n, output, x2, y2, x3, y3, u2, v2, u3, v3);
        return n;
    }

    private static void Add(ref int n, Span<NineSliceQuad> o, float xa, float ya, float xb, float yb,
                            float ua, float va, float ub, float vb)
    {
        if (xb - xa <= 0.001f || yb - ya <= 0.001f)
            return;
        o[n++] = new NineSliceQuad(new UiRect(xa, ya, xb - xa, yb - ya), new UvRect(ua, va, ub, vb));
    }
}
