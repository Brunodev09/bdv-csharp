using System.Globalization;
using System.Numerics;

namespace BdvEngine.Gui;

/// <summary>[malleus-hud] One background layer of a CSS <c>background</c> list: a gradient / colour, or an image with its
/// <c>background-position</c>, <c>background-size</c> and <c>background-repeat</c>.</summary>
public sealed class UiBgLayer
{
    public Paint Paint;
    /// <summary>A texture name (CSS <c>url(name)</c>; resolved lazily: textures may be registered after the sheet is parsed).</summary>
    public string? ImageName;
    internal Texture? Image;
    public float PosX, PosY; public bool PosXPct = true, PosYPct = true;
    /// <summary>0 auto, 1 contain, 2 cover, 3 explicit (<see cref="SizeX"/> / <see cref="SizeY"/>; NaN = auto on that axis).</summary>
    public byte SizeMode;
    public float SizeX = float.NaN, SizeY = float.NaN; public bool SizeXPct, SizeYPct;
    public bool RepeatX = true, RepeatY = true;
    public bool IsImage => ImageName != null;
    /// <summary>[wyrdmark-ui] A gradient layer whose stops are lengths (px / calc()): its CSS, resolved per tile size.</summary>
    public string? GradientCss;
    internal Paint SizedPaint; internal int SizedW = -1, SizedH = -1;
    internal Texture? Resolve() => Image ??= UiLoader.ResolveTexture(ImageName);
}

/// <summary>[malleus-hud] One transform function (CSS order): translate (px + % of the box), scale (x, y), rotate (deg).</summary>
public struct TransformOp
{
    /// <summary>0 translate, 1 scale, 2 rotate.</summary>
    public byte Kind;
    public float X, Y, Px, Py;   // translate: X/Y px, Px/Py percent of the box; scale: X, Y; rotate: X degrees
    public static TransformOp Identity(byte kind) => kind == 1 ? new TransformOp { Kind = 1, X = 1, Y = 1 } : new TransformOp { Kind = kind };
    public static TransformOp Lerp(in TransformOp a, in TransformOp b, float t) => new()
    {
        Kind = a.Kind,
        X = a.X + (b.X - a.X) * t,
        Y = a.Y + (b.Y - a.Y) * t,
        Px = a.Px + (b.Px - a.Px) * t,
        Py = a.Py + (b.Py - a.Py) * t,
    };
}

