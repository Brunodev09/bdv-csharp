using System.Numerics;

namespace BdvEngine.Gui;

/// <summary>[malleus-hud] Browser-parity rendering and timing of a <see cref="Box"/>: CSS transform lists, layered backgrounds,
/// per-side borders, text decoration, CSS transitions (per property, timed, eased) and <c>@keyframes</c> animations,
/// <c>::before</c> / <c>::after</c> generated boxes and <c>::first-letter</c>.</summary>
public partial class Box
{
    // ── transform list ──
    /// <summary>The CSS transform (interpolated ops) as a logical-space affine (row vectors), about the transform-origin.</summary>
    private Matrix3x2 OpsMatrix(in UiRect r)
    {
        var o = Computed.Fx.Origin;
        float ox = r.X + (o.XPct ? r.W * o.X / 100f : o.X), oy = r.Y + (o.YPct ? r.H * o.Y / 100f : o.Y);
        var m = Matrix3x2.Identity;
        // CSS: transform = op1 · op2 · … applied to the point in the origin's frame: x' = T(o) · op1 · op2 · … · T(−o) · x
        // (row vectors: x' = x · T(−o) · …opN… · op1 · T(o))
        var acc = Matrix3x2.Identity;
        for (int i = Vis.OpCount - 1; i >= 0; i--)
        {
            var op = Vis.OpAt(i);
            Matrix3x2 k = op.Kind switch
            {
                0 => Matrix3x2.CreateTranslation(op.X + r.W * op.Px / 100f, op.Y + r.H * op.Py / 100f),
                1 => Matrix3x2.CreateScale(op.X, op.Y),
                _ => Matrix3x2.CreateRotation(op.X * MathF.PI / 180f),
            };
            acc *= k;
        }
        m = Matrix3x2.CreateTranslation(-ox, -oy) * acc * Matrix3x2.CreateTranslation(ox, oy);
        return m;
    }

    /// <summary>[malleus-hud] Hit testing through the CSS transform: map a screen point into this box's layout space (its subtree
    /// is tested there), so a translated / rotated box is clicked where it is drawn (a title page at translateY(-50%)).</summary>
    internal void UntransformPoint(ref float x, ref float y)
    {
        if (Vis.OpCount == 0)
            return;
        var (rx, ry, rw, rh) = AbsoluteRect();
        var m = OpsMatrix(new UiRect(rx + Vis.TranslateX, ry + Vis.TranslateY, rw, rh));
        if (!Matrix3x2.Invert(m, out var inv))
            return;
        var p = Vector2.Transform(new Vector2(x, y), inv);
        x = p.X;
        y = p.Y;
    }

    /// <summary>[malleus-hud] Where a point of this box's layout space is drawn on screen, through its own and its ancestors' CSS
    /// transforms (tests and tooltips aiming at a transformed box; the inverse of what hit testing does).</summary>
    public Vector2 VisualPoint(float x, float y)
    {
        var p = new Vector2(x, y);
        for (Element? e = this; e != null; e = e.Parent)
            if (e is Box b && b.Vis.OpCount > 0)
            {
                var (rx, ry, rw, rh) = b.AbsoluteRect();
                p = Vector2.Transform(p, b.OpsMatrix(new UiRect(rx + b.Vis.TranslateX, ry + b.Vis.TranslateY, rw, rh)));
            }
        return p;
    }

