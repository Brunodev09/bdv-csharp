using System.Collections.Generic;

namespace BdvEngine.Gui;

/// <summary>One stylesheet rule: a selector, its declarations, and where it came in the sheet.</summary>
public sealed class UiRule
{
    public Selector Selector
    {
        get;
    }
    /// <summary>Normal declarations.</summary>
    public UiStyle Style
    {
        get;
    }
    /// <summary>Declarations marked <c>!important</c> (null when none).</summary>
    public UiStyle? Important
    {
        get;
    }
    /// <summary>Source order (later wins at equal specificity).</summary>
    public int Order
    {
        get;
    }
    internal UiRule(Selector sel, UiStyle style, UiStyle? important, int order)
    {
        Selector = sel;
        Style = style;
        Important = important;
        Order = order;
    }
    public override string ToString() => Selector.Text;
}

/// <summary>
/// Runtime style sheet. Two halves that coexist:
/// <list type="bullet">
/// <item><b>CSS rules</b> for the styled widgets (<see cref="Box"/> and everything built on it).
/// Selectors: type (<c>Box</c>, <c>UiButton</c>, or a box's <see cref="Box.Tag"/>), <c>.class</c>,
/// <c>#name</c> (<see cref="Element.Name"/>), <c>*</c>, compounds (<c>Box.panel.big</c>), descendant
/// (<c>.panel .title</c>), child (<c>.list &gt; .row</c>), siblings (<c>.a + .b</c>, <c>.a ~ .b</c>), pseudo-classes
/// on any compound (<c>:hover :active :focus :disabled :enabled :selected :drop-ok :drop-bad
/// :first-child :last-child :only-child :empty :nth-child(an+b) :nth-last-child() :not(…)</c>), comma
/// lists, <c>!important</c>.
/// <code>
/// root.Styles.AddCss(@"
///   .panel { background: linear-gradient(180deg,#241b14,#0f0b08); border: 1px solid #6b5230; border-radius: 6px; }
///   .panel:hover .title { color: #fff1cf; }
///   .list > .row:nth-child(odd) { background: #ffffff08; }
/// ");
/// root.Styles.LoadCss("ui/theme.css", watch: true);   // edits apply live
/// </code></item>
/// <item><b>JSON node classes</b> (<see cref="Classes"/>) — the original USS-lite mechanism for
/// <see cref="UiLoader"/>: a class name maps to a <see cref="UiNode"/> whose set properties fill in
/// whatever the node leaves unset.</item>
/// </list>
/// <para><b>Cascade.</b> By default the sheet keeps the toolkit's original precedence (widget default
/// &lt; rules by specificity — type &lt; class (in the element's class order) &lt; #name — &lt; inline
/// style, then the same layers' state rules), so existing UIs look the same. Set
/// <see cref="Standard"/> (or <see cref="CssCascade"/>) for the CSS cascade: widget defaults are the
/// user-agent origin, author rules sort by specificity (pseudo-classes count) then source order, inline
/// style beats them, and <c>!important</c> flips it. <c>!important</c> is honoured in both modes.</para>
/// <para>Matching is indexed by the rightmost compound (<c>#id</c>, first class, type, <c>*</c>) and cached
/// per element; a cache is rebuilt only when the sheet, the element's classes/name/type, its ancestors'
/// classes or (for structural selectors) its siblings change. Interactive pseudo-classes are re-checked
/// each frame against the cached candidates only.</para>
/// </summary>
public sealed class UiStyleSheet
{
    /// <summary>Style declarations indexed by class name. Multi-class
    /// nodes (<c>"class": "primary-button large"</c>) look each name
    /// up in order — earlier keys applied first, later ones override.</summary>
    public readonly Dictionary<string, UiNode> Classes = new();

    /// <summary>Simple rules (one compound: <c>.slot</c>, <c>#title</c>, <c>Box</c>, with at most one
    /// state) merged per selector, with states in each rule's <see cref="UiStyle.Hover"/> etc. — a
    /// read-only legacy view; the cascade uses <see cref="AllRules"/>.</summary>
    public readonly Dictionary<string, UiStyle> Rules = new(StringComparer.Ordinal);

    private readonly List<UiRule> _rules = new();
    private readonly Dictionary<string, List<UiRule>> _index = new(StringComparer.Ordinal);
    private int _order;

    /// <summary>Every rule in source order.</summary>
    public IReadOnlyList<UiRule> AllRules => _rules;

    /// <summary>Bumped on every change so elements can cache their rule lookups.</summary>
    public int Version
    {
        get; private set;
    }

