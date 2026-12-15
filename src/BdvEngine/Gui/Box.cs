using System.Numerics;

namespace BdvEngine.Gui;

/// <summary>Modifier keys and position at the start of a drag.</summary>
public readonly struct DragStartInfo
{
    public readonly Box Source;
    public readonly float X, Y;
    public readonly bool Shift, Ctrl, Alt;
    public DragStartInfo(Box source, float x, float y, bool shift, bool ctrl, bool alt)
    {
        Source = source;
        X = x;
        Y = y;
        Shift = shift;
        Ctrl = ctrl;
        Alt = alt;
    }
}

/// <summary>
/// The styled element — the toolkit's <c>&lt;div&gt;</c>. A Box has a CSS-like
/// <see cref="Style"/> (backgrounds, gradients, borders, radii, shadows, glows, opacity, nine-slice
/// images, padding/margin, min/max sizes, text styling), optional <see cref="Text"/> content, a
/// layout for its children (flex row/column, grid, stack or absolute), states
/// (<c>:hover :active :focus :disabled :selected :drop-ok :drop-bad</c>) with transitions, and
/// DOM-style events (clicks bubble to the nearest handler).
/// <code>
/// var panel = ui.Add(new Box()
///     .Css("layout: column; gap: 8px; padding: 14px; border-radius: 6px;" +
///          "background: linear-gradient(180deg,#241b14,#0f0b08); border: 1px solid #6b5230;" +
///          "box-shadow: 0 12px 32px rgba(0,0,0,.6), inset 0 0 18px rgba(201,161,74,.18)")
///     .At(Anchor.TopRight, -20, 20).Size(320, Sizing.Auto));
/// panel.Add(new Box("Inventory").Class("title"));
/// panel.Add(new Box("Close").Class("btn").OnClick(() => panel.Visible = false));
/// </code>
/// <para>Sizes: a Box with no width/height sizes to its content. A size set by a flex/grid parent
/// wins over the box's own. <c>Width/Height</c> fields hold the resolved size after layout.</para>
/// <para>Pointer: invisible layout boxes are click-through; a box takes the pointer when it paints
/// something or has a handler (override with <c>pointer-events</c>).</para>
/// </summary>
public partial class Box : Element, IDragSource, IDropTarget
{
    public override bool IsNativeUi => true;

    // ── content & style ──────────────────────────────────────────────────────

    /// <summary>Text content, drawn inside the padding box with the computed text style.
    /// Supports rich tags when <c>rich: true</c> (see <see cref="TextStyle.Rich"/>).</summary>
    public string? Text;

    private UiStyle? _style;
    /// <summary>The element's own style (CSS <c>style=""</c>), created on first access.</summary>
    public UiStyle Style
    {
        get => _style ??= new UiStyle(); set => _style = value;
    }

    private string? _classes;
    private string[] _classSelectors = Array.Empty<string>();
    private string[] _classNames = Array.Empty<string>();
    private int _classGen;
    /// <summary>Space-separated class names matched by the stylesheet (<see cref="Root.Styles"/>).</summary>
    public string? Classes
    {
        get => _classes;
        set
        {
            if (string.Equals(_classes, value, StringComparison.Ordinal))
                return;
            _classes = value;
            var parts = string.IsNullOrWhiteSpace(value) ? Array.Empty<string>() : value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            _classNames = parts;
            _classSelectors = new string[parts.Length];
            for (int i = 0; i < parts.Length; i++)
                _classSelectors[i] = "." + parts[i];
            _classGen++;
            // sibling combinators (+ ~) look backwards: following siblings may match differently now
            if (Parent != null)
            {
                bool after = false;
                foreach (var sib in Parent.Children)
                {
                    if (after && sib is Box sb)
                        sb._siblingDirty = true;
                    else if (sib == this)
                        after = true;
                }
            }
        }
    }
    private bool _siblingDirty;
    public bool HasClass(string name)
    {
        foreach (var s in _classNames)
        if (s == name)
            return true;
        return false;
    }
    /// <summary>The element's classes (DOM <c>classList</c>): <c>box.ClassList.Add("on")</c>,
    /// <c>.Remove</c>, <c>.Toggle(name, on)</c>, <c>.Contains</c>. Changing classes restyles the box (and,
    /// for descendant / sibling selectors, the boxes that depend on it) next frame.</summary>
    public UiClassList ClassList => new(this);
    internal string[] ClassNames => _classNames;
    internal string[] ClassSelectors => _classSelectors;
    internal int ClassIndex(string name)
    {
        for (int i = 0; i < _classNames.Length; i++)
        if (_classNames[i] == name)
            return i;
        return -1;
    }

    /// <summary>The element type matched by type selectors (<c>Box</c>, <c>UiButton</c> …). Set it to
    /// match HTML-like tags (<c>"div"</c>, <c>"span"</c>, <c>"button"</c>) instead of the C# type name.</summary>
    public string? TagName
    {
        get => _tagName; set
        {
            if (_tagName != value)
            {
                _tagName = value;
                _classGen++;
            }
        }
    }
    private string? _tagName;
    private string? _typeName;
    internal string TypeTag => _tagName ?? (_typeName ??= GetType().Name);

    // [malleus-hud] DOM-like attributes (data-*, etc. from UiMarkup or code) and generated (pseudo-element) boxes
    private Dictionary<string, string>? _attrs;
    /// <summary>[malleus-hud] An attribute value (<c>data-hand</c>, …) set with <see cref="SetAttr"/> or by <see cref="UiMarkup"/>; null when unset.</summary>
    public string? Attr(string name) => _attrs != null && _attrs.TryGetValue(name, out var v) ? v : null;
    /// <summary>[malleus-hud] Set (or with null, remove) an attribute.</summary>
    public Box SetAttr(string name, string? value)
    {
        if (value == null)
            _attrs?.Remove(name);
        else
            (_attrs ??= new(StringComparer.Ordinal))[name] = value;
        return this;
    }
    /// <summary>[malleus-hud] True for a box generated by a <c>::before</c> / <c>::after</c> rule (owned by the cascade).</summary>
    public bool Generated
    {
        get; internal set;
    }
    /// <summary>[malleus-hud] The nearest ancestor-or-self box with class <paramref name="cls"/> (DOM <c>closest('.cls')</c>).</summary>
    public Box? Closest(string cls)
    {
        for (Element? e = this; e != null; e = e.Parent)
        if (e is Box b && b.HasClass(cls))
            return b;
        return null;
    }

    /// <summary>Style resolved this frame (read it, don't write it).</summary>
    public readonly ComputedStyle Computed = new();
    internal VisualState Vis, VisTarget;
    /// <summary>Cached layout of <see cref="Text"/> at the box's width (used when it wraps).</summary>
    protected readonly TextLayout TextLayout = new();
    /// <summary>Cached single-line (natural width) layout — most labels never need more.</summary>
    private readonly TextLayout _natural = new();

    /// <summary>Extra visual scale (multiplies the style's), what <see cref="Tweens.PopIn"/> drives.</summary>
    public float Scale = 1f;
    /// <summary>Drives the <c>:selected</c> state (tabs, toggles, chosen slots).</summary>
    public bool Selected;
    /// <summary>Can take keyboard focus (Tab, arrows; Enter/Space click it).</summary>
    public bool Focusable;
    /// <summary>While this box has focus it takes typing: <see cref="Root.WantsKeyboard"/> and
    /// <see cref="InputManager.UiWantsKeyboard"/> report it so game hotkeys stand down (text fields).</summary>
    public bool CapturesKeyboard;
    /// <summary>States active this frame.</summary>
    public UiState State
    {
        get; private set;
    }

    /// <summary>Vertical scroll offset when <c>overflow: scroll</c>.</summary>
    public float ScrollY;
    /// <summary>Height of the laid-out content (for scrolling).</summary>
    public float ContentHeight
    {
        get; private set;
    }

    // ── events ───────────────────────────────────────────────────────────────

    public Action<PointerEvent>? Click;
    public Action<PointerEvent>? RightClick;
    /// <summary>[malleus-hud] DOM <c>pointerdown</c>: called on the press (either button, <see cref="PointerEvent.Button"/>),
    /// bubbling from the box under the pointer up through its ancestors; return true to stop the propagation. The box the
    /// press landed on is <see cref="Root.ElementAt"/> at the event's position (DOM <c>event.target</c>).</summary>
    public Func<PointerEvent, bool>? PointerDown;
    /// <summary>[malleus-hud] DOM <c>wheel</c>: the wheel turned over this box (notches, positive = away from the user / up),
    /// bubbling from the box under the pointer; return true to take it (<c>preventDefault</c>: no box scrolls).</summary>
    public Func<float, bool>? Wheel;
    public Action? HoverEnter, HoverExit;
    /// <summary>Called every update (animate, refresh text). Set via <c>.OnUpdate(...)</c>.</summary>
    public Action<Box, float>? Tick;
    /// <summary>Tooltip text (rich tags allowed) or builder for arbitrary content.</summary>
    public string? TooltipText;
    public Func<Element?>? TooltipBuilder;
    /// <summary>Start a drag from this box: return a payload, or null to refuse.</summary>
    public Func<DragStartInfo, DragPayload?>? OnDragStart;
    /// <summary>Drop-target filter: true → <c>:drop-ok</c>, false → <c>:drop-bad</c>.</summary>
    public Func<DragPayload, bool>? AcceptsDrop;
    /// <summary>Finer drop verdict than <see cref="AcceptsDrop"/> (return None to ignore the payload).</summary>
    public Func<DragPayload, DropResult>? OnDragOver;
    public Action<DragPayload>? OnDrop;

    private int _styleFrame = -1;
    private bool _wasHovered;
    private float _lastW = -1, _lastH = -1;
    private int _mFrame = -1, _mPass = -1;
    private bool _mSp;   // [wyrdmark-integ-ui] measured inside a shrink-to-fit pass
    private float _mAw = -1, _mAh = -1;
    private Vector2 _mSize;

    public Box()
    {
    }
    /// <summary>A box with text content.</summary>
    public Box(string text)
    {
        Text = text;
    }
    /// <summary>A box with an explicit position and size (0 = auto).</summary>
    public Box(float x, float y, float w = 0, float h = 0)
    {
        X = x;
        Y = y;
        if (w > 0)
            Style.Width = w;
        if (h > 0)
            Style.Height = h;
        Width = w;
        Height = h;
    }

    /// <summary>Lowest-priority style for this widget type (themes and classes override it).</summary>
    protected virtual UiStyle? DefaultStyle => null;

    /// <summary>Hook after the style is resolved each frame.</summary>
    protected virtual void OnStyleComputed(ComputedStyle c)
    {
    }

    /// <summary>Hook called each update before layout (widgets animate here).</summary>
    protected virtual void OnUpdate(Context ctx)
    {
    }

    /// <summary>Hook between the box's own background/text and its children.</summary>
    protected virtual void DrawContent(Context ctx, in UiRect rect, float alpha)
    {
    }

    /// <summary>Hook after the children (overlays, badges, previews).</summary>
    protected virtual void DrawOverlay(Context ctx, in UiRect rect, float alpha)
    {
    }

    /// <summary>Whether this box (absent explicit pointer-events) should take the pointer.</summary>
    protected virtual bool WantsPointer => Click != null || DoubleClick != null || RightClick != null || TooltipText != null
        || TooltipBuilder != null || OnDragStart != null || AcceptsDrop != null || OnDragOver != null || OnDrop != null
        || Focusable || HoverEnter != null || HoverExit != null || Computed.Overflow == Overflow.Scroll
        || PointerDown != null || Wheel != null;   // [malleus-hud]

    // ── style resolution ─────────────────────────────────────────────────────

    // ── selector matching cache ──
    private UiRule[] _rules = Array.Empty<UiRule>();      // static matches, cascade order
    private UiRule[] _impRules = Array.Empty<UiRule>();   // those with !important declarations
    private int _legacySplit;                             // legacy: rules before this index are the base phase
    private int _mVersion = -1, _mClassGen = -1, _mAncStamp = -1, _mIndex = -1, _mCount, _mKids;
    private bool _mText;
    private string? _mName;
    private Element? _mParent;
    private UiStyleSheet? _mSheet;
    private bool _anyPointerRule;
    /// <summary>Bumped each time this box re-ran selector matching (diagnostics).</summary>
    internal int MatchStamp;
    /// <summary>Changes when this box's or an ancestor's classes / name / tag changed — what descendant
    /// and child selectors of the subtree depend on.</summary>
    internal int AncestryGen;
    private Root? _root;
    internal bool IsFocusedBox => MatchesFocus;
    /// <summary>What <c>:focus</c> means for this box (default: it is the root's focused element).
    /// Override for widgets that keep their own focus.</summary>
    protected internal virtual bool MatchesFocus => _root != null && _root.Focused == this;
    /// <summary>The root frame of the style resolution in progress (for <see cref="Selector.Matches"/>).</summary>
    protected int StyleFrame => _styleFrame;
    private static readonly List<UiRule> _scratchRules = new();

