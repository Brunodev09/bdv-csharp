namespace BdvEngine.Dom.Css;

/// <summary>Running CSS transitions and @keyframes animations of one element.</summary>
internal sealed class AnimState
{
    public readonly Dictionary<P, RunningTransition> Transitions = new();
    public readonly List<RunningAnimation> Animations = new();
    /// <summary>Web Animations (<c>element.animate</c>) targeting the element, in composite order.</summary>
    public readonly List<Animation> Web = new();
    public bool Active => Transitions.Count > 0 || LiveAnimations || Web.Count > 0;
    /// <summary>A keyframe animation that has not finished (finished ones stay listed, so a restyle doesn't restart them — CSS
    /// restarts an animation only when its name changes or the element starts being rendered again).</summary>
    public bool LiveAnimations
    {
        get
        {
            foreach (var a in Animations)
            if (!a.Finished)
                return true;
            return false;
        }
    }
}

internal sealed class RunningTransition
{
    public object From = null!, To = null!;
    public double StartMs, DurationMs, DelayMs;
    public Timing Timing = Timing.Ease;
    /// <summary>[dom-fixes] Paused through its CSSTransition object (the time it was paused at), -1 = running.</summary>
    public double PausedAt = -1;
    /// <summary>[dom-fixes] Its getAnimations() object (created on first use).</summary>
    public CSSTransition? Obj;
}

internal sealed class RunningAnimation
{
    public string Name = "";
    public AnimationDef Def = null!;
    public KeyframesRule Rule = null!;
    /// <summary>Start time; NaN = pending: starts when the element is next composed while rendered (it was created, or
    /// its subtree left display: none, while not rendered).</summary>
    public double StartMs;
    public double PausedAt = -1;
    public bool Finished;
    /// <summary>[dom-fixes] Its getAnimations() object (created on first use); cancelled through it (stays off until the name changes).</summary>
    public CSSAnimation? Obj;
    public bool Cancelled;
    /// <summary>Settled for a capture (<see cref="Animations.Settle"/>): the CSS play state no longer resumes it.</summary>
    public bool Pinned;
    // keyframe styles computed for this element (offset, style, props present, timing)
    public List<(float offset, ComputedStyle style, HashSet<P> props, Timing? timing)>? Frames;
    public int FramesBaseVersion = -1;
    public object? FramesBase;
}

/// <summary>CSS transitions + animations: interpolated values layered over the cascade, advanced every DOM tick.</summary>
internal static class Animations
{
    private static readonly HashSet<Element> _active = new();

    /// <summary>Properties that interpolate (others are discrete).</summary>
    private static readonly P[] Animatable =
    {
        P.Opacity, P.Transform, P.Translate, P.Rotate, P.Scale, P.Width, P.Height, P.Top, P.Right, P.Bottom, P.Left,
        P.MinWidth, P.MinHeight, P.MaxWidth, P.MaxHeight, P.MarginTop, P.MarginRight, P.MarginBottom, P.MarginLeft,
        P.PaddingTop, P.PaddingRight, P.PaddingBottom, P.PaddingLeft, P.Color, P.BackgroundColor,
        P.BorderTopColor, P.BorderRightColor, P.BorderBottomColor, P.BorderLeftColor, P.OutlineColor, P.BorderTopWidth, P.BorderRightWidth,
        P.BorderBottomWidth, P.BorderLeftWidth, P.BoxShadow, P.TextShadow, P.Filter, P.FontSize, P.LetterSpacing, P.Visibility, P.ZIndex,
        P.FlexGrow, P.FlexShrink, P.FlexBasis, P.RowGap, P.ColumnGap, P.BackgroundPositionX, P.BackgroundPositionY, P.TransformOrigin,
        P.BorderTopLeftRadius, P.BorderTopRightRadius, P.BorderBottomRightRadius, P.BorderBottomLeftRadius, P.OutlineWidth, P.OutlineOffset,
        P.LineHeight, P.TextIndent, P.WordSpacing, P.FontWeight,
    };

    private static readonly Dictionary<string, P> _byName = Animatable.ToDictionary(p => Props.NameOf(p), p => p);

    /// <summary>Is a transform of <paramref name="e"/> being animated now (a running transition of transform / translate /
    /// rotate / scale, or an unfinished @keyframes animation with such keyframes)? The paint treats such an element like
    /// Chrome's compositor: its layer is rastered once and resampled with the moving transform.</summary>
    internal static bool TransformAnimating(Element e, double now)
    {
        var anim = e._st?.Anim;
        if (anim == null)
            return false;
        foreach (var p in anim.Transitions.Keys)
        if (p is P.Transform or P.Translate or P.Rotate or P.Scale)
            return true;
        foreach (var a in anim.Animations)
        {
            if (a.Finished || a.PausedAt >= 0 || a.Frames == null || double.IsNaN(a.StartMs))
                continue;
            var def = a.Def;
            if (!double.IsInfinity(def.Iterations) && now - a.StartMs - def.DelayMs >= def.DurationMs * def.Iterations)
                continue;
            foreach (var f in a.Frames)
                if (f.props.Contains(P.Transform) || f.props.Contains(P.Translate) || f.props.Contains(P.Rotate) || f.props.Contains(P.Scale))
                    return true;
        }
        return false;
    }

    // ── value access ──────────────────────────────────────────────────────────