/// <summary>[malleus-hud] A CSS easing function.</summary>
public readonly struct UiEasing
{
    public readonly float X1, Y1, X2, Y2; public readonly byte Steps; public readonly bool Linear;
    public UiEasing(float x1, float y1, float x2, float y2)
    {
        X1 = x1;
        Y1 = y1;
        X2 = x2;
        Y2 = y2;
        Steps = 0;
        Linear = false;
    }
    private UiEasing(bool linear)
    {
        X1 = Y1 = X2 = Y2 = 0;
        Steps = 0;
        Linear = linear;
    }
    public static readonly UiEasing Ease = new(0.25f, 0.1f, 0.25f, 1f), EaseIn = new(0.42f, 0, 1, 1), EaseOut = new(0, 0, 0.58f, 1), EaseInOut = new(0.42f, 0, 0.58f, 1);
    public static readonly UiEasing LinearE = new(true);
    public static bool TryParse(string s, out UiEasing e)
    {
        switch (s)
        {
            case "ease":
                e = Ease;
                return true;
            case "ease-in":
                e = EaseIn;
                return true;
            case "ease-out":
                e = EaseOut;
                return true;
            case "ease-in-out":
                e = EaseInOut;
                return true;
            case "linear":
                e = LinearE;
                return true;
        }
        if (s.StartsWith("cubic-bezier("))
        {
            var a = s[13..^1].Split(',');
            if (a.Length == 4)
            {
                e = new UiEasing(F(a[0]), F(a[1]), F(a[2]), F(a[3]));
                return true;
            }
        }
        e = Ease;
        return false;
        static float F(string x) => float.Parse(x.Trim(), CultureInfo.InvariantCulture);
    }
    /// <summary>y at progress x (0..1): the cubic Bézier solved for t by Newton / bisection.</summary>
    public float At(float x)
    {
        if (x <= 0)
            return 0;
        if (x >= 1)
            return 1;
        if (Linear)
            return x;
        float t = x;
        for (int i = 0; i < 8; i++)
        {
            float cx = Bez(t, X1, X2) - x;
            float dx = BezD(t, X1, X2);
            if (MathF.Abs(cx) < 1e-5f)
                break;
            if (MathF.Abs(dx) < 1e-6f)
                break;
            t -= cx / dx;
        }
        if (t < 0 || t > 1 || MathF.Abs(Bez(t, X1, X2) - x) > 1e-3f)
        {
            float lo = 0, hi = 1;
            t = x;
            for (int i = 0; i < 24; i++)
            {
                float v = Bez(t, X1, X2);
                if (v < x)
                    lo = t;
                else
                    hi = t;
                t = (lo + hi) * 0.5f;
            }
        }
        return Bez(t, Y1, Y2);
    }
    private static float Bez(float t, float p1, float p2)
    {
        float u = 1 - t;
        return 3 * u * u * t * p1 + 3 * u * t * t * p2 + t * t * t;
    }
    private static float BezD(float t, float p1, float p2)
    {
        float u = 1 - t;
        return 3 * u * u * p1 + 6 * u * t * (p2 - p1) + 3 * t * t * (1 - p2);
    }
}

/// <summary>[malleus-hud] Transitioned property groups (CSS <c>transition-property</c> names map onto these).</summary>
[Flags]
public enum UiTrProp : ushort
{
    None = 0, Opacity = 1, Transform = 2, Background = 4, Border = 8, Text = 16, Shadow = 32, Filter = 64, Mask = 128, Tint = 256,
    All = 0x1FF,
}

/// <summary>[malleus-hud] One entry of a CSS <c>transition</c> list.</summary>
public readonly record struct UiTransition(UiTrProp Props, float Duration, float Delay, UiEasing Easing);

/// <summary>[malleus-hud] A CSS <c>animation</c>: a <c>@keyframes</c> name, timing, iterations, direction and fill.</summary>
public sealed record UiAnimation(string Name, float Duration, float Delay, UiEasing Easing, float Iterations, bool Alternate, bool FillForwards, bool FillBackwards);

/// <summary>[malleus-hud] One side of a border (CSS <c>border-top</c> …): its width and colour (NaN / null = the box's
/// uniform border-width / border-color).</summary>
public readonly record struct BorderSide(float Width, Color? Color);

