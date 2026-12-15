#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-fp-ui] Gate for the Gui features the WYRDMARK final UI pass added (docs/native/hud.md "The WYRDMARK skin" → "Final pass"):
//
//   dotnet run tools/check_css_fpui.cs            (from the repo root; headless, in-process)
//
// 1. UiStyleSheet.CssPercentMinMax (@ui percent-max;): max-height with a percentage / calc(% ± px) resolves against the containing
//    block's height — an absolute box against its parent, a flex column's item against a definite column height; an indefinite height
//    (an auto-height parent) = none, as in CSS; a later px rule wins over an earlier % and the other way round. Off (the default) the
//    percentage is parsed but ignored: the layout is exactly the old one (the declaration used to be refused as a "bad length").
// 2. UiTextField.Mask: <input type="password"> — the field draws the mask once per letter; Value keeps the text. Unset = unchanged.
// 3. UiStyleSheet.CssRoundSides (@ui round-sides;): per-side border colours on a round box (the CSS spinner) as the ring's quarters.
// 4. UiStyleSheet.CssKeyframeRotate (@ui keyframe-rotate;): a keyframe's transform: rotate(…) turns the box.
using BdvEngine;
using BdvEngine.Gui;
using GateKit;

Gate.TimeoutSeconds = 180;
const int VW = 1600, VH = 900;
Console.WriteLine("CSS fp-ui gate — percentage max-height, password fields (headless)");

Root NewRoot(string css, bool on)
{
    var r = new Root();
    r.Styles.Standard = true;
    r.Styles.CssBorders = true;
    r.Styles.CssPercentMinMax = on;
    r.Styles.AddCss(UiMarkup.UserAgentCss);
    r.Styles.AddCss(css);
    return r;
}
void Step(Root r, int n = 3) { for (int i = 0; i < n; i++) { r.Update(new UiInput(-10, -10, false), 1 / 60f, VW, VH); r.Layout(VW, VH); r.Render(VW, VH); } }

// ═══ 1. percentage max-height ═══════════════════════════════════════════════════
const string Css = @"
    .host { position:absolute; left:0; top:0; width:800px; height:600px; }
    .leg { position:absolute; right:14px; bottom:14px; width:262px; max-height:calc(100% - 200px); overflow:auto; }
    .half { position:absolute; left:0; top:0; width:100px; max-height:50%; overflow:hidden; }
    .tall { height:900px; }
    .px.later { max-height:120px; }
    .pc { max-height:120px; }
    .pc.later { max-height:25%; }
    .none.later { max-height:none; }
    .col { position:absolute; left:300px; top:0; width:200px; height:400px; display:flex; flex-direction:column; }
    .col .it { max-height:50%; overflow:hidden; flex:none; }
    .auto { position:absolute; left:600px; top:0; width:100px; display:flex; flex-direction:column; }
    .auto .it { max-height:50%; overflow:hidden; flex:none; }";
string warnings = "";
// the same sheet without the percentage declarations: what the old engine laid out (it refused them as a "bad length")
string CssNoPct = Css.Replace("max-height:calc(100% - 200px);", "").Replace("max-height:50%;", "").Replace("max-height:25%;", "");
(float Leg, float Half, float PxLater, float PcLater, float None, float ColItem, float AutoItem, float AutoBox) Lay(bool on, string? css = null)
{
    var err = Console.Error; var sw = new StringWriter(); Console.SetError(sw);
    Root r;
    try { r = NewRoot(css ?? Css, on); }
    finally { Console.SetError(err); }
    warnings += sw.ToString();
    var host = r.Add(new Box { Classes = "host" });
    Box Tall(Box p, string cls) { var b = p.Add(new Box { Classes = cls }); b.Add(new Box { Classes = "tall" }); return b; }
    var leg = Tall(host, "leg");
    var half = Tall(host, "half");
    var pxl = Tall(host, "half px later");
    var pcl = Tall(host, "half pc later");
    var non = Tall(host, "half none later");
    var col = r.Add(new Box { Classes = "col" }); var ci = Tall(col, "it");
    var auto = r.Add(new Box { Classes = "auto" }); var ai = Tall(auto, "it");
    Step(r);
    return (leg.AbsoluteRect().H, half.AbsoluteRect().H, pxl.AbsoluteRect().H, pcl.AbsoluteRect().H, non.AbsoluteRect().H, ci.AbsoluteRect().H, ai.AbsoluteRect().H, auto.AbsoluteRect().H);
}
var on = Lay(true); var off = Lay(false); var bas = Lay(false, CssNoPct);
static bool Near(float a, float b) => MathF.Abs(a - b) < 0.6f;
Gate.Check("CssPercentMinMax on: max-height: calc(100% - 200px) of a 600 px parent = 400 px (the map legend's rule)", Near(on.Leg, 400), $"{on.Leg:F1}");
Gate.Check("…max-height: 50% of a 600 px parent = 300 px", Near(on.Half, 300), $"{on.Half:F1}");
Gate.Check("…a later px max-height wins over an earlier % (120 px) — and a later % over an earlier px (25% = 150 px)", Near(on.PxLater, 120) && Near(on.PcLater, 150), $"px later {on.PxLater:F1} · % later {on.PcLater:F1}");
Gate.Check("…a later max-height: none clears an earlier %", Near(on.None, 900), $"{on.None:F1}");
Gate.Check("…a flex column item: 50% of the column's definite 400 px = 200 px", Near(on.ColItem, 200), $"{on.ColItem:F1}");
Gate.Check("…an auto-height parent's height is indefinite: the % is none (the item keeps 900 px, as in CSS)", Near(on.AutoItem, 900) && Near(on.AutoBox, 900), $"item {on.AutoItem:F1} · parent {on.AutoBox:F1}");
Gate.Check("CssPercentMinMax off (default): the old layout exactly — every box as with the percentage declarations taken out (an earlier px kept under a later %)",
    off == bas && Near(off.Leg, 900) && Near(off.PcLater, 120),
    $"off {off} · without the % rules {bas}");