    /// <summary>Any rule depends on ancestors (descendant / child combinators).</summary>
    internal bool UsesAncestry
    {
        get; private set;
    }
    /// <summary>Any rule depends on siblings or position (sibling combinators, structural pseudo-classes).</summary>
    internal bool UsesStructure
    {
        get; private set;
    }
    /// <summary>Any rule uses a sibling combinator (<c>+</c> / <c>~</c>).</summary>
    internal bool UsesSiblings
    {
        get; private set;
    }

    private bool _cssCascade, _cssFlex;
    /// <summary>CSS cascade order (see the class remarks). Off by default (legacy precedence).</summary>
    public bool CssCascade
    {
        get => _cssCascade; set
        {
            if (_cssCascade != value)
            {
                _cssCascade = value;
                Version++;
            }
        }
    }
    /// <summary>CSS flex defaults: every flex item gets <c>flex-shrink: 1</c> (the toolkit's default is 0 for
    /// fixed / percent sizes and classic widgets). Off by default.</summary>
    public bool CssFlexDefaults
    {
        get => _cssFlex; set
        {
            if (_cssFlex != value)
            {
                _cssFlex = value;
                Version++;
            }
        }
    }
    /// <summary>Standards mode: <see cref="CssCascade"/> + <see cref="CssFlexDefaults"/>. Also switched on by
    /// an <c>@ui standard;</c> line in a stylesheet.</summary>
    public bool Standard
    {
        get => _cssCascade && _cssFlex; set
        {
            CssCascade = value;
            CssFlexDefaults = value;
        }
    }

