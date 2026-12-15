using System.Globalization;

namespace BdvEngine.Gui;

// [wyrdmark-ui] CSS border-image, background-clip and the background-size longhand on layered backgrounds — what the
// WYRDMARK skin (hud/skin.ts: carved-wood frames, item slots, stone frames over a repeating stone background) needs
// (docs/native/hud.md "Borders and backgrounds"; gate: tools/check_css_wm.cs):
//   border-image: <source> <slice>{1,4} [fill] [/ <width>{1,4}] [stretch]   + the -source / -slice / -width / -repeat longhands
//     the image is nine-sliced into the BORDER box: corners from the source's slice px drawn at the border-image widths
//     (default: the border widths), edges stretched along one axis, the centre only with `fill`; it replaces the border's
//     own style (a transparent `border: 24px solid transparent` keeps taking room as in the browser).
//   background-clip: border-box | padding-box | content-box   (the colour and every background layer)
//   background-size: <x> [<y>]   on layers that do not set their own size (the shorthand's `/ size` wins)

public sealed partial class UiFx
{
    /// <summary>[wyrdmark-ui] <c>border-image-source</c>: a texture name (<c>url(name)</c>), "" = none.</summary>
    public string? BorderImage;
    /// <summary>[wyrdmark-ui] <c>border-image-slice</c> in source pixels (top right bottom left).</summary>
    public Insets? BorderImageSlice;
    /// <summary>[wyrdmark-ui] <c>border-image-slice … fill</c>: the centre slice is drawn too.</summary>
    public bool? BorderImageFill;
    /// <summary>[wyrdmark-ui] <c>border-image-width</c> in px (NaN on a side = that side's border width).</summary>
    public Insets? BorderImageWidth;
    /// <summary>[wyrdmark-ui] <c>background-clip</c>: 0 border-box, 1 padding-box, 2 content-box.</summary>
    public byte? BgClip;
    /// <summary>[wyrdmark-ui] the <c>background-size</c> longhand (NaN = auto on that axis).</summary>
    public (float X, bool XPct, float Y, bool YPct)? BgSize;
    /// <summary>[wyrdmark-ui] <c>flex-direction: row-reverse | column-reverse</c> (the direction itself is <see cref="UiStyle.Layout"/>).</summary>
    public bool? FlexReverse;
    /// <summary>[wyrdmark-ui] An explicit <c>flex-direction</c> (1 row, 2 column): it outlives a later rule's bare <c>display: flex</c>
    /// (whose implied row is only a default), as in CSS where the two are separate properties.</summary>
    public byte? FlexDir;

    internal void MergeWm(UiFx o)
    {
        FlexReverse = o.FlexReverse ?? FlexReverse;
        FlexDir = o.FlexDir ?? FlexDir;
        BorderImage = o.BorderImage ?? BorderImage;
        BorderImageSlice = o.BorderImageSlice ?? BorderImageSlice;
        BorderImageFill = o.BorderImageFill ?? BorderImageFill;
        BorderImageWidth = o.BorderImageWidth ?? BorderImageWidth;
        BgClip = o.BgClip ?? BgClip;
        BgSize = o.BgSize ?? BgSize;
    }
}

public sealed partial class ComputedFx
{
    /// <summary>[wyrdmark-ui] Computed <c>border-image-source</c> (null = none).</summary>
    public string? BorderImage;
    public Insets BorderImageSlice;
    public bool BorderImageFill;
    /// <summary>[wyrdmark-ui] NaN on a side = the border width of that side.</summary>
    public Insets BorderImageWidth = new(float.NaN, float.NaN, float.NaN, float.NaN);
    public byte BgClip;
    public (float X, bool XPct, float Y, bool YPct)? BgSize;
    /// <summary>[wyrdmark-ui] Items run from the main-end edge (row-reverse: right to left; column-reverse: bottom up).</summary>
    public bool FlexReverse;
    /// <summary>[wyrdmark-ui] The cascaded explicit flex-direction (0 none, 1 row, 2 column).</summary>
    public byte FlexDir;
    private string? _biName; private Texture? _biTex;
    /// <summary>[wyrdmark-ui] The border image (resolved lazily: textures may be registered after the sheet is parsed).</summary>
    public Texture? BorderImageTexture
    {
        get
        {
            if (string.IsNullOrEmpty(BorderImage))
                return null;
            if (!ReferenceEquals(_biName, BorderImage) || _biTex == null)
            {
                _biName = BorderImage;
                _biTex = UiLoader.ResolveTexture(BorderImage);
            }
            return _biTex;
        }
    }

