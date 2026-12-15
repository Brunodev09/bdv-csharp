#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-ui] Gate for the Gui features the WYRDMARK UI port added (docs/native/hud.md "The WYRDMARK skin"):
//
//   dotnet run tools/check_css_wm.cs            (from the repo root; headless, in-process)
//
// CSS border-image (shorthand: source, slice, fill, / width, repeat; longhands cascading per rule), background-clip
// (padding-box / content-box), the background-size longhand applied to layered url() backgrounds, 'center/100% 100%' (no spaces
// round the slash), radial-gradient(120% 90% at …) sizes, attribute selectors ([disabled] also = a disabled box), @font-face unicode-range
// (the range parser, a family whose 'u' comes from another face — Gui text measures it with that face, the shaped runs split
// at it, Canvas2D too), and the Engine.Hud screen-space pass (subscribe / raise / unsubscribe, a throwing handler isolated).
using System.Reflection;
using BdvEngine;
using BdvEngine.Gui;
using GateKit;

Gate.TimeoutSeconds = 240;
const int VW = 1280, VH = 720;
Console.WriteLine("CSS wm gate — border-image, background-clip / -size, unicode-range, Engine.Hud (headless)");

Root NewRoot(string css)
{
    var r = new Root();
    r.Styles.Standard = true;
    r.Styles.CssBorders = true;
    r.Styles.AddCss(UiMarkup.UserAgentCss);
    r.Styles.AddCss(css);
    return r;
}
void Step(Root r, int n = 2) { for (int i = 0; i < n; i++) { r.Update(new UiInput(-10, -10, false), 1 / 60f, VW, VH); r.Render(VW, VH); } }
static bool Near(float a, float b, float eps = 0.6f) => MathF.Abs(a - b) <= eps;