    internal void EnsureStyle(Context ctx)
    {
        if (_styleFrame == ctx.Frame && _stylePass == ctx.LayoutPass)
            return;
        _styleFrame = ctx.Frame;
        _stylePass = ctx.LayoutPass;
        _root = ctx.Root;
        Box? pb = null;
        for (var e = Parent; e != null; e = e.Parent)
        if (e is Box b)
        {
            pb = b;
            break;
        }
        if (pb != null)
            pb.EnsureStyle(ctx);
        var c = Computed;
        c.Reset(pb?.Computed);

        var sheet = ctx.Styles;
        var def = DefaultStyle;
        if (sheet != null)
            EnsureMatches(sheet, pb);
        else if (_rules.Length > 0)
        {
            _rules = Array.Empty<UiRule>();
            _impRules = Array.Empty<UiRule>();
            _anyPointerRule = false;
        }

        var st = UiState.None;
        if (HoverStamp == ctx.Frame)
            st |= UiState.Hover;
        if (PressStamp == ctx.Frame)
            st |= UiState.Active;
        if (ctx.Root != null && ctx.Root.Focused == this)
            st |= UiState.Focus;
        if (!Enabled)
            st |= UiState.Disabled;
        if (Selected)
            st |= UiState.Selected;
        if (DropStamp == ctx.Frame)
            st |= DropAccepted ? UiState.DropOk : UiState.DropBad;
        State = st;

        var rules = _rules;
        int frame = ctx.Frame;
        if (sheet != null && sheet.CssCascade)
        {
            // CSS: user-agent (widget default, then its states) < author rules (specificity, order) < inline
            c.Apply(def);
            if (st != UiState.None)
                c.ApplyStates(def, st);
            for (int i = 0; i < rules.Length; i++)
                if (Holds(rules[i], frame))
                    c.Apply(rules[i].Style);
            c.Apply(_style);
            if (st != UiState.None)
                c.ApplyStates(_style, st);
        }
        else
        {
            // legacy precedence: default < rules < inline, then the same layers' state rules
            c.Apply(def);
            int split = _legacySplit;
            for (int i = 0; i < split; i++)
                if (Holds(rules[i], frame))
                    c.Apply(rules[i].Style);
            c.Apply(_style);
            c.ApplyStates(def, st);
            for (int i = split; i < rules.Length; i++)
                if (Holds(rules[i], frame))
                    c.Apply(rules[i].Style);
            c.ApplyStates(_style, st);
        }
        // !important: author, then inline
        var imp = _impRules;
        for (int i = 0; i < imp.Length; i++)
            if (Holds(imp[i], frame))
                c.Apply(imp[i].Important);
        if (_style?.Important != null)
            c.Apply(_style.Important);
        // [malleus-kernel] CSS box model (opt-in, UiStyleSheet.CssBorders): a border takes room as in the browser — an
        // auto-sized box grows by it and its content (text, children) is inset by it (the border joins the padding)
        if (sheet != null && sheet.CssBorders && (c.BorderWidth > 0 || c.Fx.AnySide))
        {
            var bs = SideWidths();
            var pp = c.Padding;   // [malleus-hud] per-side borders take room too
            c.Padding = new Insets(pp.Top + bs.Top, pp.Right + bs.Right, pp.Bottom + bs.Bottom, pp.Left + bs.Left);
        }
        // [wyrdmark-integ-ui] CSS box-sizing (opt-in, UiStyleSheet.CssBoxSizing): a content-box box's sizes mean its content box — the
        // toolkit sizes the border box, so the padding + borders are added to every definite size (percentages through the calc offset)
        if (sheet != null && sheet.CssBoxSizing && sheet.CssBorders && !c.BorderBox)
        {
            var pd = c.Padding;
            float ph = pd.Left + pd.Right, pv = pd.Top + pd.Bottom;
            static Sizing? Grow(Sizing? z, float d) => z is { } v && d != 0 ? v.Mode switch
            {
                SizeMode.Fixed => new Sizing(SizeMode.Fixed, v.Value + d),
                SizeMode.Percent => new Sizing(SizeMode.Percent, v.Value, v.Offset + d),
                _ => v,
            } : z;
            c.Width = Grow(c.Width, ph);
            c.Height = Grow(c.Height, pv);
            if (c.MinWidth > 0)
                c.MinWidth += ph;
            if (!float.IsPositiveInfinity(c.MaxWidth))
                c.MaxWidth += ph;
            if (c.MinHeight > 0)
                c.MinHeight += pv;
            if (!float.IsPositiveInfinity(c.MaxHeight))
                c.MaxHeight += pv;
            if (c.MaxHeightPct is { } mhp)
                c.MaxHeightPct = new Sizing(SizeMode.Percent, mhp.Value, mhp.Offset + pv);   // [wyrdmark-fp-ui]
        }
        _roundSides = sheet != null && sheet.CssRoundSides;   // [wyrdmark-fp-ui] (DrawSideBorders)

        // [malleus-hud] resolve em letter-spacing and the parsed fx objects after the cascade
        if (c.LetterSpacingEm is float lse)
            c.LetterSpacing = lse * c.FontSize;
        if (c.Fx.AnyCorner)
            c.Radius = c.Fx.Corners(c.Radius);   // [malleus-hud] border-top-left-radius …
        c.Fx.Finish();
        // [wyrdmark-ui] an explicit flex-direction outlives a later rule's bare display: flex (#wh-death { flex-direction: column }
        // + #wh-death.on { display: flex } is a column, not the row display: flex implies on its own)
        if (c.FlexBox && c.Fx.FlexDir != 0 && c.Layout is UiLayout.Row or UiLayout.Column)
            c.Layout = c.Fx.FlexDir == 2 ? UiLayout.Column : UiLayout.Row;
        if (_pseudoSb != null)
            ApplyWebkitScrollbar(c, frame);   // [malleus-glue] (CssLists.cs)
        if (_pseudoBefore != null || _pseudoAfter != null || _before != null || _after != null)
            UpdatePseudo(ctx, _pseudoBefore, _pseudoAfter, frame, PseudoSig(frame));
        if (c.ListItem || _marker != null)
            UpdateMarker(ctx, c, frame);   // [malleus-glue] the list item's ::marker
        if (_pseudoFirst != null)
            UpdateFirstLetter(ctx, frame);
        else if (_flStyle != null)
            ClearFirstLetter();
        c.FirstLetter = FirstLetterOf;

        // does any layer style hover/press? (then the box must take the pointer to show it)
        bool hasStateStyles = HasPointerStates(def) || HasPointerStates(_style) || _anyPointerRule;

        OnStyleComputed(c);

        VisTarget.From(c);
        if (c.Fx.Transitions != null || c.Fx.Animation != null)
        {
            StyleOpacity = Math.Clamp(Vis.Opacity, 0f, 1f);
            StepCss(ctx, c);
        }   // [malleus-hud] CSS timing
        else if (!Vis.Valid || c.Transition <= 0)
            Vis = VisTarget;
        else
            Vis.StepToward(VisTarget, 1f - MathF.Exp(-ctx.Dt * 4.6f / c.Transition));
        StyleOpacity = Math.Clamp(Vis.Opacity, 0f, 1f);
        // [malleus-hud] what the transitions show for the filter's blur and the mask's position
        if (c.Fx.Filter != null || Vis.FilterBlur > 0)
        {
            if (Vis.BlurFilter)
                c.Fx.Filter = Vis.FilterBlur > 0.01f ? UiFilter.Blur(Vis.FilterBlur) : null;
        }
        if (c.Fx.Mask != null)
        {
            c.Fx.Mask.PosX = Vis.MaskX;
            c.Fx.Mask.PosY = Vis.MaskY;
            c.Fx.Mask.PosPctX = !Vis.MaskPxX;
            c.Fx.Mask.PosPctY = !Vis.MaskPxY;
        }

        bool paints = c.Background.IsVisible || (c.BorderWidth > 0 && c.BorderColor.A > 0) || c.Image != null || c.Fx.BgLayers != null || c.Fx.AnySide || c.Fx.BorderImage != null;   // [wyrdmark-ui] border-image
        StylePickable(c.Fx.Hidden, c.PointerEvents, paints || hasStateStyles || WantsPointer);   // [malleus-hud] a hidden box takes no pointer; a code-set Pickable stands
    }
    private int _stylePass = -1;

    private bool Holds(UiRule r, int frame) => !r.Selector.Dynamic || r.Selector.Matches(this, false, frame);

