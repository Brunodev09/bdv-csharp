#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// CSS features gate for the styled-UI toolkit.
//
//   dotnet run tools/check_css.cs            (from the repo root; opens a window briefly for part 2)
//
// Part 1 runs IN-PROCESS and headless: real Roots driven by synthetic input, asserting on computed
// styles, rects, hit-tests and costs — selectors + specificity, the cascade (legacy and CSS modes,
// !important), inheritance (inherit / initial), auto margins, z-index paint/hit order, the inline
// formatting context, display:none, Root.Layout(), scrollbars (overlay fade, thumb drag), keyboard
// plumbing and matching cost. Part 2 renders sketches/css_features_demo.cs and checks pixels
// (z-order, wrapping, overlay scrollbar shown → faded) and an offscreen 1920×1080 capture.
using BdvEngine;
using BdvEngine.Gui;
using GateKit;
using System.Globalization;

Gate.TimeoutSeconds = 600;   // sketches compile + render; generous on a loaded machine

const int VW = 1280, VH = 720;
Console.WriteLine("CSS gate — part 1: headless selectors, cascade, layout, stacking, scrollbars");

// ═══ selector parsing + specificity ═══════════════════════════════════════════
int Spec(string s) => Selector.Parse(s, out _)!.Specificity;
Gate.Check("specificity a,b,c", Spec("Box") == 1 && Spec(".a") == 1000 && Spec("#x") == 1_000_000 && Spec("Box.a.b") == 2001
                                && Spec(".a .b > .c") == 3000 && Spec(".a:hover") == 2000 && Spec(".a:not(#x)") == 1_001_000
                                && Spec("li:nth-child(2n+1)") == 1001 && Spec("*") == 0,
           $"Box={Spec("Box")} .a.b compound={Spec("Box.a.b")} desc/child={Spec(".a .b > .c")} :not(#x)={Spec(".a:not(#x)")}");
var bad = new List<string>();
var parsed = Selector.ParseList(".a::selection, .ok, .b[x, .c:unknown", e => bad.Add(e));   // [malleus-hud] ::before / ::after are supported now (check_css_hud.cs); [malleus-glue] ::-webkit-scrollbar too (below); [wyrdmark-ui] attribute selectors too (check_css_wm.cs) — an unclosed one is still refused
Gate.Check("unsupported selectors are skipped", parsed.Count == 1 && parsed[0].Text == ".ok" && bad.Count == 3, $"{parsed.Count} kept, {bad.Count} reported");
Gate.Check("an+b parsing", Selector.ParseNth("odd", out var na, out var nb) && na == 2 && nb == 1
                           && Selector.ParseNth("-n+3", out na, out nb) && na == -1 && nb == 3
                           && Selector.ParseNth("4", out na, out nb) && na == 0 && nb == 4, "odd / -n+3 / 4");

// ═══ matching ═════════════════════════════════════════════════════════════════
Root NewRoot(string css, bool standard = true)
{
    var r = new Root();
    r.Styles.Standard = standard;
    r.Styles.AddCss(css);
    return r;
}
void Step(Root r, int n = 1, float mx = -10, float my = -10, bool left = false, UiKeys keys = UiKeys.None, float wheel = 0)
{
    for (int i = 0; i < n; i++)
    {
        r.Update(new UiInput(mx, my, left) { Pressed = i == 0 ? keys : UiKeys.None, Wheel = i == 0 ? wheel : 0 }, 1 / 60f, VW, VH);
        r.Render(VW, VH);
    }
}
static string Hex(Color c) => UiColor.ToHex(c);

var m = NewRoot(@"
    .panel .title { color: #ff0000; }
    .list > .row { padding: 3px; }
    .row + .row { margin-top: 2px; }
    .row ~ .end { letter-spacing: 3px; }
    Box.panel.big { border-width: 4px; }
    .row:first-child { font-size: 21px; }
    .row:last-child { font-size: 23px; }
    .row:nth-child(2n) { opacity: 0.5; }
    .row:not(.skip) { line-height: 1.5; }
    .btn:hover .icon { color: #0000ff; }
    .list:empty { min-height: 33px; }
    * { font-weight: 500; }
");
var panel = m.Add(new Box().Class("panel big").At(10, 10).Size(400, 300));
var title = panel.Add(new Box("T").Class("title"));
var list = panel.Add(new Box().Class("list").Column());
var rows = new List<Box>();
for (int i = 0; i < 4; i++) rows.Add(list.Add(new Box("r" + i).Class(i == 1 ? "row skip" : i == 3 ? "row end" : "row")));
var outsider = m.Add(new Box("o").Class("title").At(500, 10));
var btn = m.Add(new Box().Class("btn").At(600, 10).Size(80, 30).Bg(Color.Gray).OnClick(() => { }));
var icon = btn.Add(new Box("i").Class("icon").Size(20, 20));
var empty = m.Add(new Box().Class("list").At(700, 10));
Step(m, 2);
Gate.Check("descendant combinator", Hex(title.Computed.Color) == "#FF0000" && Hex(outsider.Computed.Color) != "#FF0000",
           $"inside .panel {Hex(title.Computed.Color)}, outside {Hex(outsider.Computed.Color)}");
Gate.Check("child combinator", rows[0].Computed.Padding.Top == 3 && title.Computed.Padding.Top == 0, $"row pad {rows[0].Computed.Padding.Top}");
Gate.Check("adjacent sibling +", rows[0].Computed.Margin.Top == 0 && rows[1].Computed.Margin.Top == 2 && rows[3].Computed.Margin.Top == 2,
           $"margins {rows[0].Computed.Margin.Top}/{rows[1].Computed.Margin.Top}/{rows[3].Computed.Margin.Top}");
Gate.Check("general sibling ~", rows[3].Computed.LetterSpacing == 3 && rows[0].Computed.LetterSpacing == 0, $"end ls {rows[3].Computed.LetterSpacing}");
Gate.Check("compound Type.class.class", panel.Computed.BorderWidth == 4, $"border {panel.Computed.BorderWidth}");
Gate.Check(":first-child / :last-child", rows[0].Computed.FontSize == 21 && rows[3].Computed.FontSize == 23 && rows[1].Computed.FontSize != 21,
           $"sizes {rows[0].Computed.FontSize}/{rows[3].Computed.FontSize}");
Gate.Check(":nth-child(2n)", rows[1].Computed.Opacity == 0.5f && rows[3].Computed.Opacity == 0.5f && rows[0].Computed.Opacity == 1,
           $"opacity {rows[0].Computed.Opacity}/{rows[1].Computed.Opacity}/{rows[2].Computed.Opacity}/{rows[3].Computed.Opacity}");
Gate.Check(":not(.skip)", rows[0].Computed.LineHeight == 1.5f && rows[1].Computed.LineHeight != 1.5f, $"lh {rows[0].Computed.LineHeight}/{rows[1].Computed.LineHeight}");
Gate.Check(":empty and universal *", empty.Computed.MinHeight == 33 && list.Computed.MinHeight == 0 && title.Computed.FontWeight == 500,
           $"empty min-h {empty.Computed.MinHeight}, weight {title.Computed.FontWeight}");
var btnRect = btn.AbsoluteRect();
Step(m, 2, btnRect.X + 70, btnRect.Y + 25);
Gate.Check(":hover on an ancestor compound", Hex(icon.Computed.Color) == "#0000FF", $"icon {Hex(icon.Computed.Color)} while .btn hovered");
Step(m, 2);
Gate.Check("…and off again", Hex(icon.Computed.Color) != "#0000FF", $"icon {Hex(icon.Computed.Color)}");
// class change re-matches dependents
rows[1].ClassList.Remove("skip");
rows[0].ClassList.Add("end");
Step(m, 1);
Gate.Check("class changes restyle (incl. siblings)", rows[1].Computed.LineHeight == 1.5f && rows[0].Computed.LetterSpacing == 0,
           $"row1 lh {rows[1].Computed.LineHeight}; first row is .end but has no previous .row");
list.Children.Remove(rows[3]); rows[3].Parent = null;
Step(m, 1);
Gate.Check("tree changes restyle structural rules", rows[2].Computed.FontSize == 23, $"new last child size {rows[2].Computed.FontSize}");

// ═══ cascade ══════════════════════════════════════════════════════════════════
var cs = NewRoot(@"
    .a.b { color: #ff0000; }
    .b { color: #00ff00; }
    #n { color: #0000ff; }
    .s:hover { background: #111111; }
    .s { background: #222222; }
    .i { color: #abcdef !important; }
    #imp { color: #123456; }
    .late { border-color: #010101; }
    .late { border-color: #020202; }
");
var c1 = cs.Add(new Box("x").Class("a b").At(10, 10));
var c2 = cs.Add(new Box("x").Class("b a").Named("n").At(10, 40));
var c3 = cs.Add(new Box("x").Class("s").At(10, 70).Size(50, 20));
var c4 = cs.Add(new Box("x").Class("i").Named("imp").At(10, 100));
var c5 = cs.Add(new Box("x").Class("i").At(10, 130).Css("color: #999999"));
var c6 = cs.Add(new Box("x").Class("late").At(10, 160).Css("border-width: 1px"));
var c7 = cs.Add(new Box("x").At(10, 190).Css("color: #777777 !important").Class("i"));
Step(cs, 2, 30, 80);
Gate.Check("specificity beats order", Hex(c1.Computed.Color) == "#FF0000", $".a.b vs later .b → {Hex(c1.Computed.Color)}");
Gate.Check("#id beats classes", Hex(c2.Computed.Color) == "#0000FF", Hex(c2.Computed.Color));
Gate.Check(":hover (0,2,0) beats .s", Hex(c3.Computed.Background.A) == "#111111", Hex(c3.Computed.Background.A));
Gate.Check("!important beats #id and inline", Hex(c4.Computed.Color) == "#ABCDEF" && Hex(c5.Computed.Color) == "#ABCDEF",
           $"{Hex(c4.Computed.Color)} / inline {Hex(c5.Computed.Color)}");
Gate.Check("source order at equal specificity", Hex(c6.Computed.BorderColor) == "#020202", Hex(c6.Computed.BorderColor));
Gate.Check("inline !important beats rule !important", Hex(c7.Computed.Color) == "#777777", Hex(c7.Computed.Color));
// legacy mode keeps the toolkit's original precedence: class order on the element, states after inline
var lg = NewRoot(".a { color: #ff0000; } .b { color: #00ff00; } .h:hover { color: #0000ff; }", standard: false);
var l1 = lg.Add(new Box("x").Class("b a").At(10, 10));
var l2 = lg.Add(new Box("x").Class("h").At(10, 40).Size(60, 20).Css("color: #999999"));
Step(lg, 2, 30, 50);
Gate.Check("legacy cascade: class order, state > inline", Hex(l1.Computed.Color) == "#FF0000" && Hex(l2.Computed.Color) == "#0000FF",
           $"'b a' → {Hex(l1.Computed.Color)} (last class wins); hovered inline → {Hex(l2.Computed.Color)}");

// ═══ inheritance ══════════════════════════════════════════════════════════════
var ih = NewRoot(@"
    .p { color: #ff8800; font-size: 20px; letter-spacing: 2px; text-align: center; border: 3px solid #00ff00; font-style: italic; }
    .k1 { border-color: inherit; border-width: inherit; }
    .k2 { color: initial; font-size: initial; font-style: initial; }
    .k3 { color: #111111; } .k3 .k4 { color: inherit; }
");
var ip = ih.Add(new Box().Class("p").At(10, 10).Column());
var ik0 = ip.Add(new Box("plain"));
var ik1 = ip.Add(new Box("k1").Class("k1"));
var ik2 = ip.Add(new Box("k2").Class("k2"));
var ik3 = ip.Add(new Box().Class("k3"));
var ik4 = ik3.Add(new Box("k4").Class("k4"));
Step(ih, 1);
Gate.Check("inherited properties flow down", Hex(ik0.Computed.Color) == "#FF8800" && ik0.Computed.FontSize == 20 && ik0.Computed.LetterSpacing == 2
                                             && ik0.Computed.TextAlign == BdvEngine.TextAlign.Center && ik0.Computed.Italic && ik0.Computed.BorderWidth == 0,
           $"color {Hex(ik0.Computed.Color)} size {ik0.Computed.FontSize} italic {ik0.Computed.Italic}; border not inherited ({ik0.Computed.BorderWidth})");
Gate.Check("inherit on a non-inherited property", ik1.Computed.BorderWidth == 3 && Hex(ik1.Computed.BorderColor) == "#00FF00",
           $"border {ik1.Computed.BorderWidth} {Hex(ik1.Computed.BorderColor)}");
Gate.Check("initial resets to the CSS initial value", Hex(ik2.Computed.Color) == Hex(ComputedStyleInitialColor()) && ik2.Computed.FontSize == 16 && !ik2.Computed.Italic,
           $"color {Hex(ik2.Computed.Color)} size {ik2.Computed.FontSize}");
Gate.Check("explicit inherit through a descendant rule", Hex(ik4.Computed.Color) == "#111111", Hex(ik4.Computed.Color));
static Color ComputedStyleInitialColor() { var c = new ComputedStyle(); c.Reset(null); return c.Color; }

// ═══ auto margins ═════════════════════════════════════════════════════════════
var am = NewRoot(@"
    .row { layout: row; width: 300px; height: 40px; }
    .col { layout: column; width: 300px; height: 100px; }
    .it { width: 50px; height: 20px; }
    .push { margin-left: auto; }
    .mid { margin: 0 auto; }
    .both { margin: auto; }
    .pair { margin-left: auto; margin-right: auto; }
");
var ar = am.Add(new Box().Class("row").At(0, 0));
var a1 = ar.Add(new Box().Class("it")); var a2 = ar.Add(new Box().Class("it push")); var a3 = ar.Add(new Box().Class("it"));
var ac = am.Add(new Box().Class("col").At(0, 100));
var a4 = ac.Add(new Box().Class("it mid"));
var ab = am.Add(new Box().Class("row").At(0, 300).H(100));
var a5 = ab.Add(new Box().Class("it both"));
var ap = am.Add(new Box().Class("row").At(0, 450));
var a6 = ap.Add(new Box().Class("it pair")); var a7 = ap.Add(new Box().Class("it pair"));
Step(am, 1);
Gate.Check("margin-left:auto pushes the rest right", a1.X == 0 && a2.X == 200 && a3.X == 250, $"x {a1.X}/{a2.X}/{a3.X}");
Gate.Check("margin: 0 auto centres in a column", a4.X == 125, $"x {a4.X}");
Gate.Check("margin: auto centres both axes", a5.X == 125 && a5.Y == 40, $"at {a5.X},{a5.Y}");
Gate.Check("auto margins share free space", a6.X == 50 && a7.X == 200, $"x {a6.X}/{a7.X}");

// ═══ z-index: paint + hit order ═══════════════════════════════════════════════
var zr = NewRoot(".sq { position: absolute; width: 100px; height: 100px; background: #888; } .ctx { z-index: 0; }");
var zA = zr.Add(new Box().Class("sq").At(0, 0).Css("z-index: 2"));
var zB = zr.Add(new Box().Class("sq").At(50, 0).Css("z-index: 1"));
var zC = zr.Add(new Box().Class("sq").At(25, 50));                                   // no z: under both
var zP = zr.Add(new Box().At(300, 0).Size(100, 100));
var zY = zP.Add(new Box().Class("sq").At(0, 0).Css("z-index: 5"));                  // hoisted out of zP
var zK = zr.Add(new Box().Class("sq").At(320, 20));                                  // later sibling of zP
var zX = zr.Add(new Box().Class("sq ctx").At(500, 0));
var zN = zX.Add(new Box().Size(50, 50).Bg(Color.Red).Css("z-index: -1"));            // below zX's in-flow kids
var zF = zX.Add(new Box().At(10, 10).Size(50, 50).Bg(Color.White));
var zHidden = zr.Add(new Box().Class("sq").At(700, 0).Css("z-index: 9; display: none"));
Step(zr, 1);
Gate.Check("hit order follows z among siblings", zr.ElementAt(75, 50) == zA && zr.ElementAt(140, 50) == zB && zr.ElementAt(60, 120) == zC,
           $"(75,50)→{Who(zr.ElementAt(75, 50))} (140,50)→{Who(zr.ElementAt(140, 50))}");
Gate.Check("z-indexed child beats a later sibling of its parent", zr.ElementAt(350, 50) == zY, $"(350,50)→{Who(zr.ElementAt(350, 50))}");
Gate.Check("negative z under in-flow content, above the context", zr.ElementAt(30, 30 + 0) is not null && zr.ElementAt(530, 30) == zF && zr.ElementAt(505, 5) == zN,
           $"(530,30)→{Who(zr.ElementAt(530, 30))} (505,5)→{Who(zr.ElementAt(505, 5))}");
Gate.Check("display:none is not hit", zr.ElementAt(720, 20) == null, $"(720,20)→{Who(zr.ElementAt(720, 20))}");
UiDraw.CaptureEnabled = true; UiDraw.Clear(); UiDraw.ClearCaptured();
zr.Render(VW, VH); UiDraw.Flush();
var order = new List<int>();
foreach (var inst in UiDrawCaptured())
{
    if (inst.Kind != 0) continue;
    if (Near(inst.X, 0) && Near(inst.Y, 0)) order.Add(1);
    if (Near(inst.X, 50) && Near(inst.Y, 0)) order.Add(2);
    if (Near(inst.X, 25) && Near(inst.Y, 50)) order.Add(3);
}
UiDraw.CaptureEnabled = false; UiDraw.ClearCaptured();
Gate.Check("paint order: auto, then z=1, then z=2", order.SequenceEqual(new[] { 3, 2, 1 }), $"painted {string.Join(",", order)} (1=z2, 2=z1, 3=auto)");
string Who(Element? e) => e == zA ? "z2" : e == zB ? "z1" : e == zC ? "auto" : e == zY ? "hoisted z5" : e == zK ? "sibling" : e == zF ? "front" : e == zN ? "neg" : e == null ? "nothing" : e.GetType().Name;

// ═══ inline formatting context ════════════════════════════════════════════════
Fonts.Load("body", "Avenir Next");
var ifc = NewRoot(@"
    .flow { width: 200px; font-family: body; font-size: 16px; line-height: 1.25; }
    .chip { display: inline-block; width: 60px; height: 20px; }
    .tall { height: 40px; }
    .mid { vertical-align: middle; } .top { vertical-align: top; } .bot { vertical-align: bottom; }
    .run { display: inline; }
");
var fl = ifc.Add(new Box().Class("flow").At(0, 0));
var ch = new List<Box>();
for (int i = 0; i < 4; i++) ch.Add(fl.Add(new Box().Class("chip")));
var fl2 = ifc.Add(new Box().Class("flow").At(300, 0));
var tall = fl2.Add(new Box().Class("chip tall"));
var mid = fl2.Add(new Box().Class("chip mid"));
var top = fl2.Add(new Box().Class("chip top"));
var fl3 = ifc.Add(new Box().Class("flow").At(600, 0));
var pre = fl3.Add(new Box().Class("chip").W(120));
var run = fl3.Add(new Box("words words words words words words words").Class("run"));
var post = fl3.Add(new Box().Class("chip"));
Step(ifc, 2);
Gate.Check("inline-blocks fill lines and wrap", ch[0].X == 0 && ch[1].X == 60 && ch[2].X == 120 && ch[3].X == 0 && ch[3].Y > ch[0].Y + 19,
           $"x {ch[0].X}/{ch[1].X}/{ch[2].X}/{ch[3].X}, line 2 at y {ch[3].Y:0.#}");
Gate.Check("flow box height = its line boxes", fl.Height >= 40 && fl.Height < 60, $"height {fl.Height:0.#}");
float baseTall = tall.Y + tall.Height;   // a text-less inline-block sits on the baseline
float midCentre = mid.Y + mid.Height * 0.5f;
Gate.Check("vertical-align baseline / middle / top", Near(top.Y, 0, 0.6f) && Near(midCentre, baseTall - 16 * 0.25f, 0.6f) && tall.Y < mid.Y,
           $"baseline {baseTall:0.#}; middle centred at {midCentre:0.#} (baseline − ½ x-height); top at {top.Y:0.#}");
Gate.Check("text run continues on the same line and wraps", run.InlineLineCount >= 2 && run.X == 0 && run.Width > 150 && post.Y > pre.Y,
           $"run {run.InlineLineCount} lines, rect {run.X:0},{run.Y:0} {run.Width:0}×{run.Height:0}; chip after it at y {post.Y:0.#}");
var firstFragX = run.InlineFragment(0).X + run.X;
Gate.Check("…its first line starts after the inline-block", Near(firstFragX, 120, 0.6f), $"first fragment x {firstFragX:0.#}");

// ═══ display:none, Root.Layout(), insets ══════════════════════════════════════
var lr = NewRoot(".abs { position: absolute; right: 10px; bottom: 20px; width: 100px; height: 50px; } .gone { display: none; } .rel { position: relative; left: 7px; top: 3px; }");
var host = lr.Add(new Box().At(0, 0).Size(400, 300).Column());
var abs = host.Add(new Box().Class("abs"));
var gone = host.Add(new Box("gone").Class("gone").H(80));
var after = host.Add(new Box().H(30));
var rel = host.Add(new Box().Class("rel").H(10));
lr.Layout(VW, VH);
var absR = abs.AbsoluteRect();
Gate.Check("Root.Layout(): rects before the first update", Near(absR.X, 290) && Near(absR.Y, 230) && after.Y == 0,
           $"abs at {absR.X:0},{absR.Y:0}; display:none takes no space (next box y {after.Y})");
var relR = rel.AbsoluteRect();
Gate.Check("position: relative offsets without moving siblings", Near(relR.X, 7) && Near(relR.Y, 33) && after.Y == 0, $"rel at {relR.X},{relR.Y}");

// ═══ scrollbars ═══════════════════════════════════════════════════════════════
var sr = NewRoot(@"
    .s { overflow-y: auto; width: 200px; height: 100px; layout: column; -ui-scrollbar: overlay; -ui-scrollbar-fade: 1s; scrollbar-width: 6px; }
    .c { overflow-y: auto; width: 200px; height: 100px; layout: column; }
    .i { height: 40px; flex-shrink: 0; }
");
var ovl = sr.Add(new Box().Class("s").At(0, 0));
var cls = sr.Add(new Box().Class("c").At(300, 0));
int itemClicks = 0;
for (int i = 0; i < 10; i++) { ovl.Add(new Box().Class("i").OnClick(() => itemClicks++)); cls.Add(new Box().Class("i")); }
Step(sr, 3);
float o0 = ovl.ScrollbarOpacity, c0 = cls.ScrollbarOpacity;
Step(sr, 1, 100, 50, wheel: -1);   // wheel over the overlay box
Step(sr, 2, 100, 50);
float o1 = ovl.ScrollbarOpacity;
Step(sr, 30, 100, 50);             // 0.53 s later: held
float o2 = ovl.ScrollbarOpacity;
Step(sr, 20, 100, 50);             // ~0.87 s: fading
float o3 = ovl.ScrollbarOpacity;
Step(sr, 20, 100, 50);             // > 1 s: gone
float o4 = ovl.ScrollbarOpacity;
Gate.Check("overlay scrollbar hidden until scrolled", o0 == 0 && c0 == 1, $"overlay {o0}, classic {c0}");
Gate.Check("overlay shows on scroll, then fades", o1 == 1 && o2 == 1 && o3 > 0 && o3 < 1 && o4 == 0, $"{o1} → {o2} → {o3:0.00} → {o4}");
// drag the classic thumb: the press must not reach the content
var (cx0, cy0, cw0, ch0) = cls.AbsoluteRect();
float thumbX = cx0 + cw0 - 3 - 1.5f;
float sy0 = cls.ScrollY;
Step(sr, 1, thumbX, cy0 + 10);
bool hot = cls.ScrollbarThumbHot;
Step(sr, 1, thumbX, cy0 + 10, left: true);
for (int kk = 1; kk <= 5; kk++) Step(sr, 1, thumbX, cy0 + 10 + kk * 8, left: true);
Step(sr, 1, thumbX, cy0 + 50, left: false);
Gate.Check("thumb hover + drag scrolls", hot && cls.ScrollY > sy0 + 40, $"hot {hot}, scrollY {sy0} → {cls.ScrollY:0}");
var (ox, oy, ow, _) = ovl.AbsoluteRect();
itemClicks = 0;
Step(sr, 1, ox + 50, oy + 20, wheel: 1);   // scroll → the overlay bar shows and can be grabbed
Step(sr, 1, ox + ow - 4, oy + 20);
Step(sr, 1, ox + ow - 4, oy + 20, left: true);
Step(sr, 1, ox + ow - 4, oy + 20, left: false);
Gate.Check("a scrollbar press doesn't click the content", itemClicks == 0, $"{itemClicks} item clicks");
// a hidden overlay bar doesn't steal clicks next to the edge
Step(sr, 80, ox + 50, oy + 20);
Step(sr, 1, ox + ow - 4, oy + 20);
Step(sr, 1, ox + ow - 4, oy + 20, left: true);
Step(sr, 1, ox + ow - 4, oy + 20, left: false);
Gate.Check("…but a faded overlay bar lets clicks through", itemClicks == 1, $"{itemClicks} item click(s)");

// ═══ keyboard plumbing ════════════════════════════════════════════════════════
var kr = new Root();
bool escHandled = false;
kr.PushEscape(() => { escHandled = true; return true; });
var field = kr.Add(new Box("field").At(0, 0).Size(100, 30).Focusable());
field.CapturesKeyboard = true;
Step(kr, 1, keys: UiKeys.Escape);
var consumedEsc = kr.ConsumedKeys;
kr.Focus(field);
Step(kr, 1);
bool wantsKb = kr.WantsKeyboard && Root.AnyWantsKeyboard;
Step(kr, 1, keys: UiKeys.Tab);
Gate.Check("Escape consumed by a handler", escHandled && (consumedEsc & UiKeys.Escape) != 0, $"consumed {consumedEsc}");
Gate.Check("a focused text field claims the keyboard", wantsKb, $"root {kr.WantsKeyboard}");
var hovRoot = new Root();
var hv = hovRoot.Add(new Box().At(0, 0).Size(50, 50).Hover("background: #ff0000"));
hovRoot.HoverOverride = hv;
Step(hovRoot, 1, 900, 600);
Gate.Check("Root.HoverOverride drives :hover", Hex(hv.Computed.Background.A) == "#FF0000" && hv.IsUnderPointer, Hex(hv.Computed.Background.A));

// ═══ matching cost ════════════════════════════════════════════════════════════
var big = NewRoot(@"
    .panel .row .cell { color: #ff0000; }
    .panel > .row:nth-child(odd) { background: #222222; }
    .row:hover .cell { color: #00ff00; }
    .row + .row { margin-top: 1px; }
    .cell:not(.x):first-child { font-weight: 700; }
    .panel .row .cell.a, .panel .row .cell.b { padding: 2px; }
    .grid > * { opacity: 1; }
" + string.Concat(Enumerable.Range(0, 60).Select(i => $".k{i} .z{i} {{ color: #010203; }} .q{i}:hover {{ color: #040506; }}\n")));
var bp = big.Add(new Box().Class("panel").At(0, 0).Column());
int boxes = 1;
for (int r = 0; r < 60; r++)
{
    var row = bp.Add(new Box().Class("row").Row()); boxes++;
    for (int c = 0; c < 16; c++) { row.Add(new Box("c").Class(c % 2 == 0 ? "cell a" : "cell b")); boxes++; }
}
Step(big, 5, 50, 50);
long rb0 = UiStyleSheet.MatchRebuilds;
var sw = System.Diagnostics.Stopwatch.StartNew();
const int N = 30;
for (int i = 0; i < N; i++) big.Update(new UiInput(50, 30 + i * 10), 1 / 60f, VW, VH);
sw.Stop();
long rebuilds = UiStyleSheet.MatchRebuilds - rb0;
double perBox = sw.Elapsed.TotalMilliseconds * 1000 / N / boxes;
Gate.Info($"{boxes} boxes × {big.Styles.AllRules.Count} rules: {sw.Elapsed.TotalMilliseconds / N:0.00} ms/update ({perBox:0.00} µs/box), {rebuilds} re-matches over {N} frames");
Gate.Check("static tree never re-matches", rebuilds == 0, $"{rebuilds} rebuilds while only hover moved");
((Box)bp.Children[10]).ClassList.Add("k3");
long rb1 = UiStyleSheet.MatchRebuilds;
Step(big, 1, 50, 50);
long afterToggle = UiStyleSheet.MatchRebuilds - rb1;
// row 10 + its 16 cells (descendant rules) + the 49 rows after it (".row + .row" looks back) — not the other 900 cells
Gate.Check("a class change re-matches only dependents", afterToggle > 0 && afterToggle <= 70, $"{afterToggle} of {boxes} boxes re-matched after one row's class changed");
// the same tree with plain class rules, same process: what the selector engine costs on top of style + layout
var plain = NewRoot(".cell { color: #ff0000; } .row { margin-top: 1px; } .a { padding: 2px; } .b { padding: 2px; }");
var pp = plain.Add(new Box().Class("panel").At(0, 0).Column());
for (int r = 0; r < 60; r++) { var row = pp.Add(new Box().Class("row").Row()); for (int c = 0; c < 16; c++) row.Add(new Box("c").Class(c % 2 == 0 ? "cell a" : "cell b")); }
Step(plain, 5, 50, 50);
double complexMs = double.MaxValue, plainMs = double.MaxValue;
for (int round = 0; round < 3; round++)
{
    var s1 = System.Diagnostics.Stopwatch.StartNew();
    for (int i = 0; i < 10; i++) plain.Update(new UiInput(50, 30 + i * 10), 1 / 60f, VW, VH);
    plainMs = Math.Min(plainMs, s1.Elapsed.TotalMilliseconds / 10);
    var s2 = System.Diagnostics.Stopwatch.StartNew();
    for (int i = 0; i < 10; i++) big.Update(new UiInput(50, 30 + i * 10), 1 / 60f, VW, VH);
    complexMs = Math.Min(complexMs, s2.Elapsed.TotalMilliseconds / 10);
}
Gate.Check("selector matching overhead", complexMs < plainMs * 2.0 + 0.5, $"{complexMs:0.00} ms with 128 complex rules vs {plainMs:0.00} ms with 4 class rules ({complexMs / plainMs:0.00}×)");

// ═══ [malleus-church] per-side borders + viewport units ═══════════════════════════════════
var sb = NewRoot(@"
    .row { border-top: 1px solid rgba(110,70,30,.25); }
    .row.b { border-bottom: 3px solid #00ff00; border-left-width: 2px; border-color: #0000ff; }
    .row.n { border-top: none; }
    .tall { max-height: 50vh; width: 25vw; }
");
sb.Styles.CssBorders = true;
var sr1 = sb.Add(new Box("a").Class("row").At(10, 10));
var sr2 = sb.Add(new Box("b").Class("row b").At(10, 40));
var sr3 = sb.Add(new Box("c").Class("row n").At(10, 70));
Step(sb, 2);
// (per-side borders are one implementation since the hud merge: ComputedFx BTW..BLW / BTC..BLC, NaN / null = the uniform border)
static float Sw(Box b, char side)
{
    var f = b.Computed.Fx; float w = side switch { 't' => f.BTW, 'r' => f.BRW, 'b' => f.BBW, _ => f.BLW };
    return float.IsNaN(w) ? b.Computed.BorderWidth : w;
}
static Color Sc(Box b, char side) => (side switch { 't' => b.Computed.Fx.BTC, 'r' => b.Computed.Fx.BRC, 'b' => b.Computed.Fx.BBC, _ => b.Computed.Fx.BLC }) ?? b.Computed.BorderColor;
Gate.Check("border-top: one side, own colour", Sw(sr1, 't') == 1 && Sw(sr1, 'b') == 0 && sr1.Computed.BorderWidth == 0
                                             && Math.Abs(Sc(sr1, 't').A / 255f - 0.25f) < 0.01f,
           $"sides {Sw(sr1, 't')}/{Sw(sr1, 'r')}/{Sw(sr1, 'b')}/{Sw(sr1, 'l')} a={Sc(sr1, 't').A}");
Gate.Check("sides cascade separately; -width longhand; a later border-color recolours every side (as browsers)",
           Sw(sr2, 't') == 1 && Sw(sr2, 'b') == 3 && Sw(sr2, 'l') == 2 && Sw(sr2, 'r') == 0 && Hex(Sc(sr2, 'b')) == "#0000FF" && Hex(Sc(sr2, 't')) == "#0000FF",
           $"sides {Sw(sr2, 't')}/{Sw(sr2, 'b')}/{Sw(sr2, 'l')} bottom {Hex(Sc(sr2, 'b'))} top {Hex(Sc(sr2, 't'))}");
Gate.Check("border-top: none", Sw(sr3, 't') == 0 && Sw(sr3, 'r') == 0 && Sw(sr3, 'b') == 0 && Sw(sr3, 'l') == 0, $"top {Sw(sr3, 't')}");
Gate.Check("CSS box model: per-side borders inset the content", sr2.Computed.Padding.Top == 1 && sr2.Computed.Padding.Bottom == 3 && sr2.Computed.Padding.Left == 2 && sr2.Computed.Padding.Right == 0,
           $"padding {sr2.Computed.Padding.Top}/{sr2.Computed.Padding.Right}/{sr2.Computed.Padding.Bottom}/{sr2.Computed.Padding.Left}");
var vroot = NewRoot(".tall { max-height: 50vh; min-width: 10vmin; } .fn { width: min(620px, 94vw); max-width: max(10px, 2vw, 30px); padding: clamp(8px,2.2vh,26px) clamp(16px,3vw,30px); }");   // parsed after a frame: the viewport is known (1280×720)
var vt = vroot.Add(new Box("v").Class("tall").At(0, 0));
Step(vroot, 2);
Gate.Check("viewport units vh / vmin", vt.Computed.MaxHeight == VH * 0.5f && vt.Computed.MinWidth == VH * 0.1f,
           $"max-height {vt.Computed.MaxHeight} (want {VH * 0.5f}), min-width {vt.Computed.MinWidth}");
var vf = vroot.Add(new Box("f").Class("fn").At(0, 0));
Step(vroot, 2);
Gate.Check("min() / max() / clamp() lengths", vf.Computed.Width is { Mode: SizeMode.Fixed, Value: 620 } && vf.Computed.MaxWidth == 30
                                              && MathF.Abs(vf.Computed.Padding.Top - VH * 0.022f) < 0.01f && vf.Computed.Padding.Left == 30,
           $"width {vf.Computed.Width} max-width {vf.Computed.MaxWidth} padding {vf.Computed.Padding.Top}/{vf.Computed.Padding.Left}");

// ═══ [malleus-glue] lists / ::marker / ::-webkit-scrollbar / border-collapse (what MALLEUS's TS CSS uses) ═══════════════
{
    var errBefore = Console.Error; var errs = new StringWriter(); Console.SetError(errs);
    var pk = new List<string>();
    var pl = Selector.ParseList("li::marker, .h::-webkit-scrollbar, .h::-webkit-scrollbar-thumb, .h::-webkit-scrollbar-track", e => pk.Add(e));
    Gate.Check("::marker and ::-webkit-scrollbar(-thumb, -track) parse", pl.Count == 4 && pk.Count == 0 && pl[0].Pseudo == PseudoElement.Marker
                                                                       && pl[2].Pseudo == PseudoElement.WebkitScrollbarThumb, $"{pl.Count} kept, errors: {string.Join("; ", pk)}");
    var gl = NewRoot(UiMarkup.UserAgentCss + @"
        .page { width: 500px; font-size: 16px; line-height: 1.5; color: #202020; }
        .none { list-style: none; margin: 0; padding: 0; }
        .rub li.next::marker { color: #7a1b12; font-weight: 700; }
        .roman { list-style-type: lower-roman; }
        .tbl { border-collapse: collapse; }
        .w { overflow-y: auto; height: 60px; width: 120px; layout: column; }
        .w::-webkit-scrollbar { width: 8px; } .w::-webkit-scrollbar-thumb { background: rgba(107,76,46,.6); border-radius: 4px; }
        .hs { overflow: auto; height: 60px; width: 120px; layout: column; scrollbar-width: thin; scrollbar-color: rgba(107,76,46,.7) transparent; }
        .hs::-webkit-scrollbar { width: 8px; } .hs::-webkit-scrollbar-thumb { background: rgba(107,76,46,.6); border-radius: 4px; }
        .it { height: 30px; flex-shrink: 0; }
    ");
    gl.Styles.CssBorders = true;
    var page = gl.Add(new Box().Class("page").At(20, 20));
    var ul = page.Add(UiMarkup.Build("ul", null, "<li>Anno 1461 — Hans Weber</li><li>Anno 1470 — Grete Weber</li><li>third</li>"));
    var ol = page.Add(UiMarkup.Build("ol", "rub", "<li>Kneel</li><li class=\"next\">Pray</li><li>Rise</li><li>Go</li>"));
    var nul = page.Add(UiMarkup.Build("ul", "none", "<li>no marker</li>"));
    var rom = page.Add(UiMarkup.Build("ol", "roman", "<li>a</li><li>b</li><li>c</li><li>d</li>"));
    var nest = page.Add(UiMarkup.Build("ul", null, "<li>outer<ul><li>inner</li></ul></li>"));
    var tbl = page.Add(UiMarkup.Build("table", "tbl", "<tr><td>Place</td><td>Krähental</td></tr>"));
    var wk = gl.Add(new Box().Class("w").At(700, 20)); var hs = gl.Add(new Box().Class("hs").At(900, 20));
    for (int i = 0; i < 6; i++) { wk.Add(new Box().Class("it")); hs.Add(new Box().Class("it")); }
    Step(gl, 3);
    Console.SetError(errBefore);
    Box Li(Box list, int i) => (Box)list.Children.Where(e => e is Box { TagName: "li" }).ElementAt(i);
    var li0 = Li(ul, 0); var mk0 = li0.Marker;
    Gate.Check("UA lists: li is a list-item, ul / ol indent 40 px with 1em margins", li0.Computed.ListItem && ul.Computed.Padding.Left == 40 && ul.Computed.Margin.Top == 16
                                                                                    && ol.Computed.Padding.Left == 40 && li0.Computed.Fx.ListType == ListStyle.Disc,
               $"list-item {li0.Computed.ListItem}, ul padding-left {ul.Computed.Padding.Left}, margin-top {ul.Computed.Margin.Top}, type {li0.Computed.Fx.ListType}");
    // Chrome's symbol marker (list_marker.cc): A = round(ascent), bullet ⌊(⌊2A/3⌋+1)/2⌋, left edge ⌊2A/3⌋ + 7 px before the content
    var face = Fonts.Get(li0.Computed.FontFamily, li0.Computed.FontWeight, li0.Computed.Italic);
    int A = (int)MathF.Round(face.Ascent * 16 / FontFace.BaseSize), mOff = A * 2 / 3, bullet = (mOff + 1) / 2;
    var (lx, ly, _, _) = li0.AbsoluteRect();
    var (mx0, my0, mw0, mh0) = mk0?.AbsoluteRect() ?? default;
    Gate.Check("disc: a filled circle in the item's colour, sized and placed as Chrome's", mk0 != null && mw0 == bullet && mh0 == bullet && MathF.Abs(mx0 - (lx - mOff - 7)) < 0.51f
                                                                                         && Hex(mk0.Computed.Background.A) == Hex(li0.Computed.Color) && my0 > ly && my0 + mh0 < ly + 24,
               $"marker {mx0 - lx:0.#},{my0 - ly:0.#} {mw0}×{mh0} (want {-(mOff + 7)}, {bullet}×{bullet}) colour {Hex(mk0?.Computed.Background.A ?? default)}");
    var omk = Enumerable.Range(0, 4).Select(i => Li(ol, i).Marker?.Text).ToArray();
    var (olx, _, _, _) = Li(ol, 0).AbsoluteRect(); var (omx, _, omw, _) = Li(ol, 0).Marker!.AbsoluteRect();
    Gate.Check("ol: decimal counters, the text's end at the content's start", string.Join("|", omk) == "1. |2. |3. |4. " && MathF.Abs(omx + omw - olx) < 0.51f,
               $"[{string.Join("|", omk)}], end {omx + omw - olx:0.##} px from the content");
    var nx = Li(ol, 1).Marker!;
    Gate.Check("::marker rules (color, font-weight) style only their item's marker", Hex(nx.Computed.Color) == "#7A1B12" && nx.Computed.FontWeight == 700
                                                                                   && Hex(Li(ol, 0).Marker!.Computed.Color) == "#202020",
               $"next {Hex(nx.Computed.Color)} {nx.Computed.FontWeight}, first {Hex(Li(ol, 0).Marker!.Computed.Color)}");
    Gate.Check("list-style: none → no marker; lower-roman counters; nested ul → circle", Li(nul, 0).Marker == null && Li(rom, 3).Marker?.Text == "iv. "
                                                                                       && nest.Children.OfType<Box>().First().Children.OfType<Box>().First(b => b.TagName == "ul") is { } inner
                                                                                       && Li(inner, 0).Computed.Fx.ListType == ListStyle.Circle && Li(inner, 0).Marker?.Computed.BorderWidth == 1,
               $"none {(Li(nul, 0).Marker == null ? "no marker" : "a marker")}, roman 4 '{Li(rom, 3).Marker?.Text}'");
    var keep = mk0?.Style; var keepBox = mk0;
    Step(gl, 10);
    Gate.Check("markers are not rebuilt while nothing changes (no allocation per frame)", ReferenceEquals(li0.Marker, keepBox) && ReferenceEquals(li0.Marker?.Style, keep), "same box, same style");
    Li(rom, 0).RemoveFromParent(); Step(gl, 2);
    Gate.Check("…and renumber when the list changes", Li(rom, 0).Marker?.Text == "i. " && Li(rom, 2).Marker?.Text == "iii. ", $"after removing the first: '{Li(rom, 0).Marker?.Text}' … '{Li(rom, 2).Marker?.Text}'");
    Gate.Check("border-collapse: collapse parses and inherits", tbl.Computed.Fx.BorderCollapse && tbl.Children.OfType<Box>().First().Computed.Fx.BorderCollapse, $"{tbl.Computed.Fx.BorderCollapse}");
    Gate.Check("::-webkit-scrollbar parts style the bar while scrollbar-width / -color are auto", wk.Computed.ScrollbarWidth == 8 && wk.Computed.Fx.SbWebkit
                                                                                                && Math.Abs(wk.Computed.ScrollbarThumb!.Value.A - 153) <= 1 && wk.Computed.Fx.SbThumbRadius == 4 && wk.Computed.ScrollbarInsetRight == 0,
               $"width {wk.Computed.ScrollbarWidth} thumb {Hex(wk.Computed.ScrollbarThumb ?? default)} radius {wk.Computed.Fx.SbThumbRadius}");
    Gate.Check("…and are ignored next to scrollbar-width / scrollbar-color (Chrome ≥ 121; the hud's .hud-scroll)", !hs.Computed.Fx.SbWebkit && hs.Computed.ScrollbarWidth == 2
                                                                                                                 && Math.Abs(hs.Computed.ScrollbarThumb!.Value.A - 179) <= 1,
               $"width {hs.Computed.ScrollbarWidth} thumb alpha {hs.Computed.ScrollbarThumb?.A}");
    Gate.Check("no CSS warnings for these properties", !errs.ToString().Contains("[css]"), errs.ToString().Trim());
}

// ═══ part 2: pixels ═══════════════════════════════════════════════════════════
Gate.Blank();
Console.WriteLine("CSS gate — part 2: rendered pixels (sketches/css_features_demo.cs)");
Environment.SetEnvironmentVariable("BDV_FIXED_DT", "0.0166667");
string tmp = Path.GetTempPath();
string shownPng = Path.Combine(tmp, "css_gate_shown.png"), fadedPng = Path.Combine(tmp, "css_gate_faded.png");
var o1Out = Gate.RunSketch("sketches/css_features_demo.cs", "--shot", shownPng, "--frames", "30", "--scroll-at", "20", "--size", "1280x720", "--nostats");
var o2Out = Gate.RunSketch("sketches/css_features_demo.cs", "--shot", fadedPng, "--frames", "120", "--scroll-at", "20", "--size", "1280x720", "--nostats");
float k = Gate.Float(o1Out, @"CSSGATE scale=([\d.]+)");
var img = GateImage.Load(shownPng);
(byte R, byte G, byte B) P(GateImage im, float x, float y) => im[Math.Clamp((int)(x * k), 0, im.Width - 1), Math.Clamp((int)(y * k), 0, im.Height - 1)];
UiRect R(string o, string name)
{
    var t = Gate.Text(o, $@"CSSGATE box {name} rect=([\d.,-]+)")!.Split(',').Select(v => float.Parse(v, CultureInfo.InvariantCulture)).ToArray();
    return new UiRect(t[0], t[1], t[2], t[3]);
}
var rr = R(o1Out, "zr"); var rg = R(o1Out, "zg"); var rbx = R(o1Out, "zb"); var ry = R(o1Out, "zy"); var rk = R(o1Out, "zk");
bool IsCol((byte R, byte G, byte B) c, int r, int g, int b) => Math.Abs(c.R - r) < 24 && Math.Abs(c.G - g) < 24 && Math.Abs(c.B - b) < 24;
var overlapRG = P(img, rg.X + 20, rg.Y + 20);       // r∩g → green (z3 > z1)
var overlapGB = P(img, rbx.X + 20, rbx.Y + 20);     // g∩b → green (b has no z)
var overlapYK = P(img, rk.X + 20, rk.Y + 20);       // y∩k → yellow (hoisted z5)
Gate.Check("pixels: z3 over z1 over auto", IsCol(overlapRG, 0x40, 0xD0, 0x60) && IsCol(overlapGB, 0x40, 0xD0, 0x60), $"r∩g {Hx(overlapRG)}, g∩b {Hx(overlapGB)}");
Gate.Check("pixels: hoisted z-index over a later sibling", IsCol(overlapYK, 0xF0, 0xD0, 0x20), $"y∩k {Hx(overlapYK)}");
var c3r = R(o1Out, "c3"); var c2r = R(o1Out, "c2");
Gate.Check("pixels: inline chips drawn on their line", IsCol(P(img, c2r.X + 10, c2r.Y + 10), 0x3F, 0xA0, 0xA0) && IsCol(P(img, c3r.X + 10, c3r.Y + 10), 0xA0, 0x40, 0xA0),
           $"tall {Hx(P(img, c2r.X + 10, c2r.Y + 10))}, middle {Hx(P(img, c3r.X + 10, c3r.Y + 10))}");
var ov = R(o1Out, "overlay");
int Yellow(GateImage im)
{
    int n = 0;
    for (float y = ov.Y; y < ov.Bottom; y += 0.5f)
        for (float x = ov.Right - 12; x < ov.Right; x += 0.5f)
        { var c = P(im, x, y); if (c.R > 200 && c.G > 160 && c.B < 90) n++; }
    return n;
}
var faded = GateImage.Load(fadedPng);
int yShown = Yellow(img), yFaded = Yellow(faded);
Gate.Check("pixels: overlay scrollbar shown, then faded", yShown > 40 && yFaded == 0, $"{yShown} thumb px 10 frames after scrolling, {yFaded} after 100");

// offscreen capture bigger than the display
string bigPng = Path.Combine(tmp, "css_gate_1080p.png");
var o3Out = Gate.RunSketch("sketches/css_features_demo.cs", "--shot", bigPng, "--frames", "12", "--size", "1920x1080", "--nostats");
var bigImg = GateImage.Load(bigPng);
bool off = Gate.Has(o3Out, "offscreen=1");
float kb = Gate.Float(o3Out, @"CSSGATE scale=([\d.]+)");
var zb = R(o3Out, "zg");
var bigPix = bigImg[Math.Clamp((int)((zb.X + 30) * kb), 0, bigImg.Width - 1), Math.Clamp((int)((zb.Y + 30) * kb), 0, bigImg.Height - 1)];
Gate.Check("offscreen capture is exactly 1920×1080", bigImg.Width == 1920 && bigImg.Height == 1080 && Gate.Has(o3Out, "window=1920x1080"),
           $"{bigImg.Width}×{bigImg.Height} ({(off ? "offscreen target" : "window")}), UI reports {Gate.Text(o3Out, @"window=(\d+x\d+)")}");
Gate.Check("…with the UI drawn into it", IsCol(bigPix, 0x40, 0xD0, 0x60), $"green square pixel {Hx(bigPix)}");

return Gate.Report("CSS PASS — selectors, cascade, inheritance, auto margins, z-index, inline flow, scrollbars, input, offscreen", "CSS FAIL");

static string Hx((byte R, byte G, byte B) c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
static bool Near(float a, float b, float eps = 0.51f) => MathF.Abs(a - b) <= eps;
static IEnumerable<(float Kind, float X, float Y)> UiDrawCaptured() => UiDraw.CapturedRects();
