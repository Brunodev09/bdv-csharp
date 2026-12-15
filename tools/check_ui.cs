#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Game UI toolkit gate.
//
//   dotnet run tools/check_ui.cs            (from the repo root; ~1 minute, opens a window briefly)
//
// Part 1 runs IN-PROCESS and headless (no window, no GL): a real Root is driven by synthetic
// pointer/keyboard input, so drag & drop, layout, text measurement, tooltips and focus are
// asserted on exact numbers. Part 2 renders sketches/ui_game_demo.cs and asserts on pixels
// (gradients, borders, rounded corners, glow, nine-slice corners, ellipsis, cooldown wedge,
// red/green drop previews) and on the measured per-frame cost of the full HUD + inventory.
using BdvEngine;
using BdvEngine.Gui;
using GateKit;

const int VW = 1280, VH = 720;
var ui = new Root();
float mx = -10, my = -10;
bool left = false, right = false, shift = false;
UiKeys keys = UiKeys.None;

void Step(int n = 1)
{
    for (int i = 0; i < n; i++)
    {
        var inp = new UiInput(mx, my, left, right) { Shift = shift, Pressed = keys };
        ui.Update(inp, 1 / 60f, VW, VH);
        ui.Render(VW, VH);
        keys = UiKeys.None;
    }
}
void MoveTo(float x, float y) { mx = x; my = y; Step(); }
void Press() { left = true; Step(); }
void Release() { left = false; Step(); }
void DragTo(float x, float y, int steps = 5)
{
    float x0 = mx, y0 = my;
    for (int i = 1; i <= steps; i++) MoveTo(x0 + (x - x0) * i / steps, y0 + (y - y0) * i / steps);
}
void DragCells(InventoryGrid g, int fx, int fy, int tx, int ty, bool withShift = false, bool release = true)
{
    var a = g.CellRect(fx, fy); var b = g.CellRect(tx, ty);
    MoveTo(a.CenterX, a.CenterY);
    shift = withShift;
    Press();
    DragTo(b.CenterX, b.CenterY);
    if (release) { Release(); shift = false; }
}
InventoryItem Item(string n, int w = 1, int h = 1, string kind = "") => new(n) { W = w, H = h, Kind = kind };
InventoryItem Stack(string n, int count, int max = 20) => new(n) { Count = count, MaxStack = max };

Console.WriteLine("UI gate — part 1: headless interaction, layout and text");

// ═══ drag & drop ═════════════════════════════════════════════════════════════
var bag = ui.Add(new InventoryGrid(8, 5, 40, 2).At(100, 100));
var slot = ui.Add(new EquipmentSlot("weapon", 60, 120).At(600, 100));
InventoryItem? rightClicked = null;
bag.ItemRightClicked = (it, e) => rightClicked = it;
var sword = Item("Sword", 1, 3, "weapon");
var staff = Item("Staff", 1, 3, "weapon");
var potion = Item("Potion"); var ring = Item("Ring"); var amulet = Item("Amulet"); var bread = Item("Bread");
bag.TryPlace(sword, 0, 0);
bag.TryPlace(potion, 5, 0);
bag.TryPlace(ring, 5, 1);
bag.TryPlace(amulet, 7, 4);
Step(3);

DragCells(bag, 0, 1, 3, 1);
Gate.Check("drag moves an item", sword.X == 3 && sword.Y == 0 && bag.ItemAtCell(0, 0) == null,
           $"sword (0,0) → ({sword.X},{sword.Y})");

// invalid: over two items
DragCells(bag, 3, 1, 5, 1, release: false);
bool havePv = bag.TryGetPreview(out int pvx, out int pvy, out var pvAct);
var dragResult = ui.Drag.Current?.Result;
Release();
Gate.Check("preview red over two items", havePv && pvAct == ItemDropAction.None && dragResult == DropResult.Reject,
           $"preview at ({pvx},{pvy}) action={pvAct} verdict={dragResult}");
Gate.Check("invalid placement rejected", sword.X == 3 && sword.Y == 0 && potion.X == 5 && ring.Y == 1,
           $"sword back at ({sword.X},{sword.Y}); potion/ring untouched");
// invalid: out of bounds (1×3 dropped with its top at row 3 of 5)
DragCells(bag, 3, 1, 3, 4);
Gate.Check("out-of-bounds rejected", sword.X == 3 && sword.Y == 0, $"sword at ({sword.X},{sword.Y})");

