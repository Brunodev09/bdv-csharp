
namespace BdvEngine.Gui;

// [malleus-glue] CSS list markers, the ::-webkit-scrollbar parts and border-collapse (docs/agents/ui.md "Lists and
// scrollbars"; gate: tools/check_css.cs "lists / ::marker / ::-webkit-scrollbar"). What MALLEUS's TS CSS uses:
//   • list items (ul / ol / li with the browser defaults, list-style: none, li::marker { color; font-weight });
//   • .hud-scroll::-webkit-scrollbar / -thumb next to scrollbar-width / scrollbar-color (Chrome ≥ 121 then ignores them);
//   • table { border-collapse: collapse } (cells with no border-spacing: the Gui's tables-as-grids already are).

/// <summary>[malleus-glue] CSS <c>list-style-type</c> (the predefined counter styles game UIs use).</summary>
public enum ListStyle : byte
{
    None, Disc, Circle, Square, Decimal, DecimalLeadingZero, LowerRoman, UpperRoman, LowerAlpha, UpperAlpha
}

public sealed partial class UiFx
{
    /// <summary>[malleus-glue] <c>list-style-type</c> (inherited).</summary>
    public ListStyle? ListType;
    /// <summary>[malleus-glue] <c>list-style-position: inside</c> (inherited; outside is the default).</summary>
    public bool? ListInside;
    /// <summary>[malleus-glue] <c>border-collapse: collapse</c> (inherited).</summary>
    public bool? BorderCollapse;

    internal void MergeLists(UiFx o)
    {
        ListType = o.ListType ?? ListType;
        ListInside = o.ListInside ?? ListInside;
        BorderCollapse = o.BorderCollapse ?? BorderCollapse;
    }
}

public sealed partial class ComputedFx
{
    /// <summary>[malleus-glue] Computed <c>list-style-type</c> (inherited; initial <c>disc</c>).</summary>
    public ListStyle ListType = ListStyle.Disc;
    /// <summary>[malleus-glue] Computed <c>list-style-position</c> is <c>inside</c>.</summary>
    public bool ListInside;
    /// <summary>[malleus-glue] Computed <c>border-collapse: collapse</c>.</summary>
    public bool BorderCollapse;
    /// <summary>[malleus-glue] The scrollbar thumb's corner radius from <c>::-webkit-scrollbar-thumb</c> (NaN = half the bar).</summary>
    public float SbThumbRadius = float.NaN;
    /// <summary>[malleus-glue] A <c>::-webkit-scrollbar</c>-styled bar: a classic Chrome bar (flush with the box, square track,
    /// no hover tint unless styled).</summary>
    public bool SbWebkit;

    internal void ResetLists(ComputedFx? parent)
    {
        ListType = parent?.ListType ?? ListStyle.Disc;
        ListInside = parent?.ListInside ?? false;
        BorderCollapse = parent?.BorderCollapse ?? false;
        SbThumbRadius = float.NaN;
        SbWebkit = false;
    }
    internal void ApplyLists(UiFx s)
    {
        if (s.ListType.HasValue)
            ListType = s.ListType.Value;
        if (s.ListInside.HasValue)
            ListInside = s.ListInside.Value;
        if (s.BorderCollapse.HasValue)
            BorderCollapse = s.BorderCollapse.Value;
    }
}

public static partial class CssParser
{
    /// <summary>[malleus-glue] <c>list-style-type</c> keywords → <see cref="ListStyle"/> (null = not one).</summary>
    public static ListStyle? ParseListType(string lv) => lv switch
    {
        "none" => ListStyle.None,
        "disc" => ListStyle.Disc,
        "circle" => ListStyle.Circle,
        "square" => ListStyle.Square,
        "decimal" => ListStyle.Decimal,
        "decimal-leading-zero" => ListStyle.DecimalLeadingZero,
        "lower-roman" => ListStyle.LowerRoman,
        "upper-roman" => ListStyle.UpperRoman,
        "lower-alpha" or "lower-latin" => ListStyle.LowerAlpha,
        "upper-alpha" or "upper-latin" => ListStyle.UpperAlpha,
        _ => null,
    };

