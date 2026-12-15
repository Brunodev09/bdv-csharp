#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Font atlases as first-class fonts: pre-rendered multi-size web-font atlases, BMFont / msdf-atlas-gen
// files baked from an installed TTF and loaded back, an SDF atlas with outline + glow, a pixel font at
// whole multiples, the classic Label path (Font.FromFace) and rich text mixing atlas + TTF faces.
//
//   dotnet run sketches/font_atlas_demo.cs -- --shot shots/font_atlas_demo.png --size 1280x720 --nostats
//
// Prints FONTGATE lines (measurements + where things were drawn) for tools/check_fonts.cs.
using BdvEngine;
using BdvEngine.Gui;
using System.Globalization;

var ui = new Root();
string tmp = Path.Combine(Path.GetTempPath(), "bdv_font_atlas_demo");
string nr = "src/Examples/NovaRoma/assets/ui_fonts";
Label? classic = null;

Sketch.Run(
    title: "BdvEngine — font atlases",
    width: 1280, height: 720,
    setup: w =>
    {
        w.Camera.Orthographic();
        w.Environment.Sky = new System.Numerics.Vector3(0.09f, 0.085f, 0.08f);
        var inv = CultureInfo.InvariantCulture;

        // 1. the Nova Roma Chrome export: 19 sizes per face, em advances + kerning, coverage bitmaps
        bool haveNr = File.Exists(Path.Combine(nr, "b6.json"));
        if (haveNr)
        {
            foreach (var id in new[] { "b6", "b6i", "b7", "b7i" }) Fonts.LoadAtlas("Cormorant", Path.Combine(nr, id + ".json"));
            foreach (var id in new[] { "h6", "h7", "h9" }) Fonts.LoadAtlas("Cinzel", Path.Combine(nr, id + ".json"));
        }

        // 2. bake an installed TTF to BMFont + msdf-atlas-gen JSON, then load the files back
        var ttf = Fonts.Get("Georgia");
        var baked = FontAtlasBaker.Bake("georgia-baked", ttf, new[] { 14f, 20f, 32f }, register: false);
        var fnts = FontAtlasBaker.Save(baked, tmp, "font_georgia");
        foreach (var f in fnts) Fonts.LoadAtlas("Georgia BM", f);
        var sdf = FontAtlasBaker.Bake("georgia-sdf", ttf, new[] { 40f }, encoding: GlyphEncoding.Sdf, sdfPadding: 6, register: false);
        var sdfFiles = FontAtlasBaker.Save(sdf, tmp, "font_georgia_sdf", AtlasFileFormat.MsdfAtlasGenJson);
        Fonts.LoadAtlas("Georgia SDF", sdfFiles[0]);

        // 3. a pixel font from glyph bitmaps (5×7), written to BMFont and loaded back as a pixel font
        var px = FontAtlasBaker.FromBitmaps("px-src", 7, Font5x7(), spacing: 1, spaceAdvance: 3, register: false);
        var pxFiles = FontAtlasBaker.Save(px, tmp, "font_px");
        Fonts.LoadAtlas("pixel", pxFiles[0], new AtlasLoadOptions { Pixel = true, SystemFallbacks = false });
        ((AtlasFontFace)Fonts.Get("pixel")).MissingAdvanceEm = 4f / 7f;

        ui.Styles.AddCss(@"
            .col { layout: column; gap: 6px; padding: 14px; background: #1c1916; border: 1px solid #4a3c2a; border-radius: 4px; }
            .h { font-family: Cinzel; font-weight: 700; color: #e9c77e; letter-spacing: 2px; font-size: 20px; }
            .b { font-family: Cormorant; font-weight: 600; color: #efe3cc; }
            .tag { font-size: 11px; color: #8a7a62; font-family: Georgia; }
        ");
        var root = ui.Add(new Box().Row(14).At(16, 16));
        // column 1: Nova Roma atlases at many sizes (each picks its nearest pre-rendered size)
        var c1 = root.Add(new Box().Class("col").W(400));
        c1.Add(new Box("Nova Roma atlases").Class("tag"));
        c1.Add(new Box("Roma Resurgit").Class("h").Css("font-size: 28px; font-weight: 900"));
        foreach (var size in new[] { 11f, 14f, 17f, 22f, 30f })
            c1.Add(new Box($"{size}px — Ave, Caesar! AV To Ty kerning").Class("b").Css($"font-size: {size.ToString(inv)}px"));
        c1.Add(new Box("Italic 700: veni, vidi, vici").Class("b").Css("font-size: 20px; font-weight: 700; font-style: italic"));
        c1.Add(new Box("Rich: <c=#ff9a5a>fire</c> in <b>bold</b> and <font=Georgia>Georgia TTF</font>").Class("b").Css("font-size: 18px").Rich());
        // column 2: baked BMFont, SDF with outline + glow
        var c2 = root.Add(new Box().Class("col").W(380));
        c2.Add(new Box("BMFont baked from Georgia (3 sizes)").Class("tag"));
        foreach (var size in new[] { 14f, 20f, 32f })
            c2.Add(new Box($"{size}px Waterfall AVAWAY").Css($"font-family: 'Georgia BM'; font-size: {size.ToString(inv)}px; color: #f4ead6"));
        c2.Add(new Box("msdf-atlas-gen JSON (sdf)").Class("tag"));
        c2.Add(new Box("SDF Outline").Css("font-family: 'Georgia SDF'; font-size: 44px; color: #ffd890; -webkit-text-stroke: 2px #3a1a08"));
        c2.Add(new Box("SDF Glow 72").Css("font-family: 'Georgia SDF'; font-size: 30px; color: #fff; text-shadow: 0 0 6px #ff8030, 0 0 0 #000"));
        // column 3: pixel font at whole multiples
        var c3 = root.Add(new Box().Class("col").W(400));
        c3.Add(new Box("pixel font (1-bit, nearest, snapped)").Class("tag"));
        c3.Add(new Box("PIXEL X2 0123 HP 45/60").Css("font-family: pixel; font-size: 14px; color: #9fe870").Named("px2"));
        c3.Add(new Box("PIXEL X3 GOLD 1,250").Css("font-family: pixel; font-size: 21px; color: #ffd040").Named("px3"));
        c3.Add(new Box("x4 outline").Css("font-family: pixel; font-size: 28px; color: #fff; -webkit-text-stroke: 4px #000"));
        c3.Add(new Box("x2.5 snaps to x2/x3").Css("font-family: pixel; font-size: 17.5px; color: #c8b8ff"));

        // classic Label through Font.FromFace (SpriteBatcher path)
        if (haveNr)
        {
            var f = Font.FromFace(Fonts.Get("Cormorant", 600), 22);
            classic = ui.Add(new Label(20, 650, "Classic Label (SpriteBatcher) from an atlas face").WithFont(f).WithScale(1f).WithColor(new Color(240, 220, 180)).NoAutoFit());
        }

        // measurements for the gate
        var ts = new TextStyle { Font = Fonts.Get("Cormorant", 600), Size = 30 };
        float wAV = TextLayout.Measure("AV", ts).W, wA = TextLayout.Measure("A", ts).W, wV = TextLayout.Measure("V", ts).W;
        var cf = Fonts.Get("Cormorant", 600) as AtlasFontFace;
        Console.WriteLine($"FONTGATE nr={(haveNr ? 1 : 0)} sizes={cf?.Sizes.Count ?? 0} kernpairs={cf?.KerningPairs ?? 0} " +
                          $"av_kern_px={(wAV - wA - wV).ToString("0.000", inv)} kern_em={(cf?.KerningEm('A', 'V') ?? 0).ToString("0.0000", inv)}");
        var bm = Fonts.Get("Georgia BM") as AtlasFontFace;
        var tsT = new TextStyle { Font = ttf, Size = 32 };
        var tsB = new TextStyle { Font = bm, Size = 32 };
        Console.WriteLine($"FONTGATE bm_sizes={bm?.Sizes.Count ?? 0} bm_kern={bm?.KerningPairs ?? 0} " +
                          $"ttf_w={TextLayout.Measure("Waterfall AVAWAY", tsT).W.ToString("0.00", inv)} bm_w={TextLayout.Measure("Waterfall AVAWAY", tsB).W.ToString("0.00", inv)}");
        var sdfFace = Fonts.Get("Georgia SDF");
        Console.WriteLine($"FONTGATE sdf_enc={sdfFace.Encoding} px_pixel={(Fonts.Get("pixel").IsPixelFont ? 1 : 0)} files={fnts.Count + sdfFiles.Count + pxFiles.Count}");
    },
    update: (w, dt) =>
    {
        ui.Update(w, dt);
        if (ui.Context.Frame == 3)
        {
            ui.Layout();
            foreach (var e in ui.Layer(UiLayer.HUD).Children) Dump(e);
        }
    },
    hud: w => ui.Render(w));

void Dump(Element e)
{
    if (e is Box b && b.Name != null)
    {
        var (x, y, ww, h) = b.AbsoluteRect();
        Console.WriteLine($"FONTGATE box {b.Name} rect={x:0},{y:0},{ww:0},{h:0} scale={ui.CurrentScale:0.###}");
    }
    foreach (var c in e.Children) Dump(c);
}

static Dictionary<string, string[]> Font5x7()
{
    var d = new Dictionary<string, string>
    {
        ["0"] = ".###. #...# #..## #.#.# ##..# #...# .###.", ["1"] = "..#.. .##.. ..#.. ..#.. ..#.. ..#.. .###.",
        ["2"] = ".###. #...# ....# ...#. ..#.. .#... #####", ["3"] = "####. ....# ....# .###. ....# ....# ####.",
        ["4"] = "...#. ..##. .#.#. #..#. ##### ...#. ...#.", ["5"] = "##### #.... ####. ....# ....# #...# .###.",
        ["6"] = "..##. .#... #.... ####. #...# #...# .###.", ["7"] = "##### ....# ...#. ..#.. .#... .#... .#...",
        ["8"] = ".###. #...# #...# .###. #...# #...# .###.", ["9"] = ".###. #...# #...# .#### ....# ...#. .##..",
        ["A"] = ".###. #...# #...# ##### #...# #...# #...#", ["B"] = "####. #...# #...# ####. #...# #...# ####.",
        ["C"] = ".###. #...# #.... #.... #.... #...# .###.", ["D"] = "###.. #..#. #...# #...# #...# #..#. ###..",
        ["E"] = "##### #.... #.... ####. #.... #.... #####", ["F"] = "##### #.... #.... ####. #.... #.... #....",
        ["G"] = ".###. #...# #.... #.### #...# #...# .####", ["H"] = "#...# #...# #...# ##### #...# #...# #...#",
        ["I"] = "### .#. .#. .#. .#. .#. ###", ["J"] = "..### ...#. ...#. ...#. ...#. #..#. .##..",
        ["K"] = "#...# #..#. #.#.. ##... #.#.. #..#. #...#", ["L"] = "#.... #.... #.... #.... #.... #.... #####",
        ["M"] = "#...# ##.## #.#.# #.#.# #...# #...# #...#", ["N"] = "#...# #...# ##..# #.#.# #..## #...# #...#",
        ["O"] = ".###. #...# #...# #...# #...# #...# .###.", ["P"] = "####. #...# #...# ####. #.... #.... #....",
        ["R"] = "####. #...# #...# ####. #.#.. #..#. #...#", ["S"] = ".#### #.... #.... .###. ....# ....# ####.",
        ["T"] = "##### ..#.. ..#.. ..#.. ..#.. ..#.. ..#..", ["U"] = "#...# #...# #...# #...# #...# #...# .###.",
        ["X"] = "#...# #...# .#.#. ..#.. .#.#. #...# #...#", ["/"] = "....# ...#. ...#. ..#.. .#... .#... #....",
        [","] = ".. .. .. .. .. .# #.", ["."] = ". . . . . # #",
    };
    return d.ToDictionary(kv => kv.Key, kv => kv.Value.Split(' '));
}