    /// <summary>[malleus-kernel] The browser's box model for borders: a border takes room — an auto-sized box grows by its
    /// border width and its content is inset by it (the toolkit default draws borders over the padding). Fixed sizes keep
    /// meaning the border box (CSS <c>box-sizing: border-box</c>). Off by default (existing UIs unchanged; not part of
    /// <see cref="Standard"/>); <c>@ui borders;</c> in a sheet switches it on.</summary>
    public bool CssBorders
    {
        get => _cssBorders; set
        {
            if (_cssBorders != value)
            {
                _cssBorders = value;
                Version++;
            }
        }
    }
    private bool _cssBorders;
    /// <summary>[wyrdmark-ui] CSS margins on absolutely positioned boxes: the inset places the margin box, as in the browser
    /// (<c>left:50%; width:540px; margin-left:-270px</c> centres; <c>right:14px; margin-right:6px</c> sits 20 px in). Off by default
    /// (existing UIs keep their layout); <c>@ui abs-margins;</c> in a sheet switches it on.</summary>
    public bool CssAbsMargins
    {
        get => _cssAbsMargins; set
        {
            if (_cssAbsMargins != value)
            {
                _cssAbsMargins = value;
                Version++;
            }
        }
    }
    private bool _cssAbsMargins;
    /// <summary>[wyrdmark-ui] Rounded overflow clipping: a box with <c>overflow: hidden</c> and a <c>border-radius</c> clips its children
    /// to the rounded padding box (through an offscreen layer and a cached alpha mask, Box.RoundClipMask). Off by default (a layer per
    /// such box); <c>@ui round-clip;</c> in a sheet switches it on.</summary>
    public bool CssRoundClip
    {
        get => _cssRoundClip; set
        {
            if (_cssRoundClip != value)
            {
                _cssRoundClip = value;
                Version++;
            }
        }
    }
    private bool _cssRoundClip;
    /// <summary>[wyrdmark-integ-ui] CSS shrink-to-fit with percentages: an absolutely positioned box of auto width (placed by one horizontal
    /// inset) takes the width of its content, where a descendant's percentage width counts as auto (the browser's cyclic-percentage
    /// rule: <c>&lt;input style="width:100%"&gt;</c> in a centred panel does not stretch the panel to the screen); the percentage then
    /// resolves against the panel's final width. Off by default (existing UIs keep their layout); <c>@ui shrink-percent;</c> switches it on.
    /// Gate tools/check_ui_focus.cs.</summary>
    public bool CssShrinkPercent
    {
        get => _cssShrinkPercent; set
        {
            if (_cssShrinkPercent != value)
            {
                _cssShrinkPercent = value;
                Version++;
            }
        }
    }
    private bool _cssShrinkPercent;
    /// <summary>[wyrdmark-integ-ui] CSS box-sizing: sizes (width / height / min / max) of a <c>content-box</c> box — the CSS initial value —
    /// mean its content box, the border box adds the padding and borders; <c>box-sizing: border-box</c> keeps them as the border box (what
    /// the toolkit always did). Needs <see cref="CssBorders"/>. Off by default (every size is the border box, existing UIs unchanged);
    /// <c>@ui box-sizing;</c> switches it on. Gate tools/check_ui_focus.cs.</summary>
    public bool CssBoxSizing
    {
        get => _cssBoxSizing; set
        {
            if (_cssBoxSizing != value)
            {
                _cssBoxSizing = value;
                Version++;
            }
        }
    }
    private bool _cssBoxSizing;
    /// <summary>[wyrdmark-fp-ui] CSS percentage max-height: <c>max-height: 50%</c> / <c>calc(100% - 200px)</c> resolves against the
    /// containing block's height (an absolute box: its parent's box; a flow / flex child: the parent's content height; an indefinite
    /// height = none, as in CSS), and wins over a px max-height from an earlier rule (a later px or <c>none</c> clears it). Off by default:
    /// the percentage is parsed (no "bad length" warning any more) but ignored, every existing UI keeps its layout; <c>@ui percent-max;</c>
    /// switches it on. Gate tools/check_css_fpui.cs.</summary>
    public bool CssPercentMinMax
    {
        get => _cssPercentMax; set
        {
            if (_cssPercentMax != value)
            {
                _cssPercentMax = value;
                Version++;
            }
        }
    }
    private bool _cssPercentMax;
    /// <summary>[wyrdmark-fp-ui] Per-side border colours on a round box (<c>border-radius: 50%</c> on a square: the CSS spinner —
    /// <c>border:2px solid faint; border-top-color: gold</c>) draw as the ring's four quarters, each side's colour between the corner
    /// diagonals as the browser does, turned with the box (<c>rotate</c> / a rotating keyframe animation). Off by default (straight strips
    /// at the box's edges, as before); <c>@ui round-sides;</c> switches it on. Gate tools/check_css_fpui.cs.</summary>
    public bool CssRoundSides
    {
        get => _cssRoundSides; set
        {
            if (_cssRoundSides != value)
            {
                _cssRoundSides = value;
                Version++;
            }
        }
    }
    private bool _cssRoundSides;
    /// <summary>[wyrdmark-fp-ui] Keyframe animations turn the box: a frame's <c>transform: rotate(…)</c> (the spinner's
    /// <c>@keyframes mnSpin { to { transform: rotate(360deg) } }</c>) drives the box's drawn rotation between the frames, with the
    /// animation's timing. Off by default (keyframes animate opacity only, as before); <c>@ui keyframe-rotate;</c> switches it on.
    /// Gate tools/check_css_fpui.cs.</summary>
    public bool CssKeyframeRotate
    {
        get => _cssKfRotate; set
        {
            if (_cssKfRotate != value)
            {
                _cssKfRotate = value;
                Version++;
            }
        }
    }
    private bool _cssKfRotate;

    /// <summary>How many times elements re-ran selector matching (diagnostics / gates).</summary>
    public static long MatchRebuilds
    {
        get; internal set;
    }

    private string? _watchPath;
    private DateTime _watchStamp;
    private float _watchTimer;

    /// <summary>Register a class programmatically. Passing a fully-
    /// constructed <see cref="UiNode"/> makes it clear that the class
    /// is just "the props I'd have written on the node itself".</summary>
    public UiStyleSheet Add(string className, UiNode style)
    {
        Classes[className] = style;
        Version++;
        return this;
    }

    /// <summary>Add a rule for a selector (list): <c>".slot"</c>, <c>".slot:hover"</c>, <c>"#title"</c>,
    /// <c>".panel &gt; .row"</c>. State overlays on <paramref name="style"/> (<see cref="UiStyle.Hover"/>…)
    /// become rules with that pseudo-class added.</summary>
    public UiStyleSheet Add(string selector, UiStyle style)
    {
        _sources.Add((null, selector, style));   // [malleus-hud]
        foreach (var sel in Selector.ParseList(selector, Warn))
            AddRule(sel, style);
        Version++;
        return this;
    }

    /// <summary>Parse and add a CSS stylesheet (later rules win at equal specificity).</summary>
    public UiStyleSheet AddCss(string css)
    {
        _sources.Add((css, null, null));   // [malleus-hud] kept: re-parsed when the viewport changes (vw / vh / @media)
        ParseInto(css);
        Version++;
        return this;
    }