// valid preview
DragCells(bag, 3, 1, 1, 2, release: false);
bag.TryGetPreview(out pvx, out pvy, out pvAct);
var okResult = ui.Drag.Current?.Result;
Release();
Gate.Check("preview green over free cells", pvAct == ItemDropAction.Place && okResult == DropResult.Accept && sword.X == 1 && sword.Y == 1,
           $"preview ({pvx},{pvy}) {pvAct}, dropped at ({sword.X},{sword.Y})");

// swap: amulet onto ring
DragCells(bag, 7, 4, 5, 1);
Gate.Check("swap with a single item", amulet.X == 5 && amulet.Y == 1 && ring.X == 7 && ring.Y == 4,
           $"amulet → ({amulet.X},{amulet.Y}), ring → ({ring.X},{ring.Y})");

// stack merge
var pA = Stack("Healing Draught", 5); var pB = Stack("Healing Draught", 7);
bag.TryPlace(pA, 0, 4); bag.TryPlace(pB, 2, 4);
Step();
DragCells(bag, 0, 4, 2, 4);
Gate.Check("stack merge", pB.Count == 12 && pA.Container == null && bag.ItemAtCell(0, 4) == null,
           $"7 + 5 → {pB.Count}, source removed");
// merge overflow: remainder returns home
var pC = Stack("Healing Draught", 15);
bag.TryPlace(pC, 0, 4);
Step();
DragCells(bag, 0, 4, 2, 4);
Gate.Check("merge overflow returns remainder", pB.Count == 20 && pC.Count == 7 && pC.X == 0 && pC.Y == 4,
           $"target {pB.Count}/20, remainder {pC.Count} back at ({pC.X},{pC.Y})");

// shift-drag split
DragCells(bag, 0, 4, 4, 4, withShift: true);
var split = bag.ItemAtCell(4, 4);
Gate.Check("shift-drag splits a stack", split != null && split != pC && split.Count == 3 && pC.Count == 4,
           $"7 → {pC.Count} + {split?.Count}");

// cancel by Escape (whole item) and by right-click (split)
DragCells(bag, 1, 2, 6, 2, release: false);
bool wasDragging = ui.Drag.IsDragging;
keys = UiKeys.Escape; Step();
bool escCancelled = !ui.Drag.IsDragging;
Release();
Gate.Check("Escape cancels a drag", wasDragging && escCancelled && sword.X == 1 && sword.Y == 1,
           $"sword stays at ({sword.X},{sword.Y})");
DragCells(bag, 0, 4, 6, 3, withShift: true, release: false);
int during = pC.Count;
right = true; Step(); right = false; Step();
Release(); shift = false;
Gate.Check("right-click cancels a split", during == 2 && pC.Count == 4 && bag.ItemAtCell(6, 3) == null,
           $"source {during} while dragging → {pC.Count} after cancel");

// right-click callback
var rr = bag.CellRect(5, 0);
MoveTo(rr.CenterX, rr.CenterY);
right = true; Step(); right = false; Step();
Gate.Check("right-click item callback", rightClicked == potion, $"got {rightClicked?.Name ?? "nothing"}");

// cross-container: grid → equipment slot, filter, swap back
var sr = slot.AbsoluteRect();
var sc = bag.CellRect(1, 2);
MoveTo(sc.CenterX, sc.CenterY); Press(); DragTo(sr.X + sr.W / 2, sr.Y + sr.H / 2); Release();
Gate.Check("item equips into a slot", slot.Item == sword && sword.Container == slot && bag.ItemAtCell(1, 2) == null,
           $"slot holds {slot.Item?.Name ?? "nothing"}");
var pr2 = bag.CellRect(5, 0);
MoveTo(pr2.CenterX, pr2.CenterY); Press(); DragTo(sr.X + sr.W / 2, sr.Y + sr.H / 2, 4);
var slotVerdict = ui.Drag.Current?.Result;
Release();
Gate.Check("slot rejects wrong kind", slotVerdict == DropResult.Reject && potion.Container == bag && slot.Item == sword,
           $"potion over weapon slot: {slotVerdict}");
bag.TryPlace(staff, 1, 0);
Step();
var st = bag.CellRect(1, 1);
MoveTo(st.CenterX, st.CenterY); Press(); DragTo(sr.X + sr.W / 2, sr.Y + sr.H / 2); Release();
Gate.Check("slot swap returns occupant", slot.Item == staff && sword.Container == bag && sword.X == 1 && sword.Y == 0,
           $"staff equipped, sword back in bag at ({sword.X},{sword.Y})");