    internal static object? Get(ComputedStyle cs, P p) => p switch
    {
        P.Opacity => cs.Opacity,
        P.Transform => cs.Transform,
        P.Translate or P.Rotate or P.Scale => cs.IndividualTransforms,
        P.Width => cs.Width,
        P.Height => cs.Height,
        P.Top => cs.Top,
        P.Right => cs.Right,
        P.Bottom => cs.Bottom,
        P.Left => cs.Left,
        P.MinWidth => cs.MinWidth,
        P.MinHeight => cs.MinHeight,
        P.MaxWidth => cs.MaxWidth,
        P.MaxHeight => cs.MaxHeight,
        P.MarginTop => cs.MarginTop,
        P.MarginRight => cs.MarginRight,
        P.MarginBottom => cs.MarginBottom,
        P.MarginLeft => cs.MarginLeft,
        P.PaddingTop => cs.PaddingTop,
        P.PaddingRight => cs.PaddingRight,
        P.PaddingBottom => cs.PaddingBottom,
        P.PaddingLeft => cs.PaddingLeft,
        P.Color => cs.Color,
        P.BackgroundColor => cs.BackgroundColor.Resolve(cs.Color),
        P.BorderTopColor => cs.BorderTopColor.Resolve(cs.Color),
        P.BorderRightColor => cs.BorderRightColor.Resolve(cs.Color),
        P.BorderBottomColor => cs.BorderBottomColor.Resolve(cs.Color),
        P.BorderLeftColor => cs.BorderLeftColor.Resolve(cs.Color),
        P.OutlineColor => cs.OutlineColor.Resolve(cs.Color),
        P.BorderTopWidth => cs.BorderTopWidth,
        P.BorderRightWidth => cs.BorderRightWidth,
        P.BorderBottomWidth => cs.BorderBottomWidth,
        P.BorderLeftWidth => cs.BorderLeftWidth,
        P.BoxShadow => cs.BoxShadow,
        P.TextShadow => cs.TextShadow,
        P.Filter => cs.Filter,
        P.FontSize => cs.FontSize,
        P.LetterSpacing => cs.LetterSpacing,
        P.Visibility => cs.Visibility,
        P.ZIndex => cs.ZIndex,
        P.FlexGrow => cs.FlexGrow,
        P.FlexShrink => cs.FlexShrink,
        P.FlexBasis => cs.FlexBasis,
        P.RowGap => cs.RowGap,
        P.ColumnGap => cs.ColumnGap,
        P.BackgroundPositionX => cs.Background.Length > 0 ? cs.Background[0].PosX : Len.Percent(0),
        P.BackgroundPositionY => cs.Background.Length > 0 ? cs.Background[0].PosY : Len.Percent(0),
        P.TransformOrigin => (cs.TransformOriginX, cs.TransformOriginY),
        P.BorderTopLeftRadius => (cs.RadiusTLx, cs.RadiusTLy),
        P.BorderTopRightRadius => (cs.RadiusTRx, cs.RadiusTRy),
        P.BorderBottomRightRadius => (cs.RadiusBRx, cs.RadiusBRy),
        P.BorderBottomLeftRadius => (cs.RadiusBLx, cs.RadiusBLy),
        P.OutlineWidth => cs.OutlineWidth,
        P.OutlineOffset => cs.OutlineOffset,
        P.LineHeight => cs.LineHeight,
        P.TextIndent => cs.TextIndent,
        P.WordSpacing => cs.WordSpacing,
        P.FontWeight => cs.FontWeight,
        _ => null,
    };

    internal static void Set(ComputedStyle cs, P p, object? v)
    {
        switch (p)
        {
            case P.Opacity:
                cs.Opacity = (float)v!;
                break;
            case P.Transform:
                cs.Transform = (TfFn[])v!;
                break;
            case P.Translate:
            case P.Rotate:
            case P.Scale:
                cs.IndividualTransforms = (TfFn[])v!;
                break;
            case P.Width:
                cs.Width = (Len)v!;
                break;
            case P.Height:
                cs.Height = (Len)v!;
                break;
            case P.Top:
                cs.Top = (Len)v!;
                break;
            case P.Right:
                cs.Right = (Len)v!;
                break;
            case P.Bottom:
                cs.Bottom = (Len)v!;
                break;
            case P.Left:
                cs.Left = (Len)v!;
                break;
            case P.MinWidth:
                cs.MinWidth = (Len)v!;
                break;
            case P.MinHeight:
                cs.MinHeight = (Len)v!;
                break;
            case P.MaxWidth:
                cs.MaxWidth = (Len)v!;
                break;
            case P.MaxHeight:
                cs.MaxHeight = (Len)v!;
                break;
            case P.MarginTop:
                cs.MarginTop = (Len)v!;
                break;
            case P.MarginRight:
                cs.MarginRight = (Len)v!;
                break;
            case P.MarginBottom:
                cs.MarginBottom = (Len)v!;
                break;
            case P.MarginLeft:
                cs.MarginLeft = (Len)v!;
                break;
            case P.PaddingTop:
                cs.PaddingTop = (Len)v!;
                break;
            case P.PaddingRight:
                cs.PaddingRight = (Len)v!;
                break;
            case P.PaddingBottom:
                cs.PaddingBottom = (Len)v!;
                break;
            case P.PaddingLeft:
                cs.PaddingLeft = (Len)v!;
                break;
            case P.Color:
                cs.Color = (CColor)v!;
                break;
            case P.BackgroundColor:
                cs.BackgroundColor = (CColor)v!;
                break;
            case P.BorderTopColor:
                cs.BorderTopColor = (CColor)v!;
                break;
            case P.BorderRightColor:
                cs.BorderRightColor = (CColor)v!;
                break;
            case P.BorderBottomColor:
                cs.BorderBottomColor = (CColor)v!;
                break;
            case P.BorderLeftColor:
                cs.BorderLeftColor = (CColor)v!;
                break;
            case P.OutlineColor:
                cs.OutlineColor = (CColor)v!;
                break;
            case P.BorderTopWidth:
                cs.BorderTopWidth = (float)v!;
                break;
            case P.BorderRightWidth:
                cs.BorderRightWidth = (float)v!;
                break;
            case P.BorderBottomWidth:
                cs.BorderBottomWidth = (float)v!;
                break;
            case P.BorderLeftWidth:
                cs.BorderLeftWidth = (float)v!;
                break;
            case P.BoxShadow:
                cs.BoxShadow = (Shadow[])v!;
                break;
            case P.TextShadow:
                cs.TextShadow = (Shadow[])v!;
                break;
            case P.Filter:
                cs.Filter = (FilterFn[])v!;
                break;
            case P.FontSize:
                cs.FontSize = (float)v!;
                break;
            case P.LetterSpacing:
                cs.LetterSpacing = (float)v!;
                break;
            case P.Visibility:
                cs.Visibility = (Visibility)v!;
                break;
            case P.ZIndex:
                cs.ZIndex = (int?)v;
                break;
            case P.FlexGrow:
                cs.FlexGrow = (float)v!;
                break;
            case P.FlexShrink:
                cs.FlexShrink = (float)v!;
                break;
            case P.FlexBasis:
                cs.FlexBasis = (Len)v!;
                break;
            case P.RowGap:
                cs.RowGap = (Len)v!;
                break;
            case P.ColumnGap:
                cs.ColumnGap = (Len)v!;
                break;
            case P.BackgroundPositionX:
                if (cs.Background.Length > 0)
                {
                    var b = CloneBg(cs);
                    b[0].PosX = (Len)v!;
                    cs.Background = b;
                }
                break;
            case P.BackgroundPositionY:
                if (cs.Background.Length > 0)
                {
                    var b = CloneBg(cs);
                    b[0].PosY = (Len)v!;
                    cs.Background = b;
                }
                break;
            case P.TransformOrigin:
                (cs.TransformOriginX, cs.TransformOriginY) = ((Len, Len))v!;
                break;
            case P.BorderTopLeftRadius:
                (cs.RadiusTLx, cs.RadiusTLy) = ((Len, Len))v!;
                break;
            case P.BorderTopRightRadius:
                (cs.RadiusTRx, cs.RadiusTRy) = ((Len, Len))v!;
                break;
            case P.BorderBottomRightRadius:
                (cs.RadiusBRx, cs.RadiusBRy) = ((Len, Len))v!;
                break;
            case P.BorderBottomLeftRadius:
                (cs.RadiusBLx, cs.RadiusBLy) = ((Len, Len))v!;
                break;
            case P.OutlineWidth:
                cs.OutlineWidth = (float)v!;
                break;
            case P.OutlineOffset:
                cs.OutlineOffset = (float)v!;
                break;
            case P.LineHeight:
                cs.LineHeight = (float)v!;
                break;
            case P.TextIndent:
                cs.TextIndent = (Len)v!;
                break;
            case P.WordSpacing:
                cs.WordSpacing = (float)v!;
                break;
            case P.FontWeight:
                cs.FontWeight = (int)v!;
                break;
        }
    }