    // ── [malleus-hud] viewport-relative values, @media, @keyframes ──
    private readonly List<(string? Css, string? Selector, UiStyle? Style)> _sources = new();
    private float _vpW = -1, _vpH = -1;
    private bool _vpDependent;
    /// <summary>[malleus-hud] <c>@keyframes</c> blocks by name (see <see cref="Keyframes"/>).</summary>
    public readonly Dictionary<string, UiKeyframes> Keyframes = new(StringComparer.Ordinal);
    /// <summary>[malleus-hud] Any rule used a viewport unit or sat in an <c>@media</c> block (the sheet re-parses on resize).</summary>
    public bool ViewportDependent => _vpDependent;

    private void ParseInto(string css)
    {
        if (_vpW > 0)
        {
            CssParser.ViewportW = _vpW;
            CssParser.ViewportH = _vpH;
        }
        CssParser.UsedViewport = false;
        CssParser.ParseSheet(css, (selectors, style) =>
        {
            foreach (var sel in Selector.ParseList(selectors, Warn))
                AddRule(sel, style);
        }, atRule: AtRule, keyframes: (name, kf) => Keyframes[name] = kf);
        if (CssParser.UsedViewport)
            _vpDependent = true;
    }

    /// <summary>[malleus-hud] The viewport (logical px) the sheet's vw / vh / vmin / vmax and <c>@media</c> conditions resolve
    /// against. Root calls it every frame; when the size changed and the sheet holds viewport-relative rules, every source is
    /// re-parsed in order (programmatic rules keep their place) and <see cref="Version"/> bumps.</summary>
    public void SetViewport(float w, float h)
    {
        if (w <= 0 || h <= 0)
            return;
        if (MathF.Abs(w - _vpW) < 0.01f && MathF.Abs(h - _vpH) < 0.01f)
            return;
        _vpW = w;
        _vpH = h;
        CssParser.ViewportW = w;
        CssParser.ViewportH = h;
        if (_vpDependent)
            Reparse();
    }

    private void Reparse()
    {
        var src = _sources.ToArray();
        _rules.Clear();
        _index.Clear();
        Rules.Clear();
        Keyframes.Clear();
        _order = 0;
        UsesAncestry = false;
        UsesStructure = false;
        UsesSiblings = false;
        _vpDependent = false;
        foreach (var (css, sel, style) in src)
        {
            if (css != null)
                ParseInto(css);
            else if (sel != null && style != null)
            foreach (var se in Selector.ParseList(sel, Warn))
                AddRule(se, style);
        }
        Version++;
    }

    private void AtRule(string name, string value)
    {
        if (name == "ui" && value.Trim().Equals("standard", StringComparison.OrdinalIgnoreCase))
            Standard = true;
        if (name == "ui" && value.Trim().Equals("borders", StringComparison.OrdinalIgnoreCase))
            CssBorders = true;   // [malleus-kernel]
        if (name == "ui" && value.Trim().Equals("abs-margins", StringComparison.OrdinalIgnoreCase))
            CssAbsMargins = true;   // [wyrdmark-ui]
        if (name == "ui" && value.Trim().Equals("round-clip", StringComparison.OrdinalIgnoreCase))
            CssRoundClip = true;   // [wyrdmark-ui]
        if (name == "ui" && value.Trim().Equals("shrink-percent", StringComparison.OrdinalIgnoreCase))
            CssShrinkPercent = true;   // [wyrdmark-integ-ui]
        if (name == "ui" && value.Trim().Equals("box-sizing", StringComparison.OrdinalIgnoreCase))
            CssBoxSizing = true;   // [wyrdmark-integ-ui]
        if (name == "ui" && value.Trim().Equals("percent-max", StringComparison.OrdinalIgnoreCase))
            CssPercentMinMax = true;   // [wyrdmark-fp-ui]
        if (name == "ui" && value.Trim().Equals("round-sides", StringComparison.OrdinalIgnoreCase))
            CssRoundSides = true;   // [wyrdmark-fp-ui]
        if (name == "ui" && value.Trim().Equals("keyframe-rotate", StringComparison.OrdinalIgnoreCase))
            CssKeyframeRotate = true;   // [wyrdmark-fp-ui]
    }

    /// <summary>Remove every rule (the JSON node classes stay).</summary>
    public void Clear()
    {
        _sources.Clear();
        Keyframes.Clear();
        _vpDependent = false;   // [malleus-hud]
        _rules.Clear();
        _index.Clear();
        Rules.Clear();
        _order = 0;
        UsesAncestry = false;
        UsesStructure = false;
        UsesSiblings = false;
        Version++;
    }