    /// <summary>Re-run selector matching when the sheet, this box (classes, name, tag) or what the
    /// sheet's selectors can see (ancestors' classes, sibling position) changed.</summary>
    private void EnsureMatches(UiStyleSheet sheet, Box? pb)
    {
        bool selfChanged = _classGen != _mClassGen || !ReferenceEquals(Name, _mName);
        bool ancChanged = !ReferenceEquals(Parent, _mParent) || (pb?.AncestryGen ?? 0) != _mAncStamp;
        if (selfChanged || ancChanged)
            AncestryGen++;
        bool stale = !ReferenceEquals(sheet, _mSheet) || sheet.Version != _mVersion || selfChanged;
        if (!stale && sheet.UsesAncestry)
            stale = ancChanged;
        if (!stale && _siblingDirty && sheet.UsesSiblings)
            stale = true;
        _siblingDirty = false;
        int idx = _mIndex, count = 0;
        if (sheet.UsesStructure)
        {
            var par = Parent;
            count = par?.Children.Count ?? 0;
            if (!stale)
            {
                bool sameSpot = par != null && _mIndex >= 0 && _mIndex < count && par.Children[_mIndex] == this;
                stale = !ReferenceEquals(par, _mParent) || !sameSpot || count != _mCount
                        || Children.Count != _mKids || string.IsNullOrEmpty(Text) == _mText;
            }
            if (stale)
                idx = par?.Children.IndexOf(this) ?? -1;
        }
        if (!stale)
            return;
        _mSheet = sheet;
        _mVersion = sheet.Version;
        _mClassGen = _classGen;
        _mName = Name;
        _mParent = Parent;
        _mAncStamp = pb?.AncestryGen ?? 0;
        _mIndex = idx;
        _mCount = count;
        _mKids = Children.Count;
        _mText = !string.IsNullOrEmpty(Text);
        MatchStamp++;
        UiStyleSheet.MatchRebuilds++;

        var list = _scratchRules;
        list.Clear();
        sheet.CollectCandidates(this, list);
        // [malleus-hud] pseudo-element rules style generated boxes / the first letter, not this box
        _pseudoBefore = _pseudoAfter = _pseudoFirst = null;
        _pseudoMarker = _pseudoSb = null;   // [malleus-glue]
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var pe = list[i].Selector.Pseudo;
            if (pe == PseudoElement.None)
                continue;
            if (RoutePseudoGlue(list[i]))
            {
                list.RemoveAt(i);
                continue;
            }   // [malleus-glue] ::marker, ::-webkit-scrollbar*
            var target = pe == PseudoElement.Before ? (_pseudoBefore ??= new()) : pe == PseudoElement.After ? (_pseudoAfter ??= new()) : (_pseudoFirst ??= new());
            target.Insert(0, list[i]);
            list.RemoveAt(i);
        }
        SortPseudo(_pseudoBefore, sheet);
        SortPseudo(_pseudoAfter, sheet);
        SortPseudo(_pseudoFirst, sheet);
        SortPseudo(_pseudoMarker, sheet);
        SortPseudo(_pseudoSb, sheet);   // [malleus-glue]
        if (sheet.CssCascade)
            list.Sort((a, b) => a.Selector.Specificity != b.Selector.Specificity ? a.Selector.Specificity.CompareTo(b.Selector.Specificity) : a.Order.CompareTo(b.Order));
        else
            list.Sort(CompareLegacy);
        _rules = list.Count == 0 ? Array.Empty<UiRule>() : list.ToArray();
        _legacySplit = 0;
        if (!sheet.CssCascade)
        while (_legacySplit < _rules.Length && !_rules[_legacySplit].Selector.SubjectHasState)
            _legacySplit++;
        int nImp = 0;
        _anyPointerRule = false;
        foreach (var r in _rules)
        {
            if (r.Important != null)
                nImp++;
            if ((r.Selector.SubjectStates & (UiState.Hover | UiState.Active)) != 0)
                _anyPointerRule = true;
        }
        if (nImp == 0)
            _impRules = Array.Empty<UiRule>();
        else
        {
            _impRules = new UiRule[nImp];
            int k = 0;
            foreach (var r in _rules)
            if (r.Important != null)
                _impRules[k++] = r;
            if (!sheet.CssCascade)
                Array.Sort(_impRules, (a, b) => a.Selector.Specificity != b.Selector.Specificity ? a.Selector.Specificity.CompareTo(b.Selector.Specificity) : a.Order.CompareTo(b.Order));
        }
        list.Clear();
    }

    /// <summary>The toolkit's original precedence, generalised: base rules before state rules; within a
    /// phase by specificity (without pseudo-classes) — type &lt; class &lt; #name —, single-class rules by
    /// the element's class order, then state rank (hover &lt; selected &lt; focus &lt; active &lt; drop &lt;
    /// disabled), then source order.</summary>
    private int CompareLegacy(UiRule a, UiRule b)
    {
        int pa = a.Selector.SubjectHasState ? 1 : 0, pbb = b.Selector.SubjectHasState ? 1 : 0;
        if (pa != pbb)
            return pa.CompareTo(pbb);
        int sa = a.Selector.StaticSpecificity, sb = b.Selector.StaticSpecificity;
        if (sa != sb)
            return sa.CompareTo(sb);
        int ga = a.Selector.SingleClass != null ? 0 : 1, gb = b.Selector.SingleClass != null ? 0 : 1;
        if (ga != gb)
            return ga.CompareTo(gb);
        if (ga == 0)
        {
            int ia = ClassIndex(a.Selector.SingleClass!), ib = ClassIndex(b.Selector.SingleClass!);
            if (ia != ib)
                return ia.CompareTo(ib);
        }
        int ra = StateRank(a.Selector.SubjectStates), rb = StateRank(b.Selector.SubjectStates);
        if (ra != rb)
            return ra.CompareTo(rb);
        return a.Order.CompareTo(b.Order);
    }

    private static int StateRank(UiState s)
    {
        if ((s & UiState.Disabled) != 0)
            return 7;
        if ((s & UiState.DropBad) != 0)
            return 6;
        if ((s & UiState.DropOk) != 0)
            return 5;
        if ((s & UiState.Active) != 0)
            return 4;
        if ((s & UiState.Focus) != 0)
            return 3;
        if ((s & UiState.Selected) != 0)
            return 2;
        if ((s & UiState.Hover) != 0)
            return 1;
        return 0;
    }

    /// <summary>Rules currently matching this box, in cascade order (debugging / inspectors).</summary>
    public IReadOnlyList<UiRule> MatchedRules => _rules;

    private static bool HasPointerStates(UiStyle? s) => s != null && (s.Hover != null || s.Active != null);

    // ── update & layout ──────────────────────────────────────────────────────

    public override void Update(Context ctx)
    {
        if (!Visible)
            return;
        EnsureStyle(ctx);
        if (Computed.Display == UiDisplay.None)
        {
            if (_wasHovered)
            {
                _wasHovered = false;
                HoverExit?.Invoke();
            }
            return;
        }
        for (int i = 0; i < Behaviors.Count; i++)
            Behaviors[i].Update(ctx, this);
        Tick?.Invoke(this, ctx.Dt);
        OnUpdate(ctx);
        ApplyInsets(ctx.Styles is { CssAbsMargins: true });
        if (LayoutStamp != ctx.LayoutPass)
            ResolveOwnSize(ctx);
        LayoutChildren(ctx);
        for (int i = 0; i < Children.Count; i++)
            Children[i].Update(ctx);
        UpdateZFlags();
        TrackScroll(ctx);

        bool hovered = HoverStamp == ctx.Frame;
        if (hovered != _wasHovered)
        {
            _wasHovered = hovered;
            if (hovered)
                HoverEnter?.Invoke();
            else
                HoverExit?.Invoke();
        }
        _lastW = Width;
        _lastH = Height;
    }

    /// <summary>Style + size + layout only (no ticks, behaviours, hover events): what
    /// <see cref="Root.Layout()"/> runs so rects are valid right after building a tree.</summary>
    internal void LayoutPass(Context ctx)
    {
        if (!Visible)
            return;
        EnsureStyle(ctx);
        if (Computed.Display == UiDisplay.None)
            return;
        ApplyInsets();
        if (LayoutStamp != ctx.LayoutPass)
            ResolveOwnSize(ctx);
        LayoutChildren(ctx);
        for (int i = 0; i < Children.Count; i++)
            LayoutTree(Children[i], ctx);
        UpdateZFlags();
        _lastW = Width;
        _lastH = Height;
    }

    internal static void LayoutTree(Element e, Context ctx)
    {
        if (e is Box b)
        {
            b.LayoutPass(ctx);
            return;
        }
        if (!e.Visible)
            return;
        for (int i = 0; i < e.Children.Count; i++)
            LayoutTree(e.Children[i], ctx);
    }

    /// <summary>CSS insets: an absolute box with <c>left/top/right/bottom</c> is anchored against the
    /// parent's padding box (left + right stretch the width); a relative box is offset.</summary>
    private void ApplyInsets(bool absMargins = false)
    {
        var c = Computed;
        if (c.Absolute)
        {
            bool l = c.Left is { Mode: not SizeMode.Auto }, r = c.Right is { Mode: not SizeMode.Auto };
            bool t = c.Top is { Mode: not SizeMode.Auto }, b = c.Bottom is { Mode: not SizeMode.Auto };
            if (!(l || r || t || b))
                return;
            float bw = Parent is Box pb ? pb.Computed.BorderWidth : 0;
            // [wyrdmark-ui] UiStyleSheet.CssAbsMargins: the inset places the margin box (bw + margin on each inset side)
            var mg = absMargins ? c.Margin : default;
            float bl = bw + mg.Left, br = bw + mg.Right, bt = bw + mg.Top, bb = bw + mg.Bottom;
            var amin = AnchorMin;
            var amax = AnchorMax;
            var piv = Pivot;
            if (l && r)
            {
                amin.X = 0;
                amax.X = 1;
                piv.X = 0;
                X = InsetPx(c.Left!.Value, true) + bl;
                Width = InsetPx(c.Right!.Value, true) + br;
                _lastW = Width;
            }
            else if (l)
            {
                var v = c.Left!.Value;
                amin.X = amax.X = v.Mode == SizeMode.Percent ? v.Value * 0.01f : 0;
                X = (v.Mode == SizeMode.Percent ? v.Offset : v.Value) + bl;
                piv.X = 0;
            }   // [malleus-hud] calc offset
            else if (r)
            {
                var v = c.Right!.Value;
                amin.X = amax.X = 1 - (v.Mode == SizeMode.Percent ? v.Value * 0.01f : 0);
                X = -((v.Mode == SizeMode.Percent ? v.Offset : v.Value) + br);
                piv.X = 1;
            }
            if (t && b)
            {
                amin.Y = 0;
                amax.Y = 1;
                piv.Y = 0;
                Y = InsetPx(c.Top!.Value, false) + bt;
                Height = InsetPx(c.Bottom!.Value, false) + bb;
                _lastH = Height;
            }
            else if (t)
            {
                var v = c.Top!.Value;
                amin.Y = amax.Y = v.Mode == SizeMode.Percent ? v.Value * 0.01f : 0;
                Y = (v.Mode == SizeMode.Percent ? v.Offset : v.Value) + bt;
                piv.Y = 0;
            }   // [malleus-hud] calc offset
            else if (b)
            {
                var v = c.Bottom!.Value;
                amin.Y = amax.Y = 1 - (v.Mode == SizeMode.Percent ? v.Value * 0.01f : 0);
                Y = -((v.Mode == SizeMode.Percent ? v.Offset : v.Value) + bb);
                piv.Y = 1;
            }
            AnchorMin = amin;
            AnchorMax = amax;
            Pivot = piv;
        }
        else if (c.Relative || CssOffX != 0 || CssOffY != 0)
        {
            float ox = 0, oy = 0;
            if (c.Relative)
            {
                if (c.Left is { Mode: not SizeMode.Auto } lv)
                    ox = InsetPx(lv, true);
                else if (c.Right is { Mode: not SizeMode.Auto } rv)
                    ox = -InsetPx(rv, true);
                if (c.Top is { Mode: not SizeMode.Auto } tv)
                    oy = InsetPx(tv, false);
                else if (c.Bottom is { Mode: not SizeMode.Auto } bv)
                    oy = -InsetPx(bv, false);
            }
            CssOffX = ox;
            CssOffY = oy;
        }
    }

    private float InsetPx(Sizing v, bool horizontal)
    {
        if (v.Mode != SizeMode.Percent)
            return v.Value;
        float pw = 0, ph = 0;
        if (Parent != null)
        {
            var (_, _, w, h) = Parent.AbsoluteRect();
            pw = w;
            ph = h;
        }
        return (horizontal ? pw : ph) * v.Value * 0.01f + v.Offset;   // [malleus-hud] calc offset
    }

    /// <summary>Size a box that no layout parent sized this frame (top-level, absolute children,
    /// tooltips): its style size, else its content size. Stretched anchor axes are left alone.</summary>
    private void ResolveOwnSize(Context ctx)
    {
        var c = Computed;
        // A legacy habit: box.Width = 300 written directly. Adopt it as the style width.
        if (_lastW >= 0 && Width != _lastW && !c.Width.HasValue)
        {
            Style.Width = Width;
            c.Width = Width;
        }
        if (_lastH >= 0 && Height != _lastH && !c.Height.HasValue)
        {
            Style.Height = Height;
            c.Height = Height;
        }

        float pw = ctx.LogicalW, ph = ctx.LogicalH;
        if (Parent != null)
        {
            var (_, _, w, h) = Parent.AbsoluteRect();
            pw = w;
            ph = h;
        }
        // [malleus-hud] CSS shrink-to-fit: an absolute box placed by one horizontal inset has the containing block's width
        // minus that inset available (left: 50% + translate(-50%) centring leaves half the width, as in the browser)
        if (c.Absolute)
        {
            bool l = c.Left is { Mode: not SizeMode.Auto }, r = c.Right is { Mode: not SizeMode.Auto };
            if (l && !r)
                pw = MathF.Max(0, pw - InsetPx(c.Left!.Value, true));
            else if (r && !l)
                pw = MathF.Max(0, pw - InsetPx(c.Right!.Value, true));
        }
        bool stretchX = AnchorMin.X != AnchorMax.X, stretchY = AnchorMin.Y != AnchorMax.Y;
        if (stretchX && stretchY)
            return;
        if (stretchX)
        {
            // width comes from the anchors; height is the content height at that width
            float aw = AbsoluteRect().W;
            var c2 = Computed;
            float h = ResolveSpec(c2.Height, ph, out bool autoH);
            if (autoH)
                h = MeasureContent(ctx, MathF.Max(0, aw - c2.Padding.Horizontal), ph, false).Y + c2.Padding.Vertical;
            Height = Math.Clamp(h, c2.MinHeight, MathF.Max(c2.MinHeight, MaxH(ctx, ph)));
            return;
        }
        var m = Measure(ctx, pw, stretchY ? AbsoluteRect().H : ph);
        Width = m.X;
        if (!stretchY)
            Height = m.Y;
    }

    /// <summary>Measure this box as if it had <paramref name="availW"/>×<paramref name="availH"/>
    /// available (tooltips and custom containers use this).</summary>
    public Vector2 MeasureSelf(Context ctx, float availW, float availH) => Measure(ctx, availW, availH);

    /// <summary>Border-box size this box wants given the space available (margins excluded).</summary>
    internal Vector2 Measure(Context ctx, float availW, float availH)
    {
        EnsureStyle(ctx);
        bool sp = ctx.ShrinkPercent > 0;   // [wyrdmark-integ-ui]
        if (_mFrame == ctx.Frame && _mPass == ctx.LayoutPass && _mAw == availW && _mAh == availH && _mSp == sp)
            return _mSize;
        var c = Computed;
        var pad = c.Padding;

        float w = ResolveSpec(c.Width, availW, out bool autoW);
        // [wyrdmark-integ-ui] CSS shrink-to-fit (UiStyleSheet.CssShrinkPercent): an absolute box of auto width placed by one horizontal inset
        // measures its content with percentage widths counting as auto; inside such a measure a % width is auto
        bool shrinkOwner = autoW && c.Absolute && ctx.Styles?.CssShrinkPercent == true
                           && (c.Left is { Mode: not SizeMode.Auto }) != (c.Right is { Mode: not SizeMode.Auto });
        if (sp && !shrinkOwner && c.Width is { Mode: SizeMode.Percent } && !c.Absolute)
        {
            autoW = true;
            w = 0;
        }
        float h = ResolveSpec(c.Height, availH, out bool autoH);
        if ((autoW || autoH) && ReplacedAspect(out float iw, out float ih))
        {
            // [malleus-hud] a replaced element (img / canvas): its natural size, or the other side from its aspect ratio
            if (autoW && autoH)
            {
                w = iw + pad.Horizontal;
                h = ih + pad.Vertical;
            }
            else if (autoH)
                h = MathF.Max(0, w - pad.Horizontal) * ih / iw + pad.Vertical;
            else
                w = MathF.Max(0, h - pad.Vertical) * iw / ih + pad.Horizontal;
        }
        else if (autoW || autoH)
        {
            float innerAvailW = (autoW ? MathF.Min(availW, c.MaxWidth) : w) - pad.Horizontal;
            // CSS: a percentage height inside an auto-height box resolves as auto — measure the
            // children against an indefinite height so 100% can't inflate the parent.
            float innerAvailH = autoH ? float.PositiveInfinity : h - pad.Vertical;
            Vector2 content;
            if (shrinkOwner)
            {
                // [wyrdmark-integ-ui] CSS shrink-to-fit = min(max(min-content, available), max-content): the content measured on an
                // unbounded line (blocks take their own width, not the line's) and, when that does not fit, on a zero-width line (the
                // widest word / fixed box); percentages count as auto in both
                float avail0 = MathF.Max(0, innerAvailW);
                ctx.ShrinkPercent++;
                try
                {
                    content = MeasureContent(ctx, float.PositiveInfinity, MathF.Max(0, innerAvailH), true);
                    if (content.X > avail0)
                    {
                        float minC = MeasureContent(ctx, 0, MathF.Max(0, innerAvailH), true).X;
                        content.X = MathF.Min(MathF.Max(minC, avail0), content.X);
                    }
                }
                finally { ctx.ShrinkPercent--; }
            }
            else
                content = MeasureContent(ctx, MathF.Max(0, innerAvailW), MathF.Max(0, innerAvailH), autoW);
            if (autoW)
                w = content.X + pad.Horizontal;
            if (autoH)
            {
                if (!autoW)
                {
                    // height depends on the final width (wrapping text)
                    content = MeasureContent(ctx, MathF.Max(0, w - pad.Horizontal), MathF.Max(0, innerAvailH), false);
                }
                else if (shrinkOwner)
                {
                    // [wyrdmark-integ-ui] the shrink-to-fit box's height: its content laid out at the width it found (percentages resolved)
                    int keep = ctx.ShrinkPercent;
                    ctx.ShrinkPercent = 0;
                    try
                    {
                        content = MeasureContent(ctx, MathF.Max(0, Math.Clamp(w, c.MinWidth, MathF.Max(c.MinWidth, c.MaxWidth)) - pad.Horizontal), MathF.Max(0, innerAvailH), false);
                    }
                    finally { ctx.ShrinkPercent = keep; }
                }
                h = content.Y + pad.Vertical;
            }
        }
        w = Math.Clamp(w, c.MinWidth, MathF.Max(c.MinWidth, c.MaxWidth));
        h = Math.Clamp(h, c.MinHeight, MathF.Max(c.MinHeight, MaxH(ctx, availH)));
        _mFrame = ctx.Frame;
        _mPass = ctx.LayoutPass;
        _mAw = availW;
        _mAh = availH;
        _mSp = sp;
        _mSize = new Vector2(w, h);
        return _mSize;
    }

    /// <summary>[malleus-hud] The size of this box when its border-box width is already decided (a flex item's used main size):
    /// its own width spec is not resolved again (a 42% item measured at its 312 px was re-resolved to 42% of 312 px and its text
    /// wrapped twice as often).</summary>
    internal Vector2 MeasureWithWidth(Context ctx, float w, float availH)
    {
        EnsureStyle(ctx);
        var c = Computed;
        var pad = c.Padding;
        float h = ResolveSpec(c.Height, availH, out bool autoH);
        if (autoH && ReplacedAspect(out float iw, out float ih))
            h = MathF.Max(0, w - pad.Horizontal) * ih / iw + pad.Vertical;
        else if (autoH)
        {
            var content = MeasureContent(ctx, MathF.Max(0, w - pad.Horizontal), float.PositiveInfinity, false);
            h = content.Y + pad.Vertical;
        }
        h = Math.Clamp(h, c.MinHeight, MathF.Max(c.MinHeight, MaxH(ctx, availH)));
        return new Vector2(w, h);
    }

    /// <summary>[wyrdmark-fp-ui] The used max-height against a containing block <paramref name="containing"/> px high: a percentage
    /// max-height (UiStyleSheet.CssPercentMinMax) resolves against it; else the px value. As in CSS an indefinite containing height makes
    /// it none: an in-flow box whose parent has no definite height (auto: sized by its content), or no height known at all.</summary>
    internal float MaxH(Context ctx, float containing)
    {
        var c = Computed;
        if (c.MaxHeightPct is not { } p || ctx.Styles?.CssPercentMinMax != true)
            return c.MaxHeight;
        if (float.IsPositiveInfinity(containing) || float.IsNaN(containing))
            return float.PositiveInfinity;
        if (!c.Absolute && Parent is Box pb && pb.Computed.Height is not { Mode: SizeMode.Fixed or SizeMode.Percent }
            && pb.AnchorMin.Y == pb.AnchorMax.Y)
            return float.PositiveInfinity;
        return MathF.Max(0, containing * p.Value * 0.01f + p.Offset);
    }

    /// <summary>[malleus-hud] The natural size of a replaced element (an <c>img</c> / <c>canvas</c> box showing its image, no
    /// children): CSS sizes it from the image (a canvas with <c>width: 520px; height: auto</c> keeps its aspect).</summary>
    private bool ReplacedAspect(out float iw, out float ih)
    {
        iw = ih = 0;
        if (TagName is not ("img" or "canvas") || Children.Count > 0 || Computed.Image is not { } tex)
            return false;
        var uv = Computed.ImageUv;
        iw = MathF.Abs(uv.U1 - uv.U0) * tex.Width;
        ih = MathF.Abs(uv.V1 - uv.V0) * tex.Height;
        return iw > 0 && ih > 0;
    }

    private static float ResolveSpec(Sizing? s, float avail, out bool auto)
    {
        auto = false;
        if (!s.HasValue)
        {
            auto = true;
            return 0;
        }
        var v = s.Value;
        switch (v.Mode)
        {
            case SizeMode.Fixed:
                return v.Value;
            case SizeMode.Percent:
                return float.IsPositiveInfinity(avail) ? MathF.Max(0, v.Offset) : avail * v.Value * 0.01f + v.Offset;   // [malleus-hud] calc offset
            case SizeMode.Flex:
                if (float.IsPositiveInfinity(avail))
                {
                    auto = true;
                    return 0;
                }
                return avail;
            default:
                auto = true;
                return 0;
        }
    }

    /// <summary>Intrinsic content size (inside the padding) for the given inner space.</summary>
    protected virtual Vector2 MeasureContent(Context ctx, float innerW, float innerH, bool autoWidth)
    {
        var c = Computed;
        float tw = 0, th = 0;
        if (!string.IsNullOrEmpty(Text) && !OwnTextFlows)
        {
            var ts = c.ToTextStyle();
            bool wrap = c.TextWrap ?? true;
            ts.Wrap = false;
            _natural.Set(Text, ts);
            tw = _natural.Width;
            th = _natural.Height;
            if (wrap && tw > innerW + 0.5f)
            {
                // only text that actually overflows pays for a wrapped layout (cached per width)
                ts.Wrap = true;
                TextLayout.Set(Text, ts, innerW);
                tw = TextLayout.Width;
                th = TextLayout.Height;
            }
            if (!wrap && c.Ellipsis && !autoWidth)
                tw = MathF.Min(tw, innerW);
        }
        var cs = MeasureChildren(ctx, innerW, innerH);
        return new Vector2(MathF.Max(tw, cs.X), MathF.Max(th, cs.Y));
    }

    private Vector2 MeasureChildren(Context ctx, float innerW, float innerH)
    {
        var c = Computed;
        int n = Children.Count;
        if (n == 0)
            return Vector2.Zero;
        EnsureChildStyles(ctx);
        float gap = c.Gap, rowGap = float.IsNaN(c.RowGap) ? c.Gap : c.RowGap;
        switch (EffectiveLayout())
        {
            case UiLayout.Flow:
                return Flow(ctx, new UiRect(0, 0, innerW, innerH), place: false);
            case UiLayout.Row:
                {
                    float sum = 0, max = 0;
                    int k = 0;
                    float lineW = 0, lineH = 0, totalH = 0, widest = 0;
                    for (int i = 0; i < n; i++)
                    {
                        var ch = Children[i];
                        if (!InFlow(ch))
                            continue;
                        var m = MeasureChild(ctx, ch, innerW, innerH);
                        var mg = MarginOf(ch);
                        float cw = m.X + mg.Horizontal, chh = m.Y + mg.Vertical;
                        if (c.FlexWrap && k > 0 && lineW + gap + cw > innerW)
                        {
                            widest = MathF.Max(widest, lineW);
                            totalH += lineH + rowGap;
                            lineW = 0;
                            lineH = 0;
                            k = 0;
                        }
                        lineW += (k > 0 ? gap : 0) + cw;
                        lineH = MathF.Max(lineH, chh);
                        sum += (k > 0 ? gap : 0) + cw;
                        max = MathF.Max(max, chh);
                        k++;
                    }
                    if (c.FlexWrap)
                        return new Vector2(MathF.Max(widest, lineW), totalH + lineH);
                    if (innerW > 0 && !float.IsPositiveInfinity(innerW))
                        max = FlexRowHeight(ctx, innerW, innerH, gap, sum, max);   // [malleus-hud]
                    return new Vector2(sum, max);
                }
            case UiLayout.Column:
                {
                    float sum = 0, max = 0;
                    int k = 0;
                    for (int i = 0; i < n; i++)
                    {
                        var ch = Children[i];
                        if (!InFlow(ch))
                            continue;
                        var mg = MarginOf(ch);
                        var m = MeasureChild(ctx, ch, innerW - mg.Horizontal, innerH);
                        sum += (k > 0 ? gap : 0) + m.Y + mg.Vertical;
                        max = MathF.Max(max, m.X + mg.Horizontal);
                        k++;
                    }
                    return new Vector2(max, sum);
                }
            case UiLayout.Grid:
                return GridLayout(ctx, new UiRect(0, 0, innerW, innerH), false, false);   // [malleus-hud]
            case UiLayout.Stack:
                {
                    float mw = 0, mh = 0;
                    for (int i = 0; i < n; i++)
                    {
                        var ch = Children[i];
                        if (!InFlow(ch))
                            continue;
                        var mg = MarginOf(ch);
                        var m = MeasureChild(ctx, ch, innerW, innerH);
                        mw = MathF.Max(mw, m.X + mg.Horizontal);
                        mh = MathF.Max(mh, m.Y + mg.Vertical);
                    }
                    return new Vector2(mw, mh);
                }
            default:
                {
                    // absolute: extents of top-left point-anchored children
                    float mw = 0, mh = 0;
                    for (int i = 0; i < n; i++)
                    {
                        var ch = Children[i];
                        if (!IsDisplayed(ch) || ch.AnchorMin != Vector2.Zero || ch.AnchorMax != Vector2.Zero)
                            continue;
                        var m = MeasureChild(ctx, ch, innerW, innerH);
                        mw = MathF.Max(mw, ch.X + m.X);
                        mh = MathF.Max(mh, ch.Y + m.Y);
                    }
                    return new Vector2(mw, mh);
                }
        }
    }

    /// <summary>[malleus-hud] The height of a (non-wrapping) flex row of definite width: the children's widths resolved as
    /// <see cref="ArrangeFlex"/> does (basis, grow, shrink), each child's height measured at its used width — CSS takes the
    /// hypothetical cross size from the used main size (a <c>flex: 1</c> cell of wrapping options is as tall as at its share of
    /// the row, not at the whole row). Unchanged (<paramref name="maxContentH"/>) when nothing flexes.</summary>
    private float FlexRowHeight(Context ctx, float innerW, float innerH, float gap, float sumMaxContent, float maxContentH)
    {
        int n = Children.Count;
        bool cssFlex = ctx.Styles?.CssFlexDefaults ?? false;
        Span<float> basis = n <= 64 ? stackalloc float[n] : new float[n];
        Span<float> grow = n <= 64 ? stackalloc float[n] : new float[n];
        Span<float> shrink = n <= 64 ? stackalloc float[n] : new float[n];
        float used = 0, totalGrow = 0;
        int k = 0;
        bool anyPercent = false;
        for (int i = 0; i < n; i++)
        {
            var ch = Children[i];
            basis[i] = -1;
            if (ch is Box { Computed.Width.Mode: SizeMode.Percent })
                anyPercent = true;
            if (!InFlow(ch))
                continue;
            var b = ch as Box;
            var mg = MarginOf(ch);
            float g = b?.Computed.Grow ?? 0, sh;
            var spec = b?.Computed.Width ?? ch.WidthSpec;
            float bs;
            if (spec is { } sp && sp.Mode == SizeMode.Fixed)
            {
                bs = sp.Value;
                sh = b?.Computed.Shrink is float fs && !float.IsNaN(fs) ? fs : 0;
            }
            else if (spec is { } sp2 && sp2.Mode == SizeMode.Percent)
            {
                bs = innerW * sp2.Value * 0.01f + sp2.Offset;
                sh = 0;
            }
            else if (spec is { } sp3 && sp3.Mode == SizeMode.Flex)
            {
                bs = 0;
                g = MathF.Max(g, sp3.Value);
                sh = 1;
            }
            else
            {
                bs = MeasureChild(ctx, ch, innerW, innerH).X;
                sh = 1;
                if (g > 0 && b != null)
                    bs = 0;
            }
            if (cssFlex)
                sh = 1;
            if (b != null && !float.IsNaN(b.Computed.Shrink))
                sh = b.Computed.Shrink;
            if (b != null)
                bs = Math.Clamp(bs, b.Computed.MinWidth, MathF.Max(b.Computed.MinWidth, b.Computed.MaxWidth));
            basis[i] = bs;
            grow[i] = g;
            shrink[i] = sh;
            used += (k > 0 ? gap : 0) + bs + mg.Horizontal;
            totalGrow += g;
            k++;
        }
        float free = innerW - used;
        if (!(free > 0 && totalGrow > 0) && !(free < 0) && !anyPercent)
            return maxContentH;
        float totalShrink = 0;
        if (free < 0)
        for (int i = 0; i < n; i++)
        if (basis[i] >= 0)
            totalShrink += shrink[i] * basis[i];
        float h = 0;
        for (int i = 0; i < n; i++)
        {
            if (basis[i] < 0)
                continue;
            var ch = Children[i];
            var b = ch as Box;
            var mg = MarginOf(ch);
            float main = basis[i];
            if (free > 0 && grow[i] > 0)
                main = MathF.Min(b?.Computed.MaxWidth ?? float.PositiveInfinity, main + free * grow[i] / totalGrow);
            else if (free < 0 && totalShrink > 0 && shrink[i] > 0)
                main = MathF.Max(b?.Computed.MinWidth ?? 0, main + free * shrink[i] * main / totalShrink);
            var m = ch is Box mb ? mb.MeasureWithWidth(ctx, MathF.Max(0, main), innerH) : MeasureChild(ctx, ch, MathF.Max(0, main), innerH);
            h = MathF.Max(h, m.Y + mg.Vertical);
        }
        return h;
    }

    private static bool InFlow(Element e) => e.Visible && !(e is Box b && (b.Computed.Absolute || b.Computed.Display == UiDisplay.None));

    /// <summary>Is the element laid out / drawn at all (visible and not <c>display: none</c>)?</summary>
    internal static bool IsDisplayed(Element e) => e.Visible && !(e is Box b && b.Computed.Display == UiDisplay.None);

    /// <summary>Resolve the children's styles before this box measures / arranges them, so position,
    /// display and margins are this frame's values even on the first frame.</summary>
    private void EnsureChildStyles(Context ctx)
    {
        for (int i = 0; i < Children.Count; i++)
            if (Children[i] is Box b && b.Visible)
                b.EnsureStyle(ctx);
    }

    private static Insets MarginOf(Element e) => e is Box b ? b.Computed.Margin : Insets.Zero;

    /// <summary>Desired size of any element (styled boxes measure; labels use font metrics;
    /// classic widgets report their Width/Height or size spec).</summary>
    internal static Vector2 MeasureChild(Context ctx, Element e, float availW, float availH)
    {
        if (e is Box b)
            return b.Measure(ctx, availW, availH);
        float w = e.WidthSpec is { Mode: SizeMode.Fixed } ws ? ws.Value : e.Width;
        float h = e.HeightSpec is { Mode: SizeMode.Fixed } hs ? hs.Value : e.Height;
        if (e is Label lbl)
        {
            var f = lbl.Font ?? ctx.DefaultFont;
            if (f != null)
            {
                if (w <= 0)
                    w = f.Measure(lbl.Text) * lbl.Scale;
                if (h <= 0)
                    h = f.LineAdvance * lbl.Scale;
            }
        }
        return new Vector2(w, h);
    }

    // scratch for flex layout (UI updates are single-threaded)
    private struct FlexItem
    {
        public Element E;
        public float Basis, Main, Cross, Grow, Shrink, MinM, MaxM;
        public Insets M;
        public bool StretchCross;
        public FlexAlign Align;
        public byte MA;   // auto margins (1 top, 2 right, 4 bottom, 8 left)
    }
    private static FlexItem[] _items = new FlexItem[32];

    /// <summary>Position children according to the layout. Called every update.</summary>
    protected virtual void LayoutChildren(Context ctx)
    {
        var c = Computed;
        if (Children.Count == 0)
        {
            ContentHeight = 0;
            return;
        }
        EnsureChildStyles(ctx);
        var layout = EffectiveLayout();
        if (layout == UiLayout.Absolute)
        {
            ContentHeight = 0;
            ClampScroll();
            return;
        }
        var (ax, ay, aw, ah) = AbsoluteRect();
        var pad = c.Padding;
        var content = new UiRect(ax + pad.Left, ay + pad.Top, MathF.Max(0, aw - pad.Horizontal), MathF.Max(0, ah - pad.Vertical));
        bool scroll = c.Overflow == Overflow.Scroll;
        switch (layout)
        {
            case UiLayout.Flow:
                {
                    var size = Flow(ctx, new UiRect(content.X, content.Y - (scroll ? ScrollY : 0), content.W, content.H), place: true);
                    ContentHeight = size.Y;
                    break;
                }
            case UiLayout.Row:
                ArrangeFlex(ctx, content, true, scroll);
                if (c.Fx.FlexReverse)
                    MirrorMain(ctx, content, true);
                break;
            case UiLayout.Column:
                ArrangeFlex(ctx, content, false, scroll);
                if (c.Fx.FlexReverse && !scroll)
                    MirrorMain(ctx, content, false);
                break;
            case UiLayout.Grid:
                ArrangeGrid(ctx, content, scroll);
                break;
            case UiLayout.Stack:
                ArrangeStack(ctx, content);
                break;
        }
        ClampScroll();
    }

    /// <summary>[wyrdmark-ui] <c>row-reverse / column-reverse</c>: the laid-out line is mirrored along the main axis inside the
    /// content box, so the first item sits at the main-end edge and <c>flex-start</c> packs there (wrapped lines keep their
    /// cross-axis order, as CSS).</summary>
    private void MirrorMain(Context ctx, UiRect content, bool row)
    {
        var (ax, ay, _, _) = AbsoluteRect();
        float o = row ? 2 * (content.X - ax) + content.W : 2 * (content.Y - ay) + content.H;
        for (int i = 0; i < Children.Count; i++)
        {
            var e = Children[i];
            if (!InFlow(e) || e.LayoutStamp != ctx.LayoutPass)
                continue;
            if (row)
                e.X = o - e.X - e.Width;
            else
                e.Y = o - e.Y - e.Height;
        }
    }

    private void ClampScroll()
    {
        float view = Height - Computed.Padding.Vertical;
        float max = MathF.Max(0, ContentHeight - view);
        ScrollY = Math.Clamp(ScrollY, 0, max);
    }

    private void Place(Context ctx, Element e, float x, float y, float w, float h, float ax, float ay)
    {
        e.AnchorMin = Vector2.Zero;
        e.AnchorMax = Vector2.Zero;
        e.Pivot = Vector2.Zero;
        e.X = x - ax;
        e.Y = y - ay;
        e.Width = MathF.Max(0, w);
        e.Height = MathF.Max(0, h);
        e.LayoutStamp = ctx.LayoutPass;
    }

    private void ArrangeFlex(Context ctx, UiRect content, bool row, bool scroll)
    {
        var c = Computed;
        int n = Children.Count;
        if (_items.Length < n)
            _items = new FlexItem[Math.Max(n, _items.Length * 2)];
        var (ax, ay, _, _) = AbsoluteRect();
        float availMain = row ? content.W : (scroll ? float.PositiveInfinity : content.H);
        float availCross = row ? content.H : content.W;
        float gap = c.Gap;
        float rowGap = float.IsNaN(c.RowGap) ? gap : c.RowGap;
        bool cssFlex = ctx.Styles?.CssFlexDefaults ?? false;

        int count = 0;
        for (int i = 0; i < n; i++)
        {
            var e = Children[i];
            if (!InFlow(e))
                continue;
            ref var it = ref _items[count++];
            it = default;
            it.E = e;
            var b = e as Box;
            it.M = b?.Computed.Margin ?? Insets.Zero;
            float mMain = row ? it.M.Horizontal : it.M.Vertical;
            float mCross = row ? it.M.Vertical : it.M.Horizontal;
            Sizing? mainSpec = b != null ? (row ? b.Computed.Width : b.Computed.Height) : (row ? e.WidthSpec : e.HeightSpec);
            Sizing? crossSpec = b != null ? (row ? b.Computed.Height : b.Computed.Width) : (row ? e.HeightSpec : e.WidthSpec);
            it.Align = b?.Computed.AlignSelf ?? c.AlignItems;
            it.MA = b?.Computed.MarginAuto ?? 0;
            it.Grow = b?.Computed.Grow ?? 0;
            it.MinM = b != null ? (row ? b.Computed.MinWidth : b.Computed.MinHeight) : 0;
            it.MaxM = b != null ? (row ? b.Computed.MaxWidth : b.MaxH(ctx, c.Height is { Mode: not SizeMode.Auto } ? content.H : float.PositiveInfinity)) : float.PositiveInfinity;   // [wyrdmark-fp-ui] (a % of a definite column height; auto = none, as the measure saw it)
            float crossAvail = availCross - mCross;
            bool crossAuto = !crossSpec.HasValue || crossSpec.Value.Mode == SizeMode.Auto;
            it.StretchCross = it.Align == FlexAlign.Stretch && crossAuto && (b != null || crossSpec.HasValue || (row ? e.Height : e.Width) <= 0)
                              && (it.MA & (row ? 5 : 10)) == 0;   // cross-axis auto margins align instead of stretching

            // column: the width (cross) is known before the height (main) — text wraps to it
            if (!row)
            {
                it.Cross = it.StretchCross ? crossAvail : CrossSize(ctx, e, crossSpec, crossAvail, false, float.PositiveInfinity);
            }

            if (mainSpec.HasValue)
            {
                var s = mainSpec.Value;
                switch (s.Mode)
                {
                    case SizeMode.Fixed:
                        it.Basis = s.Value;
                        it.Shrink = b?.Computed.Shrink is float fs && !float.IsNaN(fs) ? fs : 0;
                        break;
                    case SizeMode.Percent:
                        it.Basis = float.IsPositiveInfinity(availMain) ? 0 : availMain * s.Value * 0.01f + s.Offset;
                        it.Shrink = 0;
                        break;   // [malleus-hud] calc offset
                    case SizeMode.Flex:
                        it.Basis = 0;
                        it.Grow = MathF.Max(it.Grow, s.Value);
                        it.Shrink = 1;
                        break;
                    default:
                        it.Basis = MainMeasure(ctx, e, row, availMain, it.Cross, crossAvail);
                        it.Shrink = 1;
                        break;
                }
            }
            else if (b != null)
            {
                it.Basis = MainMeasure(ctx, e, row, availMain, it.Cross, crossAvail);
                it.Shrink = 1;
            }
            else
            {
                it.Basis = MainMeasure(ctx, e, row, availMain, it.Cross, crossAvail);
                it.Shrink = 0;
            }
            if (cssFlex)
                it.Shrink = 1;   // CSS default flex-shrink: 1 for every item (opt-in)
            if (b != null && !float.IsNaN(b.Computed.Shrink))
                it.Shrink = b.Computed.Shrink;
            // CSS `flex: 1` → basis 0: growers share the free space evenly, whatever their content
            if (it.Grow > 0 && b != null && (!mainSpec.HasValue || mainSpec.Value.Mode == SizeMode.Auto) && !float.IsPositiveInfinity(availMain))
                it.Basis = 0;
            it.Basis = Math.Clamp(it.Basis, it.MinM, MathF.Max(it.MinM, it.MaxM));
            it.Main = it.Basis;
            _ = mMain;
        }

        // lines (wrap) — each line resolves flexing independently
        int lineStart = 0;
        float crossCursor = row ? content.Y : content.X;
        float totalMainUsed = 0;
        while (lineStart < count)
        {
            int lineEnd = lineStart;
            float used = 0;
            for (int i = lineStart; i < count; i++)
            {
                ref var it = ref _items[i];
                float mm = row ? it.M.Horizontal : it.M.Vertical;
                float add = (i > lineStart ? gap : 0) + it.Basis + mm;
                if (c.FlexWrap && row && i > lineStart && used + add > availMain)
                    break;
                used += add;
                lineEnd = i + 1;
            }
            if (lineEnd == lineStart)
                lineEnd = lineStart + 1;

            // flex
            float free = float.IsPositiveInfinity(availMain) ? 0 : availMain - used;
            if (free > 0)
            {
                float totalGrow = 0;
                for (int i = lineStart; i < lineEnd; i++)
                    totalGrow += _items[i].Grow;
                if (totalGrow > 0)
                {
                    for (int i = lineStart; i < lineEnd; i++)
                    {
                        ref var it = ref _items[i];
                        if (it.Grow <= 0)
                            continue;
                        it.Main = MathF.Min(it.MaxM, it.Basis + free * it.Grow / totalGrow);
                    }
                    free = 0;
                }
            }
            else if (free < 0)
            {
                float totalShrink = 0;
                for (int i = lineStart; i < lineEnd; i++)
                    totalShrink += _items[i].Shrink * _items[i].Basis;
                if (totalShrink > 0)
                {
                    for (int i = lineStart; i < lineEnd; i++)
                    {
                        ref var it = ref _items[i];
                        if (it.Shrink <= 0)
                            continue;
                        it.Main = MathF.Max(it.MinM, it.Basis + free * (it.Shrink * it.Basis) / totalShrink);
                    }
                    free = 0;
                }
            }

            // row: cross (height) depends on the final width
            float lineCross = 0;
            for (int i = lineStart; i < lineEnd; i++)
            {
                ref var it = ref _items[i];
                float mCross = row ? it.M.Vertical : it.M.Horizontal;
                if (row)
                {
                    var b = it.E as Box;
                    Sizing? crossSpec = b != null ? b.Computed.Height : it.E.HeightSpec;
                    float crossAvail = (c.FlexWrap ? float.PositiveInfinity : availCross) - mCross;
                    it.Cross = it.StretchCross && !c.FlexWrap ? availCross - mCross
                             : CrossSize(ctx, it.E, crossSpec, crossAvail, true, it.Main);
                }
                lineCross = MathF.Max(lineCross, it.Cross + mCross);
            }
            if (!c.FlexWrap)
                lineCross = availCross;
            else
                for (int i = lineStart; i < lineEnd; i++)
                {
                    ref var it = ref _items[i];
                    if (it.StretchCross)
                        it.Cross = lineCross - (row ? it.M.Vertical : it.M.Horizontal);
                }

            // justify
            float sumMain = 0;
            int k = lineEnd - lineStart;
            for (int i = lineStart; i < lineEnd; i++)
                sumMain += _items[i].Main + (row ? _items[i].M.Horizontal : _items[i].M.Vertical);
            float leftover = float.IsPositiveInfinity(availMain) ? 0 : availMain - sumMain - gap * (k - 1);
            float start = 0, between = gap;
            // CSS auto margins on the main axis take the free space before justify-content does
            byte mStart = (byte)(row ? 8 : 1), mEnd = (byte)(row ? 2 : 4);
            int autoN = 0;
            for (int i = lineStart; i < lineEnd; i++)
            {
                if ((_items[i].MA & mStart) != 0)
                    autoN++;
                if ((_items[i].MA & mEnd) != 0)
                    autoN++;
            }
            float autoPer = 0;
            if (autoN > 0)
            {
                if (leftover > 0)
                    autoPer = leftover / autoN;
            }
            else
                switch (c.Justify)
                {
                    case FlexJustify.Center:
                        start = leftover * 0.5f;
                        break;
                    case FlexJustify.End:
                        start = leftover;
                        break;
                    case FlexJustify.SpaceBetween:
                        if (k > 1 && leftover > 0)
                            between = gap + leftover / (k - 1);
                        break;
                    case FlexJustify.SpaceAround:
                        if (leftover > 0)
                        {
                            between = gap + leftover / k;
                            start = leftover / k * 0.5f;
                        }
                        break;
                    case FlexJustify.SpaceEvenly:
                        if (leftover > 0)
                        {
                            between = gap + leftover / (k + 1);
                            start = leftover / (k + 1);
                        }
                        break;
                }
            float cursor = (row ? content.X : content.Y) + start - (row ? 0 : ScrollY);
            for (int i = lineStart; i < lineEnd; i++)
            {
                ref var it = ref _items[i];
                float m0 = row ? it.M.Left : it.M.Top, m1 = row ? it.M.Right : it.M.Bottom;
                if (autoPer > 0)
                {
                    if ((it.MA & mStart) != 0)
                        m0 += autoPer;
                    if ((it.MA & mEnd) != 0)
                        m1 += autoPer;
                }
                float c0 = row ? it.M.Top : it.M.Left, c1 = row ? it.M.Bottom : it.M.Right;
                float crossSpace = lineCross - c0 - c1;
                byte cStart = (byte)(row ? 1 : 8), cEnd = (byte)(row ? 4 : 2);
                float cpos = (it.MA & (cStart | cEnd)) != 0
                    ? ((it.MA & (cStart | cEnd)) == (cStart | cEnd) ? (crossSpace - it.Cross) * 0.5f : (it.MA & cStart) != 0 ? crossSpace - it.Cross : 0)
                    : it.Align switch
                    {
                        FlexAlign.Center => (crossSpace - it.Cross) * 0.5f,
                        FlexAlign.End => crossSpace - it.Cross,
                        _ => 0,
                    };
                float mainPos = cursor + m0;
                float crossPos = crossCursor + c0 + cpos;
                if (row)
                    Place(ctx, it.E, mainPos, crossPos, it.Main, it.Cross, ax, ay);
                else
                    Place(ctx, it.E, crossPos, mainPos, it.Cross, it.Main, ax, ay);
                cursor += m0 + it.Main + m1 + (i < lineEnd - 1 ? between : 0);
            }
            totalMainUsed = MathF.Max(totalMainUsed, cursor - (row ? content.X : content.Y - ScrollY));
            crossCursor += lineCross + rowGap;
            lineStart = lineEnd;
        }
        ContentHeight = row ? (crossCursor - rowGap - content.Y) : totalMainUsed;
        for (int i = 0; i < count; i++)
            _items[i].E = null!;
    }

    // ── normal flow / inline formatting context ──────────────────────────────

    /// <summary>The layout actually used for the children: <see cref="UiLayout.Flow"/> when this is a block
    /// (column) or absolute-layout box whose in-flow children are all inline-level.</summary>
    internal UiLayout EffectiveLayout()
    {
        var l = Computed.Layout;
        if (l is not (UiLayout.Absolute or UiLayout.Column))
            return l;
        if (Computed.FlexBox)
            return l;   // [malleus-hud] a flex container's children are flex items, inline or not (CSS blockifies them)
        bool any = false, block = false;
        for (int i = 0; i < Children.Count; i++)
        {
            var ch = Children[i];
            if (!InFlow(ch))
                continue;
            if (ch is Box { Computed.Fx.Float: not 0 })
            {
                any = true;
                continue;
            }   // [malleus-hud] a float needs normal flow
            if (ch is not Box b || b.Computed.Display is not (UiDisplay.Inline or UiDisplay.InlineBlock or UiDisplay.InlineFlex))
            {
                block = true;
                continue;
            }
            any = true;
        }
        if (!any)
            return l;
        // [malleus-hud] a block container (not display: flex) with block AND inline-level children: CSS normal flow (the inline runs
        // sit in anonymous line boxes, text-align centres an inline-block button under a column of paragraphs)
        if (block)
            return l == UiLayout.Column && !Computed.FlexBox && Computed.Layout != UiLayout.Absolute ? UiLayout.Flow : l;
        return UiLayout.Flow;
    }

    /// <summary>This box's own <see cref="Text"/> is the first inline run of its flow layout (rather than
    /// a block drawn over the content box).</summary>
    private bool OwnTextFlows => !string.IsNullOrEmpty(Text) && Children.Count > 0 && EffectiveLayout() == UiLayout.Flow;

    private enum FlowKind : byte
    {
        Block, Atomic, Text
    }

    private struct FlowAtom
    {
        public Element E;
        public Box? Run;           // text runs: the box whose text this is
        public FlowKind Kind;
        public int Line, TextLine;
        public float X, W, H, Above, Y;
        public Insets M;
        public InlineAlign Va;
    }

    private struct FlowLine
    {
        public float Top, Height, Baseline, Width; public int First, Count;
    }

    /// <summary>Per-box state of an inline text run laid out by a flow parent.</summary>
    internal sealed class FlowRun
    {
        public readonly TextLayout Layout = new();
        public float[] ShiftX = Array.Empty<float>(), ShiftY = Array.Empty<float>();
        public UiRect[] Frags = Array.Empty<UiRect>();   // per-line fragment rects, box-relative
        public int Pass = -1;
        public int Lines;
    }

    private List<FlowAtom>? _flowAtoms;
    private List<FlowLine>? _flowLines;
    private List<(Box Box, int First, int End)>? _flowContainers;
    private List<(Box B, float X, float Y, float W, float H)>? _flowFloats;   // [malleus-hud]
    internal FlowRun? Run;

    /// <summary>Lines this box's text occupies as an inline run of a flow parent (0 = not an inline run).</summary>
    public int InlineLineCount => Run?.Lines ?? 0;
    /// <summary>Fragment <paramref name="line"/> of this box's inline run, relative to the box's rect.</summary>
    public UiRect InlineFragment(int line) => Run != null && line >= 0 && line < Run.Lines && line < Run.Frags.Length ? Run.Frags[line] : default;

    /// <summary>CSS normal flow inside <paramref name="content"/>: blocks stack at full width, inline-level
    /// boxes and text runs fill lines that wrap, aligned by <c>vertical-align</c> (baseline, middle, top,
    /// bottom, text-top/-bottom) and <c>text-align</c>; line boxes include the container's strut. Returns
    /// the used (width, height). With <paramref name="place"/>, children are positioned.</summary>
    private Vector2 Flow(Context ctx, UiRect content, bool place)
    {
        var atoms = _flowAtoms ??= new List<FlowAtom>();
        var lines = _flowLines ??= new List<FlowLine>();
        var conts = _flowContainers ??= new List<(Box, int, int)>();
        atoms.Clear();
        lines.Clear();
        conts.Clear();
        float W = content.W;
        bool infinite = float.IsPositiveInfinity(W) || W <= 0;
        if (infinite)
            W = float.PositiveInfinity;
        var c = Computed;

        // strut: the container's own font
        var ts0 = c.ToTextStyle();
        var face0 = ts0.Font ?? Fonts.Default;
        float size0 = ts0.Size > 0 ? ts0.Size : 16f;
        float k0 = size0 / FontFace.BaseSize;
        float lh0 = ts0.LineHeight > 0 ? size0 * ts0.LineHeight : TextLayout.NormalLineHeightPx(face0, size0);   // [malleus-fonts] Blink's rounded metrics
        float strutAbove = TextLayout.BaselineInLine(face0, size0, lh0), strutBelow = lh0 - strutAbove;
        float xHeight = size0 * 0.5f;

        float x = 0, y = 0, widest = 0;
        int lineFirst = 0;
        // [malleus-hud] floats: placed at the top of the line they start on; lines beside them are narrower
        var floats = _flowFloats ??= new List<(Box B, float X, float Y, float W, float H)>();
        floats.Clear();
        float W0 = W, leftInset = 0, leftBottom = 0, rightBottom = 0;

        void CloseLine()
        {
            int n = atoms.Count - lineFirst;
            float A = strutAbove, B = strutBelow, width = x;
            for (int i = lineFirst; i < atoms.Count; i++)
            {
                var a = atoms[i];
                float total = a.H + (a.Kind == FlowKind.Text ? 0 : a.M.Vertical);
                float above = a.Va switch
                {
                    InlineAlign.Middle => xHeight * 0.5f + total * 0.5f,
                    InlineAlign.TextTop => face0.Ascent * k0,
                    InlineAlign.TextBottom => total + face0.Descent * k0,
                    _ => a.Above,
                };
                if (a.Va is InlineAlign.Top or InlineAlign.Bottom)
                    continue;
                A = MathF.Max(A, above);
                B = MathF.Max(B, total - above);
                a.Above = above;
                atoms[i] = a;
            }
            float h = A + B;
            for (int i = lineFirst; i < atoms.Count; i++)
                if (atoms[i].Va is InlineAlign.Top or InlineAlign.Bottom)
                    h = MathF.Max(h, atoms[i].H + (atoms[i].Kind == FlowKind.Text ? 0 : atoms[i].M.Vertical));
            for (int i = lineFirst; i < atoms.Count; i++)
            {
                var a = atoms[i];
                float total = a.H + (a.Kind == FlowKind.Text ? 0 : a.M.Vertical);
                float top = a.Va switch
                {
                    InlineAlign.Top => 0,
                    InlineAlign.Bottom => h - total,
                    _ => A - a.Above
                };
                a.Y = y + top + (a.Kind == FlowKind.Text ? 0 : a.M.Top);
                a.Line = lines.Count;
                atoms[i] = a;
            }
            if (n > 0 || x > 0)
            {
                lines.Add(new FlowLine { Top = y, Height = h, Baseline = y + A, Width = width, First = lineFirst, Count = n });
                widest = MathF.Max(widest, width);
                y += h;
            }
            if (rightBottom > 0 && y >= rightBottom)
            {
                W = W0;
                rightBottom = 0;
            }
            if (leftBottom > 0 && y >= leftBottom)
            {
                leftInset = 0;
                leftBottom = 0;
            }
            x = leftInset;
            lineFirst = atoms.Count;
        }

        void AddFloat(Box b, bool right)
        {
            var mg = b.Computed.Margin;
            var m = MeasureChild(ctx, b, infinite ? float.PositiveInfinity : MathF.Max(0, W - mg.Horizontal), float.PositiveInfinity);
            float top = atoms.Count > lineFirst || x > leftInset ? (lines.Count > 0 ? y : 0) : y;
            if (right && !infinite)
            {
                floats.Add((b, W - m.X - mg.Right, top + mg.Top, m.X, m.Y));
                W = MathF.Max(0, W - m.X - mg.Horizontal);
                rightBottom = MathF.Max(rightBottom, top + m.Y + mg.Vertical);
            }
            else
            {
                floats.Add((b, leftInset + mg.Left, top + mg.Top, m.X, m.Y));
                float add = m.X + mg.Horizontal;
                leftInset += add;
                x += add;
                leftBottom = MathF.Max(leftBottom, top + m.Y + mg.Vertical);
            }
            widest = MathF.Max(widest, W0 == float.PositiveInfinity ? m.X + mg.Horizontal : 0);
        }

        void AddBlock(Element e)
        {
            if (atoms.Count > lineFirst || x > 0)
                CloseLine();
            var b = e as Box;
            var mg = MarginOf(e);
            float availW = infinite ? float.PositiveInfinity : MathF.Max(0, W - mg.Horizontal);
            bool fixedW = b != null ? b.Computed.Width is { Mode: SizeMode.Fixed or SizeMode.Percent } : e.Width > 0;
            Vector2 m;
            float w;
            if (!fixedW && !infinite)
            {
                w = availW;
                if (b != null)
                    w = Math.Clamp(w, b.Computed.MinWidth, MathF.Max(b.Computed.MinWidth, b.Computed.MaxWidth));
                m = MeasureChild(ctx, e, w, float.PositiveInfinity);
            }
            else
            {
                m = MeasureChild(ctx, e, availW, float.PositiveInfinity);
                w = m.X;
            }
            float bx = mg.Left;
            byte ma = b?.Computed.MarginAuto ?? 0;
            if (!infinite && (ma & 10) != 0)
            {
                float free = MathF.Max(0, W - mg.Horizontal - w);
                bx += (ma & 10) == 10 ? free * 0.5f : (ma & 8) != 0 ? free : 0;
            }
            atoms.Add(new FlowAtom { E = e, Kind = FlowKind.Block, X = bx, W = w, H = m.Y, M = mg, Y = y + mg.Top, Line = -1 });
            widest = MathF.Max(widest, w + mg.Horizontal);
            y += m.Y + mg.Vertical;
            lineFirst = atoms.Count;
        }

        void AddAtomic(Box b)
        {
            var mg = b.Computed.Margin;
            float avail = infinite ? float.PositiveInfinity : MathF.Max(0, W - mg.Horizontal);
            var m = MeasureChild(ctx, b, avail, float.PositiveInfinity);
            if (x > 0 && !infinite && x + m.X + mg.Horizontal > W + 0.01f)
                CloseLine();
            float above = mg.Top + b.InlineBaseline(ctx, m.X, m.Y);
            atoms.Add(new FlowAtom { E = b, Kind = FlowKind.Atomic, X = x + mg.Left, W = m.X, H = m.Y, M = mg, Above = above, Va = b.Computed.InlineAlign });
            x += m.X + mg.Horizontal;
        }

        void AddText(Box b)
        {
            var run = b.Run ??= new FlowRun();
            var ts = b.Computed.ToTextStyle();
            ts.Align = BdvEngine.TextAlign.Left;
            ts.VAlign = TextVAlign.Top;   // [malleus-hud] the flow aligns the line boxes itself (a centred run measured the whole width)
            bool wrap = b.Computed.TextWrap ?? true;
            ts.Wrap = wrap && !infinite;
            float first = infinite ? float.PositiveInfinity : MathF.Max(0, W - x);
            run.Layout.Set(b.Text, ts, W, wrap ? first : W);
            var lay = run.Layout;
            int nl = Math.Max(1, lay.LineCountPublic);
            var face = ts.Font ?? Fonts.Default;
            float size = ts.Size > 0 ? ts.Size : 16f;
            float lh = lay.LineHeightPx > 0 ? lay.LineHeightPx : TextLayout.NormalLineHeightPx(face, size);   // [malleus-fonts]
            for (int i = 0; i < nl; i++)
            {
                if (i > 0)
                    CloseLine();
                // [malleus-hud] the run's last line keeps its trailing spaces: they separate it from the next inline run of the line
                float lw = i == nl - 1 ? lay.LineFullWidth(i) : lay.LineWidth(i);
                float above = lay.LineCountPublic > 0 ? lay.LineBaseline(i) - i * lh : lh * 0.8f;
                atoms.Add(new FlowAtom { E = b, Run = b, Kind = FlowKind.Text, TextLine = i, X = x, W = lw, H = lh, Above = above, Va = InlineAlign.Baseline });
                x += lw;
            }
            run.Lines = nl;
        }

        void Walk(Box container, bool self)
        {
            if (self && !string.IsNullOrEmpty(container.Text))
                AddText(container);
            for (int i = 0; i < container.Children.Count; i++)
            {
                var ch = container.Children[i];
                if (!InFlow(ch))
                    continue;
                if (ch is Box fb && fb.Computed.Fx.Float != 0)
                {
                    AddFloat(fb, fb.Computed.Fx.Float == 2);
                    continue;
                }   // [malleus-hud]
                if (ch is Box b)
                {
                    switch (b.Computed.Display)
                    {
                        case UiDisplay.Inline:
                            {
                                // [malleus-hud] an inline box's start / end edges (margin + border + padding) take room in its line, as in CSS
                                var ip = b.Computed.Padding;
                                var im = b.Computed.Margin;
                                float lead = im.Left + ip.Left, trail = ip.Right + im.Right;
                                if (lead > 0)
                                {
                                    if (!infinite && x > 0 && x + lead > W)
                                        CloseLine();
                                    x += lead;
                                }
                                int first = atoms.Count;
                                if (!string.IsNullOrEmpty(b.Text))
                                    AddText(b);
                                b.EnsureChildStyles(ctx);
                                Walk(b, false);
                                x += trail;
                                conts.Add((b, first, atoms.Count));
                                break;
                            }
                        case UiDisplay.InlineBlock:
                        case UiDisplay.InlineFlex:
                            AddAtomic(b);
                            break;
                        default:
                            AddBlock(b);
                            break;
                    }
                }
                else
                    AddBlock(ch);
            }
        }

        Walk(this, OwnTextFlows);
        if (atoms.Count > lineFirst || x > leftInset)
            CloseLine();
        W = W0;
        foreach (var f in floats)
            y = MathF.Max(y, f.Y + f.H + f.B.Computed.Margin.Bottom);   // [malleus-hud] a float's bottom

        if (place)
        {
            float af = c.TextAlign switch
            {
                BdvEngine.TextAlign.Center => 0.5f,
                BdvEngine.TextAlign.Right => 1f,
                _ => 0f
            };
            var (ax, ay, _, _) = AbsoluteRect();
            foreach (var f in floats)
                Place(ctx, f.B, content.X + f.X, content.Y + f.Y, f.W, f.H, f.B.Parent == this ? ax : ParentX(f.B), f.B.Parent == this ? ay : ParentY(f.B));   // [malleus-hud]
            // line alignment offsets
            for (int li = 0; li < lines.Count; li++)
            {
                var ln = lines[li];
                float off = infinite ? 0 : (W - ln.Width) * af;
                for (int i = ln.First; i < ln.First + ln.Count; i++)
                {
                    var a = atoms[i];
                    a.X += off;
                    atoms[i] = a;
                }
            }
            // inline containers first (outermost first), as the union of their atoms
            for (int ci = 0; ci < conts.Count; ci++)
            {
                var (cb, f, e) = conts[ci];
                if (e <= f)
                {
                    Place(ctx, cb, content.X, content.Y + y, 0, 0, cb.Parent == this ? ax : ParentX(cb), cb.Parent == this ? ay : ParentY(cb));
                    continue;
                }
                float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
                for (int i = f; i < e; i++)
                {
                    var a = atoms[i];
                    float ty0 = a.Y, ty1 = a.Y + a.H;
                    if (a.Kind == FlowKind.Text && a.Run != null)
                    {
                        // [malleus-hud] CSS: an inline box's background / border wrap its font's content area (ascent..descent around
                        // the baseline), not the line height
                        var rts = a.Run.Computed.ToTextStyle();
                        var rf = rts.Font ?? Fonts.Default;
                        float rk = (rts.Size > 0 ? rts.Size : 16f) / FontFace.BaseSize;
                        float bl = a.Y + a.Above;
                        ty0 = bl - rf.Ascent * rk;
                        ty1 = bl - rf.Descent * rk;
                    }
                    x0 = MathF.Min(x0, a.X);
                    y0 = MathF.Min(y0, ty0);
                    x1 = MathF.Max(x1, a.X + a.W);
                    y1 = MathF.Max(y1, ty1);
                }
                {
                    var ip = cb.Computed.Padding;
                    x0 -= ip.Left;
                    x1 += ip.Right;
                    y0 -= ip.Top;
                    y1 += ip.Bottom;
                }   // [malleus-hud] its border box
                var (pxa, pya) = cb.Parent == this ? (ax, ay) : (ParentX(cb), ParentY(cb));
                Place(ctx, cb, content.X + x0, content.Y + y0, x1 - x0, y1 - y0, pxa, pya);
            }
            // text runs: shifts so each line's glyphs land on its line box
            Box? curRun = null;
            for (int i = 0; i < atoms.Count; i++)
            {
                var a = atoms[i];
                if (a.Kind == FlowKind.Text)
                {
                    var rb = a.Run!;
                    var run = rb.Run!;
                    if (rb != curRun)
                    {
                        curRun = rb;
                        if (run.ShiftX.Length < run.Lines)
                        {
                            run.ShiftX = new float[run.Lines];
                            run.ShiftY = new float[run.Lines];
                            run.Frags = new UiRect[run.Lines];
                        }
                        run.Pass = ctx.LayoutPass;
                    }
                    // the run box's rect: the union of its own fragments (and children if it's a container)
                    continue;
                }
                var (px, py) = a.E.Parent == this ? (ax, ay) : (ParentX(a.E), ParentY(a.E));
                Place(ctx, a.E, content.X + a.X, content.Y + a.Y, a.W, a.H, px, py);
            }
            // text-run boxes that are not containers (their rect is only their text); then shifts for all
            for (int i = 0; i < atoms.Count; i++)
            {
                var a = atoms[i];
                if (a.Kind != FlowKind.Text || a.TextLine != 0)
                    continue;
                var rb = a.Run!;
                if (rb == this)
                    continue;
                bool isCont = false;
                foreach (var cc in conts)
                if (cc.Box == rb)
                {
                    isCont = true;
                    break;
                }
                if (isCont)
                    continue;
                float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
                for (int j = i; j < atoms.Count; j++)
                {
                    var t = atoms[j];
                    if (t.Run != rb)
                        break;
                    x0 = MathF.Min(x0, t.X);
                    y0 = MathF.Min(y0, t.Y);
                    x1 = MathF.Max(x1, t.X + t.W);
                    y1 = MathF.Max(y1, t.Y + t.H);
                }
                var (px, py) = rb.Parent == this ? (ax, ay) : (ParentX(rb), ParentY(rb));
                Place(ctx, rb, content.X + x0, content.Y + y0, MathF.Max(0, x1 - x0), MathF.Max(0, y1 - y0), px, py);
            }
            for (int i = 0; i < atoms.Count; i++)
            {
                var a = atoms[i];
                if (a.Kind != FlowKind.Text)
                    continue;
                var rb = a.Run!;
                var run = rb.Run!;
                float rx, ry;
                if (rb == this)
                {
                    rx = content.X;
                    ry = content.Y;
                }
                else
                {
                    var r = rb.AbsoluteRect();
                    rx = r.X;
                    ry = r.Y;
                }
                var ln = lines[a.Line];
                int tl = a.TextLine;
                if (tl < run.ShiftX.Length)
                {
                    run.ShiftX[tl] = content.X + a.X - rx;
                    run.ShiftY[tl] = (content.Y + ln.Baseline) - ry - run.Layout.LineBaseline(tl);
                    run.Frags[tl] = new UiRect(content.X + a.X - rx, content.Y + ln.Baseline - a.Above - ry, a.W, a.H);
                }
            }
        }
        return new Vector2(infinite ? widest : (place ? W : MathF.Min(W, widest)), y);

        static float ParentX(Element e) => e.Parent?.AbsoluteRect().X ?? 0;
        static float ParentY(Element e) => e.Parent?.AbsoluteRect().Y ?? 0;
    }

    /// <summary>Distance from the top of this (inline-block) box to its baseline: the baseline of its first
    /// text line when it has text, else its bottom edge (CSS).</summary>
    internal float InlineBaseline(Context ctx, float w, float h)
    {
        var c = Computed;
        if (string.IsNullOrEmpty(Text))
            return h;
        var ts = c.ToTextStyle();
        ts.Wrap = false;
        _natural.Set(Text, ts);
        float textTop = c.Padding.Top;
        float innerH = h - c.Padding.Vertical;
        if (c.VerticalAlign == TextVAlign.Middle)
            textTop += (innerH - _natural.Height) * 0.5f;
        else if (c.VerticalAlign == TextVAlign.Bottom)
            textTop += innerH - _natural.Height;
        return textTop + _natural.LineBaseline(0);
    }

    private static float MainMeasure(Context ctx, Element e, bool row, float availMain, float crossKnown, float crossAvail)
    {
        if (row)
            return MeasureChild(ctx, e, availMain, crossAvail).X;
        return MeasureChild(ctx, e, crossKnown, availMain).Y;
    }

    private static float CrossSize(Context ctx, Element e, Sizing? spec, float avail, bool row, float mainKnown)
    {
        if (spec.HasValue)
        {
            var s = spec.Value;
            if (s.Mode == SizeMode.Fixed)
                return s.Value;
            if (s.Mode == SizeMode.Percent && !float.IsPositiveInfinity(avail))
                return avail * s.Value * 0.01f + s.Offset;   // [malleus-hud] calc offset
            if (s.Mode == SizeMode.Flex && !float.IsPositiveInfinity(avail))
                return avail;
        }
        if (e is not Box)
            return row ? e.Height : e.Width;
        if (row && e is Box rb && !float.IsPositiveInfinity(mainKnown))
            return rb.MeasureWithWidth(ctx, mainKnown, avail).Y;   // [malleus-hud]
        var m = row ? MeasureChild(ctx, e, mainKnown, avail) : MeasureChild(ctx, e, avail, float.PositiveInfinity);
        return row ? m.Y : m.X;
    }

    private void ArrangeGrid(Context ctx, UiRect content, bool scroll) => GridLayout(ctx, content, true, scroll);   // [malleus-hud]

    private void ArrangeStack(Context ctx, UiRect content)
    {
        var c = Computed;
        var (ax, ay, _, _) = AbsoluteRect();
        foreach (var ch in Children)
        {
            if (!InFlow(ch))
                continue;
            var b = ch as Box;
            var mg = MarginOf(ch);
            var inner = content.Inset(mg);
            float w = inner.W, h = inner.H;
            bool fixW = b != null ? b.Computed.Width is { Mode: not SizeMode.Auto } : ch.WidthSpec.HasValue || ch.Width > 0;
            bool fixH = b != null ? b.Computed.Height is { Mode: not SizeMode.Auto } : ch.HeightSpec.HasValue || ch.Height > 0;
            var align = b?.Computed.AlignSelf ?? c.AlignItems;
            byte ma = b?.Computed.MarginAuto ?? 0;
            if (ma != 0 && (!fixW || !fixH))
            {
                // auto margins: shrink-to-fit on that axis, then centre / push
                var m = MeasureChild(ctx, ch, inner.W, inner.H);
                if (!fixW && (ma & 10) != 0)
                    w = m.X;
                if (!fixH && (ma & 5) != 0)
                    h = m.Y;
            }
            if (align != FlexAlign.Stretch && (!fixW || !fixH))
            {
                var m = MeasureChild(ctx, ch, inner.W, inner.H);
                if (!fixW)
                    w = m.X;
                if (!fixH)
                    h = m.Y;
            }
            if (fixW || fixH)
            {
                var m = MeasureChild(ctx, ch, inner.W, inner.H);
                if (fixW)
                    w = m.X;
                if (fixH)
                    h = m.Y;
            }
            float fx = c.Justify switch
            {
                FlexJustify.Center => (inner.W - w) * 0.5f,
                FlexJustify.End => inner.W - w,
                _ => 0
            };
            float fy = align switch
            {
                FlexAlign.Center => (inner.H - h) * 0.5f,
                FlexAlign.End => inner.H - h,
                _ => 0
            };
            if ((ma & 10) != 0)
                fx = (ma & 10) == 10 ? (inner.W - w) * 0.5f : (ma & 8) != 0 ? inner.W - w : 0;
            if ((ma & 5) != 0)
                fy = (ma & 5) == 5 ? (inner.H - h) * 0.5f : (ma & 1) != 0 ? inner.H - h : 0;
            Place(ctx, ch, inner.X + fx, inner.Y + fy, w, h, ax, ay);
        }
        ContentHeight = content.H;
    }

    // ── z-index ────────────────────────────────────────────────────────────────

    /// <summary>Some descendant (through boxes without a z-index) has a z-index.</summary>
    internal bool ZDesc;
    internal int ZMark, ZHitMark;
    private Action<Context>? _plainChildren;

    private void UpdateZFlags()
    {
        bool z = false;
        for (int i = 0; i < Children.Count && !z; i++)
        {
            var ch = Children[i];
            if (!IsDisplayed(ch))
                continue;
            if (ch is Box b)
                z = b.Computed.ZIndex.HasValue || (b.ZDesc && !b.CreatesStack);
            else if (ch.Children.Count > 0)
                z = ZOrder.HasZ(ch);
        }
        ZDesc = z;
    }

    /// <summary>[malleus-hud] A stacking context for its descendants' z-index (CSS): <c>isolation: isolate</c>, and also a transform,
    /// filter, mask, blend mode or opacity below 1 — their z-indexed descendants are painted inside it (inside its offscreen layer /
    /// transform), not hoisted to an outer context (a rotated title leaf's corner fleurons were drawn untransformed).</summary>
    public bool CreatesStack
    {
        get
        {
            var c = Computed;
            return c.Isolate || Vis.OpCount > 0 || c.Fx.Ops != null || c.Fx.Filter != null || c.Fx.Mask != null || c.Fx.Blend != UiBlend.Normal || c.Opacity < 1f;
        }
    }

    private void RenderChildrenPlain(Context ctx)
    {
        for (int i = 0; i < Children.Count; i++)
            RenderChild(ctx, Children[i]);
    }

    /// <summary>Render the children honouring z-index stacking (what <see cref="Render"/> does between the
    /// box's own paint and its overlay) — for subclasses that override <see cref="Render"/>.</summary>
    protected void RenderChildren(Context ctx)
    {
        var c = Computed;
        if (ZDesc && (c.ZIndex.HasValue || CreatesStack || ZOrder.ScopeDepth == 0))
            ZOrder.RenderScope(this, ctx, _plainChildren ??= RenderChildrenPlain);
        else
            for (int i = 0; i < Children.Count; i++)
                RenderChild(ctx, Children[i]);
    }

    /// <summary>When a z-indexed descendant is painted by its stacking context (outside this box's own
    /// render), re-establish what this box's <see cref="Render"/> sets up for its children: by default
    /// its scale transform and its overflow clip. Returns a token for <see cref="PopDescendantState"/>.
    /// Subclasses with their own transforms / clips override both.</summary>
    protected internal virtual int PushDescendantState()
    {
        var (rx, ry, rw, rh) = AbsoluteRect();
        var rect = new UiRect(rx + Vis.TranslateX, ry + Vis.TranslateY, rw, rh);
        int token = 0;
        float scale = Vis.Scale * Scale;
        if (MathF.Abs(scale - 1f) > 0.0005f)
        {
            UiDraw.PushTransform(scale, rect.CenterX, rect.CenterY);
            token |= 1;
        }
        if (Computed.Overflow != Overflow.Visible)
        {
            UiDraw.PushClip(rect.Inset(Computed.BorderWidth));
            token |= 2;
        }
        return token;
    }

    protected internal virtual void PopDescendantState(int token)
    {
        if ((token & 2) != 0)
            UiDraw.PopClip();
        if ((token & 1) != 0)
            UiDraw.PopTransform();
    }

    // ── scrolling ────────────────────────────────────────────────────────────

    public bool CanScroll => Computed.Overflow == Overflow.Scroll && ContentHeight > Height - Computed.Padding.Vertical + 0.5f;
    public void ScrollBy(float dy)
    {
        ScrollY += dy;
        ClampScroll();
    }
    internal override bool ClipsHitTest => Computed.Overflow != Overflow.Visible;

    // ── events ───────────────────────────────────────────────────────────────

    /// <summary>Handle a (bubbled) left click. Returns true if this box consumed it.</summary>
    internal bool HandleClick(PointerEvent e)
    {
        if (Click == null && DoubleClick == null)
            return false;
        if (!Enabled)
            return true;
        // [malleus-hud] DOM dblclick: a second click on the same box within 500 ms and 4 px (after its click, as in the browser)
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        bool dbl = ReferenceEquals(_lastClickBox, this) && System.Diagnostics.Stopwatch.GetElapsedTime(_lastClickAt, now).TotalMilliseconds < 500
                   && MathF.Abs(e.X - _lastClickX) < 4 && MathF.Abs(e.Y - _lastClickY) < 4;
        _lastClickBox = dbl ? null : this;
        _lastClickAt = now;
        _lastClickX = e.X;
        _lastClickY = e.Y;
        Click?.Invoke(e);
        if (dbl)
            DoubleClick?.Invoke(e);
        return true;
    }
    /// <summary>[malleus-hud] A double click (DOM <c>dblclick</c>): fires after the second click's <see cref="Click"/>.</summary>
    public Action<PointerEvent>? DoubleClick;
    private static Box? _lastClickBox; private static long _lastClickAt; private static float _lastClickX, _lastClickY;

    internal bool HandleRightClick(PointerEvent e)
    {
        if (RightClick == null)
            return false;
        if (!Enabled)
            return true;
        RightClick(e);
        return true;
    }

    /// <summary>Simulate a click (keyboard activation, scripts).</summary>
    public void PerformClick() => HandleClick(new PointerEvent(0, 0, 0, 0, false));

    bool IDragSource.CanDrag => CanStartDrag;
    /// <summary>Whether a press on this box may start a drag right now.</summary>
    protected virtual bool CanStartDrag => OnDragStart != null && Enabled;

    public virtual DragPayload? BeginDrag(float x, float y, bool shift, bool ctrl, bool alt)
        => OnDragStart?.Invoke(new DragStartInfo(this, x, y, shift, ctrl, alt));

    public virtual DropResult DragOver(DragPayload payload)
    {
        if (OnDragOver != null)
            return OnDragOver(payload);
        if (AcceptsDrop != null)
            return AcceptsDrop(payload) ? DropResult.Accept : DropResult.Reject;
        if (OnDrop != null)
            return DropResult.Accept;
        return DropResult.None;
    }

    public virtual void DragLeave(DragPayload payload)
    {
    }

    public virtual bool Drop(DragPayload payload)
    {
        if (OnDrop == null)
            return false;
        OnDrop(payload);
        return true;
    }

    public override object? GetTooltipKey(Context ctx) => (object?)TooltipBuilder ?? TooltipText;

    public override Element? BuildTooltip(object key)
    {
        if (key is Func<Element?> f)
            return f();
        if (key is string s)
            return TooltipBox(s);
        return null;
    }

    /// <summary>The default tooltip for a string (a <see cref="TooltipPanel"/>; restyle it with a
    /// <c>TooltipPanel</c> or <c>.tooltip</c> CSS rule).</summary>
    public static Box TooltipBox(string text) => new TooltipPanel(text);

    /// <summary>Default look shared by tooltips (override with a <c>.tooltip</c> rule).</summary>
    internal static readonly UiStyle TooltipDefault = UiStyle.Css(
        "padding: 9px 12px; border-radius: 4px; max-width: 340px; font-size: 14px; line-height: 1.35;" +
        "background: linear-gradient(180deg, #1e1813, #0e0b09);" +
        "border: 1px solid #6b5432; box-shadow: 0 8px 24px rgba(0,0,0,.65), inset 0 0 14px rgba(201,161,74,.12);" +
        "color: #e8dcc4");

    // ── render ───────────────────────────────────────────────────────────────

    public override void Render(Context ctx)
    {
        if (!Visible || Computed.Display == UiDisplay.None)
            return;
        float alpha = EffectiveAlpha;
        if (alpha <= 0.002f)
            return;
        var c = Computed;
        var (rx, ry, rw, rh) = AbsoluteRect();
        var rect = new UiRect(rx + Vis.TranslateX, ry + Vis.TranslateY, rw, rh);
        float scale = Vis.Scale * Scale;
        // [malleus-hud] the CSS transform list (with % of the box), filter / mask / blend / backdrop: an offscreen layer when
        // the result can't be drawn directly (rotation, mirroring, non-uniform scale, blur, shadows of a subtree, masks …)
        var fx = c.Fx;
        if (fx.Hidden && !HasVisibleDescendant(this))
            return;   // [malleus-hud] visibility: hidden (a visible child still paints)
        bool hasOps = Vis.OpCount > 0;
        System.Numerics.Matrix3x2 m = default;
        bool affineSimple = true;
        float simpleScale = 1, simpleDx = 0, simpleDy = 0;
        if (hasOps)
        {
            m = OpsMatrix(rect);
            affineSimple = MathF.Abs(m.M12) < 1e-5f && MathF.Abs(m.M21) < 1e-5f && MathF.Abs(m.M11 - m.M22) < 1e-5f && m.M11 > 0;
            // x' = x·s + M31 = cx + (x − cx)·s + d  →  d = M31 − cx·(1 − s)
            if (affineSimple)
            {
                simpleScale = m.M11;
                simpleDx = m.M31 - rect.CenterX * (1 - m.M11);
                simpleDy = m.M32 - rect.CenterY * (1 - m.M22);
            }
        }
        if (fx.Backdrop != null)
            UiCompositor.Backdrop(rect, c.Radius, fx.Backdrop);
        bool leafFilter = fx.Filter != null && IsLeafImage;
        bool directBlend = fx.Blend is UiBlend.Screen or UiBlend.Multiply or UiBlend.Add
                           && !(hasOps && !affineSimple)
                           && (fx.Filter == null || leafFilter)
                           && fx.Mask == null
                           && IsDirectBlendLeaf(ctx, c);
        bool layer = (hasOps && !affineSimple) || (fx.Filter != null && !leafFilter) || fx.Mask != null || (fx.Blend != UiBlend.Normal && !directBlend);
        UiCompositor.Layer? L = null;
        if (layer)
        {
            float pad = fx.Filter?.Extent ?? 0;
            L = UiCompositor.Begin(InkBounds(rect), pad + 2, _fxLayer ??= new UiLayerCache(this, 0));   // [wyrdmark-perf-ui] retained
        }
        bool xf = !layer && (MathF.Abs(scale - 1f) > 0.0005f || (hasOps && affineSimple && (MathF.Abs(simpleScale - 1) > 1e-5f || simpleDx != 0 || simpleDy != 0)));
        if (xf)
        {
            if (hasOps && affineSimple)
                UiDraw.PushTransform(scale * simpleScale, rect.CenterX, rect.CenterY, simpleDx, simpleDy);
            else
                UiDraw.PushTransform(scale, rect.CenterX, rect.CenterY);
        }
        var prevBlend = UiBlend.Normal;
        if (directBlend)
        {
            prevBlend = UiDraw.CurrentBlend;
            UiDraw.SetBlend(fx.Blend);
        }
        RenderBody(ctx, rect, alpha, c, leafFilter);
        if (directBlend)
            UiDraw.SetBlend(prevBlend);
        if (xf)
            UiDraw.PopTransform();
        // (a layer takes the whole transform, the simple translate / scale too — `translate(-50%)` + a drop-shadow lost its shift)
        if (L != null)
            UiCompositor.End(L, leafFilter ? null : fx.Filter, fx.Mask, rect, 1, fx.Blend, m, hasOps);
    }

    internal static bool DirectBlendEnabled = Environment.GetEnvironmentVariable("BDV_UI_DIRECT_BLEND") != "0";
    internal static bool? DirectBlendAB;
    /// <summary>[perf] Single-quad leaf box whose <c>mix-blend-mode</c> (Screen / Multiply / Add) can be drawn directly with
    /// hardware blend factors instead of allocating an offscreen render target and extra render pass.</summary>
    private bool IsDirectBlendLeaf(Context ctx, ComputedStyle c)
        => (DirectBlendAB ?? DirectBlendEnabled)
           && GetType() == typeof(Box)
           && Children.Count == 0
           && string.IsNullOrEmpty(Text)
           && Behaviors.Count == 0
           && Vis.ShadowCount == 0
           && c.OutlineWidth <= 0
           && Vis.BorderWidth <= 0 && !HasSideBorders && c.Fx.BorderImage == null
           && c.Fx.BgLayers == null
           && c.Overflow != Overflow.Scroll
           && !(Vis.Background.IsVisible && c.Image != null)
           && (c.Image == null || c.ImageFit != ImageFit.NineSlice)
           && (ctx.Root == null || ctx.Root.Focused != this);

    /// <summary>[wyrdmark-perf-ui] This box's retained layers (UiCompositor.Retain.cs): the filter / mask / blend / transform layer and
    /// the rounded overflow clip.</summary>
    private UiLayerCache? _fxLayer, _roundLayer;

    private static bool HasVisibleDescendant(Element e)
    {
        foreach (var ch in e.Children)
        if (ch is Box b && b.Visible && (!b.Computed.Fx.Hidden || HasVisibleDescendant(b)))
            return true;
        return false;
    }

    /// <summary>[malleus-hud] Everything the box draws (self, text, content, children, scrollbar, overlay, focus ring).</summary>
    private void RenderBody(Context ctx, in UiRect rect, float alpha, ComputedStyle c, bool leafFilter)
    {
        var mod = EffectiveModulate;
        if (c.Fx.Hidden)
        {
            RenderChildren(ctx);
            return;
        }   // [malleus-hud] visibility: hidden — only a visible descendant paints
        for (int i = 0; i < Behaviors.Count; i++)
            Behaviors[i].Render(ctx, this);
        var run = Run != null && Run.Pass == ctx.LayoutPass ? Run : null;
        if (run != null && c.Display == UiDisplay.Inline && run.Lines > 1)
            for (int i = 0; i < run.Lines; i++)
                DrawBox(new UiRect(rect.X + run.Frags[i].X, rect.Y + run.Frags[i].Y, run.Frags[i].W, run.Frags[i].H), alpha, mod);
        else
            DrawBox(rect, alpha, mod, leafFilter);
        if (!string.IsNullOrEmpty(Text))
        {
            if (run != null)
                DrawRun(run, rect, alpha, mod);
            else
                DrawText(rect, alpha, mod);
            if (c.Fx.TextDecoration != 0)
                DrawDecoration(run, rect, alpha, mod);
        }
        DrawContent(ctx, rect, alpha);

        bool clip = c.Overflow != Overflow.Visible;
        if (clip)
            UiDraw.PushClip(rect.Inset(c.BorderWidth));
        // [wyrdmark-ui] UiStyleSheet.CssRoundClip: a rounded overflow clip — the children through the rounded rect's alpha mask
        UiCompositor.Layer? roundL = null;
        UiMask? roundM = null;
        UiRect roundR = default;
        if (clip && !c.Radius.IsZero && Children.Count > 0 && ctx.Styles is { CssRoundClip: true } && Gfx.Ctx != null)
        {
            roundR = rect.Inset(c.BorderWidth);
            roundM = RoundClipMask(roundR, c.BorderWidth > 0 ? c.Radius.Grow(-c.BorderWidth) : c.Radius);
            if (roundM != null)
                roundL = UiCompositor.Begin(roundR, 1, _roundLayer ??= new UiLayerCache(this, 1));   // [wyrdmark-perf-ui] retained
        }
        RenderChildren(ctx);
        if (roundL != null)
            UiCompositor.End(roundL, null, roundM, roundR, 1, UiBlend.Normal, System.Numerics.Matrix3x2.Identity, false);
        if (clip)
            UiDraw.PopClip();
        if (c.Overflow == Overflow.Scroll)
            DrawScrollbar(ctx, rect, alpha);

        DrawOverlay(ctx, rect, alpha);
        if (ctx.Root != null && ctx.Root.Focused == this && ctx.Root.FocusVisible)
            UiDraw.Box(rect.Expand(3), Paint.None, c.Radius.Grow(3), 2f, UiColor.MulAlpha(UiTheme.FocusRing, alpha));
    }

    /// <summary>Paint shadows, outline, background (solid/gradient), image, inner glows and border.</summary>
    protected void DrawBox(in UiRect r, float alpha, Color mod) => DrawBox(r, alpha, mod, false);
    private void DrawBox(in UiRect r, float alpha, Color mod, bool leafFilter)
    {
        var c = Computed;
        var radii = c.Radius;
        int sc = Vis.ShadowCount;
        bool anyInset = false;
        for (int i = sc - 1; i >= 0; i--)
        {
            var s = Vis.ShadowAt(i);
            if (s.Inset)
            {
                anyInset = true;
                continue;
            }
            if (!s.IsVisible)
                continue;
            UiDraw.Shadow(r, radii, s.X, s.Y, s.Blur, s.Spread, Col(s.Color, alpha, mod));
        }
        if (c.OutlineWidth > 0 && Vis.OutlineColor.A > 0)
        {
            float o = c.OutlineOffset + c.OutlineWidth;
            UiDraw.Box(r.Expand(o), Paint.None, radii.Grow(o), c.OutlineWidth, Col(Vis.OutlineColor, alpha, mod));
        }
        float bw = Vis.BorderWidth;
        bool hasImage = c.Image != null;
        bool separateBorder = (hasImage || anyInset) && bw > 0;
        var bg = Vis.Background.Modulate(mod).MulAlpha(alpha);
        float rot = Vis.Rotate * MathF.PI / 180f;
        var layers = c.Fx.BgLayers;   // [malleus-hud] CSS background layers (drawn over the colour, the first on top)
        bool sides = HasSideBorders;
        if (sides)
        {
            separateBorder = false;
        }
        // [wyrdmark-ui] background-clip: the colour and the layers paint inside the padding (or content) box; a border image
        // replaces the border's own drawing (CssBorderImage.cs)
        bool clipBg = c.Fx.BgClip != 0, borderImg = c.Fx.BorderImage != null;
        if (clipBg || borderImg)
        {
            var br = clipBg ? BgClipRect(r) : r;
            var brad = clipBg ? radii.Grow(-MathF.Max(0, bw)) : radii;
            if (bg.IsVisible)
                UiDraw.Box(br, bg, brad, 0, default, rot);
            if (layers != null)
                DrawBgLayers(layers, br, brad, alpha, mod);
            if (!(borderImg && DrawBorderImage(r, alpha, mod)) && !sides && bw > 0 && !separateBorder)
                UiDraw.Box(r, Paint.None, radii, bw, Col(Vis.BorderColor, alpha, mod), rot, c.Fx.BorderDash);
            if (borderImg)
            {
                separateBorder = false;
                sides = false;
            }
        }
        else
        {
            if (bg.IsVisible || (!separateBorder && bw > 0 && !sides && layers == null))
                UiDraw.Box(r, bg, radii, separateBorder || sides || layers != null ? 0 : bw, Col(Vis.BorderColor, alpha, mod), rot, c.Fx.BorderDash);
            if (layers != null)
            {
                DrawBgLayers(layers, r, radii, alpha, mod);
                if (!sides && bw > 0)
                    UiDraw.Box(r, Paint.None, radii, bw, Col(Vis.BorderColor, alpha, mod), rot, c.Fx.BorderDash);
            }
        }
        if (hasImage)
        {
            if (leafFilter)
                DrawFilteredImage(r, alpha, mod);
            else
                DrawImage(r, alpha, mod);
        }
        if (sides)
            DrawSideBorders(r, alpha, mod, radii, Vis.OpCount > 0 ? 0 : rot);   // [wyrdmark-fp-ui] (a transform list turns the whole layer)
        if (anyInset)
            for (int i = sc - 1; i >= 0; i--)
            {
                var s = Vis.ShadowAt(i);
                if (!s.Inset || !s.IsVisible)
                    continue;
                UiDraw.InsetShadow(r, radii, s.X, s.Y, s.Blur, s.Spread, Col(s.Color, alpha, mod));
            }
        if (separateBorder)
            UiDraw.Box(r, Paint.None, radii, bw, Col(Vis.BorderColor, alpha, mod), rot, c.Fx.BorderDash);
    }

    private void DrawImage(in UiRect r, float alpha, Color mod)
    {
        var c = Computed;
        var tex = c.Image!;
        var tint = Col(Vis.ImageTint, alpha, mod);
        var uv = c.ImageUv;
        float tw = MathF.Abs(uv.U1 - uv.U0) * tex.Width, th = MathF.Abs(uv.V1 - uv.V0) * tex.Height;
        var content = r.Inset(c.Padding);
        switch (c.ImageFit)
        {
            case ImageFit.NineSlice:
                UiDraw.NineSlice(tex, r, c.ImageSlice, tint, c.ImageSliceScale, uv);
                break;
            case ImageFit.Contain:
                {
                    if (tw <= 0 || th <= 0)
                        return;
                    float k = MathF.Min(content.W / tw, content.H / th);
                    float w = tw * k, h = th * k;
                    UiDraw.Image(tex, new UiRect(content.X + (content.W - w) * 0.5f, content.Y + (content.H - h) * 0.5f, w, h), uv, tint,
                        default, c.Grayscale);
                    break;
                }
            case ImageFit.Cover:
                {
                    if (tw <= 0 || th <= 0)
                        return;
                    float k = MathF.Max(r.W / tw, r.H / th);
                    float vw = r.W / k / tw, vh = r.H / k / th;   // visible fraction of the source
                    float du = (uv.U1 - uv.U0), dv = (uv.V1 - uv.V0);
                    float u0 = uv.U0 + du * (1 - vw) * 0.5f, v0 = uv.V0 + dv * (1 - vh) * 0.5f;
                    UiDraw.Image(tex, r, new UvRect(u0, v0, u0 + du * vw, v0 + dv * vh), tint, c.Radius, c.Grayscale);
                    break;
                }
            case ImageFit.Center:
                UiDraw.Image(tex, new UiRect(content.CenterX - tw * 0.5f, content.CenterY - th * 0.5f, tw, th), uv, tint, default, c.Grayscale);
                break;
            default:
                UiDraw.Image(tex, r, uv, tint, c.Radius, c.Grayscale);
                break;
        }
    }

    /// <summary>Text laid out by a flow parent (an inline run, or this box's own text in its flow).</summary>
    private void DrawRun(FlowRun run, in UiRect r, float alpha, Color mod)
    {
        var c = Computed;
        var ts = c.ToTextStyle();
        ts.Color = UiColor.Mul(Vis.TextColor, mod);
        ts.Align = BdvEngine.TextAlign.Left;
        ts.VAlign = TextVAlign.Top;
        float x = r.X, y = r.Y;
        if (run == Run && Children.Count > 0 && c.Display != UiDisplay.Inline)
        {
            // own text in this box's flow: shifts are relative to the content box
            x += c.Padding.Left;
            y += c.Padding.Top - (c.Overflow == Overflow.Scroll ? ScrollY : 0);
        }
        run.Layout.LineShiftX = run.ShiftX;
        run.Layout.LineShift = run.ShiftY;
        run.Layout.Draw(x, y, 0, 0, ts, alpha);
        run.Layout.LineShiftX = null;
        run.Layout.LineShift = null;
    }

    private void DrawText(in UiRect r, float alpha, Color mod)
    {
        var c = Computed;
        var ts = c.ToTextStyle();
        ts.Color = UiColor.Mul(Vis.TextColor, mod);
        // [malleus-hud] a flex container's text is an anonymous flex item: justify-content / align-items place it
        if (Children.Count == 0 && c.Layout is UiLayout.Row or UiLayout.Column)
        {
            var main = c.Justify;
            var cross = c.AlignItems;
            TextAlign H(FlexJustify j) => j switch
            {
                FlexJustify.Center or FlexJustify.SpaceAround or FlexJustify.SpaceEvenly => TextAlign.Center,
                FlexJustify.End => TextAlign.Right,
                _ => ts.Align
            };
            TextVAlign V(FlexJustify j) => j switch
            {
                FlexJustify.Center or FlexJustify.SpaceAround or FlexJustify.SpaceEvenly => TextVAlign.Middle,
                FlexJustify.End => TextVAlign.Bottom,
                _ => TextVAlign.Top
            };
            TextAlign HA(FlexAlign a) => a switch
            {
                FlexAlign.Center => TextAlign.Center,
                FlexAlign.End => TextAlign.Right,
                _ => ts.Align
            };
            TextVAlign VA(FlexAlign a) => a switch
            {
                FlexAlign.Center => TextVAlign.Middle,
                FlexAlign.End => TextVAlign.Bottom,
                _ => TextVAlign.Top
            };
            if (c.Layout == UiLayout.Row)
            {
                ts.Align = H(main);
                ts.VAlign = VA(cross);
            }
            else
            {
                ts.VAlign = V(main);
                ts.Align = HA(cross);
            }
        }
        bool wrap = c.TextWrap ?? true;
        var content = r.Inset(c.Padding);
        ts.Wrap = false;
        _natural.Set(Text, ts);
        if (_natural.Width <= content.W + 0.5f || (!wrap && !c.Ellipsis))
        {
            _natural.Draw(content.X, content.Y, content.W, content.H, ts, alpha);
            return;
        }
        ts.Wrap = wrap;
        TextLayout.Set(Text, ts, content.W);
        TextLayout.Draw(content.X, content.Y, content.W, content.H, ts, alpha);
    }

    // ── scrollbar ──────────────────────────────────────────────────────────────

    private float _lastScrollY, _scrollShownAt = -1e9f;
    internal int ThumbHotFrame = -1;
    internal bool ThumbDragging;
    /// <summary>The pointer is over this box's scrollbar thumb, or dragging it.</summary>
    public bool ScrollbarThumbHot => ThumbDragging || (FindRoot() is { } r && ThumbHotFrame == r.Frame);

    /// <summary>Seconds of UI time since this box last scrolled (overlay scrollbars fade after it).</summary>
    public float SinceScrolled(Context ctx) => ctx.Time - _scrollShownAt;

    private void TrackScroll(Context ctx)
    {
        if (ScrollY != _lastScrollY)
        {
            _lastScrollY = ScrollY;
            _scrollShownAt = ctx.Time;
        }
    }

    /// <summary>Scrollbar track and thumb in logical px (null when there is no bar to show / grab).</summary>
    internal bool ScrollbarGeometry(in UiRect r, out UiRect track, out UiRect thumb, out bool overflowing)
    {
        var c = Computed;
        track = thumb = default;
        overflowing = false;
        if (c.Overflow != Overflow.Scroll || c.Scrollbar == ScrollbarMode.None)
            return false;
        float view = r.H - c.Padding.Vertical;
        overflowing = ContentHeight > view + 0.5f;
        if (!overflowing && c.Scrollbar != ScrollbarMode.Always)
            return false;
        float w = c.ScrollbarWidth < 0 ? 3 : c.ScrollbarWidth;
        if (w <= 0)
            return false;
        float trackH = r.H - 2 * c.ScrollbarInsetV;
        float x = r.Right - c.ScrollbarInsetRight - w;
        track = new UiRect(x, r.Y + c.ScrollbarInsetV, w, trackH);
        if (overflowing)
        {
            float thumbH = MathF.Max(c.ScrollbarMinThumb, trackH * view / ContentHeight);
            float t = ScrollY / MathF.Max(1, ContentHeight - view);
            thumb = new UiRect(x, r.Y + c.ScrollbarInsetV + (trackH - thumbH) * t, w, thumbH);
        }
        return true;
    }

    /// <summary>Overlay scrollbars: 1 while shown, fading to 0 over the last 0.4 s of
    /// <c>-ui-scrollbar-fade</c>; other modes: 1.</summary>
    internal float ScrollbarFadeAlpha(Context ctx)
    {
        var c = Computed;
        if (c.Scrollbar != ScrollbarMode.Overlay)
            return 1;
        if (ThumbDragging || ThumbHotFrame == ctx.Frame)
            return 1;
        float since = ctx.Time - _scrollShownAt;
        float total = MathF.Max(0.01f, c.ScrollbarFade), hold = MathF.Max(0, total - 0.4f);
        if (since >= total)
            return 0;
        return since < hold ? 1 : 1 - (since - hold) / MathF.Max(1e-3f, total - hold);
    }

    /// <summary>Pointer over the bar area: overlay bars appear; returns whether the point grabs the bar.</summary>
    internal bool ScrollbarHit(Context ctx, float x, float y, out bool onThumb, out UiRect thumb, out UiRect track)
    {
        onThumb = false;
        var (rx, ry, rw, rh) = AbsoluteRect();
        var r = new UiRect(rx, ry, rw, rh);
        if (!ScrollbarGeometry(r, out track, out thumb, out bool overflowing) || !overflowing)
            return false;
        // grab zone: the track ± 2 px (content right next to it stays clickable)
        if (x < track.X - 2 || x > track.Right + 2 || y < r.Y || y > r.Bottom)
            return false;
        // an overlay bar is only grabbable while it shows (after a scroll, or while dragged / hovered)
        if (Computed.Scrollbar == ScrollbarMode.Overlay && ScrollbarFadeAlpha(ctx) <= 0)
            return false;
        if (Computed.Scrollbar == ScrollbarMode.Overlay)
            _scrollShownAt = MathF.Max(_scrollShownAt, ctx.Time - 0.0001f);   // keep it up while pointed at
        onThumb = y >= thumb.Y && y <= thumb.Bottom;
        return true;
    }

    /// <summary>Drag the thumb so its top sits at <paramref name="thumbTop"/> (logical px).</summary>
    internal void DragThumbTo(float thumbTop, in UiRect track, float thumbH)
    {
        float view = Height - Computed.Padding.Vertical;
        float range = MathF.Max(1, ContentHeight - view);
        float travel = MathF.Max(1, track.H - thumbH);
        ScrollY = Math.Clamp((thumbTop - track.Y) / travel, 0, 1) * range;
        ClampScroll();
    }

    /// <summary>Page the content one view toward <paramref name="dir"/> (track clicks).</summary>
    internal void ScrollPage(int dir) => ScrollBy(dir * MathF.Max(16, Height - Computed.Padding.Vertical - 16));

    /// <summary>Opacity the scrollbar was last drawn with (0 = hidden / faded out, 1 = fully shown).</summary>
    public float ScrollbarOpacity
    {
        get; private set;
    }

    /// <summary>Draw the scrollbar for the border-box <paramref name="r"/> (per the box's scrollbar style);
    /// <see cref="Render"/> calls it, subclasses that override <see cref="Render"/> can too.</summary>
    protected void DrawScrollbar(Context ctx, in UiRect r, float alpha)
    {
        ScrollbarOpacity = 0;
        if (!ScrollbarGeometry(r, out var track, out var thumb, out bool overflowing))
            return;
        var c = Computed;
        float fade = ScrollbarFadeAlpha(ctx);
        ScrollbarOpacity = fade;
        if (fade <= 0)
            return;
        float a = alpha * fade;
        float rad = track.W * 0.5f;
        bool wk = c.Fx.SbWebkit;   // [malleus-glue] a ::-webkit-scrollbar bar: square track, the thumb's own radius, no hover tint
        if ((c.Scrollbar != ScrollbarMode.Overlay || c.ScrollbarTrack.HasValue) && (!wk || c.ScrollbarTrack is { A: > 0 }))
            UiDraw.Rect(track.X, track.Y, track.W, track.H, UiColor.MulAlpha(c.ScrollbarTrack ?? new Color(255, 255, 255, 18), a), wk ? 0 : rad);
        if (!overflowing)
            return;
        bool hot = !wk && (ThumbDragging || ThumbHotFrame == ctx.Frame);
        var col = c.ScrollbarThumb ?? UiTheme.GoldDim;
        if (hot)
            col = c.ScrollbarThumb is { } tc ? UiColor.Lerp(tc, new Color(255, 255, 255, tc.A), 0.35f) : UiTheme.Gold;
        float trad = wk ? (float.IsNaN(c.Fx.SbThumbRadius) ? 0 : MathF.Min(c.Fx.SbThumbRadius, MathF.Min(thumb.W, thumb.H) * 0.5f)) : rad;
        if (col.A > 0)
            UiDraw.Rect(thumb.X, thumb.Y, thumb.W, thumb.H, UiColor.MulAlpha(col, a), trad);
    }

    /// <summary>Apply element modulate + alpha to a colour.</summary>
    protected static Color Col(Color c, float alpha, Color mod) => UiColor.MulAlpha(UiColor.Mul(c, mod), alpha);
}