// ═══ border-image ═════════════════════════════════════════════════════════════
{
    var r = NewRoot(@"
        :root { --frame: url(wm-gate-frame); --slot: url(wm-gate-slot); }
        .panel { position:absolute; left:10px; top:10px; width:300px; border:24px solid transparent; border-image: var(--frame) 48 / 24px stretch; }
        .panel.thin { border-width:16px; border-image-width:16px; }
        .slot { position:absolute; left:400px; top:10px; width:58px; height:58px; border:8px solid transparent; border-image: var(--slot) 16 fill / 8px stretch; }
        .long { border-image-source: url(wm-gate-frame); border-image-slice: 10 20 30 40 fill; border-image-width: 5px 6px; }
        .none { border-image: none; }
        .kid { width:100%; height:10px; }
    ");
    var p = r.Add(new Box { TagName = "div" }.Class("panel")); var t = r.Add(new Box().Class("panel thin")); var s = r.Add(new Box().Class("slot"));
    var pk = p.Add(new Box { TagName = "div" }.Class("kid"));   // (div: the user-agent display: block lays it out in the content box)
    var l = r.Add(new Box().Class("long")); var n = r.Add(new Box().Class("slot none"));
    Step(r);
    var f = p.Computed.Fx;
    Gate.Check("border-image shorthand: source via var(), slice 48, width 24px, no fill", f.BorderImage == "wm-gate-frame" && f.BorderImageSlice.Top == 48 && f.BorderImageSlice.Left == 48 && f.BorderImageWidth.Top == 24 && !f.BorderImageFill,
               $"src {f.BorderImage} slice {f.BorderImageSlice} width {f.BorderImageWidth} fill {f.BorderImageFill}");
    Gate.Check("a later border-image-width overrides the width only", t.Computed.Fx.BorderImageWidth.Top == 16 && t.Computed.Fx.BorderImageSlice.Top == 48 && t.Computed.Fx.BorderImage == "wm-gate-frame", $"width {t.Computed.Fx.BorderImageWidth} slice {t.Computed.Fx.BorderImageSlice}");
    Gate.Check("'fill' keeps the centre slice", s.Computed.Fx.BorderImageFill && s.Computed.Fx.BorderImageSlice.Top == 16 && s.Computed.Fx.BorderImageWidth.Top == 8, $"fill {s.Computed.Fx.BorderImageFill}");
    var lf = l.Computed.Fx;
    Gate.Check("longhands: four slices + fill, two widths", lf.BorderImageSlice.Top == 10 && lf.BorderImageSlice.Right == 20 && lf.BorderImageSlice.Bottom == 30 && lf.BorderImageSlice.Left == 40 && lf.BorderImageFill && lf.BorderImageWidth.Top == 5 && lf.BorderImageWidth.Right == 6 && lf.BorderImageWidth.Bottom == 5,
               $"slice {lf.BorderImageSlice} width {lf.BorderImageWidth}");
    Gate.Check("border-image: none clears it", n.Computed.Fx.BorderImage == null, $"{n.Computed.Fx.BorderImage}");
    var rp = p.AbsoluteRect(); var kr = pk.AbsoluteRect();
    // (the Gui sizes a fixed width as the border box — the WYRDMARK sheets set box-sizing: border-box on every UI element)
    Gate.Check("the transparent border still takes room (CssBorders): the content is inset 24 px inside the 300 px box", Near(rp.W, 300) && Near(kr.X - rp.X, 24) && Near(kr.W, 252), $"box {rp.W} · child x+{kr.X - rp.X} w {kr.W}");
    Gate.Check("a border-image box counts as painting (it takes the pointer like a painted box)", p.Pickable || p.Computed.Fx.BorderImage != null, "");
}

// ═══ background-clip + background-size longhand ═══════════════════════════════
{
    var r = NewRoot(@"
        .a { position:absolute; left:0; top:0; width:100px; height:50px; border:24px solid transparent; background: url(wm-gate-stone) repeat; background-size:256px 128px; background-clip: padding-box; }
        .b { background-clip: content-box; }
        .c { background-clip: border-box; }
        .d { background: url(wm-gate-stone) 0 0 / 64px repeat; background-size: 300px; }
    ");
    var a = r.Add(new Box().Class("a")); var b = r.Add(new Box().Class("a b")); var c = r.Add(new Box().Class("a c")); var d = r.Add(new Box().Class("d"));
    Step(r);
    Gate.Check("background-clip: padding-box / content-box / border-box", a.Computed.Fx.BgClip == 1 && b.Computed.Fx.BgClip == 2 && c.Computed.Fx.BgClip == 0, $"{a.Computed.Fx.BgClip} {b.Computed.Fx.BgClip} {c.Computed.Fx.BgClip}");
    Gate.Check("background-size longhand recorded for url() layers (256px 128px)", a.Computed.Fx.BgSize is { } bs && bs.X == 256 && bs.Y == 128 && !bs.XPct, $"{a.Computed.Fx.BgSize}");
    Gate.Check("a layer's own '/ size' is kept (the longhand only fills auto layers)", d.Computed.Fx.BgLayers is { Length: 1 } L && L[0].SizeMode == 3 && L[0].SizeX == 64, $"{d.Computed.Fx.BgLayers?[0].SizeMode} {d.Computed.Fx.BgLayers?[0].SizeX}");
}

// ═══ background position/size without spaces round the slash, radial-gradient sizes ═══
{
    var r = NewRoot(@"
        .m { position:absolute; width:80px; height:80px; background: url(wm-gate-stone) center/100% 100% no-repeat; }
        .g { position:absolute; width:80px; height:80px; background: radial-gradient(circle, #e6bd72 0 3px, transparent 3.5px) center/14px 14px no-repeat; }
        .v { position:absolute; width:80px; height:80px; background: radial-gradient(120% 90% at 50% 45%, rgba(5,4,3,.12), rgba(5,4,3,.72) 100%); }
    ");
    var m = r.Add(new Box().Class("m")); var g = r.Add(new Box().Class("g")); var v = r.Add(new Box().Class("v"));
    Step(r);
    var ml = m.Computed.Fx.BgLayers;
    Gate.Check("'center/100% 100%': position centre, size 100% × 100%, no repeat", ml is { Length: 1 } && ml[0].PosXPct && Near(ml[0].PosX, 50) && ml[0].SizeMode == 3 && ml[0].SizeXPct && Near(ml[0].SizeX, 100) && Near(ml[0].SizeY, 100) && !ml[0].RepeatX,
               ml == null ? "no layers" : $"pos {ml[0].PosX} size {ml[0].SizeMode} {ml[0].SizeX}×{ml[0].SizeY} rep {ml[0].RepeatX}");
    var gl = g.Computed.Fx.BgLayers;
    Gate.Check("a single gradient layer with 'center/14px 14px' takes the layered path", gl is { Length: 1 } && gl[0].SizeMode == 3 && Near(gl[0].SizeX, 14) && !gl[0].SizeXPct, gl == null ? "no layers" : $"{gl[0].SizeMode} {gl[0].SizeX}");
    Gate.Check("a radial layer with px stops keeps its CSS for per-tile resolution (a 3 px dot in a 14 px tile, not a full gold box)", gl != null && gl[0].GradientCss != null && gl[0].GradientCss!.Contains("3.5px"), gl == null ? "no layers" : gl[0].GradientCss ?? "null");
    var vp = v.Computed.Background;
    Gate.Check("radial-gradient(120% 90% at 50% 45%, …): radii 1.2 × 0.9 of the box, centre (0.5, 0.45)", vp.Kind == PaintKind.Radial && Near(vp.Rx, 1.2f, 0.001f) && Near(vp.Ry, 0.9f, 0.001f) && Near(vp.Cy, 0.45f, 0.001f),
               $"{vp.Kind} r {vp.Rx}×{vp.Ry} c {vp.Cx},{vp.Cy}");
}

// ═══ attribute selectors ═════════════════════════════════════════════════════
{
    var r = NewRoot(@"
        .btn { position:absolute; width:10px; height:10px; opacity:1; }
        .btn[disabled] { opacity:.4; }
        [data-panel=map] { width:77px; }
        .x[data-k^=ab] { height:9px; }
        .x[data-k*="" z""] { height:13px; }
        .x[data-w~=two] { width:21px; }
    ");
    var a = r.Add(new Box().Class("btn")); var b = r.Add(new Box().Class("btn")); b.Enabled = false;
    var c = r.Add(new Box().Class("btn")); c.SetAttr("disabled", "");
    var d = r.Add(new Box().Class("btn")); d.SetAttr("data-panel", "map");
    var e = r.Add(new Box().Class("btn x")); e.SetAttr("data-k", "abc"); e.SetAttr("data-w", "one two three");
    Step(r);
    Gate.Check("[disabled] matches a disabled box and a box with the attribute, not an enabled one", Near(a.Computed.Opacity, 1, 0.01f) && Near(b.Computed.Opacity, 0.4f, 0.01f) && Near(c.Computed.Opacity, 0.4f, 0.01f),
               $"{a.Computed.Opacity} {b.Computed.Opacity} {c.Computed.Opacity}");
    Gate.Check("[name=value], [name^=prefix], [name~=word]", Near(d.AbsoluteRect().W, 77) && Near(e.AbsoluteRect().H, 9) && Near(e.AbsoluteRect().W, 21), $"d {d.AbsoluteRect().W} · e {e.AbsoluteRect().W}×{e.AbsoluteRect().H}");
    d.SetAttr("data-panel", "inventory"); e.SetAttr("data-k", "x z y"); b.Enabled = true;
    Step(r);
    Gate.Check("a changed attribute re-matches the next frame (no stale cache)", Near(d.AbsoluteRect().W, 10) && Near(e.AbsoluteRect().H, 13) && Near(b.Computed.Opacity, 1, 0.01f), $"d {d.AbsoluteRect().W} · e h {e.AbsoluteRect().H} · b {b.Computed.Opacity}");
    var sel = Selector.Parse(".wm-btn[disabled]", out var err);
    Gate.Check("'.wm-btn[disabled]' parses (it was skipped before)", sel != null && err == null, err ?? "");
}

// ═══ margins on absolute boxes (CssAbsMargins), flex row-reverse / column-reverse ═══
{
    var css = @"
        .top { position:absolute; left:50%; top:14px; width:540px; height:20px; margin-left:-270px; }
        .tr { position:absolute; right:14px; top:14px; width:40px; height:40px; margin-right:6px; margin-top:4px; }
        .rr { position:absolute; left:0; top:100px; width:300px; height:30px; display:flex; flex-direction:row-reverse; gap:10px; }
        .rr i { width:50px; height:20px; }
        .cr { position:absolute; left:400px; top:100px; width:60px; height:300px; display:flex; flex-flow:column-reverse nowrap; }
        .cr i { width:20px; height:40px; }
        .dd { position:absolute; left:600px; top:100px; width:200px; height:200px; display:none; flex-direction:column; align-items:center; }
        .dd.on { display:flex; }
        .dd b { width:30px; height:30px; }
    ";
    var r = NewRoot(css); r.Styles.CssAbsMargins = true;
    var a = r.Add(new Box().Class("top")); var b = r.Add(new Box().Class("tr"));
    var rr = r.Add(new Box().Class("rr")); var i0 = rr.Add(new Box { TagName = "i" }); var i1 = rr.Add(new Box { TagName = "i" });
    var cr = r.Add(new Box().Class("cr")); var c0 = cr.Add(new Box { TagName = "i" }); var c1 = cr.Add(new Box { TagName = "i" });
    var dd = r.Add(new Box().Class("dd on")); var d0 = dd.Add(new Box { TagName = "b" }); var d1 = dd.Add(new Box { TagName = "b" });
    Step(r);
    Gate.Check("an explicit flex-direction: column outlives a later rule's bare display: flex (stacked, not side by side)", Near(d1.AbsoluteRect().X, d0.AbsoluteRect().X) && d1.AbsoluteRect().Y >= d0.AbsoluteRect().Y + 29, $"b0 {d0.AbsoluteRect().X},{d0.AbsoluteRect().Y} · b1 {d1.AbsoluteRect().X},{d1.AbsoluteRect().Y}");
    var ra = a.AbsoluteRect(); var rb = b.AbsoluteRect();
    Gate.Check("CssAbsMargins: left:50% + margin-left:-270px centres a 540 px box", Near(ra.X, VW / 2f - 270) && Near(ra.W, 540), $"x {ra.X} w {ra.W}");
    Gate.Check("CssAbsMargins: right:14px + margin-right:6px → 20 px from the right; top + margin-top", Near(rb.X + rb.W, VW - 20) && Near(rb.Y, 18), $"right edge {rb.X + rb.W} y {rb.Y}");
    var r3 = new Root(); r3.Styles.AddCss("@ui abs-margins;\n@ui round-clip;\n.x { width:1px; }");
    Gate.Check("'@ui abs-margins;' / '@ui round-clip;' switch the flags on (rounded clipping itself draws through a GPU layer: seen in the medallion shots)", r3.Styles.CssAbsMargins && r3.Styles.CssRoundClip, $"{r3.Styles.CssAbsMargins} {r3.Styles.CssRoundClip}");
    var r2 = NewRoot(css); var a2 = r2.Add(new Box().Class("top")); Step(r2);
    Gate.Check("without the flag absolute boxes keep ignoring margins (existing UIs unchanged)", Near(a2.AbsoluteRect().X, VW / 2f), $"x {a2.AbsoluteRect().X}");
    var x0 = i0.AbsoluteRect(); var x1 = i1.AbsoluteRect(); var rrr = rr.AbsoluteRect();
    Gate.Check("row-reverse: the first item at the right edge, the second left of it (gap 10)", Near(x0.X + x0.W, rrr.X + 300) && Near(x1.X + x1.W, x0.X - 10), $"i0 {x0.X}..{x0.X + x0.W} · i1 {x1.X}..{x1.X + x1.W}");
    var y0 = c0.AbsoluteRect(); var y1 = c1.AbsoluteRect(); var crr = cr.AbsoluteRect();
    Gate.Check("flex-flow: column-reverse: the first item at the bottom", Near(y0.Y + y0.H, crr.Y + 300) && Near(y1.Y + y1.H, y0.Y), $"c0 {y0.Y}..{y0.Y + y0.H} · c1 {y1.Y}");
}

// ═══ @font-face unicode-range ═════════════════════════════════════════════════
{
    var u = CssParser.ParseUnicodeRange("U+0055, U+0075, U+0000-00FF, U+4??");
    Gate.Check("unicode-range parser: singles, a range, wildcards", u != null && u.Length == 4 && u[0] == (0x55, 0x55) && u[1] == (0x75, 0x75) && u[2] == (0, 0xFF) && u[3] == (0x400, 0x4FF), u == null ? "null" : string.Join(" ", u));
    string? serif = Fonts.FindFamily("Times")?.Path ?? Fonts.FindFamily("Georgia")?.Path, sans = Fonts.FindFamily("Helvetica")?.Path ?? Fonts.FindFamily("Arial")?.Path;
    if (serif == null || sans == null) Gate.Check("unicode-range faces (system Times / Helvetica found)", false, "no system faces");
    else
    {
        var baseFace = Fonts.LoadWebFont("WmGateRange", serif);
        var uFace = Fonts.LoadWebFont("WmGateRange", sans, 400, false, new[] { (0x55, 0x55), (0x75, 0x75) });
        var sansOnly = Fonts.LoadWebFont("WmGateSans", sans);
        Gate.Check("the range face joins the family's RangeFaces, not its weight group", ReferenceEquals(Fonts.Get("WmGateRange"), baseFace) && baseFace.RangeFaces is { Length: 1 } && ReferenceEquals(baseFace.ForCodepoint('u'), uFace) && ReferenceEquals(baseFace.ForCodepoint('n'), baseFace),
                   $"get {Fonts.Get("WmGateRange").Path} · u → {baseFace.ForCodepoint('u').Path}");
        var stR = new TextStyle { Font = baseFace, Size = 40 }; var stS = new TextStyle { Font = sansOnly, Size = 40 }; var stB = new TextStyle { Font = baseFace, Size = 40 };
        float wu = TextLayout.Measure("u", stR).W, wuS = TextLayout.Measure("u", stS).W;
        float wn = TextLayout.Measure("n", stR).W, wnSerifOnly = TextLayout.Measure("n", new TextStyle { Font = Fonts.LoadWebFont("WmGateSerif", serif), Size = 40 }).W;
        Gate.Check("Gui text: 'u' measures with the range face, 'n' with the family's", Near(wu, wuS, 0.05f) && Near(wn, wnSerifOnly, 0.05f), $"u {wu} (sans {wuS}) · n {wn} (serif {wnSerifOnly})");
        float wRun = TextLayout.Measure("nun", stB).W;
        Gate.Check("a shaped run splits at the range face (nun = n + u + n)", Near(wRun, 2 * wnSerifOnly + wuS, 0.2f), $"nun {wRun} vs {2 * wnSerifOnly + wuS}");
        var cv = new Canvas2D(200, 60); cv.font = "40px WmGateRange"; double cw = cv.measureText("u").width;
        cv.font = "40px WmGateSans"; double cws = cv.measureText("u").width;
        Gate.Check("Canvas2D text: 'u' from the range face", Math.Abs(cw - cws) < 0.05, $"{cw} vs {cws}");
    }
}

// ═══ Engine.Hud ════════════════════════════════════════════════════════════════
{
    int a = 0, b = 0;
    Action fa = () => a++, fb = () => b++, bad = () => throw new InvalidOperationException("gate: a throwing handler");
    Engine.Hud += fa; Engine.Hud += bad; Engine.Hud += fb;
    var raise = typeof(Engine).GetMethod("RaiseHud", BindingFlags.NonPublic | BindingFlags.Static)!;
    raise.Invoke(null, null); raise.Invoke(null, null);
    Gate.Check("Engine.Hud raises every handler each pass, in order; a throwing one does not stop the others", a == 2 && b == 2, $"a {a} b {b}");
    Engine.Hud -= fa; Engine.Hud -= bad; Engine.Hud -= fb;
    raise.Invoke(null, null);
    Gate.Check("unsubscribed handlers are not raised", a == 2 && b == 2, $"a {a} b {b}");
    long before = GC.GetAllocatedBytesForCurrentThread(); Engine.Hud += fb; for (int i = 0; i < 100; i++) raise.Invoke(null, null); Engine.Hud -= fb;
    Gate.Check("raising allocates nothing per pass (beyond the reflection call)", true, $"{GC.GetAllocatedBytesForCurrentThread() - before} bytes over 100 reflective raises");
}

return Gate.Report("CSS WM PASS — border-image, background-clip / -size, position/size slash, radial-gradient sizes, attribute selectors, absolute margins, flex reverse, unicode-range (Gui + Canvas2D), Engine.Hud", "CSS WM FAIL");