Gate.Check("max-height percentages parse (no 'bad length' warning any more)", !warnings.Contains("bad length"), warnings.Trim().Length > 0 ? warnings.Trim() : "no warnings");

// ═══ 2. password fields ══════════════════════════════════════════════════════════
{
    var r = NewRoot(".f { position:absolute; left:10px; top:10px; width:200px; font-size:16px; }", false);
    var plain = r.Add(new UiTextField { Classes = "f", Value = "thread" });
    var pw = r.Add(new UiTextField { Classes = "f", Value = "loom", Mask = '•' });
    Step(r);
    pw.Value = "loomstone";
    Gate.Check("UiTextField.Mask: the field draws the mask per letter, the value keeps the text", pw.DisplayText == "•••••••••" && pw.Value == "loomstone", $"'{pw.DisplayText}' / '{pw.Value}'");
    Gate.Check("…unset (default): the field draws its value, unchanged", plain.DisplayText == "thread", plain.DisplayText);
}

// ═══ 3. per-side colours on a round box (the CSS spinner) ═══════════════════════════
(int Arcs, int Boxes) Spinner(bool on)
{
    var r = NewRoot(".spin { position:absolute; left:100px; top:100px; width:54px; height:54px; border-radius:50%; border:2px solid rgba(242,201,122,.16); border-top-color:#f7c46e; border-right-color:rgba(247,196,110,.5); }", false);
    r.Styles.CssRoundSides = on;
    r.Add(new Box { Classes = "spin" });
    Step(r);
    UiDraw.CaptureEnabled = true; UiDraw.Clear(); UiDraw.ClearCaptured();
    r.Render(VW, VH); UiDraw.Flush();
    int arcs = 0, boxes = 0; foreach (var (k, _, _) in UiDraw.CapturedRects()) { if (k == 6) arcs++; else if (k == 0) boxes++; }
    UiDraw.CaptureEnabled = false; UiDraw.ClearCaptured();
    return (arcs, boxes);
}
var spOn = Spinner(true); var spOff = Spinner(false);
Gate.Check("CssRoundSides on: a round box's per-side border colours are the ring's four quarters (4 arcs, no straight strips)", spOn.Arcs == 4 && spOn.Boxes == 0, $"{spOn.Arcs} arcs · {spOn.Boxes} boxes");
Gate.Check("CssRoundSides off (default): the straight side strips as before (4 boxes, no arcs)", spOff.Arcs == 0 && spOff.Boxes == 4, $"{spOff.Arcs} arcs · {spOff.Boxes} boxes");

// ═══ 4. keyframe rotation (the spinner turns) ═══════════════════════════════════════
(float A, float B) Spin(bool on)
{
    var r = NewRoot("@keyframes gSpin { to { transform: rotate(360deg); } } .spin { position:absolute; left:10px; top:10px; width:40px; height:40px; animation: gSpin 1s linear infinite; }", false);
    r.Styles.CssKeyframeRotate = on;
    var b = r.Add(new Box { Classes = "spin" });
    for (int i = 0; i < 15; i++) { r.Update(new UiInput(-10, -10, false), 1 / 60f, VW, VH); r.Layout(VW, VH); r.Render(VW, VH); }
    float a = b.DrawnRotation;
    for (int i = 0; i < 15; i++) { r.Update(new UiInput(-10, -10, false), 1 / 60f, VW, VH); r.Layout(VW, VH); r.Render(VW, VH); }
    return (a, b.DrawnRotation);
}
var kOn = Spin(true); var kOff = Spin(false);
Gate.Check("CssKeyframeRotate on: @keyframes { to { transform: rotate(360deg) } } turns the box (the drawn rotation moves on)", kOn.A > 1 && kOn.A < 359 && MathF.Abs(kOn.B - kOn.A) > 1, $"{kOn.A:F1}° → {kOn.B:F1}°");
Gate.Check("CssKeyframeRotate off (default): keyframes animate opacity only, as before (no rotation)", kOff.A == 0 && kOff.B == 0, $"{kOff.A:F1}° → {kOff.B:F1}°");

return Gate.Report("CSS FP-UI PASS — percentage max-height, password fields, round per-side borders, keyframe rotation (opt-in)", "CSS FP-UI FAIL");