/// <summary>[malleus-hud] The browser-parity properties of a <see cref="UiStyle"/> (every field optional, like the rest).</summary>
public sealed partial class UiFx
{
    public UiBgLayer[]? BgLayers;
    /// <summary>CSS source of <c>filter</c> / <c>backdrop-filter</c> ("" = none).</summary>
    public string? Filter, Backdrop;
    public string? MaskImage, MaskRepeat;
    public (float X, bool XPct, float Y, bool YPct)? MaskSize, MaskPos;
    public UiBlend? Blend;
    /// <summary>The transform list (an empty array = <c>none</c>).</summary>
    public TransformOp[]? Ops;
    /// <summary>CSS <c>transform-origin</c> (percent of the box when the flag is set).</summary>
    public (float X, bool XPct, float Y, bool YPct)? Origin;
    public UiTransition[]? Transitions;
    /// <summary>The animation (an empty name = <c>none</c>).</summary>
    public UiAnimation? Animation;
    public float? LetterSpacingEm;
    /// <summary>Generated content (<c>::before</c> / <c>::after</c>); null = unset, "none" = none.</summary>
    public string? Content;
    /// <summary>0 none, 1 line-through, 2 underline.</summary>
    public byte? TextDecoration;
    /// <summary>Per-side border widths / colours, top right bottom left (null = unset here).</summary>
    public float? BTW, BRW, BBW, BLW;
    /// <summary>[malleus-hud] border-style of a uniform border: 0 solid, 1 dashed, 2 dotted.</summary>
    public byte? BorderDash;
    /// <summary>[malleus-hud] CSS float: 0 none, 1 left, 2 right (in normal flow).</summary>
    public byte? Float;
    public Color? BTC, BRC, BBC, BLC;
    /// <summary>[malleus-hud] Per-corner radii (<c>border-top-left-radius: x [y]</c> …; X / Y as in <see cref="CornerRadii"/>,
    /// Y 0 = circular), over the <c>border-radius</c> shorthand.</summary>
    public (float X, float Y)? RTL, RTR, RBR, RBL;
    public Sizing[]? RowTemplate;
    /// <summary>Grid placement: (start line 1-based or 0 = auto, span).</summary>
    public (int Start, int Span)? GridRow, GridCol;
    /// <summary><c>repeat(auto-fill, minmax(min, 1fr))</c> columns: the minimum track size (px).</summary>
    public float? AutoFillMin;
    /// <summary>Whitespace collapsing mode for <c>white-space: pre</c> (true keeps newlines).</summary>
    public bool? PreserveNewlines;
    /// <summary>[malleus-hud] CSS <c>visibility: hidden</c> (inherited; a child may be <c>visible</c> again).</summary>
    public bool? Hidden;
    public float? MaxHeightVh;

    public UiFx Clone() => (UiFx)MemberwiseClone();
    public void Merge(UiFx o)
    {
        BgLayers = o.BgLayers ?? BgLayers;
        Filter = o.Filter ?? Filter;
        Backdrop = o.Backdrop ?? Backdrop;
        MaskImage = o.MaskImage ?? MaskImage;
        MaskRepeat = o.MaskRepeat ?? MaskRepeat;
        MaskSize = o.MaskSize ?? MaskSize;
        MaskPos = o.MaskPos ?? MaskPos;
        Blend = o.Blend ?? Blend;
        Ops = o.Ops ?? Ops;
        Origin = o.Origin ?? Origin;
        Transitions = o.Transitions ?? Transitions;
        Animation = o.Animation ?? Animation;
        LetterSpacingEm = o.LetterSpacingEm ?? LetterSpacingEm;
        Content = o.Content ?? Content;
        TextDecoration = o.TextDecoration ?? TextDecoration;
        BTW = o.BTW ?? BTW;
        BRW = o.BRW ?? BRW;
        BBW = o.BBW ?? BBW;
        BLW = o.BLW ?? BLW;
        BorderDash = o.BorderDash ?? BorderDash;
        Float = o.Float ?? Float;
        BTC = o.BTC ?? BTC;
        BRC = o.BRC ?? BRC;
        BBC = o.BBC ?? BBC;
        BLC = o.BLC ?? BLC;
        RTL = o.RTL ?? RTL;
        RTR = o.RTR ?? RTR;
        RBR = o.RBR ?? RBR;
        RBL = o.RBL ?? RBL;
        RowTemplate = o.RowTemplate ?? RowTemplate;
        GridRow = o.GridRow ?? GridRow;
        GridCol = o.GridCol ?? GridCol;
        AutoFillMin = o.AutoFillMin ?? AutoFillMin;
        PreserveNewlines = o.PreserveNewlines ?? PreserveNewlines;
        Hidden = o.Hidden ?? Hidden;
        MergeLists(o);   // [malleus-glue] list-style, border-collapse (CssLists.cs)
        MergeWm(o);   // [wyrdmark-ui] border-image, background-clip, background-size (CssBorderImage.cs)
    }
}