    /// <summary>[malleus-glue] The list and table properties. False when <paramref name="prop"/> is not one of them.</summary>
    internal static bool ApplyLists(UiStyle s, string prop, string lv)
    {
        switch (prop)
        {
            case "list-style-type":
                if (ParseListType(lv) is { } t)
                    s.FxSet.ListType = t;
                else
                    Warn($"[css] list-style-type '{lv}' not supported (ignored)");
                return true;
            case "list-style-position":
                if (lv == "inside")
                    Warn("[css] list-style-position: inside is not supported (markers stay outside)");
                s.FxSet.ListInside = false;
                return true;
            case "list-style":
                foreach (var part in SplitSpacesKeepParens(lv))
                {
                    if (part == "outside")
                        s.FxSet.ListInside = false;
                    else if (part == "inside")
                    {
                        Warn("[css] list-style-position: inside is not supported (markers stay outside)");
                        s.FxSet.ListInside = false;
                    }
                    else if (ParseListType(part) is { } lt)
                        s.FxSet.ListType = lt;
                    else if (part.StartsWith("url(", StringComparison.Ordinal))
                        Warn("[css] list-style-image is not supported (ignored)");
                    else
                        Warn($"[css] list-style '{part}' not supported (ignored)");
                }
                return true;
            case "border-collapse":
                // the Gui lays tables out as blocks / grids of cells with no border-spacing: what `collapse` gives in the
                // browser for borderless cells (all MALLEUS uses). `separate` + border-spacing has no table model to act on.
                if (lv is not ("collapse" or "separate"))
                {
                    Warn($"[css] border-collapse '{lv}' not supported (ignored)");
                    return true;
                }
                if (lv == "separate")
                    Warn("[css] border-collapse: separate has no effect (the Gui has no border-spacing; cells touch)");
                s.FxSet.BorderCollapse = lv == "collapse";
                return true;
        }
        return false;
    }
}

public partial class Box
{
    // ── [malleus-glue] ::marker and ::-webkit-scrollbar rule lists (filled by EnsureMatches) ──
    private List<UiRule>? _pseudoMarker, _pseudoSb;
    private Box? _marker;
    private long _markerSig = long.MinValue;
    private static readonly System.Text.StringBuilder _markerText = new();

    /// <summary>[malleus-glue] This list item's generated marker box (null when it has none) — gates and tools.</summary>
    public Box? Marker => _marker;

    /// <summary>Route a pseudo-element rule of the scrollbar / marker kinds (EnsureMatches); false = not one of them.</summary>
    private bool RoutePseudoGlue(UiRule r)
    {
        switch (r.Selector.Pseudo)
        {
            case PseudoElement.Marker:
                (_pseudoMarker ??= new()).Insert(0, r);
                return true;
            case PseudoElement.WebkitScrollbar:
            case PseudoElement.WebkitScrollbarThumb:
            case PseudoElement.WebkitScrollbarTrack:
                (_pseudoSb ??= new()).Insert(0, r);
                return true;
        }
        return false;
    }

    /// <summary>Chrome ≥ 121: <c>::-webkit-scrollbar</c> parts style the bar only while <c>scrollbar-width</c> and
    /// <c>scrollbar-color</c> are both <c>auto</c>; then the bar is a classic one — width from <c>::-webkit-scrollbar</c>, track
    /// from its (or <c>-track</c>'s) background, thumb from <c>-thumb</c>'s background and border-radius; an unstyled part is
    /// transparent.</summary>
    private void ApplyWebkitScrollbar(ComputedStyle c, int frame)
    {
        var rules = _pseudoSb;
        if (rules == null || c.ScrollbarWidth >= 0 || c.ScrollbarThumb.HasValue || c.ScrollbarTrack.HasValue)
            return;
        bool any = false;
        Color? thumb = null, track = null;
        float width = -1, radius = float.NaN;
        for (int i = 0; i < rules.Count; i++)
        {
            var r = rules[i];
            if (!Holds(r, frame))
                continue;
            var s = r.Style;
            any = true;
            switch (r.Selector.Pseudo)
            {
                case PseudoElement.WebkitScrollbar:
                    if (s.Width is { Mode: SizeMode.Fixed } w)
                        width = w.Value;
                    if (s.Background is { Kind: not PaintKind.None } tb)
                        track = tb.A;
                    break;
                case PseudoElement.WebkitScrollbarTrack:
                    if (s.Background is { Kind: not PaintKind.None } tk)
                        track = tk.A;
                    break;
                case PseudoElement.WebkitScrollbarThumb:
                    if (s.Background is { Kind: not PaintKind.None } th)
                        thumb = th.A;
                    if (s.Radius is { } rad)
                        radius = rad.TopLeft;
                    break;
            }
        }
        if (!any)
            return;
        // Chrome's default custom-scrollbar width when only the parts are styled: 15 px (the classic bar)
        c.ScrollbarWidth = width >= 0 ? width : 15;
        c.ScrollbarThumb = thumb ?? new Color(0, 0, 0, 0);
        c.ScrollbarTrack = track ?? new Color(0, 0, 0, 0);
        c.ScrollbarInsetRight = 0;
        c.ScrollbarInsetV = 0;
        if (c.Scrollbar == ScrollbarMode.Overlay)
            c.Scrollbar = ScrollbarMode.Auto;
        c.Fx.SbThumbRadius = radius;
        c.Fx.SbWebkit = true;
    }