    private static BgLayer[] CloneBg(ComputedStyle cs)
    {
        var a = new BgLayer[cs.Background.Length];
        for (int i = 0; i < a.Length; i++)
        {
            var l = cs.Background[i];
            a[i] = new BgLayer { Image = l.Image, PosX = l.PosX, PosY = l.PosY, SizeX = l.SizeX, SizeY = l.SizeY, SizeKeyword = l.SizeKeyword, RepeatX = l.RepeatX, RepeatY = l.RepeatY, Clip = l.Clip, Origin = l.Origin };
        }
        return a;
    }

    internal static bool ValueEquals(object? a, object? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a == null || b == null)
            return false;
        switch (a)
        {
            case TfFn[] ta when b is TfFn[] tb:
                if (ta.Length != tb.Length)
                    return false;
                for (int i = 0; i < ta.Length; i++)
                    if (ta[i].Kind != tb[i].Kind || ta[i].A != tb[i].A || ta[i].B != tb[i].B || ta[i].C != tb[i].C || ta[i].D != tb[i].D || ta[i].E != tb[i].E || ta[i].F != tb[i].F || ta[i].LX != tb[i].LX || ta[i].LY != tb[i].LY)
                        return false;
                return true;
            case Shadow[] sa when b is Shadow[] sb:
                if (sa.Length != sb.Length)
                    return false;
                for (int i = 0; i < sa.Length; i++)
                    if (sa[i].X != sb[i].X || sa[i].Y != sb[i].Y || sa[i].Blur != sb[i].Blur || sa[i].Spread != sb[i].Spread || sa[i].Color != sb[i].Color || sa[i].Inset != sb[i].Inset)
                        return false;
                return true;
            case FilterFn[] fa when b is FilterFn[] fb:
                if (fa.Length != fb.Length)
                    return false;
                for (int i = 0; i < fa.Length; i++)
                if (fa[i].Kind != fb[i].Kind || fa[i].Amount != fb[i].Amount || fa[i].Url != fb[i].Url)
                    return false;
                return true;
        }
        return a.Equals(b);
    }

    // ── interpolation ─────────────────────────────────────────────────────────

    internal static object? Lerp(P p, object? a, object? b, float t)
    {
        if (a == null || b == null)
            return t < 0.5f ? a : b;
        switch (a)
        {
            case float fa when b is float fb:
                return fa + (fb - fa) * t;
            case int ia when b is int ib:
                return p == P.FontWeight ? (int)Math.Round((ia + (ib - ia) * t)) : (int)Math.Round(ia + (ib - ia) * t);
            case CColor ca when b is CColor cb:
                return CColor.Lerp(ca, cb, t);
            case Len la when b is Len lb:
                return LerpLen(la, lb, t);
            case ValueTuple<Len, Len> pa when b is ValueTuple<Len, Len> pb:
                return (LerpLen(pa.Item1, pb.Item1, t), LerpLen(pa.Item2, pb.Item2, t));
            case Visibility va when b is Visibility vb:
                return va == Visibility.Visible || vb == Visibility.Visible ? (t <= 0 ? va : t >= 1 ? vb : Visibility.Visible) : (t < 0.5f ? va : vb);
            case TfFn[] ta when b is TfFn[] tb:
                return LerpTransforms(ta, tb, t);
            case Shadow[] sa when b is Shadow[] sb:
                return LerpShadows(sa, sb, t);
            case FilterFn[] fa2 when b is FilterFn[] fb2:
                return LerpFilters(fa2, fb2, t);
        }
        if (p == P.ZIndex && a is int za && b is int zb)
            return (int)Math.Round(za + (zb - za) * t);
        return t < 0.5f ? a : b;
    }

    private static Len LerpLen(Len a, Len b, float t)
    {
        if (a.Unit == LU.Px && b.Unit == LU.Px)
            return Len.Pixels(a.Px + (b.Px - a.Px) * t);
        if (a.Unit == LU.Pct && b.Unit == LU.Pct)
            return Len.Percent(a.Pct + (b.Pct - a.Pct) * t);
        if (a.IsLength && b.IsLength && a.Tree == null && b.Tree == null)
        {
            float apx = a.Unit == LU.Pct ? 0 : a.Px, apc = a.Unit == LU.Px ? 0 : a.Pct, bpx = b.Unit == LU.Pct ? 0 : b.Px, bpc = b.Unit == LU.Px ? 0 : b.Pct;
            return new Len(LU.Calc, apx + (bpx - apx) * t, apc + (bpc - apc) * t);
        }
        return t < 0.5f ? a : b;
    }

    private static TfFn[] LerpTransforms(TfFn[] a, TfFn[] b, float t)
    {
        // pad the shorter list with identity functions of the same kinds
        int n = Math.Max(a.Length, b.Length);
        bool same = true;
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
        if (a[i].Kind != b[i].Kind)
        {
            same = false;
            break;
        }
        if (same)
        {
            var r = new TfFn[n];
            for (int i = 0; i < n; i++)
            {
                var fa = i < a.Length ? a[i] : Identity(b[i].Kind);
                var fb = i < b.Length ? b[i] : Identity(a[i].Kind);
                r[i] = new TfFn(fa.Kind, fa.A + (fb.A - fa.A) * t, fa.B + (fb.B - fa.B) * t, fa.C + (fb.C - fa.C) * t, fa.D + (fb.D - fa.D) * t,
                    fa.E + (fb.E - fa.E) * t, fa.F + (fb.F - fa.F) * t, LerpLen(fa.LX, fb.LX, t), LerpLen(fa.LY, fb.LY, t));
            }
            return r;
        }
        return t < 0.5f ? a : b;   // mismatched lists: discrete (matrix decomposition not implemented)
    }

    private static TfFn Identity(TfKind k) => k switch
    {
        TfKind.Scale => new TfFn(TfKind.Scale, 1, 1),
        TfKind.Matrix => new TfFn(TfKind.Matrix, 1, 0, 0, 1, 0, 0),
        TfKind.Translate => new TfFn(TfKind.Translate, lx: Len.Zero, ly: Len.Zero),
        _ => new TfFn(k),
    };

    private static Shadow[] LerpShadows(Shadow[] a, Shadow[] b, float t)
    {
        int n = Math.Max(a.Length, b.Length);
        var r = new Shadow[n];
        for (int i = 0; i < n; i++)
        {
            var sa = i < a.Length ? a[i] : new Shadow(0, 0, 0, 0, CColor.Transparent, i < b.Length && b[i].Inset);
            var sb = i < b.Length ? b[i] : new Shadow(0, 0, 0, 0, CColor.Transparent, sa.Inset);
            if (sa.Inset != sb.Inset)
                return t < 0.5f ? a : b;
            var ca = sa.Color.Current ? CColor.Black : sa.Color;
            var cb = sb.Color.Current ? CColor.Black : sb.Color;
            r[i] = new Shadow(sa.X + (sb.X - sa.X) * t, sa.Y + (sb.Y - sa.Y) * t, Math.Max(0, sa.Blur + (sb.Blur - sa.Blur) * t),
                sa.Spread + (sb.Spread - sa.Spread) * t, CColor.Lerp(ca, cb, t), sa.Inset);
        }
        return r;
    }

    private static FilterFn[] LerpFilters(FilterFn[] a, FilterFn[] b, float t)
    {
        int n = Math.Max(a.Length, b.Length);
        var r = new FilterFn[n];
        for (int i = 0; i < n; i++)
        {
            var fa = i < a.Length ? a[i] : IdentityFilter(b[i].Kind);
            var fb = i < b.Length ? b[i] : IdentityFilter(a[i].Kind);
            if (fa.Kind != fb.Kind || fa.Kind == FilterKind.Url)
                return t < 0.5f ? a : b;   // ([dom-filter] url(): discrete)
            r[i] = new FilterFn(fa.Kind, fa.Amount + (fb.Amount - fa.Amount) * t,
                fa.Kind == FilterKind.DropShadow ? LerpShadows(new[] { fa.Shadow }, new[] { fb.Shadow }, t)[0] : default);
        }
        return r;
    }

    private static FilterFn IdentityFilter(FilterKind k) => new(k, k is FilterKind.Brightness or FilterKind.Contrast or FilterKind.Saturate or FilterKind.Opacity ? 1 : 0);

    // ── lifecycle ─────────────────────────────────────────────────────────────

    /// <summary>After a cascade: start transitions for changed properties, start / stop keyframe animations, then layer
    /// the current animated values over the new base style.</summary>
    internal static void OnStyleComputed(Element e, ElementState st, ComputedStyle? oldBase, RuleSet rules)
    {
        if (SetUp(e, st, oldBase, rules))
            _active.Add(e);
        else
            _active.Remove(e);
    }

    /// <summary>[casino] <see cref="OnStyleComputed"/> for an element or for one of its ::before / ::after (<paramref name="st"/>
    /// then a pseudo state, see <see cref="OnPseudoComputed"/>): start / stop its transitions and keyframe animations and set
    /// <c>st.Style</c>; true while any runs.</summary>
    private static bool SetUp(Element e, ElementState st, ComputedStyle? oldBase, RuleSet rules)
    {
        var cs = st.Base!;
        var anim = st.Anim;
        double now = DOM.Now;

        // transitions
        if (oldBase != null && cs.Transitions.Length > 0 && e._connected)
        {
            var oldShown = st.Anim != null && st.Anim.Active ? st.Style : oldBase;
            foreach (var p in Animatable)
            {
                var def = TransitionFor(cs, p);
                if (def == null || def.DurationMs + Math.Max(0, def.DelayMs) <= 0)
                    continue;
                var ov = Get(oldBase, p);
                var nv = Get(cs, p);
                if (ValueEquals(ov, nv))
                    continue;
                anim ??= st.Anim = new AnimState();
                object from = Get(oldShown ?? oldBase, p) ?? ov!;
                // reversing a running transition back to where it came from: shorten (simplified: restart from the current value)
                anim.Transitions[p] = new RunningTransition { From = from, To = nv!, StartMs = now, DurationMs = def.DurationMs, DelayMs = def.DelayMs, Timing = def.Timing };
            }
        }
        // properties no longer transitioned / changed back by the cascade: drop transitions whose target is stale
        if (anim != null && anim.Transitions.Count > 0)
            foreach (var kv in anim.Transitions.ToList())
            {
                var nv = Get(cs, kv.Key);
                if (!ValueEquals(nv, kv.Value.To))
                    kv.Value.To = nv!;
                if (TransitionFor(cs, kv.Key) == null)
                    anim.Transitions.Remove(kv.Key);
            }

        // keyframe animations
        var names = cs.Animations;
        if (names.Length > 0 || (anim != null && anim.Animations.Count > 0))
        {
            anim ??= st.Anim = new AnimState();
            var keep = new List<RunningAnimation>();
            foreach (var def in names)
            {
                if (def.Name == "none" || !rules.Keyframes.TryGetValue(def.Name, out var kf))
                    continue;
                var run = anim.Animations.FirstOrDefault(a => a.Name == def.Name && !keep.Contains(a));
                // a new run starts now (pending when the element is not rendered: it starts with its rendering)
                if (run == null)
                    run = new RunningAnimation { Name = def.Name, StartMs = RenderedNow(e) ? now : double.NaN };
                // timing changed after it finished (longer / infinite): let the next compose re-evaluate it
                if (run.Finished && run.Def != null && (run.Def.DurationMs != def.DurationMs || run.Def.Iterations != def.Iterations
                    || run.Def.DelayMs != def.DelayMs || run.Def.FillMode != def.FillMode))
                    run.Finished = false;
                run.Def = def;
                run.Rule = kf;
                if (def.Paused && run.PausedAt < 0)
                    run.PausedAt = now;
                else if (!def.Paused && run.PausedAt >= 0 && !run.Pinned)
                {
                    if (!double.IsNaN(run.StartMs))
                        run.StartMs += now - run.PausedAt;
                    run.PausedAt = -1;
                }
                run.Frames = null;   // keyframe values depend on the (new) base style / custom properties
                keep.Add(run);
            }
            anim.Animations.Clear();
            anim.Animations.AddRange(keep);
        }

        if (anim != null && anim.Active)
        {
            st.Style = Compose(e, st, now);
            return true;
        }
        st.Style = cs;
        return false;
    }

    // ── [casino] ::before / ::after ──────────────────────────────────────────────
    // A generated box animates like an element (Chrome: CSSAnimation / CSSTransition with a pseudoElement target). Each
    // animating pseudo-element keeps a pseudo state (ElementState.PseudoAnim: Base = its cascade result, Anim, Style = shown);
    // the shown style replaces the cascade's in ElementState.Pseudo, which the box tree and getComputedStyle read.

    private static readonly HashSet<Element> _activePseudo = new();
    private static readonly string[] _animPseudos = { "before", "after" };

    /// <summary>The cascade result of <paramref name="e"/>'s ::<paramref name="which"/> before a restyle (for its transitions).</summary>
    internal static ComputedStyle? PseudoBase(ElementState st, string which)
    {
        if (st.PseudoAnim != null && st.PseudoAnim.TryGetValue(which, out var ps))
            return ps.Base;
        return st.Pseudo != null && st.Pseudo.TryGetValue(which, out var cs) ? cs : null;
    }

    /// <summary>After <see cref="OnStyleComputed"/>: transitions and keyframe animations of ::before / ::after
    /// (<paramref name="oldBefore"/> / <paramref name="oldAfter"/>: their cascade results before this restyle).</summary>
    internal static void OnPseudoComputed(Element e, ElementState st, ComputedStyle? oldBefore, ComputedStyle? oldAfter, RuleSet rules)
    {
        if (st.Pseudo == null && st.PseudoAnim == null)
            return;
        bool live = false;
        for (int k = 0; k < _animPseudos.Length; k++)
        {
            string w = _animPseudos[k];
            ComputedStyle? pcs = null;
            st.Pseudo?.TryGetValue(w, out pcs);
            ElementState? ps = null;
            st.PseudoAnim?.TryGetValue(w, out ps);
            if (pcs == null)
            {
                if (ps != null)
                    st.PseudoAnim!.Remove(w);
                continue;
            }
            var old = k == 0 ? oldBefore : oldAfter;
            if (ps == null && pcs.Animations.Length == 0 && (pcs.Transitions.Length == 0 || old == null || ReferenceEquals(old, pcs)))
                continue;
            if (ps == null)
            {
                ps = new ElementState { Dirty = false, Rematch = false, Style = old };
                (st.PseudoAnim ??= new())[w] = ps;
            }
            ps.Base = pcs;
            if (SetUp(e, ps, old, rules))
            {
                st.Pseudo![w] = ps.Style!;
                live = true;
            }
            else
                st.PseudoAnim!.Remove(w);
        }
        if (live)
            _activePseudo.Add(e);
        else
            _activePseudo.Remove(e);
    }

    /// <summary>Advance the running pseudo-element animations: recompose; the changed generated boxes repaint (relayout when
    /// a layout property moved).</summary>
    private static void AdvancePseudo(double now)
    {
        foreach (var e in _activePseudo.ToList())
        {
            var st = e._st;
            var pm = st?.PseudoAnim;
            if (st?.Base == null || pm == null || pm.Count == 0 || st.Pseudo == null || !e._connected)
            {
                _activePseudo.Remove(e);
                continue;
            }
            if (st.Dirty)
                continue;   // the pending restyle recomposes
            bool changed = false;
            List<string>? dead = null;
            foreach (var (w, ps) in pm)
            {
                var anim = ps.Anim;
                if (anim == null || !st.Pseudo.TryGetValue(w, out var shown))
                {
                    (dead ??= new()).Add(w);
                    continue;
                }
                if (!anim.Active)
                {
                    (dead ??= new()).Add(w);
                    st.Pseudo[w] = ps.Base!;
                    changed = true;
                    continue;
                }
                if (Frozen(anim))
                {
                    if (!ReferenceEquals(shown, ps.Style))
                    {
                        st.Pseudo[w] = ps.Style!;
                        changed = true;
                    }
                    continue;
                }
                _keys.Clear();
                foreach (var key in anim.Transitions.Keys)
                    _keys.Add(key);
                var old = ps.Style!;
                var composed = Compose(e, ps, now);
                if (!anim.Active)
                {
                    (dead ??= new()).Add(w);
                    ps.Style = ps.Base;
                    st.Pseudo[w] = ps.Base!;
                    changed = true;
                    continue;
                }
                if (old.Animated && ReferenceEquals(shown, old) && SameAnimatedValues(old, composed, anim))
                    continue;
                ps.Style = composed;
                st.Pseudo[w] = composed;
                changed = true;
            }
            if (dead != null)
            foreach (var w in dead)
                pm.Remove(w);
            if (pm.Count == 0)
                _activePseudo.Remove(e);
            if (changed)
                Layout.LayoutEngine.SyncStyle(e, paint: false);   // the element's own style is unchanged: only its ::before / ::after boxes sync + repaint
        }
    }

    private static TransitionDef? TransitionFor(ComputedStyle cs, P p)
    {
        TransitionDef? found = null;
        string name = Props.NameOf(p);
        foreach (var t in cs.Transitions)
        {
            if (t.Property == "all" || t.Property == name || (t.Property == "background" && p is P.BackgroundColor or P.BackgroundPositionX or P.BackgroundPositionY)
                || (t.Property == "border-color" && p is P.BorderTopColor or P.BorderRightColor or P.BorderBottomColor or P.BorderLeftColor)
                || (t.Property == "border" && p is P.BorderTopColor or P.BorderRightColor or P.BorderBottomColor or P.BorderLeftColor or P.BorderTopWidth or P.BorderRightWidth or P.BorderBottomWidth or P.BorderLeftWidth)
                || (t.Property == "inset" && p is P.Top or P.Right or P.Bottom or P.Left)
                || (t.Property == "margin" && p is P.MarginTop or P.MarginRight or P.MarginBottom or P.MarginLeft)
                || (t.Property == "padding" && p is P.PaddingTop or P.PaddingRight or P.PaddingBottom or P.PaddingLeft)
                || (t.Property == "border-radius" && p is P.BorderTopLeftRadius or P.BorderTopRightRadius or P.BorderBottomRightRadius or P.BorderBottomLeftRadius))
                found = t;   // the last matching entry wins
            else if (t.Property == "none")
                found = null;
        }
        return found;
    }

    /// <summary>Base style + current transition / animation values.</summary>
    private static ComputedStyle Compose(Element e, ElementState st, double now)
    {
        var baseCs = st.Base!;
        var anim = st.Anim!;
        var cs = baseCs.Clone();
        cs.Animated = true;
        // animations (lower priority than transitions? CSS: transitions override animations of normal declarations)
        bool? rendered = null;
        for (int i = anim.Animations.Count - 1; i >= 0; i--)
        {
            var a = anim.Animations[i];
            if (a.Finished || a.Cancelled)
                continue;   // kept: a later restyle must not restart it
            if (double.IsNaN(a.StartMs))
            {
                // pending: starts with the element's rendering (not while it or an ancestor is display: none)
                rendered ??= RenderedNow(e);
                if (!rendered.Value)
                    continue;
                a.StartMs = now;
                if (a.PausedAt >= 0)
                    a.PausedAt = now;
            }
            ApplyAnimation(e, st, a, cs, now);
        }
        // Web Animations (element.animate) above CSS animations, in creation order
        for (int i = 0; i < anim.Web.Count; i++)
            WebAnim.Apply(e, st, anim.Web[i], cs);
        foreach (var kv in anim.Transitions.ToList())
        {
            var tr = kv.Value;
            double el = (tr.PausedAt >= 0 ? tr.PausedAt : now) - tr.StartMs - tr.DelayMs;   // [dom-fixes] (paused through its CSSTransition)
            if (el < 0)
            {
                Set(cs, kv.Key, tr.From);
                continue;
            }
            float p = tr.DurationMs <= 0 ? 1 : (float)Math.Min(1, el / tr.DurationMs);
            if (p >= 1)
            {
                anim.Transitions.Remove(kv.Key);
                Set(cs, kv.Key, Get(baseCs, kv.Key));
                continue;
            }
            Set(cs, kv.Key, Lerp(kv.Key, tr.From, tr.To, tr.Timing.Apply(p)));
        }
        return cs;
    }

    /// <summary>Apply one keyframe animation's current value; false when it has no effect now.</summary>
    private static bool ApplyAnimation(Element e, ElementState st, RunningAnimation a, ComputedStyle cs, double now)
    {
        var def = a.Def;
        double t = (a.PausedAt >= 0 ? a.PausedAt : now) - a.StartMs - def.DelayMs;
        double dur = def.DurationMs;
        string fill = def.FillMode;
        double iters = def.Iterations;
        double progress;
        if (t < 0)
        {
            if (fill is not ("backwards" or "both"))
                return false;
            progress = 0;
        }
        else if (dur <= 0)
        {
            if (!double.IsInfinity(iters) && fill is not ("forwards" or "both"))
            {
                a.Finished = true;
                return false;
            }
            progress = iters;
        }
        else
        {
            double total = dur * iters;
            if (!double.IsInfinity(iters) && t >= total)
            {
                if (fill is not ("forwards" or "both"))
                {
                    a.Finished = true;
                    return false;
                }
                progress = iters;
            }
            else
                progress = t / dur;
        }
        // iteration + direction
        double iter = Math.Floor(progress);
        double frac = progress - iter;
        if (progress > 0 && frac == 0 && progress >= iters && !double.IsInfinity(iters))
        {
            iter -= 1;
            frac = 1;
        }
        bool reverse = def.Direction switch
        {
            "reverse" => true,
            "alternate" => ((long)iter & 1) == 1,
            "alternate-reverse" => ((long)iter & 1) == 0,
            _ => false,
        };
        float x = (float)(reverse ? 1 - frac : frac);
        EnsureFrames(e, st, a);
        var frames = a.Frames!;
        if (frames.Count == 0)
            return false;
        // every animated property: find the surrounding keyframes that specify it
        var props = new HashSet<P>();
        foreach (var f in frames)
            props.UnionWith(f.props);
        foreach (var p in props)
        {
            (float off, ComputedStyle s, Timing? tf)? lo = null, hi = null;
            foreach (var f in frames)
            {
                if (!f.props.Contains(p))
                    continue;
                if (f.offset <= x)
                    lo = (f.offset, f.style, f.timing);
                if (f.offset >= x && hi == null)
                    hi = (f.offset, f.style, f.timing);
            }
            // implicit 0% / 100% keyframes take the base value
            lo ??= (0f, st.Base!, null);
            hi ??= (1f, st.Base!, null);
            var vlo = Get(lo.Value.s, p);
            var vhi = Get(hi.Value.s, p);
            float span = hi.Value.off - lo.Value.off;
            float local = span <= 0 ? 1 : (x - lo.Value.off) / span;
            var timing = lo.Value.tf ?? def.Timing;
            Set(cs, p, Lerp(p, vlo, vhi, timing.Apply(local)));
        }
        return true;
    }

    internal static void EnsureFramesFor(Element e, ElementState st, RunningAnimation a) => EnsureFrames(e, st, a);

    private static void EnsureFrames(Element e, ElementState st, RunningAnimation a)
    {
        if (a.Frames != null && ReferenceEquals(a.FramesBase, st.Base))
            return;
        a.FramesBase = st.Base;
        var list = new List<(float, ComputedStyle, HashSet<P>, Timing?)>();
        var ctx = new ComputeCtx
        {
            Parent = !ReferenceEquals(st, e._st) ? e._st?.Base : e._parent is Element pe ? pe._st?.Style : null,
            Element = e,
            VpW = DOM.ViewportWidth,
            VpH = DOM.ViewportHeight,
            Dpr = DOM.DevicePixelRatio,
            RootFontSize = e.OwnerDocOrSelf().documentElement._st?.Style?.FontSize ?? 16,
        };
        ctx._fontSize = st.Base!.FontSize;
        var custom = st.Base!.Custom;
        string? Lookup(string n) => custom != null && custom.TryGet(n, out var v) ? v : null;
        foreach (var kf in a.Rule.Frames)
        {
            var s = st.Base!.Clone();
            var set = new HashSet<P>();
            foreach (var d in kf.Decls)
            {
                if (d.IsCustom)
                    continue;
                string value = d.Value;
                if (d.HasVar)
                {
                    value = StyleEngine.Substitute(value, Lookup, out bool ok);
                    if (!ok)
                        continue;
                    if (d.FromShorthand != null)
                    {
                        var parts = Shorthand.ExpandValue(d.FromShorthand, value);
                        var mine = parts?.FirstOrDefault(x => x.Item1 == d.Id);
                        if (mine == null || mine.Value.Item2 == null)
                            continue;
                        value = mine.Value.Item2;
                    }
                }
                if (StyleCompute.Apply(s, d.Id, value, ctx) && _byName.ContainsKey(Props.NameOf(d.Id)))
                    set.Add(d.Id);
            }
            Timing? tf = kf.TimingFunction != null ? Timing.Parse(StyleCompute.Tokens(kf.TimingFunction), 0, StyleCompute.Tokens(kf.TimingFunction).Count) : null;
            foreach (var off in kf.Offsets)
                list.Add((off, s, set, tf));
        }
        list.Sort((p, q) => p.Item1.CompareTo(q.Item1));
        a.Frames = list;
    }

    /// <summary>Advance running animations (called every DOM tick): recompose animated styles; flag paint / layout.</summary>
    internal static void Advance(Document doc, double dt)
    {
        if (_activePseudo.Count > 0)
            AdvancePseudo(DOM.Now);   // [casino]
        if (_active.Count == 0)
            return;
        double now = DOM.Now;
        foreach (var e in _active.ToList())
        {
            var st = e._st;
            if (st?.Base == null || st.Anim == null || !e._connected)
            {
                _active.Remove(e);
                continue;
            }
            if (st.Dirty)
                continue;   // the pending restyle recomposes
            if (Frozen(st.Anim))
                continue;   // nothing moves (paused / pinned animations, no transitions)
            var old = st.Style!;
            if (st.Anim.Active)
            {
                // [perf-dom] like Blink: a frame whose animated values equal the shown ones (a hold between equal keyframes,
                // an opacity-0 stretch) changes nothing — no style version, no SVG re-raster, no paint invalidation
                _keys.Clear();
                foreach (var k in st.Anim.Transitions.Keys)
                    _keys.Add(k);
                var composed = Compose(e, st, now);
                if (st.Anim.Active && old.Animated && SameAnimatedValues(old, composed, st.Anim))
                    continue;
                // [perf-dom] like Chrome's compositor animations: an opacity-only change of a composited layer (opacity < 1
                // before and after) patches the layer's composite alpha in the display list — no repaint of anything
                if (st.Anim.Active && old.Animated && e is not SVGElement && e._box is { Rendered: true } ob && ReferenceEquals(ob.Style, old)
                    && OnlyOpacityDiffers(old, composed, st.Anim) && Paint.Painter.PatchOpacity(ob, old, composed))
                {
                    st.Style = composed;
                    st.Version++;
                    Layout.LayoutEngine.SyncStyle(e, paint: false);
                    continue;
                }
                st.Style = composed;
            }
            else
                st.Style = st.Base;
            if (!st.Anim.Active)
            {
                _active.Remove(e);
                st.Style = st.Base;
            }
            st.Version++;
            if (e is SVGElement svgEl)
                svgEl.TouchSvg(false);
            if (StyleEngine.LayoutDiffers(old, st.Style!))
                Layout.LayoutEngine.StyleChanged(e, false);
            Layout.LayoutEngine.SyncStyle(e);
            if (StyleEngine.InheritedDiffers(old, st.Style!))
                for (var n = e._first; n != null; n = n._next)
                if (n is Element c)
                    StyleEngine.Mark(c, rematch: false, subtree: true);
        }
    }

    private static readonly HashSet<P> _keys = new(), _seen = new();

    /// <summary>[perf-dom] Do the animated values of <paramref name="a"/> and <paramref name="b"/> differ in opacity only?</summary>
    private static bool OnlyOpacityDiffers(ComputedStyle a, ComputedStyle b, AnimState anim)
    {
        if (anim.Web.Count > 0 || a.Opacity == b.Opacity)
            return false;
        foreach (var p in _keys)
        if (p != P.Opacity && !ValueEquals(Get(a, p), Get(b, p)))
            return false;
        _seen.Clear();
        foreach (var r in anim.Animations)
        {
            if (r.Cancelled)
                continue;
            if (r.Frames == null)
            {
                if (!r.Finished)
                    return false;
                continue;
            }
            foreach (var f in r.Frames)
                foreach (var p in f.props)
                    if (p != P.Opacity && _seen.Add(p) && !ValueEquals(Get(a, p), Get(b, p)))
                        return false;
        }
        return true;
    }

    /// <summary>[perf-dom] Does <paramref name="b"/> (just composed) show the same value as <paramref name="a"/> (the shown
    /// style, composed from the same base) for every property the element's transitions (<see cref="_keys"/>, taken before
    /// composing) and keyframe animations set? Web Animations: always treated as changed.</summary>
    private static bool SameAnimatedValues(ComputedStyle a, ComputedStyle b, AnimState anim)
    {
        if (anim.Web.Count > 0)
            return false;
        foreach (var p in _keys)
        if (!ValueEquals(Get(a, p), Get(b, p)))
            return false;
        _seen.Clear();
        foreach (var r in anim.Animations)
        {
            if (r.Cancelled)
                continue;
            if (r.Frames == null)
            {
                if (!r.Finished)
                    return false;
                continue;
            }
            foreach (var f in r.Frames)
                foreach (var p in f.props)
                    if (_seen.Add(p) && !ValueEquals(Get(a, p), Get(b, p)))
                        return false;
        }
        return true;
    }

    internal static int ActiveCount => _active.Count;

    /// <summary>[casino] The elements whose paint keeps changing now (Chrome promotes them to composited layers): a running
    /// transition, an unfinished unpaused @keyframes animation or a Web Animation on the element (pseudo null) or on its
    /// ::before / ::after. Paused / pinned animations (the comparison protocol's capture state) do not count.</summary>
    internal static void Moving(List<(Element e, string? pseudo)> into)
    {
        foreach (var e in _active)
            if (e._connected && e._st?.Anim is { Active: true } a && !Frozen(a))
                into.Add((e, null));
        foreach (var e in _activePseudo)
        {
            if (!e._connected || e._st?.PseudoAnim is not { Count: > 0 } pm)
                continue;
            foreach (var (w, ps) in pm)
                if (ps.Anim is { Active: true } pa && !Frozen(pa))
                    into.Add((e, w));
        }
    }
    internal static bool AnyMoving => _active.Count > 0 || _activePseudo.Count > 0;

    /// <summary>[dom-fixes] Recompose <paramref name="e"/>'s animations from now on (its CSSAnimation / CSSTransition was driven).</summary>
    internal static void Wake(Element e) => _active.Add(e);

    /// <summary>Only paused keyframe animations (composed when they paused): nothing to recompose per frame.</summary>
    private static bool Frozen(AnimState a)
    {
        if (a.Transitions.Count > 0 || a.Web.Count > 0 || !a.LiveAnimations)
            return false;
        foreach (var r in a.Animations)
        if (!r.Finished && (r.PausedAt < 0 || r.Frames == null || double.IsNaN(r.StartMs)))
            return false;
        return true;
    }

    /// <summary>The element generates boxes now: connected, and neither it nor an ancestor is display: none.</summary>
    private static bool RenderedNow(Element e)
    {
        if (!e._connected)
            return false;
        for (Node? n = e; n is Element el; n = n._parent)
            if (el._st?.Style is { } cs && cs.Display == Display.None)
                return false;
        return true;
    }

    /// <summary>[restart] The element left rendering (display: none on it or an ancestor — its box was dropped): like Chrome,
    /// its subtree's CSS animations are cancelled; they start again from 0 when it is rendered again (pending runs).</summary>
    internal static void StoppedRendering(Element root)
    {
        void Visit(Element e)
        {
            if (e._st?.Anim is { } anim && anim.Animations.Count > 0)
            {
                foreach (var a in anim.Animations)
                {
                    if (a.Pinned)
                        continue;
                    a.StartMs = double.NaN;
                    a.Finished = false;
                    a.Frames = null;
                    if (a.PausedAt >= 0)
                        a.PausedAt = double.NaN;
                }
                _active.Add(e);
            }
            if (e._st?.PseudoAnim is { Count: > 0 } pm)   // [casino] its ::before / ::after
            {
                foreach (var ps in pm.Values)
                    if (ps.Anim != null)
                        foreach (var a in ps.Anim.Animations)
                        {
                            if (a.Pinned)
                                continue;
                            a.StartMs = double.NaN;
                            a.Finished = false;
                            a.Frames = null;
                            if (a.PausedAt >= 0)
                                a.PausedAt = double.NaN;
                        }
                _activePseudo.Add(e);
            }
            for (var n = e._first; n != null; n = n._next)
            if (n is Element c)
                Visit(c);
        }
        Visit(root);
    }

    /// <summary>
    /// The comparison protocol's capture state (Chrome side: <c>document.getAnimations().forEach(a =&gt; finite ? a.finish() :
    /// (a.pause(), a.currentTime = 0))</c>): finite CSS animations and transitions jump to their end, infinite animations are
    /// paused at current time 0 (their delay still applies: a negative delay shows that point of the cycle); they stay so
    /// until the element's animation-name changes.
    /// </summary>
    internal static void Settle(Document doc)
    {
        double now = DOM.Now;
        foreach (var e in _active.ToList())
        {
            var st = e._st;
            if (st?.Base == null || st.Anim == null)
                continue;
            var anim = st.Anim;
            foreach (var tr in anim.Transitions.Values)
                tr.StartMs = now - tr.DelayMs - tr.DurationMs - 1;
            foreach (var a in anim.Animations)
            {
                var def = a.Def;
                if (double.IsNaN(a.StartMs) && !RenderedNow(e))
                    continue;   // not rendered: nothing to settle
                a.Pinned = true;
                if (double.IsInfinity(def.Iterations))
                {
                    a.StartMs = now;
                    a.PausedAt = now;
                }
                else
                {
                    a.PausedAt = -1;
                    a.StartMs = now - def.DelayMs - def.DurationMs * def.Iterations - 1;
                }
            }
            var old = st.Style!;
            st.Style = Compose(e, st, now);
            if (!st.Anim.Active)
            {
                _active.Remove(e);
                st.Style = st.Base;
            }
            st.Version++;
            if (e is SVGElement svgEl)
                svgEl.TouchSvg(false);
            if (StyleEngine.LayoutDiffers(old, st.Style!))
                Layout.LayoutEngine.StyleChanged(e, false);
            Layout.LayoutEngine.SyncStyle(e);
            if (StyleEngine.InheritedDiffers(old, st.Style!))
                for (var n = e._first; n != null; n = n._next)
                if (n is Element c)
                    StyleEngine.Mark(c, rematch: false, subtree: true);
        }
        // [casino] ::before / ::after: the same capture state
        foreach (var e in _activePseudo.ToList())
        {
            var st = e._st;
            if (st?.PseudoAnim is not { Count: > 0 } pm || st.Pseudo == null)
                continue;
            foreach (var (w, ps) in pm)
            {
                if (ps.Anim == null)
                    continue;
                foreach (var tr in ps.Anim.Transitions.Values)
                    tr.StartMs = now - tr.DelayMs - tr.DurationMs - 1;
                foreach (var a in ps.Anim.Animations)
                {
                    var def = a.Def;
                    if (double.IsNaN(a.StartMs) && !RenderedNow(e))
                        continue;
                    a.Pinned = true;
                    if (double.IsInfinity(def.Iterations))
                    {
                        a.StartMs = now;
                        a.PausedAt = now;
                    }
                    else
                    {
                        a.PausedAt = -1;
                        a.StartMs = now - def.DelayMs - def.DurationMs * def.Iterations - 1;
                    }
                }
                ps.Style = Compose(e, ps, now);
                if (!ps.Anim.Active)
                    ps.Style = ps.Base;
                st.Pseudo[w] = ps.Style!;
            }
            Layout.LayoutEngine.SyncStyle(e, paint: false);
        }
    }
}
