#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-fonts] Outline text at the exact device size: the lines of tools/baselines/text_exact/lines.json (MALLEUS's fonts,
// sizes, weights, letter-spacing and colours, light on dark and dark on parchment) in the same boxes as the Chrome reference page
// that made the reference crops (tools/baselines/text_exact/*_dprN.png): padding 4px 6px, line-height normal, the TTFs declared by
// CSS @font-face. tools/check_text_exact.cs crops each box from the shot and compares it with Chrome's.
//
//   dotnet run sketches/text_exact_demo.cs -- --offscreen --size 900x1400 --dpr 2 --shot /tmp/text_exact.png --nostats --frames 30
//
// Prints TEXTGATE lines (each box's rect in UI px).
using System.Globalization;
using System.Text.Json;
using BdvEngine;
using BdvEngine.Gui;

var ui = new Root { ScaleMode = CanvasScaleMode.ConstantPixelSize };
var inv = CultureInfo.InvariantCulture;
string dir = "tools/baselines/text_exact";
const string F = "src/Examples/Malleus/assets/fonts/";
int frames = 0;
var boxes = new List<Box>();

Sketch.Run(
    title: "BdvEngine — exact-size outline text",
    width: 900, height: 1400,
    setup: w =>
    {
        // calibration hooks: CoreText's smoothing dilation and Skia's fake-bold amount (defaults: the engine's)
        if (float.TryParse(Environment.GetEnvironmentVariable("BDV_TEXT_SMOOTHING"), NumberStyles.Float, inv, out var sm)) GlyphCache.SmoothingScale = sm;
        if (float.TryParse(Environment.GetEnvironmentVariable("BDV_FAKE_BOLD"), NumberStyles.Float, inv, out var fb)) GlyphCache.FakeBoldScale = fb;
        w.Camera.Orthographic();
        w.Environment.Sky = new System.Numerics.Vector3(0.533f, 0.533f, 0.533f);
        ui.Styles.Standard = true; ui.Styles.CssBorders = true;
        ui.Styles.AddCss($@"
@font-face {{ font-family: 'UnifrakturMaguntia'; src: url({F}unifrakturmaguntia/UnifrakturMaguntia-Book.ttf); font-weight: 400; }}
@font-face {{ font-family: 'IM Fell English'; src: url({F}imfellenglish/IMFellEnglish-Regular.ttf); font-weight: 400; font-style: normal; }}
@font-face {{ font-family: 'IM Fell English'; src: url({F}imfellenglish/IMFellEnglish-Italic.ttf); font-weight: 400; font-style: italic; }}
@font-face {{ font-family: 'IM Fell English SC'; src: url({F}imfellenglishsc/IMFellEnglishSC-Regular.ttf); font-weight: 400; }}
@font-face {{ font-family: 'Cinzel'; src: url({F}cinzel/Cinzel-Regular.ttf); font-weight: 400; }}
@font-face {{ font-family: 'Cinzel'; src: url({F}cinzel/Cinzel-SemiBold.ttf); font-weight: 600; }}
@font-face {{ font-family: 'Cinzel'; src: url({F}cinzel/Cinzel-Bold.ttf); font-weight: 700; }}
@font-face {{ font-family: 'Uncial Antiqua'; src: url({F}uncialantiqua/UncialAntiqua-Regular.ttf); font-weight: 400; }}
.b {{ position: absolute; left: 0; box-sizing: border-box; padding: 4px 6px; line-height: normal; white-space: nowrap; overflow: hidden; }}
");
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "lines.json")));
        int y = 0;
        foreach (var l in doc.RootElement.EnumerateArray())
        {
            float size = l.GetProperty("size").GetSingle();
            int h = (int)Math.Ceiling(size * 1.6) + 8;   // (double, as the reference page's JS)
            string css = $"top: {y}px; width: {l.GetProperty("w").GetInt32()}px; height: {h}px; font-family: '{l.GetProperty("family").GetString()}'; " +
                         $"font-size: {size.ToString(inv)}px; font-weight: {l.GetProperty("weight").GetInt32()}; font-style: {(l.GetProperty("italic").GetBoolean() ? "italic" : "normal")}; " +
                         $"letter-spacing: {l.GetProperty("ls").GetSingle().ToString(inv)}px; color: {l.GetProperty("fg").GetString()}; background: {l.GetProperty("bg").GetString()}";
            boxes.Add(ui.Add(new Box(l.GetProperty("text").GetString()!) { Classes = "b", Name = l.GetProperty("name").GetString()! }.Css(css)));
            y += h + 10;
        }
    },
    update: (w, dt) =>
    {
        ui.Update(w, dt);
        if (++frames == 5)
            foreach (var b in boxes)
                {
                    var (x, yy, ww, hh) = b.AbsoluteRect();
                    Console.WriteLine($"TEXTGATE box {b.Name} rect={x.ToString("0.##", inv)},{yy.ToString("0.##", inv)},{ww.ToString("0.##", inv)},{hh.ToString("0.##", inv)}");
                }
    },
    hud: w => ui.Render(w));
