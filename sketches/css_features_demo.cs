#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// CSS features of the styled-UI toolkit: selectors (compound, descendant, child, siblings,
// structural and interactive pseudo-classes on any compound, :not), the cascade (specificity,
// source order, !important), inheritance with inherit / initial, auto margins, z-index stacking,
// an inline formatting context (inline-block + inline text runs that wrap together), stylable /
// overlay scrollbars and Root.Layout().
//
//   dotnet run sketches/css_features_demo.cs -- --shot shots/css_features_demo.png --size 1280x720 --nostats
//   --scroll-at N   scroll the overlay list at frame N (the capture frame decides whether it shows)
//
// Prints CSSGATE lines (scale, rects) for tools/check_css.cs.
using BdvEngine;
using BdvEngine.Gui;
using System.Globalization;

var cli = Environment.GetCommandLineArgs();
int scrollAt = int.TryParse(Arg("--scroll-at"), out var sa) ? sa : 10;
var ui = new Root();
Box list = null!, hoverRow = null!;
int frame = 0;

Sketch.Run(
    title: "BdvEngine — CSS features",
    width: 1280, height: 720,
    setup: w =>
    {
        w.Camera.Orthographic();
        w.Environment.Sky = new System.Numerics.Vector3(0.08f, 0.08f, 0.09f);
        ui.Styles.Standard = true;   // CSS cascade + flex-shrink defaults
        ui.Styles.AddCss(@"
            * { font-family: 'Avenir Next'; }
            .card { layout: column; gap: 8px; padding: 12px; background: #1b1c22; border: 1px solid #3a3d4a; border-radius: 6px; color: #d8dbe6; font-size: 13px; }
            .card > .h { font-size: 15px; font-weight: 700; color: #ffd27a; }
            .sq { position: absolute; width: 100px; height: 100px; border: 2px solid #000; }
            .r { background: #e04040; z-index: 1; } .g { background: #40d060; z-index: 3; } .b { background: #4070f0; }
            .y { background: #f0d020; z-index: 5; } .k { background: #707070; }
            .neg { background: #a050e0; z-index: -1; }
            .ctx { background: #2a6aa0; z-index: 0; }

            /* inline formatting context */
            .flow { width: 330px; line-height: 1.4; font-size: 15px; color: #e8e8e8; background: #24262e; padding: 6px; }
            .chip { display: inline-block; width: 48px; height: 26px; background: #c07a30; margin: 2px; }
            .chip.tall { height: 44px; background: #3fa0a0; }
            .chip.mid { vertical-align: middle; background: #a040a0; }
            .chip.top { vertical-align: top; background: #4060c0; }
            .em { display: inline; color: #ffcf60; }
            .em.hl { background: #5a3a10; }

            /* auto margins */
            .rowbox { layout: row; width: 300px; height: 36px; background: #2c2e38; align-items: center; }
            .pill { width: 60px; height: 24px; background: #58a0ff; }
            .push { margin-left: auto; background: #ff8a58; }
            .colbox { layout: column; width: 300px; height: 70px; background: #2c2e38; }
            .center { width: 120px; height: 24px; margin: 0 auto; background: #b0e070; }
            .vcenter { margin: auto 0; }

            /* selectors */
            .list { layout: column; width: 220px; }
            .list > .row { padding: 3px 6px; color: #c8c8d0; height: 22px; }
            .list > .row:nth-child(odd) { background: #2b2d37; }
            .list > .row:nth-child(even) { background: #23252d; }
            .row + .row { border-width: 0; }
            .row:first-child { color: #ffffff; font-weight: 700; }
            .row:last-child { color: #ff9090; }
            .row:not(.dim) .tag { color: #7fd0ff; }
            .row.dim { color: #686870 !important; }
            .row ~ .end { background: #503020; }
            .list:hover .row.hot { background: #3c5a2a; }
            .tag { display: inline; }
            .inh { layout: column; border: 2px solid #ffd27a; color: #ffd27a; }
            .inh > .kid { border: 2px solid; border-color: inherit; color: initial; padding: 2px; }

            /* scrollbars */
            .scroller { overflow-y: auto; width: 200px; height: 160px; background: #20222a; layout: column; gap: 4px; padding: 6px;
                        -ui-scrollbar: overlay; -ui-scrollbar-fade: 1s; scrollbar-width: 6px; scrollbar-color: #ffcc33 #ffffff22; }
            .item { height: 30px; background: #30333f; flex-shrink: 0; }
            .classic { overflow-y: auto; width: 200px; height: 160px; background: #20222a; layout: column; gap: 4px; padding: 6px; }
        ");

        // z-index (absolute squares overlapping)
        var zc = ui.Add(new Box().Class("card").At(20, 20).Size(360, 300).Named("zcard"));
        zc.Add(new Box("z-index: stacking + hit order").Class("h"));
        var area = zc.Add(new Box().H(240));
        area.Add(new Box().Class("sq r").At(10, 10).Named("zr"));
        area.Add(new Box().Class("sq g").At(50, 50).Named("zg"));
        area.Add(new Box().Class("sq b").At(90, 90).Named("zb"));                 // no z: under r and g
        var p1 = area.Add(new Box().At(200, 10).Size(120, 120));
        p1.Add(new Box().Class("sq y").At(0, 0).Named("zy"));                     // hoisted out of p1
        area.Add(new Box().Class("sq k").At(220, 30).Named("zk"));                // later sibling, no z
        var ctxBox = area.Add(new Box().Class("ctx").At(200, 150).Size(120, 80).Named("zctx"));
        ctxBox.Add(new Box().Class("neg").At(10, 10).Size(60, 40).Named("zneg"));   // under ctx's children, over its bg
        ctxBox.Add(new Box().At(40, 20).Size(60, 40).Bg(new Color(240, 240, 240)).Named("zfront"));

        // inline flow
        var fc = ui.Add(new Box().Class("card").At(20, 340).W(360).Named("flowcard"));
        fc.Add(new Box("Inline formatting context").Class("h"));
        var flow = fc.Add(new Box().Class("flow").Named("flow"));
        flow.Add(new Box("Gold ").Class("em"));
        flow.Add(new Box().Class("chip").Named("c1"));
        flow.Add(new Box("coins and a long run of text that wraps across lines with its neighbours ").Class("em hl").Named("run"));
        flow.Add(new Box().Class("chip tall").Named("c2"));
        flow.Add(new Box().Class("chip mid").Named("c3"));
        flow.Add(new Box().Class("chip top").Named("c4"));
        flow.Add(new Box(" baseline / middle / top.").Class("em").Named("tail"));

        // auto margins
        var mc = ui.Add(new Box().Class("card").At(400, 20).W(330).Named("margincard"));
        mc.Add(new Box("margin: auto").Class("h"));
        var rb = mc.Add(new Box().Class("rowbox"));
        rb.Add(new Box().Class("pill"));
        rb.Add(new Box().Class("pill push").Named("push"));
        var cb = mc.Add(new Box().Class("colbox"));
        cb.Add(new Box().Class("center").Named("hcenter"));
        var rb2 = mc.Add(new Box().Class("rowbox").H(60));
        rb2.Add(new Box().Class("pill vcenter").Css("margin: auto").Named("bothauto"));

        // selectors, cascade, inheritance
        var sc = ui.Add(new Box().Class("card").At(400, 250).W(330).Named("selcard"));
        sc.Add(new Box("selectors · cascade · inherit").Class("h"));
        list = sc.Add(new Box().Class("list").Named("list"));
        string[] names = { "First row", "Second", "Third (dim)", "Fourth hot", "Fifth", "End" };
        for (int i = 0; i < names.Length; i++)
        {
            var r = list.Add(new Box().Class("row" + (i == 2 ? " dim" : "") + (i == 3 ? " hot" : "") + (i == 5 ? " end" : "")).Named("row" + i));
            r.Add(new Box(names[i]).Class("tag").Named("tag" + i));
            if (i == 3) hoverRow = r;
        }
        var inh = sc.Add(new Box().Class("inh").Pad(4).Named("inh"));
        inh.Add(new Box("border-color: inherit; color: initial").Class("kid").Named("kid"));

        // scrollbars: overlay (fades) vs classic (always while overflowing)
        var sb = ui.Add(new Box().Class("card").At(750, 20).W(470).Named("sbcard"));
        sb.Add(new Box("scrollbars: overlay (fades) · classic").Class("h"));
        var sbr = sb.Add(new Box().Row(12));
        var ov = sbr.Add(new Box().Class("scroller").Named("overlay"));
        var cl = sbr.Add(new Box().Class("classic").Named("classicsb"));
        for (int i = 0; i < 12; i++) { ov.Add(new Box($"item {i}").Class("item")); cl.Add(new Box($"item {i}").Class("item")); }

        // positions are valid before the first update
        ui.Layout(1280, 720);
        var (px0, py0, _, _) = ui.Layer(UiLayer.HUD).Children[0].AbsoluteRect();
        var push = Find(ui, "push")!;
        Console.WriteLine(F($"CSSGATE prelayout zcard={px0:0},{py0:0} push_x={push.AbsoluteRect().X:0}"));
    },
    update: (w, dt) =>
    {
        frame++;
        ui.HoverOverride = frame >= 3 ? list : null;   // :hover on the list → .list:hover .row.hot
        if (frame == scrollAt) { (Find(ui, "overlay") as Box)!.ScrollBy(90); (Find(ui, "classicsb") as Box)!.ScrollBy(90); }
        ui.Update(w, dt);
        if (frame == 4) Dump();
    },
    hud: w => ui.Render(w));

void Dump()
{
    float scale = Gfx.WindowWidth > 0 ? Gfx.FramebufferWidth / (float)Gfx.WindowWidth : 1;
    Console.WriteLine(F($"CSSGATE scale={scale:0.###} window={Gfx.WindowWidth}x{Gfx.WindowHeight} fb={Gfx.FramebufferWidth}x{Gfx.FramebufferHeight} offscreen={(Gfx.IsOffscreen ? 1 : 0)}"));
    foreach (var e in ui.Layer(UiLayer.HUD).Children) DumpTree(e);
}

void DumpTree(Element e)
{
    if (e is Box b && b.Name != null)
    {
        var (x, y, ww, h) = b.AbsoluteRect();
        Console.WriteLine(F($"CSSGATE box {b.Name} rect={x:0.#},{y:0.#},{ww:0.#},{h:0.#} color={UiColor.ToHex(b.Computed.Color)} bg={UiColor.ToHex(b.Computed.Background.A)} z={b.Computed.ZIndex?.ToString() ?? "auto"}"));
    }
    foreach (var c in e.Children) DumpTree(c);
}

static Element? Find(Element root, string name)
{
    if (root.Name == name) return root;
    foreach (var c in root.Children) if (Find(c, name) is { } f) return f;
    return null;
}

static string F(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
string? Arg(string flag) { for (int i = 0; i < cli.Length - 1; i++) if (cli[i] == flag) return cli[i + 1]; return null; }