/// <summary>[malleus-hud] The computed browser-parity properties of a box.</summary>
public sealed partial class ComputedFx   // [malleus-glue] partial: CssLists.cs
{
    public UiBgLayer[]? BgLayers;
    public string? FilterCss, BackdropCss;
    public UiFilter? Filter, Backdrop;
    public string? MaskImage, MaskRepeat;
    public (float X, bool XPct, float Y, bool YPct)? MaskSize, MaskPos;
    public UiMask? Mask;
    public UiBlend Blend;
    public TransformOp[]? Ops;
    public (float X, bool XPct, float Y, bool YPct) Origin = (50, true, 50, true);
    public UiTransition[]? Transitions;
    public UiAnimation? Animation;
    public string? Content;
    public byte TextDecoration;
    /// <summary>Per-side border widths / colours as set (NaN / null = the uniform border).</summary>
    public float BTW = float.NaN, BRW = float.NaN, BBW = float.NaN, BLW = float.NaN;
    public byte BorderDash;
    public byte Float;
    public Color? BTC, BRC, BBC, BLC;
    /// <summary>[malleus-hud] Per-corner radius longhands as set (null = the shorthand's corner).</summary>
    public (float X, float Y)? RTL, RTR, RBR, RBL;
    public bool AnyCorner => RTL.HasValue || RTR.HasValue || RBR.HasValue || RBL.HasValue;
    /// <summary>[malleus-hud] <paramref name="r"/> with the corner longhands applied.</summary>
    public CornerRadii Corners(CornerRadii r)
    {
        var tl = RTL ?? (r.TopLeft, r.TopLeftY);
        var tr = RTR ?? (r.TopRight, r.TopRightY);
        var br = RBR ?? (r.BottomRight, r.BottomRightY);
        var bl = RBL ?? (r.BottomLeft, r.BottomLeftY);
        return new CornerRadii(tl.X, tr.X, br.X, bl.X, tl.Y, tr.Y, br.Y, bl.Y);
    }
    public bool AnySide => !float.IsNaN(BTW) || !float.IsNaN(BRW) || !float.IsNaN(BBW) || !float.IsNaN(BLW) || BTC.HasValue || BRC.HasValue || BBC.HasValue || BLC.HasValue;
    public Sizing[]? RowTemplate;
    public (int Start, int Span)? GridRow, GridCol;
    public float AutoFillMin;
    public bool PreserveNewlines;
    /// <summary>[malleus-hud] <c>visibility: hidden</c>: laid out, not painted, not hit (inherited).</summary>
    public bool Hidden;
    private string? _maskKey;