    internal void ResetWm()
    {
        BorderImage = null;
        BorderImageSlice = default;
        BorderImageFill = false;
        BorderImageWidth = new(float.NaN, float.NaN, float.NaN, float.NaN);
        BgClip = 0;
        BgSize = null;
        FlexReverse = false;
        FlexDir = 0;
    }
    internal void ApplyWm(UiFx s)
    {
        if (s.BorderImage != null)
            BorderImage = s.BorderImage.Length == 0 ? null : s.BorderImage;
        if (s.BorderImageSlice.HasValue)
            BorderImageSlice = s.BorderImageSlice.Value;
        if (s.BorderImageFill.HasValue)
            BorderImageFill = s.BorderImageFill.Value;
        if (s.BorderImageWidth.HasValue)
            BorderImageWidth = s.BorderImageWidth.Value;
        if (s.BgClip.HasValue)
            BgClip = s.BgClip.Value;
        if (s.BgSize.HasValue)
            BgSize = s.BgSize;
        if (s.FlexReverse.HasValue)
            FlexReverse = s.FlexReverse.Value;
        if (s.FlexDir.HasValue)
            FlexDir = s.FlexDir.Value;
    }
}

public static partial class CssParser
{
    /// <summary>[wyrdmark-ui] Split on spaces outside parentheses (for the mask gradient's per-size stop resolution).</summary>
    internal static List<string> SplitSpacesKeepParensPublic(string s) => SplitSpacesKeepParens(s);