    /// <summary>Keep the generated <c>::marker</c> child of a list item (<c>display: list-item</c> with a list-style-type other
    /// than none) in step: Chrome's outside markers — disc / circle / square drawn as shapes sized from the font's ascent
    /// (Chromium list_marker.cc: bullet ⌊(⌊2A/3⌋ + 1) / 2⌋ px, its left 7 px + ⌊2A/3⌋ before the content), counters as text
    /// ("3. ", "iv. ") whose end touches the content's start, on the first line. <c>::marker</c> rules (color, font-*) style
    /// it. Rebuilt only when something it depends on changed (no allocation per frame otherwise).</summary>
    private void UpdateMarker(Context ctx, ComputedStyle c, int frame)
    {
        if (Generated)
            return;
        var type = c.ListItem ? c.Fx.ListType : ListStyle.None;
        if (type == ListStyle.None)
        {
            if (_marker != null)
            {
                _marker.RemoveFromParent();
                _marker = null;
            }
            _markerSig = long.MinValue;
            return;
        }
        // the item's number: list items before it among its siblings (+1)
        int index = 1;
        if (Parent != null)
        {
            var sib = Parent.Children;
            for (int i = 0; i < sib.Count && sib[i] != this; i++)
                if (sib[i] is Box { Generated: false } b)
                {
                    b.EnsureStyle(ctx);
                    if (b.Computed.ListItem && b.Computed.Display != UiDisplay.None)
                        index++;
                }
        }
        int ruleBits = 0;
        var mr = _pseudoMarker;
        if (mr != null)
        for (int i = 0; i < mr.Count && i < 30; i++)
        if (Holds(mr[i], frame))
            ruleBits |= 1 << i;
        long sig;
        unchecked
        {
            sig = (long)type * 1_000_003 + index;
            sig = sig * 31 + ruleBits;
            sig = sig * 31 + MatchStamp;
            sig = sig * 31 + BitConverter.SingleToInt32Bits(c.FontSize);
            sig = sig * 31 + c.FontWeight;
            sig = sig * 31 + (c.Italic ? 1 : 0);
            sig = sig * 31 + (c.FontFamily?.GetHashCode() ?? 0);
            sig = sig * 31 + c.Color.GetHashCode();
            sig = sig * 31 + BitConverter.SingleToInt32Bits(c.LineHeight);
            sig = sig * 31 + BitConverter.SingleToInt32Bits(c.Padding.Left);
            sig = sig * 31 + BitConverter.SingleToInt32Bits(c.Padding.Top);
            sig = sig * 31 + BitConverter.SingleToInt32Bits(c.BorderWidth);
        }
        if (sig == _markerSig && _marker != null && _marker.Parent == this)
            return;
        _markerSig = sig;

        // the marker's own style: the ::marker rules over the item's text properties
        UiStyle? ms = null;
        if (mr != null)
        for (int i = 0; i < mr.Count && i < 30; i++)
        if ((ruleBits & (1 << i)) != 0)
            (ms ??= new UiStyle()).Merge(mr[i].Style);
        float fs = ms?.FontSize ?? c.FontSize;
        int fw = ms?.FontWeight ?? c.FontWeight;
        bool it = ms?.Italic ?? c.Italic;
        string? fam = ms?.FontFamily ?? c.FontFamily;
        var col = ms?.Color ?? c.Color;
        var face = Fonts.Get(fam, fw, it);
        float k = fs / FontFace.BaseSize;
        float asc = face.Ascent * k, desc = -face.Descent * k;
        float lhm = c.LineHeight < 0 ? -c.LineHeight / MathF.Max(1f, c.FontSize) : c.LineHeight;
        float lineH = c.FontSize * (lhm > 0 ? lhm : face.NormalLineHeight);
        float bw = c.BorderWidth;
        float contentLeft = c.Padding.Left - bw, contentTop = c.Padding.Top - bw;   // in the item's padding box (absolute origin)
        float textTop = contentTop + (lineH - (asc + desc)) * 0.5f;

        var st = new UiStyle { Absolute = true };
        if (type is ListStyle.Disc or ListStyle.Circle or ListStyle.Square)
        {
            int A = (int)MathF.Round(asc);
            int off = A * 2 / 3, bullet = (off + 1) / 2;
            float x = contentLeft - off - 7, y = textTop + 3 * (A - off) / 2;
            st.Left = Sizing.Fixed(x);
            st.Top = Sizing.Fixed(y);
            st.Width = Sizing.Fixed(bullet);
            st.Height = Sizing.Fixed(bullet);
            if (type == ListStyle.Circle)
            {
                st.BorderWidth = 1;
                st.BorderColor = col;
                st.Background = Paint.None;
                st.Radius = new CornerRadii(bullet * 0.5f);
            }
            else
            {
                st.Background = col;
                st.Radius = new CornerRadii(type == ListStyle.Disc ? bullet * 0.5f : 0);
            }
            st.Opacity = ms?.Opacity;
            EnsureMarkerBox(st, null);
        }
        else
        {
            _markerText.Clear();
            AppendCounter(_markerText, type, index);
            _markerText.Append(". ");
            string text = _markerText.ToString();
            if (ms != null)
                st.Merge(ms);
            st.Absolute = true;
            st.TextWrap = false;
            st.Color = col;
            st.FontSize = fs;
            st.FontWeight = fw;
            st.Italic = it;
            st.FontFamily = fam;
            var ts = new TextStyle { Font = face, Size = fs, Weight = fw, LetterSpacing = c.LetterSpacing, LineHeight = lhm };
            float w = MathF.Ceiling(TextLayout.Measure(text, ts).W);
            st.Left = Sizing.Fixed(contentLeft - w);
            st.Top = Sizing.Fixed(contentTop);
            st.Width = Sizing.Fixed(w);
            st.Padding = Insets.Zero;
            st.Margin = Insets.Zero;
            EnsureMarkerBox(st, text);
        }
    }