    public void Reset(ComputedFx? parent)
    {
        BgLayers = null;
        FilterCss = null;
        BackdropCss = null;
        MaskImage = null;
        MaskRepeat = null;
        MaskSize = null;
        MaskPos = null;
        Blend = UiBlend.Normal;
        Ops = null;
        Origin = (50, true, 50, true);
        Transitions = null;
        Animation = null;
        Content = null;
        TextDecoration = 0;
        BorderDash = 0;
        Float = 0;
        BTW = BRW = BBW = BLW = float.NaN;
        BTC = BRC = BBC = BLC = null;
        RTL = RTR = RBR = RBL = null;
        RowTemplate = null;
        GridRow = GridCol = null;
        AutoFillMin = 0;
        PreserveNewlines = parent?.PreserveNewlines ?? false;
        Hidden = parent?.Hidden ?? false;
        ResetLists(parent);   // [malleus-glue]
        ResetWm();   // [wyrdmark-ui]
    }
    public void Apply(UiFx s)
    {
        if (s.BgLayers != null)
            BgLayers = s.BgLayers;
        if (s.Filter != null)
            FilterCss = s.Filter;
        if (s.Backdrop != null)
            BackdropCss = s.Backdrop;
        if (s.MaskImage != null)
            MaskImage = s.MaskImage;
        if (s.MaskRepeat != null)
            MaskRepeat = s.MaskRepeat;
        if (s.MaskSize.HasValue)
            MaskSize = s.MaskSize;
        if (s.MaskPos.HasValue)
            MaskPos = s.MaskPos;
        if (s.Blend.HasValue)
            Blend = s.Blend.Value;
        if (s.Ops != null)
            Ops = s.Ops;
        if (s.Origin.HasValue)
            Origin = s.Origin.Value;
        if (s.Transitions != null)
            Transitions = s.Transitions;
        if (s.Animation != null)
            Animation = s.Animation.Name.Length == 0 ? null : s.Animation;
        if (s.Content != null)
            Content = s.Content;
        if (s.TextDecoration.HasValue)
            TextDecoration = s.TextDecoration.Value;
        if (s.BorderDash.HasValue)
            BorderDash = s.BorderDash.Value;
        if (s.Float.HasValue)
            Float = s.Float.Value;
        if (s.BTW.HasValue)
            BTW = s.BTW.Value;
        if (s.BRW.HasValue)
            BRW = s.BRW.Value;
        if (s.BBW.HasValue)
            BBW = s.BBW.Value;
        if (s.BLW.HasValue)
            BLW = s.BLW.Value;
        if (s.BTC.HasValue)
            BTC = s.BTC;
        if (s.BRC.HasValue)
            BRC = s.BRC;
        if (s.BBC.HasValue)
            BBC = s.BBC;
        if (s.BLC.HasValue)
            BLC = s.BLC;
        if (s.RTL.HasValue)
            RTL = s.RTL;
        if (s.RTR.HasValue)
            RTR = s.RTR;
        if (s.RBR.HasValue)
            RBR = s.RBR;
        if (s.RBL.HasValue)
            RBL = s.RBL;
        if (s.RowTemplate != null)
            RowTemplate = s.RowTemplate;
        if (s.GridRow.HasValue)
            GridRow = s.GridRow;
        if (s.GridCol.HasValue)
            GridCol = s.GridCol;
        if (s.AutoFillMin.HasValue)
            AutoFillMin = s.AutoFillMin.Value;
        if (s.PreserveNewlines.HasValue)
            PreserveNewlines = s.PreserveNewlines.Value;
        if (s.Hidden.HasValue)
            Hidden = s.Hidden.Value;
        ApplyLists(s);   // [malleus-glue]
        ApplyWm(s);   // [wyrdmark-ui]
    }
    /// <summary>Resolve the parsed objects after the cascade (cached: the sheets hand out the same strings each frame).</summary>
    public void Finish()
    {
        Filter = FilterCss is { Length: > 0 } f ? UiFilter.Parse(f) : null;
        Backdrop = BackdropCss is { Length: > 0 } b ? UiFilter.Parse(b) : null;
        if (MaskImage is { Length: > 0 } mi && mi != "none")
        {
            // rebuild the mask only when an input changed (no garbage per frame)
            var key = mi;
            if (!ReferenceEquals(key, _maskKey) || Mask == null)
            {
                Mask = UiFx.ParseMaskImage(mi);
                _maskKey = key;
            }
            if (Mask != null)
            {
                if (MaskSize is { } sz)
                {
                    Mask.SizeX = sz.X;
                    Mask.SizePctX = sz.XPct;
                    Mask.SizeY = sz.Y;
                    Mask.SizePctY = sz.YPct;
                }
                else
                {
                    Mask.SizeX = float.NaN;
                    Mask.SizeY = float.NaN;
                }
                if (MaskPos is { } ps)
                {
                    Mask.PosX = ps.X;
                    Mask.PosPctX = ps.XPct;
                    Mask.PosY = ps.Y;
                    Mask.PosPctY = ps.YPct;
                }
                else
                {
                    Mask.PosX = 0;
                    Mask.PosY = 0;
                    Mask.PosPctX = Mask.PosPctY = true;
                }
                var rp = MaskRepeat ?? "repeat";
                Mask.RepeatX = rp is "repeat" or "repeat-x";
                Mask.RepeatY = rp is "repeat" or "repeat-y";
            }
        }
        else
        {
            Mask = null;
            _maskKey = null;
        }
    }
}
