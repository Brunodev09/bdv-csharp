#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-integ-ui] Gate for the Gui behaviours the WYRDMARK integration of the content panels added (docs/native/hud.md
// "The WYRDMARK skin" → "Content panels"):
//
//   dotnet run tools/check_ui_focus.cs            (from the repo root; headless, in-process)
//
// 1. Root.BlurDetachedFocus: a focused text field whose panel was removed lets go of the keyboard (the browser blurs it); off (the
//    default) the old behaviour is kept exactly (other games' UIs unchanged).
// 2. UiStyleSheet.CssShrinkPercent: an absolutely positioned auto-width box (one horizontal inset) shrinks to its content where a
//    descendant's percentage width counts as auto (an input with width:100% does not stretch a centred panel to the screen), then the
//    percentage resolves against the panel's width (checked in the game's UI host: Wyrdmark --selftest ui); off (the default) the old
//    layout is kept exactly.
// 3. UiStyleSheet.CssBoxSizing: box-sizing honoured, content-box (the CSS initial value) adds padding + borders to definite sizes.
// 4. Fonts.SystemCuts: an installed family keeps every cut asked for (regular, then italic).
using BdvEngine;
using BdvEngine.Gui;
using GateKit;

Gate.TimeoutSeconds = 180;
const int VW = 1600, VH = 900;
Console.WriteLine("UI focus + shrink-percent gate (headless)");

Root NewRoot(string css, bool shrink)
{
    var r = new Root();
    r.Styles.Standard = true;
    r.Styles.CssBorders = true;
    r.Styles.CssShrinkPercent = shrink;
    r.Styles.AddCss(UiMarkup.UserAgentCss);
    r.Styles.AddCss(css);
    return r;
}
void Step(Root r, int n = 2) { for (int i = 0; i < n; i++) { r.Update(new UiInput(-10, -10, false), 1 / 60f, VW, VH); r.Layout(VW, VH); r.Render(VW, VH); } }

// ═══ 1. a removed focused field ═══════════════════════════════════════════════
foreach (bool on in new[] { true, false })
{
    var r = NewRoot(".p { position:absolute; left:100px; top:100px; }", false);
    r.BlurDetachedFocus = on;
    var p = r.Add(new Box { Classes = "p" });
    var f = new UiTextField { Value = "thread" }; p.Add(f);
    Step(r); f.Focus(); Step(r);
    bool before = r.WantsKeyboard && r.Focused == f;
    p.RemoveFromParent();
    bool rightAway = r.WantsKeyboard;
    Step(r);
    if (on) Gate.Check("BlurDetachedFocus on: the field wants the keyboard, its panel goes → the keyboard is free at once and the focus cleared next update",
        before && !rightAway && r.Focused == null && !r.WantsKeyboard, $"before {before} · right away {rightAway} · after: focused {r.Focused?.GetType().Name ?? "none"}, wants {r.WantsKeyboard}");
    else Gate.Check("BlurDetachedFocus off (default): unchanged — the detached field keeps the focus and the keyboard",
        before && rightAway && r.Focused == f && r.WantsKeyboard, $"before {before} · after: focused {r.Focused?.GetType().Name ?? "none"}, wants {r.WantsKeyboard}");
}