// ═══ events, states, focus ══════════════════════════════════════════════════
int clicks = 0, focusClicks = 0;
var btn = ui.Add(new Box().At(100, 400).Size(160, 40).Bg(new Color(40, 40, 40)).Hover("background: #ff0000").OnClick(() => clicks++));
btn.Add(new Box("Child label").Fill().BlockPointer());   // the child takes the hit; the click must bubble
var f1 = ui.Add(new Box("A").At(300, 400).Size(60, 30).Focusable().OnClick(() => focusClicks += 1));
var f2 = ui.Add(new Box("B").At(380, 400).Size(60, 30).Focusable().OnClick(() => focusClicks += 10));
Step(2);
MoveTo(150, 425); Press(); Release();
Gate.Check("click bubbles from a child", clicks == 1, $"parent handler fired {clicks}×");
var hoverBg = btn.Computed.Background.A;
Gate.Check(":hover style applies", UiColor.Equal(hoverBg, new Color(255, 0, 0)), $"background {UiColor.ToHex(hoverBg)}");
MoveTo(1000, 650);
keys = UiKeys.Tab; Step(); keys = UiKeys.Tab; Step();
var focused = ui.Focused;
keys = UiKeys.Enter; Step();
Gate.Check("Tab focus order + Enter clicks", focused == f2 && focusClicks == 10, $"focused {(focused as Box)?.Text}, clicks {focusClicks}");
keys = UiKeys.Left; Step();
Gate.Check("arrow keys move focus spatially", ui.Focused == f1, $"focused {(ui.Focused as Box)?.Text}");

// ═══ tooltips ═══════════════════════════════════════════════════════════════
ui.Tooltips.Delay = 0.1f;
var tipL = ui.Add(new Box().At(40, 600).Size(40, 40).Bg(Color.Gray).Tooltip("A tooltip with a fair amount of text in it"));
var tipR = ui.Add(new Box().At(VW - 50, 300).Size(40, 40).Bg(Color.Gray).Tooltip("A tooltip with a fair amount of text in it"));
var tipBR = ui.Add(new Box().At(VW - 50, VH - 50).Size(40, 40).Bg(Color.Gray).Tooltip("Corner tooltip text that is long enough"));
Step();
MoveTo(60, 610); Step(12);
var tl = ui.Tooltips.Rect;
Gate.Check("tooltip follows the cursor", ui.Tooltips.IsVisible && !ui.Tooltips.FlippedX && Math.Abs(tl.X - (60 + ui.Tooltips.OffsetX)) < 0.5f,
           $"at {tl}");
MoveTo(VW - 30, 320); Step(12);
var tr = ui.Tooltips.Rect;
Gate.Check("tooltip flips at the right edge", ui.Tooltips.FlippedX && tr.Right <= VW - ui.Tooltips.Margin + 0.5f && tr.Right <= VW - 30,
           $"at {tr}, right edge {tr.Right:0} ≤ {VW}");
MoveTo(VW - 30, VH - 30); Step(12);
var tb = ui.Tooltips.Rect;
Gate.Check("tooltip flips at the bottom edge", ui.Tooltips.FlippedX && ui.Tooltips.FlippedY && tb.Bottom <= VH - 30 && tb.Y >= 0,
           $"at {tb}");
var pl = TooltipManager.Place(1270, 715, 300, 120, 1280, 720, 18, 22, 8, out var fx, out var fy);
Gate.Check("tooltip placement stays on screen", fx && fy && pl.X >= 8 && pl.Bottom <= 712, $"{pl}");
MoveTo(1000, 100); Step();

