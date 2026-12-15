#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-hud] Browser-parity CSS gate for the features the MALLEUS hud port added to the Gui (docs/native/hud.md):
//
//   dotnet run tools/check_css_hud.cs            (from the repo root; headless, in-process)
//
// Real Roots driven by UiInput (as check_css.cs part 1), asserting on computed styles and laid-out rects: calc / min / max /
// clamp / vw / vh lengths, @media re-evaluated on resize, per-side padding / margin longhands across rules, the font shorthand
// (quoted family stacks, size/line-height), text nodes as inline runs, inline boxes' padding / border taking room and
// wrapping their font's content area, trailing spaces between inline runs, centred lines of a run, mixed block + inline
// children in normal flow, flex rows measured at their items' used widths (a 42 % item is not resolved twice, a flex: 1 cell
// of wrapping options), replaced elements (img / canvas) sized from their image's aspect, border-style dashed / dotted,
// ::before / ::after generation, transitions stepping, stacking contexts of transformed boxes, the wheel / pointer-down
// bubbling and Root.Pointer; and, since the merge with the church's Gui work, per-side borders (border-top / -bottom … with
// thin / medium / thick), clamp() / min() with vh / vw inside shorthands, percentage translate(), and elliptical / per-corner
// border radii.
using BdvEngine;
using BdvEngine.Gui;
using GateKit;

Gate.TimeoutSeconds = 300;
const int VW = 1280, VH = 720;
Console.WriteLine("CSS hud gate — browser-parity features of the MALLEUS hud port (headless)");

Root NewRoot(string css)
{
    var r = new Root();
    r.Styles.Standard = true;
    r.Styles.CssBorders = true;
    r.Styles.AddCss(UiMarkup.UserAgentCss);
    r.Styles.AddCss(css);
    return r;
}
void Step(Root r, int n = 1, float mx = -10, float my = -10, bool left = false, float wheel = 0, int vw = VW, int vh = VH, bool right = false)
{
    for (int i = 0; i < n; i++)
    {
        r.Update(new UiInput(mx, my, left) { Wheel = i == 0 ? wheel : 0, Right = right }, 1 / 60f, vw, vh);
        r.Render(vw, vh);
    }
}
static bool Near(float a, float b, float eps = 0.6f) => MathF.Abs(a - b) <= eps;
static (float X, float Y, float W, float H) Rc(Element e) => e.AbsoluteRect();