    private void EnsureMarkerBox(UiStyle st, string? text)
    {
        _marker ??= new Box { TagName = "::marker", Generated = true, Pickable = false };
        _marker.Style = st;
        _marker.Text = text;
        if (_marker.Parent != this)
        {
            _marker.RemoveFromParent();
            Add(_marker);
        }
    }

    /// <summary>The counter of a list item as CSS writes it (decimal 7, decimal-leading-zero 07, roman vii / VII, alpha g / G).</summary>
    internal static void AppendCounter(System.Text.StringBuilder sb, ListStyle type, int n)
    {
        switch (type)
        {
            case ListStyle.DecimalLeadingZero:
                if (n is >= 0 and < 10)
                    sb.Append('0');
                sb.Append(n);
                return;
            case ListStyle.LowerRoman:
            case ListStyle.UpperRoman:
                {
                    if (n <= 0 || n >= 4000)
                    {
                        sb.Append(n);
                        return;
                    }
                    ReadOnlySpan<int> v = stackalloc int[] { 1000, 900, 500, 400, 100, 90, 50, 40, 10, 9, 5, 4, 1 };
                    string[] s = type == ListStyle.LowerRoman ? RomanLower : RomanUpper;
                    for (int i = 0; i < v.Length; i++)
                    while (n >= v[i])
                    {
                        sb.Append(s[i]);
                        n -= v[i];
                    }
                    return;
                }
            case ListStyle.LowerAlpha:
            case ListStyle.UpperAlpha:
                {
                    if (n <= 0)
                    {
                        sb.Append(n);
                        return;
                    }
                    char a = type == ListStyle.LowerAlpha ? 'a' : 'A';
                    Span<char> buf = stackalloc char[8];
                    int len = 0;
                    while (n > 0 && len < 8)
                    {
                        n--;
                        buf[len++] = (char)(a + n % 26);
                        n /= 26;
                    }
                    for (int i = len - 1; i >= 0; i--)
                        sb.Append(buf[i]);
                    return;
                }
            default:
                sb.Append(n);
                return;
        }
    }
    private static readonly string[] RomanLower = { "m", "cm", "d", "cd", "c", "xc", "l", "xl", "x", "ix", "v", "iv", "i" };
    private static readonly string[] RomanUpper = { "M", "CM", "D", "CD", "C", "XC", "L", "XL", "X", "IX", "V", "IV", "I" };
}