// ═══ layout ═════════════════════════════════════════════════════════════════
var row = ui.Add(new Box().At(20, 20).Size(400, 60).Row(5).Pad(10));
var r1 = row.Add(new Box().W(100));
var r2 = row.Add(new Box().Grow(1));
var r3 = row.Add(new Box().Grow(2));
var col = ui.Add(new Box().At(20, 100).Size(120, 300).Column().Justify(FlexJustify.SpaceBetween));
var c1 = col.Add(new Box().H(40)); var c2 = col.Add(new Box().H(40)); var c3 = col.Add(new Box().H(40));
var grid = ui.Add(new Box().At(500, 20).W(400).Css("grid-template-columns: 100px 1fr 2fr; row-height: 30px"));
var g1 = grid.Add(new Box()); var g2 = grid.Add(new Box()); var g3 = grid.Add(new Box()); var g4 = grid.Add(new Box());
var auto = ui.Add(new Box("Hello world").At(20, 450).Pad(12).Font(null, 20).NoWrap());
var clamp = ui.Add(new Box("A long label that must wrap inside a narrow box").At(20, 520).Css("max-width: 120px; font-size: 16px"));
var stack = ui.Add(new Box().At(700, 400).Size(200, 100).Stack().Center());
var sChild = stack.Add(new Box().Size(50, 20));
Step(2);
Gate.Check("flex row: fixed + 1fr + 2fr", Near(r1.Width, 100) && Near(r2.Width, 90) && Near(r3.Width, 180) && Near(r2.X, 115) && Near(r3.X, 210),
           $"widths {r1.Width:0}/{r2.Width:0}/{r3.Width:0}, x {r1.X:0}/{r2.X:0}/{r3.X:0}");
Gate.Check("flex cross-axis stretch + padding", Near(r1.Height, 40) && Near(r1.Y, 10), $"h {r1.Height:0} y {r1.Y:0}");
Gate.Check("column space-between", Near(c1.Y, 0) && Near(c2.Y, 130) && Near(c3.Y, 260), $"y {c1.Y:0}/{c2.Y:0}/{c3.Y:0}");
Gate.Check("grid template 100px 1fr 2fr", Near(g1.Width, 100) && Near(g2.Width, 100) && Near(g3.Width, 200) && Near(g4.Y, 30) && Near(grid.Height, 60),
           $"cols {g1.Width:0}/{g2.Width:0}/{g3.Width:0}, row 2 at y {g4.Y:0}, height {grid.Height:0}");
var helloW = TextLayout.Measure("Hello world", new TextStyle { Font = Fonts.Default, Size = 20 }).W;
Gate.Check("auto size = text + padding", Near(auto.Width, helloW + 24, 0.6f), $"{auto.Width:0.0} vs {helloW + 24:0.0}");
Gate.Check("max-width clamps and wraps", clamp.Width <= 120.01f && clamp.Height > 30, $"{clamp.Width:0}×{clamp.Height:0}");
Gate.Check("stack centres a fixed child", Near(sChild.X, 75) && Near(sChild.Y, 40), $"at {sChild.X:0},{sChild.Y:0}");

// nine-slice geometry: corners keep slice × scale whatever the destination size
Span<NineSliceQuad> q = stackalloc NineSliceQuad[9];
int nA = NineSlice.Compute(new UiRect(0, 0, 300, 160), 30, 30, UvRect.Full, Insets.All(10), 2f, true, q);
var cornerA = q[0].Dest; var brA = q[nA - 1].Dest;
int nB = NineSlice.Compute(new UiRect(0, 0, 120, 300), 30, 30, UvRect.Full, Insets.All(10), 2f, true, q);
var cornerB = q[0].Dest; var edgeB = q[3].Dest;
nB = NineSlice.Compute(new UiRect(0, 0, 30, 30), 30, 30, UvRect.Full, Insets.All(10), 2f, true, q);
var cornerTiny = q[0].Dest;
Gate.Check("nine-slice corners unscaled", nA == 9 && Near(cornerA.W, 20) && Near(cornerA.H, 20) && Near(brA.W, 20) && Near(cornerB.W, 20) && Near(cornerB.H, 20) && Near(edgeB.H, 260),
           $"corners {cornerA.W}×{cornerA.H} and {cornerB.W}×{cornerB.H}; stretched edge {edgeB.H}");
Gate.Check("nine-slice shrinks only when it must", Near(cornerTiny.W, 15), $"30px box → corner {cornerTiny.W}");