/// <summary>DOM-style class list of a <see cref="Box"/> (see <see cref="Box.ClassList"/>).</summary>
public readonly struct UiClassList
{
    private readonly Box _b;
    internal UiClassList(Box b)
    {
        _b = b;
    }
    public int Count => _b.ClassNames.Length;
    public string this[int i] => _b.ClassNames[i];
    public bool Contains(string name) => _b.HasClass(name);
    /// <summary>Add one or more space-separated classes (no-op for ones already present).</summary>
    public Box Add(string names)
    {
        if (names.IndexOf(' ') < 0 && (names.Length == 0 || _b.HasClass(names)))
            return _b;   // [malleus-kernel] no garbage when already present (per-frame toggles)
        string? cur = _b.Classes;
        foreach (var n in names.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (!_b.HasClass(n))
                cur = string.IsNullOrEmpty(cur) ? n : cur + " " + n;
        _b.Classes = cur;
        return _b;
    }
    public Box Remove(string name)
    {
        if (!_b.HasClass(name))
            return _b;
        _b.Classes = string.Join(' ', _b.ClassNames.Where(c => c != name));
        return _b;
    }
    /// <summary>Add when <paramref name="on"/>, remove otherwise.</summary>
    public Box Toggle(string name, bool on) => on ? Add(name) : Remove(name);
    public Box Toggle(string name) => Toggle(name, !_b.HasClass(name));
    public Box Replace(string oldName, string newName)
    {
        Remove(oldName);
        return Add(newName);
    }
    public IEnumerator<string> GetEnumerator() => ((IEnumerable<string>)_b.ClassNames).GetEnumerator();
    public override string ToString() => _b.Classes ?? "";
}

/// <summary>The box a string tooltip is shown in: dark gradient, thin gold border, shadow, rich
/// text, max 340px wide. Use it as the root of custom tooltip content to get the same frame.</summary>
public class TooltipPanel : Box
{
    public TooltipPanel()
    {
        Classes = "tooltip";
    }
    public TooltipPanel(string text) : this() { Text = text; Style.Rich = true; }
    protected override UiStyle? DefaultStyle => TooltipDefault;
}