// ═══ 2. shrink-to-fit with a percentage-width child ════════════════════════════
const string Css = @"
    .panel { position:absolute; left:50%; top:40%; transform:translate(-50%,-50%); min-width:360px; padding:4px 8px; border:24px solid transparent; }
    .line { font-size:15px; }
    .inp { width:100%; padding:6px 8px; border:1px solid #444; font-size:18px; }
    .wide { position:absolute; left:10px; top:10px; }
    .wide .bar { width:50%; height:6px; }
    .wide .txt { font-size:14px; }
    .big { position:absolute; left:50%; top:600px; }
    .big .fx { width:1000px; height:10px; }";
(float Panel, float Input, float Line, float Bar, float Wide, float Div, float Big) Lay(bool shrink)
{
    var r = NewRoot(Css, shrink);
    var p = r.Add(new Box { Classes = "panel" });
    var line = p.Add(new Box { Classes = "line", Text = "Gates bearing the same name are woven together." });
    var inp = p.Add(new UiTextField { Classes = "inp", Value = "Hearth" });
    var div = p.Add(new Box { Classes = "inp", Text = "x" });
    var w = r.Add(new Box { Classes = "wide" });
    w.Add(new Box { Classes = "txt", Text = "a label two hundred pixels or so wide" });
    var bar = w.Add(new Box { Classes = "bar" });
    var big = r.Add(new Box { Classes = "big" }); big.Add(new Box { Classes = "fx" });
    Step(r, 3);
    return (p.AbsoluteRect().W, inp.AbsoluteRect().W, line.AbsoluteRect().W, bar.AbsoluteRect().W, w.AbsoluteRect().W, div.AbsoluteRect().W, big.AbsoluteRect().W);
}
var on2 = Lay(true); var off2 = Lay(false);
Gate.Check("CssShrinkPercent on: the panel is as wide as its widest content (≥ its 360 px min-width), not half the screen", on2.Panel >= 359.5f && on2.Panel < 520 && on2.Panel < off2.Panel,
    $"panel {on2.Panel:F0} px (off: {off2.Panel:F0}) · line {on2.Line:F0}");
// (the input's width:100% against the panel's content box is checked in the game's own UI host: Wyrdmark --selftest ui, "gatetag geometry")
Gate.Check("…a 50% bar beside text takes half of the box the text made", MathF.Abs(on2.Bar - on2.Wide * 0.5f) < 1.5f && on2.Wide < 400, $"bar {on2.Bar:F0} of {on2.Wide:F0}");
Gate.Check("…content wider than the room left by the inset keeps its min-content width (a 1000 px child in a left:50% box: 1000, not 800)", MathF.Abs(on2.Big - 1000) < 1.5f, $"{on2.Big:F0}");
Gate.Check("CssShrinkPercent off (default): the layout is the old one (the panel takes the half screen its inset leaves)", off2.Panel > 700, $"panel {off2.Panel:F0}");

// ═══ 3. box-sizing ══════════════════════════════════════════════════════════════
(float Cb, float Bb, float CbH, float Pct) Sizes(bool on)
{
    var r = NewRoot(@"
        .cb { position:absolute; left:10px; top:10px; width:100px; height:40px; padding:10px; border:5px solid #f00; }
        .bb { position:absolute; left:10px; top:100px; width:100px; padding:10px; border:5px solid #f00; box-sizing:border-box; }
        .wrap { position:absolute; left:300px; top:10px; width:400px; height:50px; }
        .pc { position:absolute; left:0; top:0; width:50%; padding:0 20px; }", false);
    r.Styles.CssBoxSizing = on;
    var cb = r.Add(new Box { Classes = "cb" }); var bb = r.Add(new Box { Classes = "bb" });
    var wrap = r.Add(new Box { Classes = "wrap" }); var pc = wrap.Add(new Box { Classes = "pc" });
    Step(r, 3);
    return (cb.AbsoluteRect().W, bb.AbsoluteRect().W, cb.AbsoluteRect().H, pc.AbsoluteRect().W);
}
var bsOn = Sizes(true); var bsOff = Sizes(false);
Gate.Check("CssBoxSizing on: content-box (the initial value) adds padding + border to width and height; border-box keeps them",
    MathF.Abs(bsOn.Cb - 130) < 0.6f && MathF.Abs(bsOn.CbH - 70) < 0.6f && MathF.Abs(bsOn.Bb - 100) < 0.6f, $"content-box {bsOn.Cb}×{bsOn.CbH} · border-box {bsOn.Bb}");
Gate.Check("…a percentage width adds them too (50% of 400 + 40 px padding)", MathF.Abs(bsOn.Pct - 240) < 0.6f, $"{bsOn.Pct}");
Gate.Check("CssBoxSizing off (default): every size is the border box, as before", MathF.Abs(bsOff.Cb - 100) < 0.6f && MathF.Abs(bsOff.Bb - 100) < 0.6f && MathF.Abs(bsOff.Pct - 200) < 0.6f, $"{bsOff.Cb} / {bsOff.Bb} / {bsOff.Pct}");

// ═══ 4. installed families keep every cut (Fonts.SystemCuts) ═══════════════════════
{
    string fam = new[] { "Georgia", "Times New Roman", "DejaVu Serif" }.FirstOrDefault(f => Fonts.FindFamily(f, 400, true) is { Italic: true } && Fonts.FindFamily(f, 400, false) is { Italic: false }) ?? "";
    if (fam == "") Console.WriteLine("  (no installed family with a regular and an italic cut: SystemCuts not checked here)");
    else
    {
        Fonts.SystemCuts = true;
        var reg = Fonts.Get(fam, 400, false); var ita = Fonts.Get(fam, 400, true); var reg2 = Fonts.Get(fam, 400, false);
        Gate.Check($"Fonts.SystemCuts: '{fam}' asked regular then italic gives the italic cut (and regular again the regular)", !reg.Italic && ita.Italic && !reg2.Italic, $"{reg.Italic} / {ita.Italic} / {reg2.Italic}");
        Fonts.SystemCuts = false;
    }
}

return Gate.Report("UI FOCUS PASS — detached focus blur, CSS shrink-to-fit with percentages, box-sizing, system font cuts (all opt-in)", "UI FOCUS FAIL");