// ═══ text ═══════════════════════════════════════════════════════════════════
var ts = new TextStyle { Font = Fonts.Default, Size = 20 };
float w0 = TextLayout.Measure("ABCD", ts).W;
ts.LetterSpacing = 5;
float w5 = TextLayout.Measure("ABCD", ts).W;
Gate.Check("letter spacing adds (n-1)×px", Near(w5 - w0, 15, 0.01f), $"{w0:0.00} → {w5:0.00}");
ts.LetterSpacing = 0;
var upper = new TextStyle { Font = Fonts.Default, Size = 20, Transform = TextTransform.Uppercase };
Gate.Check("uppercase transform", Near(TextLayout.Measure("stash", upper).W, TextLayout.Measure("STASH", ts).W, 0.01f), "measures as STASH");
var wrapS = new TextStyle { Font = Fonts.Default, Size = 16, Wrap = true };
var lay = new TextLayout();
lay.Set("The quick brown fox jumps over the lazy dog, twice over.", wrapS, 120);
Gate.Check("word wrap", lay.LineCountPublic >= 3 && lay.Width <= 120.01f, $"{lay.LineCountPublic} lines, widest {lay.Width:0.0}");
var ell = new TextStyle { Font = Fonts.Default, Size = 16, Ellipsis = true };
lay.Set("A sentence far too long to fit in this box", ell, 150);
Gate.Check("ellipsis truncates to fit", lay.Truncated && lay.Width <= 150.01f && lay.LineCountPublic == 1, $"width {lay.Width:0.0} ≤ 150");
var rich = new TextStyle { Font = Fonts.Default, Size = 16, Rich = true };
Gate.Check("rich tags take no space", Near(TextLayout.Measure("Deal <c=#ff8800>fire</c> damage", rich).W, TextLayout.Measure("Deal fire damage", ts with { Size = 16 }).W, 0.01f),
           "colour runs measure like plain text");