    /// <summary>Load a .css file. With <paramref name="watch"/>, the file is re-read whenever it
    /// changes on disk (checked from <see cref="Root.Update(World, double)"/> twice a second) — edit, save, see.</summary>
    public UiStyleSheet LoadCss(string path, bool watch = false)
    {
        string full = ContentPath.TryResolve(path, out var f) ? f : path;
        if (!File.Exists(full))
        {
            Console.Error.WriteLine($"[ui] stylesheet {path} not found");
            return this;
        }
        var prevBase = CssParser.BaseDir;
        CssParser.BaseDir = Path.GetDirectoryName(Path.GetFullPath(full));   // [malleus-fonts] @font-face urls
        try
        {
            AddCss(File.ReadAllText(full));
        }
        finally { CssParser.BaseDir = prevBase; }
        if (watch)
        {
            _watchPath = full;
            _watchStamp = File.GetLastWriteTimeUtc(full);
        }
        return this;
    }

    /// <summary>Re-read a watched stylesheet if it changed. Root calls this every frame.</summary>
    public void Poll(float dt)
    {
        if (_watchPath == null)
            return;
        _watchTimer += dt;
        if (_watchTimer < 0.5f)
            return;
        _watchTimer = 0;
        try
        {
            var stamp = File.GetLastWriteTimeUtc(_watchPath);
            if (stamp == _watchStamp)
                return;
            _watchStamp = stamp;
            var css = File.ReadAllText(_watchPath);
            Clear();
            var prevBase = CssParser.BaseDir;
            CssParser.BaseDir = Path.GetDirectoryName(_watchPath);   // [malleus-fonts]
            try
            {
                AddCss(css);
            }
            finally { CssParser.BaseDir = prevBase; }
            Console.WriteLine($"[ui] reloaded {_watchPath}");
        }
        catch (Exception e) { Console.Error.WriteLine($"[ui] stylesheet reload failed: {e.Message}"); }
    }

    private void AddRule(Selector sel, UiStyle style)
    {
        // a style's own state overlays become extra rules (Add(".x", new UiStyle { Hover = … }))
        var normal = style.WithoutStates(out var overlays);
        var imp = normal.Important;
        if (imp != null)
        {
            normal = normal.Clone();
            normal.Important = null;
        }
        Push(sel, normal, imp);
        if (overlays != null)
            foreach (var (state, ov) in overlays)
            {
                var s2 = Selector.Parse(sel.Text + ":" + Selector.StateName(state), out _);
                if (s2 == null)
                    continue;
                var oimp = ov.Important;
                var on = ov;
                if (oimp != null)
                {
                    on = ov.Clone();
                    on.Important = null;
                }
                Push(s2, on, oimp);
            }
    }

    private void Push(Selector sel, UiStyle style, UiStyle? important)
    {
        var rule = new UiRule(sel, style, important, _order++);
        _rules.Add(rule);
        if (!_index.TryGetValue(sel.IndexKey, out var list))
        {
            list = new List<UiRule>();
            _index[sel.IndexKey] = list;
        }
        list.Add(rule);
        if (sel.Complex && sel.Combs.Any(c => c is Combinator.Child or Combinator.Descendant))
            UsesAncestry = true;
        if (sel.Structural)
            UsesStructure = true;
        if (sel.Combs.Any(c => c is Combinator.Adjacent or Combinator.Sibling))
            UsesSiblings = true;
        // legacy merged view for simple selectors
        if (sel.Parts.Length == 1)
        {
            var c = sel.Parts[0];
            int keys = (c.Type != null ? 1 : 0) + (c.Id != null ? 1 : 0) + c.Classes.Length;
            bool oneState = c.States == 0 || (c.States & (c.States - 1)) == 0;
            if (keys == 1 && oneState && !c.Enabled && !c.IsStructural && c.Not == null)
            {
                string key = c.Id != null ? "#" + c.Id : c.Classes.Length == 1 ? "." + c.Classes[0] : c.Type!;
                if (!Rules.TryGetValue(key, out var merged))
                {
                    merged = new UiStyle();
                    Rules[key] = merged;
                }
                var target = c.States == 0 ? merged : merged.State(Selector.StateName(c.States));
                target.Merge(style);
                if (important != null)
                    target.Merge(important);
            }
        }
    }

    /// <summary>The merged simple rule for a selector (<c>.slot</c>, <c>#title</c>, <c>Box</c>), or null.</summary>
    public UiStyle? Rule(string selector) => Rules.TryGetValue(selector, out var r) ? r : null;