    /// <summary>[malleus-topstrip] The box's bounds as DRAWN on screen, through its own and its ancestors' CSS transforms.
    /// <see cref="Element.AbsoluteRect"/> is the layout box before transforms: a strip centred with left:50% + translateX(-50%)
    /// reads there half its width to the right of where it shows. For keeping one readout clear of another.</summary>
    public (float X, float Y, float W, float H) VisualRect()
    {
        var (rx, ry, rw, rh) = AbsoluteRect();
        var a = VisualPoint(rx, ry); var b = VisualPoint(rx + rw, ry); var c = VisualPoint(rx, ry + rh); var d = VisualPoint(rx + rw, ry + rh);
        float x0 = MathF.Min(MathF.Min(a.X, b.X), MathF.Min(c.X, d.X)), x1 = MathF.Max(MathF.Max(a.X, b.X), MathF.Max(c.X, d.X));
        float y0 = MathF.Min(MathF.Min(a.Y, b.Y), MathF.Min(c.Y, d.Y)), y1 = MathF.Max(MathF.Max(a.Y, b.Y), MathF.Max(c.Y, d.Y));
        return (x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>A box that only shows an image (no children, text, background or border): filters take the cached path.</summary>
    private bool IsLeafImage => Computed.Image != null && Children.Count == 0 && string.IsNullOrEmpty(Text) && !Computed.Background.IsVisible
                                && Computed.BorderWidth <= 0 && Computed.Fx.BgLayers == null && Vis.ShadowCount == 0;

    /// <summary>The union of this box's rect and its displayed descendants' rects (a layer's extent), plus own shadows.</summary>
    private UiRect InkBounds(in UiRect r)
    {
        float x0 = r.X, y0 = r.Y, x1 = r.Right, y1 = r.Bottom;
        for (int i = 0; i < Vis.ShadowCount; i++)
        {
            var s = Vis.ShadowAt(i);
            if (s.Inset)
                continue;
            float e = s.Blur * 1.5f + s.Spread;
            x0 = MathF.Min(x0, r.X + s.X - e);
            y0 = MathF.Min(y0, r.Y + s.Y - e);
            x1 = MathF.Max(x1, r.Right + s.X + e);
            y1 = MathF.Max(y1, r.Bottom + s.Y + e);
        }
        if (Computed.Overflow == Overflow.Visible)
            Ink(this, ref x0, ref y0, ref x1, ref y1, 0);
        return new UiRect(x0, y0, x1 - x0, y1 - y0);
        static void Ink(Element e, ref float x0, ref float y0, ref float x1, ref float y1, int depth)
        {
            if (depth > 32)
                return;
            foreach (var ch in e.Children)
            {
                if (!IsDisplayed(ch))
                    continue;
                var (x, y, w, h) = ch.AbsoluteRect();
                if (ch is Box b)
                {
                    x += b.Vis.TranslateX;
                    y += b.Vis.TranslateY;
                }
                x0 = MathF.Min(x0, x);
                y0 = MathF.Min(y0, y);
                x1 = MathF.Max(x1, x + w);
                y1 = MathF.Max(y1, y + h);
                if (ch is not Box cb || cb.Computed.Overflow == Overflow.Visible)
                    Ink(ch, ref x0, ref y0, ref x1, ref y1, depth + 1);
            }
        }
    }

    private void DrawFilteredImage(in UiRect r, float alpha, Color mod)
    {
        var c = Computed;
        var tint = Col(Vis.ImageTint, alpha, mod);
        var content = r.Inset(c.Padding);
        var tex = c.Image!;
        var uv = c.ImageUv;
        var dst = c.ImageFit switch
        {
            ImageFit.Contain => Fit(content, tex, uv, false),
            ImageFit.Cover => r,
            _ => r,
        };
        if (!UiCompositor.FilteredImage(tex, dst, uv, tint, c.Fx.Filter!, c.Radius))
            DrawImage(r, alpha, mod);
        static UiRect Fit(in UiRect a, Texture t, UvRect uv, bool cover)
        {
            float tw = MathF.Abs(uv.U1 - uv.U0) * t.Width, th = MathF.Abs(uv.V1 - uv.V0) * t.Height;
            if (tw <= 0 || th <= 0)
                return a;
            float k = cover ? MathF.Max(a.W / tw, a.H / th) : MathF.Min(a.W / tw, a.H / th);
            float w = tw * k, h = th * k;
            return new UiRect(a.X + (a.W - w) * 0.5f, a.Y + (a.H - h) * 0.5f, w, h);
        }
    }

    // ── layered backgrounds ──
    /// <summary>[wyrdmark-ui] A gradient background layer with its own <c>/ size</c> and position (<c>center/100% 1.5px no-repeat</c>)
    /// and stops in px (resolved for the tile: <c>circle, gold 0 2.5px, transparent 3px</c> is a 3 px dot): drawn as tiles (repeat)
    /// or one tile, clipped to the box. Gradients have no intrinsic size: an auto axis is the box's.</summary>
    private static void DrawGradientTile(UiBgLayer L, in UiRect r, CornerRadii radii, float alpha, Color mod)
    {
        float tw = r.W, th = r.H;
        if (L.SizeMode == 3)
        {
            if (!float.IsNaN(L.SizeX))
                tw = L.SizeXPct ? r.W * L.SizeX / 100f : L.SizeX;
            if (!float.IsNaN(L.SizeY))
                th = L.SizeYPct ? r.H * L.SizeY / 100f : L.SizeY;
        }
        if (tw <= 0.01f || th <= 0.01f)
            return;
        var paint = L.Paint;
        if (L.GradientCss != null)
        {
            int iw = Math.Max(1, (int)MathF.Round(tw)), ih = Math.Max(1, (int)MathF.Round(th));
            if (L.SizedW != iw || L.SizedH != ih)
            {
                L.SizedPaint = CssParser.ParsePaint(UiFx.SizedGradient(L.GradientCss, iw, ih));
                L.SizedW = iw;
                L.SizedH = ih;
            }
            paint = L.SizedPaint;
        }
        paint = paint.Modulate(mod).MulAlpha(alpha);
        float px = L.PosXPct ? r.X + (r.W - tw) * L.PosX / 100f : r.X + L.PosX;
        float py = L.PosYPct ? r.Y + (r.H - th) * L.PosY / 100f : r.Y + L.PosY;
        bool whole = MathF.Abs(tw - r.W) < 0.5f && MathF.Abs(th - r.H) < 0.5f && MathF.Abs(px - r.X) < 0.5f && MathF.Abs(py - r.Y) < 0.5f;
        if (whole)
        {
            UiDraw.Box(r, paint, radii, 0, default);
            return;
        }
        UiDraw.PushClip(r);
        float x0 = px, y0 = py;
        int nx = 1, ny = 1;
        if (L.RepeatX)
        {
            x0 = px - MathF.Ceiling((px - r.X) / tw) * tw;
            nx = (int)MathF.Ceiling((r.Right - x0) / tw);
        }
        if (L.RepeatY)
        {
            y0 = py - MathF.Ceiling((py - r.Y) / th) * th;
            ny = (int)MathF.Ceiling((r.Bottom - y0) / th);
        }
        if (nx * ny > 400)
        {
            nx = Math.Min(nx, 20);
            ny = Math.Min(ny, 20);
        }
        for (int j = 0; j < ny; j++)
        for (int i = 0; i < nx; i++)
            UiDraw.Box(new UiRect(x0 + i * tw, y0 + j * th, tw, th), paint, CornerRadii.Zero, 0, default);
        UiDraw.PopClip();
    }

    private void DrawBgLayers(UiBgLayer[] layers, in UiRect r, CornerRadii radii, float alpha, Color mod)
    {
        for (int i = layers.Length - 1; i >= 0; i--)
        {
            var L = layers[i];
            if (!L.IsImage)
            {
                if (!L.Paint.IsVisible)
                    continue;
                if (L.SizeMode != 3 && L.GradientCss == null)
                {
                    UiDraw.Box(r, L.Paint.Modulate(mod).MulAlpha(alpha), radii, 0, default);
                    continue;
                }
                DrawGradientTile(L, r, radii, alpha, mod);   // [wyrdmark-ui] a sized / positioned / px-stop gradient layer
                continue;
            }
            var tex = L.Resolve();
            if (tex == null || tex.Width <= 0)
                continue;
            float iw = tex.Width, ih = tex.Height;
            float tw, th;
            byte sizeMode = L.SizeMode;
            float lsx = L.SizeX, lsy = L.SizeY;
            bool lsxp = L.SizeXPct, lsyp = L.SizeYPct;
            if (sizeMode == 0 && Computed.Fx.BgSize is { } bgs)
            {
                sizeMode = 3;
                lsx = bgs.X;
                lsxp = bgs.XPct;
                lsy = bgs.Y;
                lsyp = bgs.YPct;
            }   // [wyrdmark-ui] background-size longhand
            switch (sizeMode)
            {
                case 1:
                    {
                        float k = MathF.Min(r.W / iw, r.H / ih);
                        tw = iw * k;
                        th = ih * k;
                        break;
                    }
                case 2:
                    {
                        float k = MathF.Max(r.W / iw, r.H / ih);
                        tw = iw * k;
                        th = ih * k;
                        break;
                    }
                case 3:
                    {
                        tw = float.IsNaN(lsx) ? float.NaN : lsxp ? r.W * lsx / 100f : lsx;
                        th = float.IsNaN(lsy) ? float.NaN : lsyp ? r.H * lsy / 100f : lsy;
                        if (float.IsNaN(tw) && float.IsNaN(th))
                        {
                            tw = iw;
                            th = ih;
                        }
                        else if (float.IsNaN(tw))
                            tw = th * iw / ih;
                        else if (float.IsNaN(th))
                            th = tw * ih / iw;
                        break;
                    }
                default:
                    tw = iw;
                    th = ih;
                    break;
            }
            if (tw <= 0.01f || th <= 0.01f)
                continue;
            float px = L.PosXPct ? r.X + (r.W - tw) * L.PosX / 100f : r.X + L.PosX;
            float py = L.PosYPct ? r.Y + (r.H - th) * L.PosY / 100f : r.Y + L.PosY;
            var tint = UiColor.MulAlpha(mod, alpha);
            if (L.RepeatX && L.RepeatY)
                UiDraw.Image(tex, r, new UvRect((r.X - px) / tw, (r.Y - py) / th, (r.Right - px) / tw, (r.Bottom - py) / th), tint, radii);
            else
            {
                float x0 = L.RepeatX ? r.X : MathF.Max(r.X, px), x1 = L.RepeatX ? r.Right : MathF.Min(r.Right, px + tw);
                float y0 = L.RepeatY ? r.Y : MathF.Max(r.Y, py), y1 = L.RepeatY ? r.Bottom : MathF.Min(r.Bottom, py + th);
                if (x1 <= x0 || y1 <= y0)
                    continue;
                UiDraw.Image(tex, new UiRect(x0, y0, x1 - x0, y1 - y0), new UvRect((x0 - px) / tw, (y0 - py) / th, (x1 - px) / tw, (y1 - py) / th), tint);
            }
        }
    }

    // ── per-side borders ──
    /// <summary>The border of one side as drawn: its own width / colour, else the uniform ones.</summary>
    private (float W, Color C) SideAt(float w, Color? c) => (float.IsNaN(w) ? Computed.BorderWidth : w, c ?? Vis.BorderColor);
    /// <summary>The four sides differ (the uniform rounded border can't draw them).</summary>
    private bool HasSideBorders
    {
        get
        {
            var f = Computed.Fx;
            if (!f.AnySide)
                return false;
            var t = SideAt(f.BTW, f.BTC);
            var r = SideAt(f.BRW, f.BRC);
            var b = SideAt(f.BBW, f.BBC);
            var l = SideAt(f.BLW, f.BLC);
            return !(t.W == r.W && t.W == b.W && t.W == l.W && UiColor.Equal(t.C, r.C) && UiColor.Equal(t.C, b.C) && UiColor.Equal(t.C, l.C));
        }
    }
    /// <summary>[malleus-hud] The border widths per side (top, right, bottom, left).</summary>
    internal Insets SideWidths()
    {
        var f = Computed.Fx;
        float bw = Computed.BorderWidth;
        return new Insets(float.IsNaN(f.BTW) ? bw : f.BTW, float.IsNaN(f.BRW) ? bw : f.BRW, float.IsNaN(f.BBW) ? bw : f.BBW, float.IsNaN(f.BLW) ? bw : f.BLW);
    }
    /// <summary>[wyrdmark-fp-ui] UiStyleSheet.CssRoundSides, read when the style was computed.</summary>
    private bool _roundSides;
    private void DrawSideBorders(in UiRect r, float alpha, Color mod, CornerRadii radii = default, float rot = 0)
    {
        var f = Computed.Fx;
        var t = SideAt(f.BTW, f.BTC);
        var rt = SideAt(f.BRW, f.BRC);
        var b = SideAt(f.BBW, f.BBC);
        var l = SideAt(f.BLW, f.BLC);
        // [wyrdmark-fp-ui] a round box (a square whose corners reach its middle: border-radius 50%) draws the ring's quarters — each side's
        // colour from corner diagonal to corner diagonal (12 o'clock = the top's middle), turned with the box
        if (_roundSides && MathF.Abs(r.W - r.H) < 0.5f && r.W > 0)
        {
            var cr = radii.ClampTo(r.W, r.H);
            float half = r.W * 0.5f - 0.01f;
            if (!cr.Elliptic && cr.TopLeft >= half && cr.TopRight >= half && cr.BottomRight >= half && cr.BottomLeft >= half)
            {
                float cx = r.X + r.W * 0.5f, cy = r.Y + r.H * 0.5f, q = MathF.PI * 0.5f, rad = r.W * 0.5f;
                for (int k = 0; k < 4; k++)
                {
                    var sd = k == 0 ? t : k == 1 ? rt : k == 2 ? b : l;
                    if (sd.W <= 0 || sd.C.A == 0)
                        continue;
                    UiDraw.Arc(cx, cy, rad - sd.W * 0.5f, sd.W, k * q - q * 0.5f + rot, q, Col(sd.C, alpha, mod), 0, roundCaps: false);
                }
                return;
            }
        }
        // CSS draws each side up to the corner diagonals; at these widths straight strips (top / bottom spanning the corners) read the same
        if (t.W > 0 && t.C.A > 0)
            UiDraw.Rect(r.X, r.Y, r.W, t.W, Col(t.C, alpha, mod));
        if (b.W > 0 && b.C.A > 0)
            UiDraw.Rect(r.X, r.Bottom - b.W, r.W, b.W, Col(b.C, alpha, mod));
        if (l.W > 0 && l.C.A > 0)
            UiDraw.Rect(r.X, r.Y + t.W, l.W, r.H - t.W - b.W, Col(l.C, alpha, mod));
        if (rt.W > 0 && rt.C.A > 0)
            UiDraw.Rect(r.Right - rt.W, r.Y + t.W, rt.W, r.H - t.W - b.W, Col(rt.C, alpha, mod));
    }

    // ── text decoration ──
    private readonly TextLayout _decoLay = new();
    private void DrawDecoration(FlowRun? run, in UiRect r, float alpha, Color mod)
    {
        var c = Computed;
        var ts = c.ToTextStyle();
        float size = ts.Size > 0 ? ts.Size : 16f;
        var col = Col(Vis.TextColor, alpha, mod);
        float th = MathF.Max(1, size / 14f);
        if (run != null)
        {
            for (int i = 0; i < run.Lines && i < run.Frags.Length; i++)
            {
                var fr = run.Frags[i];
                float y = c.Fx.TextDecoration == 1 ? r.Y + fr.Y + fr.H * 0.55f : r.Y + fr.Y + fr.H * 0.9f;
                UiDraw.Rect(r.X + fr.X, y, fr.W, th, col);
            }
            return;
        }
        var content = r.Inset(c.Padding);
        ts.Wrap = false;
        _decoLay.Set(Text, ts);
        float w = MathF.Min(_decoLay.Width, content.W);
        float x = c.TextAlign switch
        {
            TextAlign.Center => content.X + (content.W - w) * 0.5f,
            TextAlign.Right => content.Right - w,
            _ => content.X
        };
        float lh = _decoLay.Height;
        float yy = c.Fx.TextDecoration == 1 ? content.Y + lh * 0.55f : content.Y + lh * 0.9f;
        UiDraw.Rect(x, yy, w, th, col);
    }

    // ── CSS transitions & animations ──
    private VisualState _trFrom, _trPrevTarget;
    private readonly float[] _trStart = new float[9], _trDur = new float[9], _trDelay = new float[9];
    private readonly UiEasing[] _trEase = new UiEasing[9];
    private ushort _trActive;
    private string? _animName; private float _animStart;

    /// <summary>Step the displayed visual state toward the target with CSS timing (per property group), then apply the
    /// running <c>@keyframes</c> animation. Called by EnsureStyle when the computed style has a transition list or an animation.</summary>
    private void StepCss(Context ctx, ComputedStyle c)
    {
        float now = ctx.Time;
        var trs = c.Fx.Transitions;
        if (!Vis.Valid)
        {
            Vis = VisTarget;
            _trPrevTarget = VisTarget;
            _trActive = 0;
        }
        else
        {
            for (int g = 0; g < 9; g++)
            {
                var prop = (UiTrProp)(1 << g);
                if (!VisualState.GroupEquals(_trPrevTarget, VisTarget, prop))
                {
                    // the target moved: start this group's transition from what is shown now
                    float dur = 0, delay = 0;
                    var ease = UiEasing.Ease;
                    if (trs != null)
                    foreach (var t in trs)
                    if ((t.Props & prop) != 0)
                    {
                        dur = t.Duration;
                        delay = t.Delay;
                        ease = t.Easing;
                    }
                    if (dur <= 0)
                    {
                        _trActive &= (ushort)~(1 << g);
                    }
                    else
                    {
                        VisualState.CopyGroup(ref _trFrom, Vis, prop);
                        _trStart[g] = now;
                        _trDur[g] = dur;
                        _trDelay[g] = delay;
                        _trEase[g] = ease;
                        _trActive |= (ushort)(1 << g);
                    }
                }
                if ((_trActive & (1 << g)) != 0)
                {
                    float p = (now - _trStart[g] - _trDelay[g]) / MathF.Max(1e-4f, _trDur[g]);
                    if (p >= 1)
                    {
                        _trActive &= (ushort)~(1 << g);
                        VisualState.CopyGroup(ref Vis, VisTarget, prop);
                    }
                    else
                        VisualState.LerpGroup(ref Vis, _trFrom, VisTarget, prop, _trEase[g].At(MathF.Max(0, p)));
                }
                else
                    VisualState.CopyGroup(ref Vis, VisTarget, prop);
            }
            _trPrevTarget = VisTarget;
        }
        // keyframes (they override what the transitions show, as in CSS)
        var an = c.Fx.Animation;
        if (an == null || an.Name.Length == 0)
        {
            _animName = null;
            return;
        }
        if (!ReferenceEquals(an.Name, _animName) && an.Name != _animName)
        {
            _animName = an.Name;
            _animStart = now;
        }
        if (ctx.Styles == null || !ctx.Styles.Keyframes.TryGetValue(an.Name, out var kf) || kf.Frames.Count == 0)
            return;
        float local = now - _animStart - an.Delay;
        if (local < 0 && !an.FillBackwards)
            return;
        float adur = MathF.Max(1e-4f, an.Duration);
        float iter = MathF.Max(0, local) / adur;
        bool done = iter >= an.Iterations;
        if (done && !an.FillForwards)
            return;
        float it = done ? an.Iterations : iter;
        int n = (int)MathF.Floor(it);
        float frac = it - n;
        if (done && frac == 0 && it > 0)
        {
            frac = 1;
            n -= 1;
        }
        if (an.Alternate && (n & 1) == 1)
            frac = 1 - frac;
        ApplyKeyframes(kf, frac, an.Easing, c, ctx.Styles.CssKeyframeRotate);
        StyleOpacity = Math.Clamp(Vis.Opacity, 0f, 1f);
    }

    private void ApplyKeyframes(UiKeyframes kf, float t, UiEasing ease, ComputedStyle c, bool rotate = false)
    {
        // the two keyframes around t that set opacity (the property the manuscript UI animates; transforms too)
        float? op = KfValue(kf, t, ease, s => s.Opacity, Vis.Opacity);
        if (op.HasValue)
            Vis.Opacity = op.Value;
        // [wyrdmark-fp-ui] UiStyleSheet.CssKeyframeRotate: a keyframe's transform: rotate(…) turns the box (the spinner's
        // @keyframes mnSpin { to { transform: rotate(360deg) } }), from the box's own rotation where a frame does not say
        if (rotate)
        {
            float? rd = KfValue(kf, t, ease, KfRotate, VisTarget.Rotate);
            if (rd.HasValue)
                Vis.Rotate = rd.Value;
        }
    }
    private static float? KfRotate(UiStyle s)
    {
        var ops = s.Fx?.Ops;
        if (ops == null)
            return null;
        foreach (var o in ops)
        if (o.Kind == 2)
            return o.X;
        return null;
    }
    /// <summary>[wyrdmark-fp-ui] The rotation (deg) this box is drawn with this frame (its rotate, a transition or a keyframe animation).</summary>
    public float DrawnRotation => Vis.Rotate;
    private static float? KfValue(UiKeyframes kf, float t, UiEasing ease, Func<UiStyle, float?> get, float underlying)
    {
        float a0 = 0, b0 = 1;
        float av = underlying, bv = underlying;
        bool any = false;
        // previous frame at or before t, next after
        (float At, float V)? prev = null, next = null;
        foreach (var (at, st) in kf.Frames)
        {
            var v = get(st);
            if (!v.HasValue)
                continue;
            any = true;
            if (at <= t)
                prev = (at, v.Value);
            if (at >= t && next == null)
                next = (at, v.Value);
        }
        if (!any)
            return null;
        prev ??= (0, underlying);
        next ??= (1, underlying);
        a0 = prev.Value.At;
        av = prev.Value.V;
        b0 = next.Value.At;
        bv = next.Value.V;
        if (b0 <= a0)
            return av;
        float k = ease.At((t - a0) / (b0 - a0));
        return av + (bv - av) * k;
    }

    // ── ::before / ::after ──
    private Box? _before, _after;
    private UiStyle? _beforeStyle, _afterStyle;
    private int _pseudoSig = -1;

    /// <summary>Keep the generated children in step with the rules that target this box's pseudo-elements.</summary>
    internal void UpdatePseudo(Context ctx, List<UiRule>? before, List<UiRule>? after, int frame, int sig)
    {
        if (sig == _pseudoSig && (_before == null || _before.Parent == this) && (_after == null || _after.Parent == this))
            return;
        _pseudoSig = sig;
        _before = Sync(_before, before, true, ref _beforeStyle);
        _after = Sync(_after, after, false, ref _afterStyle);
        Box? Sync(Box? gen, List<UiRule>? rules, bool first, ref UiStyle? cache)
        {
            UiStyle? st = null;
            if (rules != null)
            foreach (var r in rules)
            if (r.Selector.Matches(this, false, frame))
                (st ??= new UiStyle()).Merge(r.Style);
            string? content = st?.Fx?.Content;
            if (st == null || content == null || content == "none")
            {
                gen?.RemoveFromParent();
                return null;
            }
            if (gen == null)
            {
                gen = new Box { TagName = first ? "::before" : "::after", Generated = true, Pickable = false };
            }
            gen.Style = st;
            gen.Text = content.Length > 0 ? content : null;
            if (gen.Parent != this)
            {
                gen.RemoveFromParent();
                if (first)
                {
                    Children.Insert(0, gen);
                    gen.Parent = this;
                }
                else
                    Add(gen);
            }
            else if (first && Children.Count > 0 && Children[0] != gen)
            {
                Children.Remove(gen);
                Children.Insert(0, gen);
            }
            else if (!first && Children.Count > 0 && Children[^1] != gen)
            {
                Children.Remove(gen);
                Children.Add(gen);
            }
            cache = st;
            return gen;
        }
    }
}

public partial class Box
{
    // ── pseudo-element rule lists (filled by EnsureMatches) ──
    private List<UiRule>? _pseudoBefore, _pseudoAfter, _pseudoFirst;
    private static void SortPseudo(List<UiRule>? l, UiStyleSheet sheet)
    {
        if (l == null || l.Count < 2)
            return;
        l.Sort((a, b) => a.Selector.Specificity != b.Selector.Specificity ? a.Selector.Specificity.CompareTo(b.Selector.Specificity) : a.Order.CompareTo(b.Order));
    }
    /// <summary>Which pseudo rules hold this frame (dynamic states), with the match stamp: the generated boxes rebuild only when it changes.</summary>
    private int PseudoSig(int frame)
    {
        unchecked
        {
            int h = MatchStamp * 31 + 7;
            if (_pseudoBefore != null)
            for (int i = 0; i < _pseudoBefore.Count; i++)
                h = h * 3 + (Holds(_pseudoBefore[i], frame) ? 1 : 0);
            h = h * 17 + 5;
            if (_pseudoAfter != null)
            for (int i = 0; i < _pseudoAfter.Count; i++)
                h = h * 3 + (Holds(_pseudoAfter[i], frame) ? 1 : 0);
            return h;
        }
    }

    // ── ::first-letter ──
    private FirstLetterStyle? _flStyle; private int _flSig = -1;
    /// <summary>The first-letter style this box's own text draws with (set on the first text-bearing box of a block that
    /// has a <c>::first-letter</c> rule).</summary>
    internal FirstLetterStyle? FirstLetterOf;
    private Box? _flTarget;
    private void UpdateFirstLetter(Context ctx, int frame)
    {
        int sig = MatchStamp;
        unchecked
        {
            foreach (var r in _pseudoFirst!)
                sig = sig * 3 + (Holds(r, frame) ? 1 : 0);
        }
        var target = FirstTextBox(this);
        if (sig != _flSig || _flStyle == null)
        {
            _flSig = sig;
            UiStyle? st = null;
            foreach (var r in _pseudoFirst!)
            if (Holds(r, frame))
                (st ??= new UiStyle()).Merge(r.Style);
            if (st == null)
            {
                ClearFirstLetter();
                return;
            }
            var c = Computed;
            string? fam = st.FontFamily ?? c.FontFamily;
            float size = st.FontSize ?? c.FontSize;
            int weight = st.FontWeight ?? c.FontWeight;
            bool it = st.Italic ?? c.Italic;
            _flStyle = new FirstLetterStyle
            {
                Face = Fonts.Get(fam, weight, it),
                Size = size,
                Color = st.Color,
                LineHeight = c.LineHeight < 0 ? -c.LineHeight / MathF.Max(1f, c.FontSize) : c.LineHeight,
            };
        }
        if (!ReferenceEquals(target, _flTarget) && _flTarget != null)
            _flTarget.FirstLetterOf = null;
        _flTarget = target;
        if (target != null)
            target.FirstLetterOf = _flStyle;
    }
    private void ClearFirstLetter()
    {
        if (_flTarget != null)
            _flTarget.FirstLetterOf = null;
        _flTarget = null;
        _flStyle = null;
        _flSig = -1;
    }
    private static Box? FirstTextBox(Box b)
    {
        if (!string.IsNullOrEmpty(b.Text))
            return b;
        foreach (var ch in b.Children)
        if (ch is Box cb && !cb.Generated && IsDisplayed(cb))
        {
            var t = FirstTextBox(cb);
            if (t != null)
                return t;
            else if (cb.Computed.Display is not (UiDisplay.Inline))
                return null;
        }
        return null;
    }
}

public partial class Box
{
    // ── [malleus-hud] CSS grid: auto-placement with spans and explicit lines, auto / % / px / fr tracks, auto-fill columns,
    // row templates, align-items in the cells. One algorithm for measuring and arranging. ──
    private struct GridItem
    {
        public Element E; public int C, R, Cs, Rs; public float W, H;
    }
    private static readonly List<GridItem> _gItems = new();
    private static readonly List<bool[]> _gOcc = new();

    private Vector2 GridLayout(Context ctx, UiRect content, bool place, bool scroll)
    {
        var c = Computed;
        float innerW = content.W, innerH = content.H;
        bool indefinite = float.IsPositiveInfinity(innerW) || innerW <= 0;
        float gap = c.Gap, rowGap = float.IsNaN(c.RowGap) ? c.Gap : c.RowGap;
        // columns
        int cols;
        Sizing[]? tmpl = c.ColumnTemplate;
        if (c.Fx.AutoFillMin > 0)
        {
            float min = c.Fx.AutoFillMin;
            cols = indefinite ? 1 : Math.Max(1, (int)MathF.Floor((innerW + gap) / (min + gap)));
            tmpl = null;
        }
        else
            cols = Math.Max(1, tmpl?.Length ?? Math.Max(1, c.Columns));
        cols = Math.Min(cols, 64);
        // placement
        var items = _gItems;
        int baseIdx = items.Count;
        var occ = _gOcc;
        int occBase = occ.Count;
        int curR = 0, curC = 0, rowsUsed = 0;
        bool Free(int r, int c0, int cs, int rs)
        {
            if (c0 + cs > cols)
                return false;
            for (int y = r; y < r + rs; y++)
            {
                if (y - 0 >= occ.Count - occBase)
                    continue;
                var row = occ[occBase + y];
                for (int x = c0; x < c0 + cs; x++)
                if (row[x])
                    return false;
            }
            return true;
        }
        void Mark(int r, int c0, int cs, int rs)
        {
            while (occ.Count - occBase < r + rs)
                occ.Add(new bool[64]);
            for (int y = r; y < r + rs; y++)
            for (int x = c0; x < c0 + cs; x++)
                occ[occBase + y][x] = true;
            rowsUsed = Math.Max(rowsUsed, r + rs);
        }
        for (int i = 0; i < Children.Count; i++)
        {
            var ch = Children[i];
            if (!InFlow(ch))
                continue;
            var gc = (ch as Box)?.Computed.Fx.GridCol;
            var gr = (ch as Box)?.Computed.Fx.GridRow;
            int cs = Math.Clamp(gc?.Span ?? 1, 1, cols), rs = Math.Max(1, gr?.Span ?? 1);
            int c0 = gc is { Start: > 0 } ? Math.Min(cols - cs, gc.Value.Start - 1) : -1;
            int r0 = gr is { Start: > 0 } ? gr.Value.Start - 1 : -1;
            int pr, pc;
            if (r0 >= 0 && c0 >= 0)
            {
                pr = r0;
                pc = c0;
            }
            else if (c0 >= 0)
            {
                pr = curR;
                if (c0 < curC)
                    pr++;
                while (!Free(pr, c0, cs, rs))
                    pr++;
                pc = c0;
            }
            else if (r0 >= 0)
            {
                pr = r0;
                pc = 0;
                while (!Free(pr, pc, cs, rs))
                {
                    pc++;
                    if (pc + cs > cols)
                    {
                        pc = 0;
                        pr++;
                    }
                }
            }
            else
            {
                pr = curR;
                pc = curC;
                while (!Free(pr, pc, cs, rs))
                {
                    pc++;
                    if (pc + cs > cols)
                    {
                        pc = 0;
                        pr++;
                    }
                }
            }
            Mark(pr, pc, cs, rs);
            if (r0 < 0)
            {
                curR = pr;
                curC = pc + cs;
                if (curC >= cols)
                {
                    curC = 0;
                    curR++;
                }
            }
            items.Add(new GridItem { E = ch, C = pc, R = pr, Cs = cs, Rs = rs });
        }
        int rows = Math.Max(rowsUsed, c.Fx.RowTemplate?.Length ?? 0);
        // column widths
        Span<float> colW = stackalloc float[cols];
        Span<byte> colKind = stackalloc byte[cols];   // 0 fixed, 1 fr, 2 auto
        Span<float> frMax = stackalloc float[cols];
        float fixedW = gap * (cols - 1), fr = 0;
        for (int k = 0; k < cols; k++)
        {
            var t = tmpl != null && k < tmpl.Length ? tmpl[k] : Sizing.Flex(1);
            switch (t.Mode)
            {
                case SizeMode.Fixed:
                    colW[k] = t.Value;
                    fixedW += t.Value;
                    colKind[k] = 0;
                    break;
                case SizeMode.Percent:
                    colW[k] = indefinite ? 0 : content.W * t.Value * 0.01f + t.Offset;
                    fixedW += colW[k];
                    colKind[k] = 0;
                    break;
                case SizeMode.Flex:
                    colW[k] = t.Value;
                    fr += t.Value;
                    colKind[k] = 1;
                    break;
                default:
                    colW[k] = 0;
                    colKind[k] = 2;
                    break;
            }
        }
        // auto tracks (and fr tracks of an indefinite grid) take their items' max-content width
        for (int i = baseIdx; i < items.Count; i++)
        {
            var it = items[i];
            if (it.Cs != 1)
                continue;
            int k = it.C;
            if (colKind[k] == 2 || (colKind[k] == 1 && indefinite))
            {
                float w = MeasureChild(ctx, it.E, float.PositiveInfinity, float.PositiveInfinity).X + MarginOf(it.E).Horizontal;
                if (colKind[k] == 2)
                {
                    if (w > colW[k])
                    {
                        fixedW += w - colW[k];
                        colW[k] = w;
                    }
                }
                else
                    frMax[k] = MathF.Max(frMax[k], w);
            }
        }
        if (indefinite)
        {
            for (int k = 0; k < cols; k++)
            if (colKind[k] == 1)
            {
                colW[k] = frMax[k];
                fixedW += colW[k];
            }
        }
        else
        {
            float frSpace = MathF.Max(0, content.W - fixedW);
            for (int k = 0; k < cols; k++)
            if (colKind[k] == 1)
                colW[k] = fr > 0 ? frSpace * colW[k] / fr : 0;
        }
        // row heights
        Span<float> rowH = stackalloc float[Math.Max(1, Math.Min(rows, 256))];
        int nr = rowH.Length;
        var rt = c.Fx.RowTemplate;
        for (int r = 0; r < nr; r++)
        {
            var t = rt != null && r < rt.Length ? rt[r] : (c.RowHeight > 0 ? Sizing.Fixed(c.RowHeight) : Sizing.Auto);
            rowH[r] = t.Mode == SizeMode.Fixed ? t.Value : t.Mode == SizeMode.Percent && !float.IsPositiveInfinity(innerH) ? innerH * t.Value * 0.01f : -1;
        }
        for (int pass = 0; pass < 2; pass++)
            for (int i = baseIdx; i < items.Count; i++)
            {
                var it = items[i];
                if ((it.Rs == 1) != (pass == 0))
                    continue;
                float w = -gap;
                for (int k = it.C; k < it.C + it.Cs; k++)
                    w += colW[k] + gap;
                var m = MeasureChild(ctx, it.E, MathF.Max(0, w - MarginOf(it.E).Horizontal), float.PositiveInfinity);
                float h = m.Y + MarginOf(it.E).Vertical;
                it.W = m.X;
                it.H = m.Y;
                items[i] = it;
                if (it.R >= nr)
                    continue;
                if (it.Rs == 1)
                {
                    if (rowH[it.R] < 0 || (rt == null || it.R >= rt.Length) && c.RowHeight <= 0)
                        rowH[it.R] = MathF.Max(rowH[it.R], h);
                }
                else
                {
                    float have = -rowGap;
                    int last = Math.Min(nr, it.R + it.Rs) - 1;
                    for (int r = it.R; r <= last; r++)
                        have += MathF.Max(0, rowH[r]) + rowGap;
                    if (h > have && rowH[last] >= -0.5f)
                        rowH[last] = MathF.Max(0, rowH[last]) + (h - have);
                    else if (h > have)
                        rowH[last] = h - have;
                }
            }
        float totalH = 0;
        for (int r = 0; r < nr; r++)
        {
            if (rowH[r] < 0)
                rowH[r] = 0;
            totalH += rowH[r];
        }
        totalH += rowGap * Math.Max(0, nr - 1);
        if (items.Count == baseIdx)
            totalH = 0;
        float totalW = 0;
        for (int k = 0; k < cols; k++)
            totalW += colW[k];
        totalW += gap * (cols - 1);
        if (place)
        {
            var (ax, ay, _, _) = AbsoluteRect();
            float y0 = content.Y - (scroll ? ScrollY : 0);
            for (int i = baseIdx; i < items.Count; i++)
            {
                var it = items[i];
                float x = content.X;
                for (int k = 0; k < it.C; k++)
                    x += colW[k] + gap;
                float y = y0;
                for (int r = 0; r < Math.Min(it.R, nr); r++)
                    y += rowH[r] + rowGap;
                float w = -gap;
                for (int k = it.C; k < it.C + it.Cs; k++)
                    w += colW[k] + gap;
                float h = -rowGap;
                for (int r = it.R; r < Math.Min(nr, it.R + it.Rs); r++)
                    h += rowH[r] + rowGap;
                var mg = MarginOf(it.E);
                var al = (it.E as Box)?.Computed.AlignSelf ?? c.AlignItems;
                float ih = al == FlexAlign.Stretch ? h - mg.Vertical : MathF.Min(h - mg.Vertical, it.H);
                float iy = al switch
                {
                    FlexAlign.Center => y + (h - ih) * 0.5f,
                    FlexAlign.End => y + h - mg.Bottom - ih,
                    _ => y + mg.Top
                };
                Place(ctx, it.E, x + mg.Left, iy, w - mg.Horizontal, ih, ax, ay);
            }
            ContentHeight = totalH;
        }
        items.RemoveRange(baseIdx, items.Count - baseIdx);
        occ.RemoveRange(occBase, occ.Count - occBase);
        return new Vector2(totalW, totalH);
    }
}