// ═══ JSON ═══════════════════════════════════════════════════════════════════
int bought = 0;
var shop = (Box)UiLoader.FromJson(@"{
  ""type"": ""Box"", ""name"": ""shop"", ""layout"": ""column"", ""gap"": 8, ""padding"": 10, ""w"": ""300px"",
  ""background"": ""linear-gradient(180deg,#241b14,#0f0b08)"", ""radius"": ""6"",
  ""children"": [
    { ""type"": ""Text"", ""text"": ""Merchant"", ""fontSize"": 20 },
    { ""type"": ""Box"", ""layout"": ""row"", ""gap"": 10, ""children"": [
      { ""type"": ""Text"", ""text"": ""Healing Draught"", ""flex"": 1 },
      { ""type"": ""UiButton"", ""text"": ""Buy"", ""onClick"": ""buy"", ""w"": ""80px"" } ] },
    { ""type"": ""Bar"", ""max"": 20, ""value"": 13, ""h"": ""14px"" } ] }", new UiEventRegistry().Register("buy", () => bought++));
ui.Add(shop.At(900, 450));
Step(2);
var buyBtn = (Box)shop.Children[1].Children[1];
var (bx, by, bw2, bh2) = buyBtn.AbsoluteRect();
MoveTo(bx + bw2 / 2, by + bh2 / 2); Press(); Release();
Gate.Check("JSON styled tree builds + events", shop.Width == 300 && Near(buyBtn.Width, 80) && bought == 1 && shop.Computed.Background.IsGradient,
           $"shop {shop.Width:0}px, button {buyBtn.Width:0}px, clicks {bought}");

// ═══ tweens ═════════════════════════════════════════════════════════════════
var fading = ui.Add(new Box().At(900, 600).Size(40, 40).Bg(Color.White));
Tweens.FadeIn(fading, 0.2f);
Step();
float mid = fading.Alpha;
Step(14);
int ticks = 0;
var every = Tweens.Every(0.05f, () => ticks++);
Step(12);
every.Kill();
Step(6);
Gate.Check("fade-in tween", mid > 0 && mid < 1 && Near(fading.Alpha, 1), $"{mid:0.00} → {fading.Alpha:0.00}");
Gate.Check("Tweens.Every repeats until killed", ticks >= 3 && ticks <= 4, $"{ticks} ticks in 0.2s at 0.05s");

// ═══ headless cost of a full HUD + inventory ══════════════════════════════════
var perfUi = BuildPerfScene(out var perfBag);
for (int i = 0; i < 30; i++) { perfUi.Update(new UiInput(300, 300), 1 / 60f, 1600, 900); perfUi.Render(1600, 900); }
var sw = System.Diagnostics.Stopwatch.StartNew();
long a0 = GC.GetAllocatedBytesForCurrentThread();
const int N = 300;
UiDraw.ResetStats();
for (int i = 0; i < N; i++)
{
    var hover = perfBag.CellRect(i % 8, (i / 8) % 5);
    perfUi.Update(new UiInput(hover.CenterX, hover.CenterY), 1 / 60f, 1600, 900);
    perfUi.Render(1600, 900);
}
sw.Stop();
long alloc = (GC.GetAllocatedBytesForCurrentThread() - a0) / N;
double ms = sw.Elapsed.TotalMilliseconds / N;
Gate.Info($"headless HUD+inventory: {ms:0.000} ms/frame, {alloc} B/frame, {UiDraw.Instances / N} instances, {UiDraw.DrawCalls / (double)N:0.0} batches");
Gate.Check("headless frame cost < 1 ms", ms < 1.0, $"{ms:0.000} ms (update + render, CPU)");
Gate.Check("no per-frame allocations", alloc < 64, $"{alloc} B/frame");

// ═══ part 2: pixels and real-GL cost ══════════════════════════════════════════
Gate.Blank();
Console.WriteLine("UI gate — part 2: rendered pixels (sketches/ui_game_demo.cs)");
string tmp = Path.GetTempPath();
string gatePng = Path.Combine(tmp, "ui_gate_card.png");
var gateOut = Gate.RunSketch("sketches/ui_game_demo.cs", "--shot", gatePng, "--state", "gate", "--frames", "40", "--size", "1600x900");
float k = Gate.Float(gateOut, @"UIGATE px_per_unit=([\d.]+)");
float cdLeft = Gate.Float(gateOut, @"cooldown_left=([\d.]+)");
int gateDraws = Gate.Int(gateOut, @"UIPERF .*?drawcalls=(\d+)");
var img = GateImage.Load(gatePng);
(byte R, byte G, byte B) P(float x, float y) => img[Math.Clamp((int)(x * k), 0, img.Width - 1), Math.Clamp((int)(y * k), 0, img.Height - 1)];
string Hex((byte R, byte G, byte B) c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
var bg = P(40, 40);
var gt = P(200, 104); var gm = P(200, 200); var gb = P(200, 296);
Gate.Check("linear gradient renders", gt.R > 220 && gt.B < 40 && gb.B > 220 && gb.R < 40 && gm.R > 80 && gm.R < 180 && gm.B > 80 && gm.B < 180,
           $"top {Hex(gt)} mid {Hex(gm)} bottom {Hex(gb)}");
var bw = P(353, 200); var bi = P(450, 200);
Gate.Check("border renders over fill", bw.R > 235 && bw.G > 235 && bw.B > 235 && bi.G > 140 && bi.R < 30,
           $"border {Hex(bw)}, fill {Hex(bi)}");
var rc = P(602, 102); var rm = P(700, 200); var re = P(601, 200);
Gate.Check("rounded corner is cut", Math.Abs(rc.R - bg.R) < 12 && rm.R > 240 && rm.B < 30 && re.R > 200,
           $"corner {Hex(rc)} (bg {Hex(bg)}), body {Hex(rm)}, edge {Hex(re)}");
var g15 = P(885, 200); var g60 = P(840, 200);
Gate.Check("outer glow falls off", g15.R > bg.R + 40 && g15.R > g15.G + 30 && Math.Abs(g60.R - bg.R) < 10,
           $"15px out {Hex(g15)}, 60px out {Hex(g60)}");
bool Mag((byte R, byte G, byte B) c) => c.R > 200 && c.G < 60 && c.B > 200;
bool Wht((byte R, byte G, byte B) c) => c.R > 220 && c.G > 220 && c.B > 220;
bool Cyn((byte R, byte G, byte B) c) => c.R < 60 && c.G > 200 && c.B > 200;
Gate.Check("nine-slice corners stay 20px", Mag(P(118.5f, 418.5f)) && Wht(P(122, 422)) && Mag(P(468.5f, 418.5f)) && Wht(P(472, 422))
                                        && Cyn(P(130, 405)) && Cyn(P(455, 440)) && Mag(P(381.5f, 541.5f)) && Mag(P(551.5f, 681.5f)),
           "same corner size in a 300×160 and a 120×300 box");
int textPx = CountWhite(img, 650 * k, 420 * k, 260 * k, 80 * k);
int ellPx = CountWhite(img, 650 * k, 518 * k, 225 * k, 30 * k);
int spill = CountWhite(img, 876 * k, 518 * k, 120 * k, 30 * k);
Gate.Check("text renders", textPx > 2000, $"{textPx} white px in 'GATE'");
Gate.Check("ellipsis stays inside its box", ellPx > 300 && spill == 0, $"{ellPx} px inside, {spill} past the edge");
// radial cooldown: revealed clockwise from 12 o'clock for (1 - remaining) of the turn
float frac = Math.Clamp(cdLeft / 10f, 0, 1);
float aOpen = (1 - frac) * 180f, aShut = (1 - frac) * 360f + frac * 180f;
var open = P(1060 + MathF.Sin(aOpen * MathF.PI / 180) * 46, 460 - MathF.Cos(aOpen * MathF.PI / 180) * 46);
var shut = P(1060 + MathF.Sin(aShut * MathF.PI / 180) * 46, 460 - MathF.Cos(aShut * MathF.PI / 180) * 46);
Gate.Check("radial cooldown wedge", open.R > 200 && shut.R < 130, $"{frac:P0} left: open side {Hex(open)}, covered side {Hex(shut)}");
Gate.Check("test card batches into ≤2 draws", gateDraws <= 2, $"{gateDraws} UI draw call(s)");

// drop previews: green over free cells, red over two items
foreach (var (stateName, wantGreen) in new[] { ("drag-ok", true), ("drag-bad", false) })
{
    string png = Path.Combine(tmp, $"ui_gate_{stateName}.png");
    var o = Gate.RunSketch("sketches/ui_game_demo.cs", "--shot", png, "--state", stateName, "--size", "1600x900");
    var rect = Gate.Text(o, @"UIDRAG .*rect=([\d,]+)")?.Split(',').Select(int.Parse).ToArray();
    bool dragging = Gate.Has(o, "dragging=True");
    if (rect == null) { Gate.Check($"{stateName} preview", false, "no UIDRAG line"); continue; }
    var im = GateImage.Load(png);
    int green = 0, red = 0;
    for (int y = rect[1] - 2; y < rect[1] + rect[3] + 2; y++)
        for (int x = rect[0] - 2; x < rect[0] + rect[2] + 2; x++)
        {
            if (x < 0 || y < 0 || x >= im.Width || y >= im.Height) continue;
            var c = im[x, y];
            if (c.G > 150 && c.R < 140 && c.B < 160) green++;
            if (c.R > 170 && c.G < 110 && c.B < 110) red++;
        }
    Gate.Check($"{stateName}: {(wantGreen ? "green" : "red")} footprint under ghost",
               dragging && (wantGreen ? green > 400 && red < green / 10 : red > 400 && green < red / 10),
               $"{green} green / {red} red px in the footprint");
}

// real cost of the full demo screen (HUD + inventory + tooltip + toasts + numbers over a 3D scene)
string demoPng = Path.Combine(tmp, "ui_gate_demo.png");
var demo = Gate.RunSketch("sketches/ui_game_demo.cs", "--shot", demoPng, "--perf", "--frames", "90", "--size", "1600x900");
var lines = demo.Split('\n').Where(l => l.StartsWith("UIPERF")).ToList();
var last = lines.Count > 0 ? lines[^1] : "";
int demoAlloc = Gate.Int(last, @"alloc_bytes_per_frame=(\d+)"), demoDraws = Gate.Int(last, @"drawcalls=(\d+)");
int demoInst = Gate.Int(last, @"instances=(\d+)"), demoEls = Gate.Int(last, @"elements=(\d+)");
Gate.Info($"demo: {demoEls} elements, {demoInst} shape instances");
// [webgpu wave 2] the CPU cost is measured uncapped (--bench: no vsync wait). In a vsync-paced window the main thread idles
// most of the frame and macOS clocks the core down, so wall-clock UI timings measure the clock, not the code: on WebGPU
// (whose frames leave the CPU idler than GL's driver does) the same UI code read 1.6–4.5x slower, and a fixed ALU loop
// beside it 1.5–2x slower. Uncapped both backends run at full clock (UI update 0.11 / 0.13 ms, render 0.22 / 0.30 ms).
var perfRun = Gate.RunSketch("sketches/ui_game_demo.cs", "--perf", "--bench", "240", "--size", "1600x900");
var perfLines = perfRun.Split('\n').Where(l => l.StartsWith("UIPERF")).ToList();
var perfLast = perfLines.Count > 0 ? perfLines[^1] : last;
float upd = Gate.Float(perfLast, @"update_ms=([\d.]+)"), ren = Gate.Float(perfLast, @"render_ms=([\d.]+)");
Gate.Check("full screen UI CPU < 1 ms", upd + ren < 1.0, $"update {upd:0.000} + render {ren:0.000} ms (uncapped)");
Gate.Check("full screen UI allocations", demoAlloc < 256, $"{demoAlloc} B/frame");
Gate.Check("full screen UI draw calls", demoDraws <= 12, $"{demoDraws} UI draw calls");

return Gate.Report("UI PASS — styling, text, drag & drop, tooltips, layout and widgets hold", "UI FAIL");

static bool Near(float a, float b, float eps = 0.51f) => MathF.Abs(a - b) <= eps;

static int CountWhite(GateImage im, float x, float y, float w, float h)
{
    int n = 0;
    for (int yy = (int)y; yy < (int)(y + h); yy++)
        for (int xx = (int)x; xx < (int)(x + w); xx++)
        {
            if (xx < 0 || yy < 0 || xx >= im.Width || yy >= im.Height) continue;
            var c = im[xx, yy];
            if (c.R > 200 && c.G > 200 && c.B > 200) n++;
        }
    return n;
}

static Root BuildPerfScene(out InventoryGrid bag)
{
    var r = new Root();
    r.Styles.AddCss(UiTheme.DarkFantasyCss);
    var win = r.Add(new Box().Class("panel").At(Anchor.TopRight, -20, 90).W(544), UiLayer.Panels);
    win.Add(new Box("Inventory").Class("title"));
    var tabs = win.Add(new TabView());
    var page = tabs.AddPage("Equipment", new Box().Column(10));
    tabs.AddPage("Stash", new Box());
    var doll = page.Add(new Box().H(230));
    for (int i = 0; i < 9; i++) doll.Add(new EquipmentSlot("x", 60, 60) { Placeholder = "Slot" }.At(200 + (i % 3) * 70, (i / 3) * 75));
    var stats = doll.Add(new Box().Column(4).W(150));
    for (int i = 0; i < 8; i++) { var rw = stats.Add(new Box().Row().Justify(FlexJustify.SpaceBetween)); rw.Add(new Box("Stat")); rw.Add(new Box("123")); }
    bag = page.Add(new InventoryGrid(10, 6, 48, 2));
    var rnd = new Random(1);
    for (int i = 0; i < 18; i++) bag.TryAdd(new InventoryItem("Item " + i) { Count = rnd.Next(1, 9), MaxStack = 20, StackKey = "k" + i, Rarity = (ItemRarity)rnd.Next(1, 7) });
    bag.TryAdd(new InventoryItem("Big") { W = 2, H = 3, Rarity = ItemRarity.Legendary });
    var foot = page.Add(new Box().Row(10));
    foot.Add(new Box("12,480")); foot.Add(new Box().Grow()); foot.Add(new UiButton("Sort")); foot.Add(new UiButton("Salvage", true));
    r.Add(new CompassStrip(440, 40).At(Anchor.TopCenter, -292, 10)).AddMarker("Gate", 30, Color.Red);
    var boss = r.Add(new ResourceBar(500, 18) { Max = 100, Segments = 4, TextMode = BarText.Percent }.At(Anchor.TopCenter, -292, 70));
    boss.Set(40);
    var unit = r.Add(new Box().Column(6).At(Anchor.BottomLeft, 20, -20).Class("panel"));
    unit.Add(new Box("Aldric").Class("title"));
    unit.Add(new ResourceBar(250, 24) { Max = 1840, Label = "HP" }).Set(900);
    unit.Add(new ResourceBar(250, 15) { Max = 620 }).Set(400);
    var buffs = unit.Add(new Box().Row(5));
    for (int i = 0; i < 4; i++) { var s = buffs.Add(new SkillSlot(null, null, 30) { Small = true }); s.Trigger(10); }
    var bar = r.Add(new Box().Row(6).At(Anchor.BottomCenter, -232, -20).Class("panel"));
    for (int i = 0; i < 6; i++) { var s = bar.Add(new SkillSlot(null, (i + 1).ToString(), 54)); s.Trigger(5 + i); }
    var fx = r.Add(new FloatingNumbers());
    for (int i = 0; i < 6; i++) fx.SpawnAt(200 + i * 40, 300, (100 + i * 37).ToString(), Color.White, life: 1000);
    var toasts = r.Add(new ToastQueue()).At(Anchor.TopLeft, 20, 150);
    toasts.Show("Legendary Item Found", "Ashbringer dropped", ToastKind.Loot, duration: 1000);
    toasts.Show("Quest Updated", "Silence the Warden", ToastKind.Info, duration: 1000);
    r.Add(new KillFeed().At(20, 16)).Add("Aldric", "Bone Archer");
    return r;
}