    /// <summary>Candidate rules for an element: those indexed under its id, classes, type and <c>*</c>,
    /// whose static part matches. Appended to <paramref name="into"/>.</summary>
    internal void CollectCandidates(Box e, List<UiRule> into)
    {
        if (_rules.Count == 0)
            return;
        if (e.Name != null && _index.TryGetValue("#" + e.Name, out var byId))
            Try(byId, e, into);
        foreach (var cl in e.ClassSelectors)
            if (_index.TryGetValue(cl, out var byClass))
                Try(byClass, e, into);
        if (_index.TryGetValue(e.TypeTag, out var byType))
            Try(byType, e, into);
        if (_index.TryGetValue("*", out var any))
            Try(any, e, into);
    }

    private static void Try(List<UiRule> rules, Box e, List<UiRule> into)
    {
        foreach (var r in rules)
            if (!into.Contains(r) && r.Selector.Matches(e, ignoreStates: true))
                into.Add(r);
    }

    private static readonly HashSet<string> _warned = new();
    private static void Warn(string msg)
    {
        if (_warned.Add(msg))
            Console.Error.WriteLine(msg);
    }

    /// <summary>Apply the sheet's classes to a node in place. Every
    /// property the class defines and the node has left unset gets
    /// filled in from the class. Node-defined props are untouched.</summary>
    public void Apply(UiNode node)
    {
        if (string.IsNullOrEmpty(node.Class))
            return;
        var names = node.Class.Split(' ', System.StringSplitOptions.RemoveEmptyEntries);
        foreach (var name in names)
        {
            if (!Classes.TryGetValue(name, out var s))
                continue;
            MergeInto(node, s);
        }
    }

    private static void MergeInto(UiNode dst, UiNode src)
    {
        dst.Background ??= src.Background;
        dst.Border ??= src.Border;
        dst.BorderThickness ??= src.BorderThickness;
        dst.Color ??= src.Color;
        dst.Scale ??= src.Scale;
        dst.Fill ??= src.Fill;
        dst.Align ??= src.Align;
        dst.ColorIdle ??= src.ColorIdle;
        dst.ColorHover ??= src.ColorHover;
        dst.ColorPressed ??= src.ColorPressed;
        dst.Anchor ??= src.Anchor;
        dst.Justify ??= src.Justify;
        dst.Layout ??= src.Layout;
        dst.Padding ??= src.Padding;
        dst.Gap ??= src.Gap;
        dst.GapRow ??= src.GapRow;
        dst.GapCol ??= src.GapCol;
        dst.W ??= src.W;
        dst.H ??= src.H;
        dst.Size ??= src.Size;
        dst.Flex ??= src.Flex;
        // styled-widget properties
        dst.Css = src.Css != null && dst.Css != null ? src.Css + ";" + dst.Css : dst.Css ?? src.Css;
        dst.Radius ??= src.Radius;
        dst.BorderWidth ??= src.BorderWidth;
        dst.BorderColor ??= src.BorderColor;
        dst.Shadow ??= src.Shadow;
        dst.Glow ??= src.Glow;
        dst.InnerGlow ??= src.InnerGlow;
        dst.Opacity ??= src.Opacity;
        dst.Font ??= src.Font;
        dst.FontSize ??= src.FontSize;
        dst.FontWeight ??= src.FontWeight;
        dst.LetterSpacing ??= src.LetterSpacing;
        dst.TextTransform ??= src.TextTransform;
        dst.TextShadow ??= src.TextShadow;
        dst.TextOutline ??= src.TextOutline;
        dst.Margin ??= src.Margin;
        dst.MinWidth ??= src.MinWidth;
        dst.MaxWidth ??= src.MaxWidth;
        dst.MinHeight ??= src.MinHeight;
        dst.MaxHeight ??= src.MaxHeight;
        dst.Image ??= src.Image;
        dst.ImageFit ??= src.ImageFit;
        dst.Slice ??= src.Slice;
        dst.Tint ??= src.Tint;
        dst.Hover ??= src.Hover;
        dst.Pressed ??= src.Pressed;
        dst.DisabledStyle ??= src.DisabledStyle;
        dst.SelectedStyle ??= src.SelectedStyle;
        dst.Transition ??= src.Transition;
        dst.VAlign ??= src.VAlign;
        dst.Ellipsis ??= src.Ellipsis;
        dst.MaxLines ??= src.MaxLines;
    }
}