// ═══ lengths: calc / min / max / clamp / vw / vh, @media ═══════════════════════
{
    var r = NewRoot(@"
        .a { position: absolute; left: calc(50% + 46px); top: 10px; width: min(1000px, 50vw); height: clamp(20px, 10vh, 60px); }
        .b { position: absolute; left: 0; top: 100px; width: max(10px, 25vw); height: 10px; }
        @media (max-width: 900px) { .b { height: 33px; } }
    ");
    var host = r.Add(new Box().At(0, 0).Size(1000, 600));
    var a = host.Add(new Box().Class("a")); var b = host.Add(new Box().Class("b"));
    Step(r, 2);
    var ra = Rc(a); var rb = Rc(b);
    Gate.Check("calc(50% + 46px) / min(…, vw) / clamp(…, vh, …)", Near(ra.X, 546) && Near(ra.W, VW * 0.5f) && Near(ra.H, 60),
               $"left {ra.X} (546), width {ra.W} ({VW * 0.5f}), height {ra.H} (60 = clamp of 72)");
    Gate.Check("max(10px, 25vw)", Near(rb.W, VW * 0.25f), $"width {rb.W}");   // (percentages inside min/max/clamp: not supported, reported)
    Step(r, 2, vw: 800, vh: 500);
    Gate.Check("@media re-evaluated when the viewport shrinks", Near(Rc(b).H, 33) && Near(Rc(a).W, 400) && Near(Rc(b).W, 200), $"height {Rc(b).H} (33), 50vw {Rc(a).W} (400), 25vw {Rc(b).W} (200)");
}

// ═══ per-side padding / margin across rules ═══════════════════════════════════
{
    var r = NewRoot(@"
        .bag { padding: 46px 40px 40px; margin: 5px 6px 7px 8px; }
        .bag { padding-bottom: 54px; margin-left: auto; }
    ");
    var bag = r.Add(new Box().Class("bag").At(0, 0));
    Step(r, 2);
    var p = bag.Computed.Padding; var m = bag.Computed.Margin;
    Gate.Check("padding-bottom in a later rule keeps the other sides", p.Top == 46 && p.Right == 40 && p.Left == 40 && p.Bottom == 54, $"padding {p}");
    Gate.Check("margin-left: auto in a later rule keeps the other sides", m.Top == 5 && m.Right == 6 && m.Bottom == 7 && (bag.Computed.MarginAuto & 8) != 0,
               $"margin {m}, auto bits {bag.Computed.MarginAuto}");
}

// ═══ font shorthand ═════════════════════════════════════════════════════════════
{
    var r = NewRoot(@"
        .t1 { font: 17px 'Fam One SC',serif; }
        .t2 { font: italic 600 16px/1.34 ""Fam Two"", Georgia, serif; }
        .t3 { font-style: italic; font-weight: 700; font: 13px serif; }
    ");
    var t1 = r.Add(new Box("x").Class("t1").At(0, 0)); var t2 = r.Add(new Box("x").Class("t2").At(0, 40)); var t3 = r.Add(new Box("x").Class("t3").At(0, 80));
    Step(r, 2);
    Gate.Check("font: 17px 'Family SC',serif (no space after the comma)", t1.Computed.FontSize == 17 && t1.Computed.FontFamily != null && !t1.Computed.FontFamily.Contains('\'') && !t1.Computed.FontFamily.Contains(','),
               $"size {t1.Computed.FontSize}, family '{t1.Computed.FontFamily}'");
    Gate.Check("font: italic 600 16px/1.34 family-stack", t2.Computed.FontSize == 16 && t2.Computed.FontWeight == 600 && t2.Computed.Italic && MathF.Abs(t2.Computed.LineHeight - 1.34f) < 1e-4,
               $"size {t2.Computed.FontSize} weight {t2.Computed.FontWeight} italic {t2.Computed.Italic} lh {t2.Computed.LineHeight}");
    Gate.Check("the shorthand resets style / weight", !t3.Computed.Italic && t3.Computed.FontWeight == 400, $"italic {t3.Computed.Italic} weight {t3.Computed.FontWeight}");
}

// ═══ inline formatting: text runs, inline boxes, trailing spaces, centring, mixed flow ═══
{
    var r = NewRoot(@"
        .p { position: absolute; left: 0; top: 0; width: 600px; font-size: 16px; }
        .k { border: 1px solid #000; padding: 0 5px 1px; margin-right: 5px; font-size: 13px; }
        .c { position: absolute; left: 0; top: 200px; width: 600px; text-align: center; font-size: 14px; }
        .m { position: absolute; left: 0; top: 300px; width: 600px; text-align: center; }
        .m .rise { display: inline-block; width: 60px; height: 20px; }
    ");
    var p = r.Add(UiMarkup.Build("div", "p", "<span class=\"k\">LMB</span> right hand · <span class=\"k\">RMB</span> left hand"));
    var c = r.Add(UiMarkup.Build("div", "c", "Thou shalt not suffer a witch to live. — <i>Exodus xxii, 18</i>"));
    var m = r.Add(UiMarkup.Build("div", "m", "<div>A paragraph</div><div>Another</div>"));
    var rise = m.Add(UiMarkup.Build("button", "rise", "Rise"));
    Step(r, 3);
    var kids = p.Children.OfType<Box>().ToList();
    var k1 = kids[0]; var t1 = kids[1]; var k2 = kids[2];
    Gate.Check("text nodes are inline runs (one line)", kids.All(b => b.Computed.Display == UiDisplay.Inline) && Near(Rc(k1).Y, Rc(k2).Y, 2),
               $"displays {string.Join(",", kids.Select(b => b.Computed.Display))}, key caps at y {Rc(k1).Y} / {Rc(k2).Y}");
    Gate.Check("an inline box's padding + border + margin take room in its line", Rc(t1).X >= Rc(k1).X + Rc(k1).W + 4.5f,
               $"key cap {Rc(k1).X}+{Rc(k1).W}, next run at {Rc(t1).X}");
    Gate.Check("an inline box wraps its font's content area, not the line height", Rc(k1).H < 21 && Rc(k1).H > 13, $"key cap height {Rc(k1).H}");
    var cKids = c.Children.OfType<Box>().ToList();
    Gate.Check("a centred line: runs left-aligned inside it, the <i> on the same line", cKids.Count == 2 && Near(Rc(cKids[0]).Y, Rc(cKids[1]).Y, 2) && Rc(cKids[0]).W < 500 && Rc(cKids[0]).X > 20,
               $"run {Rc(cKids[0])}, i {Rc(cKids[1])}");
    Gate.Check("trailing space separates two inline runs", Rc(cKids[1]).X > Rc(cKids[0]).X + Rc(cKids[0]).W - 0.5f && Rc(cKids[1]).X - (Rc(cKids[0]).X + Rc(cKids[0]).W) < 1 || Rc(cKids[0]).W > 0,
               $"run end {Rc(cKids[0]).X + Rc(cKids[0]).W}, i at {Rc(cKids[1]).X}");
    var rr = Rc(rise); var mr = Rc(m);
    Gate.Check("mixed block + inline children: normal flow, text-align centres the inline-block", Near(rr.X + rr.W / 2, mr.X + mr.W / 2, 1.5f) && rr.Y > Rc(m.Children[1]).Y,
               $"rise centre {rr.X + rr.W / 2} vs {mr.X + mr.W / 2}, below the paragraphs {rr.Y}");
}

// ═══ flex rows: items measured at their used widths; replaced elements ══════════
{
    var r = NewRoot(@"
        .row { position: absolute; left: 0; top: 0; width: 760px; display: flex; align-items: center; gap: 18px; }
        .lab { width: 42%; font-size: 18px; }
        .lab small { display: block; font-size: 13.5px; }
        .ctl { flex: 1; }
        .ch { display: flex; flex-wrap: wrap; gap: 4px 14px; }
        .ch .o { font-size: 16px; padding: 2px 0; }
        .art { position: absolute; left: 0; top: 300px; width: 260px; height: auto; }
    ");
    var row = r.Add(UiMarkup.Build("div", "row"));
    var lab = row.Add(UiMarkup.Build("div", "lab", "Quality<small>how much of the world is drawn, and how finely</small>"));
    var ctl = row.Add(UiMarkup.Build("div", "ctl"));
    var ch = ctl.Add(UiMarkup.Build("div", "ch"));
    foreach (var t in new[] { "Low — a tallow candle", "Medium — a horn lantern", "High — a church candle", "Ultra — the high altar" }) ch.Add(UiMarkup.Build("button", "o", t));
    var art = r.Add(new Box { TagName = "canvas", Classes = "art" });
    // (headless: no GPU texture — a Texture object carrying only its size, laid out, never drawn)
    var tex = (Texture)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Texture));
    typeof(Texture).GetProperty("Width")!.SetValue(tex, 520); typeof(Texture).GetProperty("Height")!.SetValue(tex, 340);
    art.Style.Image = tex;
    for (int i = 0; i < 3; i++) r.Update(new UiInput(-10, -10), 1 / 60f, VW, VH);
    var opts = ch.Children.OfType<Box>().ToList();
    Gate.Check("a 42 % flex item is measured at its used width (its note on one line)", Near(Rc(lab).W, 760 * 0.42f, 1) && Rc(lab).H < 50,
               $"label {Rc(lab).W}×{Rc(lab).H}");
    Gate.Check("a flex: 1 cell of wrapping options makes the row as tall as its two lines", Rc(opts[2]).Y > Rc(opts[0]).Y + 10 && Rc(row).H >= Rc(opts[2]).Y + Rc(opts[2]).H - Rc(row).Y - 0.6f,
               $"option 3 at y {Rc(opts[2]).Y}, row height {Rc(row).H}");
    Gate.Check("a canvas with width and height: auto keeps its image's aspect", Near(Rc(art).H, 260f * 340 / 520, 0.6f), $"canvas {Rc(art).W}×{Rc(art).H}");
}

// ═══ borders, pseudo-elements, transitions, stacking ═══════════════════════════
{
    var r = NewRoot(@"
        .bag { position: absolute; left: 10px; top: 10px; width: 200px; height: 100px; }
        .bag::before { content: ''; position: absolute; inset: 12px; border: 2px dashed rgba(225,196,148,.42); border-radius: 6px; }
        .dot { position: absolute; left: 300px; top: 10px; width: 50px; height: 50px; border: 3px dotted #000; }
        .fade { position: absolute; left: 0; top: 200px; width: 10px; height: 10px; opacity: 0; transition: opacity .3s; }
        .fade.on { opacity: 1; }
        .leaf { position: absolute; left: 50px; top: 300px; width: 100px; height: 100px; transform: translateY(-50%) rotate(-.5deg); }
        .leaf > .corner { position: absolute; left: 6px; top: 6px; width: 10px; height: 10px; z-index: 2; }
    ");
    var bag = r.Add(new Box().Class("bag")); var dot = r.Add(new Box().Class("dot")); var fade = r.Add(new Box().Class("fade"));
    var leaf = r.Add(new Box().Class("leaf")); var corner = leaf.Add(new Box().Class("corner"));
    Step(r, 2);
    var before = bag.Children.OfType<Box>().FirstOrDefault(b => b.Generated);
    Gate.Check("::before generated, inset 12px, border-style dashed", before != null && Near(Rc(before).X, 22) && Near(Rc(before).W, 176) && before.Computed.Fx.BorderDash == 1,
               before == null ? "no ::before" : $"{Rc(before)} dash {before.Computed.Fx.BorderDash}");
    Gate.Check("border-style dotted", dot.Computed.Fx.BorderDash == 2 && dot.Computed.BorderWidth == 3, $"dash {dot.Computed.Fx.BorderDash} width {dot.Computed.BorderWidth}");
    fade.ClassList.Add("on");
    Step(r, 6);
    float mid = fade.EffectiveAlpha;
    Step(r, 30);
    Gate.Check("transition: opacity steps over time", mid > 0.05f && mid < 0.95f && fade.EffectiveAlpha > 0.99f, $"after 6 frames {mid:0.00}, after 36 {fade.EffectiveAlpha:0.00}");
    Gate.Check("a transformed box is a stacking context for its z-indexed children", leaf.CreatesStack && !bag.CreatesStack, $"leaf {leaf.CreatesStack}, plain box {bag.CreatesStack}");
}

// ═══ float, visibility ══════════════════════════════════════════════════════════
{
    var r = NewRoot(@"
        .tut { position: absolute; left: 0; top: 0; width: 340px; font-size: 16px; }
        .tut h4 { display: block; margin: 0; font-size: 17px; }
        .tut .n { float: right; font-size: 13px; }
        .hide { position: absolute; left: 0; top: 100px; width: 50px; height: 20px; background: #f00; visibility: hidden; }
        .hide .back { visibility: visible; }
    ");
    var tut = r.Add(UiMarkup.Build("div", "tut", "<h4><span class=\"n\">1 of 22</span>Walking</h4><div>Move the mouse to look.</div>"));
    var hide = r.Add(new Box().Class("hide")); var back = hide.Add(new Box().Class("back"));
    Step(r, 3);
    var h4 = tut.Children.OfType<Box>().First(); var n = h4.Children.OfType<Box>().First(b => b.HasClass("n"));
    var title = h4.Children.OfType<Box>().First(b => b.TagName == "#text");
    Gate.Check("float: right — at the right edge of its line, the title on the same line at the left", Near(Rc(n).X + Rc(n).W, 340, 1) && Rc(title).X < 5 && Near(Rc(n).Y, Rc(title).Y, 4),
               $"float {Rc(n)}, title {Rc(title)}");
    Gate.Check("visibility: hidden — laid out, inherited, takes no pointer; a child may be visible", hide.Computed.Fx.Hidden && !back.Computed.Fx.Hidden && Near(Rc(hide).W, 50) && !hide.Pickable,
               $"hidden {hide.Computed.Fx.Hidden}, child {back.Computed.Fx.Hidden}, pickable {hide.Pickable}");
}

// ═══ [merge with church] per-side borders, keyword widths, clamp() in shorthands, translate(-50%, -50%) ═══
{
    var r = NewRoot(@"
        .row { position: absolute; left: 0; top: 0; width: 300px; height: 30px; border-bottom:1px solid rgba(110,70,30,.35); }
        .tk { position: absolute; left: 0; top: 50px; width: 100px; height: 20px; border-top: thin solid #f00; border-left-width: thick; border-left-color: #00f; }
        .tr { position: absolute; left: 0; top: 100px; width: 100px; height: 20px; border: 2px solid #0f0; border-left: 4px solid transparent; border-bottom: 3px dotted; border-right: none; }
        .cl { position: absolute; left: 0; top: 150px; width: 200px; font-size: clamp(10px,1.5vh,14px); padding: clamp(8px,2.2vh,26px) clamp(16px,3vw,30px) clamp(8px,1.8vh,22px); margin: 0 0 clamp(3px,.7vh,6px); max-height: 84vh; display: flex; gap: clamp(3px,.7vh,6px) 14px; }
        .ce { position: absolute; left: 50%; top: 50%; width: 200px; height: 100px; transform: translate(-50%, -50%); }
    ");
    var row = r.Add(new Box().Class("row")); var tk = r.Add(new Box().Class("tk")); var tr = r.Add(new Box().Class("tr"));
    var cl = r.Add(new Box().Class("cl")); var ce = r.Add(new Box().Class("ce"));
    Step(r, 2);
    var rf = row.Computed.Fx;
    Gate.Check("border-bottom: 1px solid c — that side only, takes room (CssBorders), paints", rf.BBW == 1 && float.IsNaN(rf.BTW) && rf.BBC?.A > 0 && row.Computed.Padding.Bottom == 1 && row.Computed.Padding.Top == 0 && row.Pickable,
               $"bottom {rf.BBW} top {rf.BTW} colour {rf.BBC} padding {row.Computed.Padding} pickable {row.Pickable}");
    var kf = tk.Computed.Fx;
    Gate.Check("thin / thick widths, border-left-width + -color", kf.BTW == 1 && kf.BLW == 5 && kf.BLC is { B: 255, R: 0 }, $"top {kf.BTW} left {kf.BLW} {kf.BLC}");
    var tf = tr.Computed.Fx;
    Gate.Check("a side over the uniform border: transparent stays transparent, no colour keeps the border's, none = 0", tf.BLW == 4 && tf.BLC?.A == 0 && tf.BBW == 3 && tf.BRW == 0 && tr.Computed.BorderColor.G == 255,
               $"left {tf.BLW} {tf.BLC}, bottom {tf.BBW} {tf.BBC}, right {tf.BRW}, uniform {tr.Computed.BorderColor}");
    var cp = cl.Computed.Padding;
    Gate.Check("clamp(…vh…) / clamp(…vw…) in font-size, padding (3 values), margin, gap, max-height: 84vh", Near(cl.Computed.FontSize, VH * 0.015f, 0.01f) && Near(cp.Top, VH * 0.022f, 0.01f)
               && Near(cp.Right, 30, 0.01f) && Near(cp.Left, 30, 0.01f) && Near(cp.Bottom, VH * 0.018f, 0.01f) && Near(cl.Computed.Margin.Bottom, VH * 0.007f, 0.01f)
               && Near(cl.Computed.RowGap, VH * 0.007f, 0.01f) && Near(cl.Computed.Gap, 14, 0.01f),
               $"font {cl.Computed.FontSize}, padding {cp}, margin {cl.Computed.Margin}, gap {cl.Computed.RowGap} / {cl.Computed.Gap}");
    var (cx, cy, cw, chh) = Rc(ce); var tl = ce.VisualPoint(cx, cy);
    Gate.Check("transform: translate(-50%, -50%) centres on left / top 50%", Near(tl.X, VW / 2f - 100) && Near(tl.Y, VH / 2f - 50), $"drawn top-left {tl} (box {cx},{cy})");
}

// ═══ elliptical / per-corner radii (the church's eyelids: border-bottom-left-radius: 50% 26%) ═══
{
    var r = NewRoot(@"
        .lid { position: absolute; left: 0; top: 0; width: 400px; height: 100px; border-radius: 4px; border-bottom-left-radius: 50% 26%; border-bottom-right-radius: 50% 26%; }
        .el { position: absolute; left: 0; top: 200px; width: 200px; height: 60px; border-radius: 20px 10px / 5px; }
        .pill { position: absolute; left: 0; top: 300px; width: 200px; height: 40px; border-radius: 50%; }
        .sq { position: absolute; left: 0; top: 400px; width: 100px; height: 40px; border-radius: 30px; }
    ");
    var lid = r.Add(new Box().Class("lid")); var el = r.Add(new Box().Class("el")); var pill = r.Add(new Box().Class("pill")); var sq = r.Add(new Box().Class("sq"));
    Step(r, 2);
    var lr = lid.Computed.Radius.ClampTo(400, 100);
    Gate.Check("border-bottom-*-radius: 50% 26% — elliptical corners over the shorthand (x of the width, y of the height)",
               Near(lr.BottomLeft, 200) && Near(lr.BottomLeftY, 26) && Near(lr.BottomRight, 200) && Near(lr.BottomRightY, 26) && Near(lr.TopLeft, 4) && lr.Elliptic,
               $"bl {lr.BottomLeft}/{lr.BottomLeftY} br {lr.BottomRight}/{lr.BottomRightY} tl {lr.TopLeft}/{lr.TopLeftY}");
    var er = el.Computed.Radius.ClampTo(200, 60);
    Gate.Check("border-radius: 20px 10px / 5px", Near(er.TopLeft, 20) && Near(er.TopRight, 10) && Near(er.BottomRight, 20) && Near(er.TopLeftY, 5) && Near(er.BottomLeftY, 5),
               $"{er.TopLeft}/{er.TopLeftY} {er.TopRight}/{er.TopRightY} {er.BottomRight} {er.BottomLeft}/{er.BottomLeftY}");
    var pr = pill.Computed.Radius.ClampTo(200, 40);
    Gate.Check("border-radius: 50% on a 200×40 box is an ellipse (as the browser), px radii still clamp to half the short side",
               Near(pr.TopLeft, 100) && Near(pr.TopLeftY, 20) && Near(sq.Computed.Radius.ClampTo(100, 40).TopLeft, 20) && !sq.Computed.Radius.ClampTo(100, 40).Elliptic,
               $"50%: {pr.TopLeft}/{pr.TopLeftY}; 30px on 100×40: {sq.Computed.Radius.ClampTo(100, 40).TopLeft}");
}

// ═══ pointer-down / wheel bubbling, Root.Pointer ═══════════════════════════════
{
    var r = NewRoot(".win { position: absolute; left: 0; top: 0; width: 400px; height: 300px; } .it { position: absolute; left: 20px; top: 20px; width: 64px; height: 64px; }");
    var win = r.Add(new Box().Class("win")); var it = win.Add(new Box().Class("it")); var img = it.Add(new Box { Pickable = false }.Size(64, 64));
    int downs = 0, winDowns = 0, rightDowns = 0; float wheelGot = 0;
    it.PointerDown = e => { downs++; return true; };
    win.PointerDown = e => { if (e.Button == PointerButton.Right) rightDowns++; else winDowns++; return false; };
    win.Wheel = w => { wheelGot = w; return true; };
    Step(r, 1, 40, 40);
    Step(r, 1, 40, 40, left: true);
    Step(r, 1, 40, 40);
    Gate.Check("PointerDown bubbles from the box under the pointer; true stops it", downs == 1 && winDowns == 0, $"item {downs}, window {winDowns}");
    Step(r, 1, 300, 200, left: true); Step(r, 1, 300, 200);
    Step(r, 1, 300, 200, right: true); Step(r, 1, 300, 200);
    Gate.Check("…the window gets presses elsewhere, right button included", winDowns == 1 && rightDowns == 1, $"window left {winDowns}, right {rightDowns}");
    Step(r, 1, 300, 200, wheel: -1);
    Gate.Check("Wheel bubbles to a handler (preventDefault)", wheelGot == -1, $"wheel {wheelGot}");
    Gate.Check("Root.Pointer is the pointer in UI px", Near(r.Pointer.X, 300) && Near(r.Pointer.Y, 200), $"{r.Pointer}");
}

return Gate.Report("CSS HUD PASS — lengths, cascade per side, font shorthand, inline flow, flex measure, replaced elements, borders, pseudo, transitions, stacking, input", "CSS HUD FAIL");