    /// <summary>[wyrdmark-ui] border-image*, background-clip, background-size (recorded for layers; the classic image-fit
    /// path still sees background-size). False when <paramref name="prop"/> is not handled here (or must also reach the
    /// classic switch).</summary>
    internal static bool ApplyWm(UiStyle s, string prop, string v, string lv)
    {
        switch (prop)
        {
            case "flex-direction":   // the classic switch still sets the axis
                s.FxSet.FlexReverse = lv.Trim().EndsWith("-reverse", StringComparison.Ordinal);
                s.FxSet.FlexDir = (byte)(lv.Trim().StartsWith("column", StringComparison.Ordinal) ? 2 : 1);
                return false;
            case "flex-flow":        // [wyrdmark-ui] <direction> || <wrap>
                {
                    foreach (var t in SplitSpaces(lv))
                    {
                        if (t is "row" or "row-reverse")
                        {
                            s.Layout = UiLayout.Row;
                            s.FxSet.FlexReverse = t == "row-reverse";
                            s.FxSet.FlexDir = 1;
                        }
                        else if (t is "column" or "column-reverse")
                        {
                            s.Layout = UiLayout.Column;
                            s.FxSet.FlexReverse = t == "column-reverse";
                            s.FxSet.FlexDir = 2;
                        }
                        else if (t is "wrap" or "wrap-reverse")
                            s.FlexWrap = true;
                        else if (t == "nowrap")
                            s.FlexWrap = false;
                    }
                    return true;
                }
            case "border-image":
                {
                    if (lv is "none" or "initial")
                    {
                        s.FxSet.BorderImage = "";
                        return true;
                    }
                    var toks = SplitSpacesKeepParens(v.Replace("/", " / "));
                    int stage = 0;   // 0 slice, 1 width, 2 outset
                    var slice = new List<float>(4);
                    var width = new List<float>(4);
                    bool fill = false;
                    foreach (var t0 in toks)
                    {
                        var t = t0.Trim();
                        if (t.Length == 0)
                            continue;
                        var lt = t.ToLowerInvariant();
                        if (lt.StartsWith("url("))
                        {
                            s.FxSet.BorderImage = UrlArg(t);
                            continue;
                        }
                        if (lt.Contains("gradient("))
                        {
                            Warn("[css] border-image with a gradient source is not supported (ignored)");
                            continue;
                        }
                        if (lt == "/")
                        {
                            stage++;
                            continue;
                        }
                        if (lt == "fill")
                        {
                            fill = true;
                            continue;
                        }
                        if (lt is "stretch" or "repeat" or "round" or "space")
                        {
                            if (lt != "stretch")
                                Warn($"[css] border-image-repeat '{lt}' is drawn as stretch");
                            continue;
                        }
                        if (stage == 0 && TryNumber(lt, out var n))
                            slice.Add(n);
                        else if (stage == 1)
                            width.Add(lt == "auto" ? float.NaN : TryNumber(lt, out var wn) && !lt.EndsWith("px") && !lt.EndsWith('%') ? float.NaN : ParseLength(lt));
                    }
                    if (slice.Count > 0)
                        s.FxSet.BorderImageSlice = Four(slice);
                    s.FxSet.BorderImageFill = fill;
                    s.FxSet.BorderImageWidth = width.Count > 0 ? Four(width) : new Insets(float.NaN, float.NaN, float.NaN, float.NaN);
                    return true;
                }
            case "border-image-source":
                s.FxSet.BorderImage = lv is "none" ? "" : lv.StartsWith("url(") ? UrlArg(v.Trim()) : "";
                return true;
            case "border-image-slice":
                {
                    var nums = new List<float>(4);
                    bool fill = false;
                    foreach (var t in SplitSpacesKeepParens(lv))
                    {
                        if (t == "fill")
                            fill = true;
                        else if (TryNumber(t, out var n))
                            nums.Add(n);
                    }
                    if (nums.Count > 0)
                        s.FxSet.BorderImageSlice = Four(nums);
                    s.FxSet.BorderImageFill = fill;
                    return true;
                }
            case "border-image-width":
                {
                    var w = new List<float>(4);
                    foreach (var t in SplitSpacesKeepParens(lv))
                        w.Add(t == "auto" ? float.NaN : ParseLength(t));
                    if (w.Count > 0)
                        s.FxSet.BorderImageWidth = Four(w);
                    return true;
                }
            case "border-image-repeat":
            case "border-image-outset":
                return true;
            case "background-clip":
            case "-webkit-background-clip":
                s.FxSet.BgClip = lv switch
                {
                    "padding-box" => 1,
                    "content-box" => 2,
                    _ => 0
                };
                return true;
            case "background-size":
                {
                    var p = SplitSpacesKeepParens(lv);
                    if (p.Count > 0 && p[0] is not ("cover" or "contain"))
                    {
                        var (x, xp) = SizeTok(p[0]);
                        var (y, yp) = p.Count > 1 ? SizeTok(p[1]) : (float.NaN, false);
                        s.FxSet.BgSize = (x, xp, y, yp);
                    }
                    return false;   // the classic image path reads it too (image-fit)
                }
        }
        return false;

        static (float, bool) SizeTok(string t) => t == "auto" ? (float.NaN, false) : t.EndsWith('%') ? (ParseFloat(t[..^1]), true) : (ParseLength(t), false);
        static bool TryNumber(string t, out float n)
        {
            var x = t.EndsWith('%') ? t[..^1] : t;
            return float.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out n);
        }
        static Insets Four(List<float> a) => a.Count switch
        {
            1 => new Insets(a[0], a[0], a[0], a[0]),
            2 => new Insets(a[0], a[1], a[0], a[1]),
            3 => new Insets(a[0], a[1], a[2], a[1]),
            _ => new Insets(a[0], a[1], a[2], a[3]),
        };
    }
}

public partial class Box
{
    /// <summary>[wyrdmark-ui] The rect the background paints into (background-clip).</summary>
    private UiRect BgClipRect(in UiRect r)
    {
        var f = Computed.Fx;
        if (f.BgClip == 0)
            return r;
        var bw = SideWidths();
        var inner = new UiRect(r.X + bw.Left, r.Y + bw.Top, MathF.Max(0, r.W - bw.Left - bw.Right), MathF.Max(0, r.H - bw.Top - bw.Bottom));
        if (f.BgClip == 2)
            inner = inner.Inset(Computed.Padding);
        return inner;
    }

    /// <summary>[wyrdmark-ui] Draw the CSS border-image (nine slices of the source into the border box). True when one was drawn
    /// (the box's own border is then not drawn).</summary>
    private bool DrawBorderImage(in UiRect r, float alpha, Color mod)
    {
        var f = Computed.Fx;
        var tex = f.BorderImageTexture;
        if (tex == null || tex.Width <= 0)
            return false;
        var bw = SideWidths();
        var iw = f.BorderImageWidth;
        float wt = float.IsNaN(iw.Top) ? bw.Top : iw.Top, wr = float.IsNaN(iw.Right) ? bw.Right : iw.Right;
        float wb = float.IsNaN(iw.Bottom) ? bw.Bottom : iw.Bottom, wl = float.IsNaN(iw.Left) ? bw.Left : iw.Left;
        // CSS: the widths of two opposite sides are scaled down together when they do not fit
        float k = 1f;
        if (wl + wr > r.W && wl + wr > 0)
            k = MathF.Min(k, r.W / (wl + wr));
        if (wt + wb > r.H && wt + wb > 0)
            k = MathF.Min(k, r.H / (wt + wb));
        wt *= k;
        wr *= k;
        wb *= k;
        wl *= k;
        var sl = f.BorderImageSlice;
        float W = tex.Width, H = tex.Height;
        float st = MathF.Min(sl.Top, H), sr = MathF.Min(sl.Right, W), sb = MathF.Min(sl.Bottom, H), sL = MathF.Min(sl.Left, W);
        var tint = UiColor.MulAlpha(mod, alpha);
        float x0 = r.X, x1 = r.X + wl, x2 = r.Right - wr, x3 = r.Right;
        float y0 = r.Y, y1 = r.Y + wt, y2 = r.Bottom - wb, y3 = r.Bottom;
        float u0 = 0, u1 = sL / W, u2 = 1 - sr / W, u3 = 1;
        float v0 = 0, v1 = st / H, v2 = 1 - sb / H, v3 = 1;
        Piece(tex, x0, y0, x1, y1, u0, v0, u1, v1, tint);
        Piece(tex, x1, y0, x2, y1, u1, v0, u2, v1, tint);
        Piece(tex, x2, y0, x3, y1, u2, v0, u3, v1, tint);
        Piece(tex, x0, y1, x1, y2, u0, v1, u1, v2, tint);
        if (f.BorderImageFill)
            Piece(tex, x1, y1, x2, y2, u1, v1, u2, v2, tint);
        Piece(tex, x2, y1, x3, y2, u2, v1, u3, v2, tint);
        Piece(tex, x0, y2, x1, y3, u0, v2, u1, v3, tint);
        Piece(tex, x1, y2, x2, y3, u1, v2, u2, v3, tint);
        Piece(tex, x2, y2, x3, y3, u2, v2, u3, v3, tint);
        return true;

        static void Piece(Texture t, float ax, float ay, float bx, float by, float u0, float v0, float u1, float v1, Color tint)
        {
            if (bx - ax <= 0.001f || by - ay <= 0.001f || u1 <= u0 || v1 <= v0)
                return;
            UiDraw.Image(t, new UiRect(ax, ay, bx - ax, by - ay), new UvRect(u0, v0, u1, v1), tint);
        }
    }
}
