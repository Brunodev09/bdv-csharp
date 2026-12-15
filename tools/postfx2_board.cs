#:project GateKit/GateKit.csproj
// [wyrdmark-post] Comparison board: WYRDMARK in Chrome (a 2-column grid of 800×450 tiles, e.g. shots/polish-sky/survey_biomes.jpg)
// next to the native renders of the same biome / hour / weather, one row per tile.
//
//   dotnet run tools/postfx2_board.cs -- <chrome grid.jpg> <out.png> <native tile 1.png> … <native tile N.png>
//   (tiles in the grid's reading order: left to right, top to bottom; captions from the native file names)
using GateKit;

//   dotnet run tools/postfx2_board.cs -- --pair <out.png> <chrome 1> <native 1> [<chrome 2> <native 2> …]
//   (whole Chrome frames next to the native renders of the same biome / hour, one row per pair, both at 800 px wide)
var a = args;
var rows = new List<GateImage>();
if (a.Length >= 4 && a[0] == "--pair")
{
    for (int i = 2; i + 1 < a.Length; i += 2)
    {
        var c = GateImage.Load(a[i]); var n = GateImage.Load(a[i + 1]);
        rows.Add(GateImage.SideBySide(new[] { c.Downscale(Math.Max(1, c.Width / 800)), n.Downscale(Math.Max(1, n.Width / 800)) },
            new[] { "CHROME " + Path.GetFileNameWithoutExtension(a[i]), "NATIVE RIG (exported veg, placeholder ground) " + Path.GetFileNameWithoutExtension(a[i + 1]) }));
    }
    return Save(rows, a[1]);
}
if (a.Length < 3) { Console.Error.WriteLine("usage: postfx2_board <chrome grid> <out> <native…> | --pair <out> <chrome> <native> …"); return 2; }
var grid = GateImage.Load(a[0]);
int tw = 800, th = 450, cols = Math.Max(1, grid.Width / tw);
for (int i = 2; i < a.Length; i++)
{
    int k = i - 2, cx = k % cols, cy = k / cols;
    if ((cy + 1) * th > grid.Height) break;
    var chrome = grid.Crop(cx * tw / (float)grid.Width, cy * th / (float)grid.Height, (cx + 1) * tw / (float)grid.Width, (cy + 1) * th / (float)grid.Height);
    var native = GateImage.Load(a[i]);
    string name = Path.GetFileNameWithoutExtension(a[i]);
    rows.Add(GateImage.SideBySide(new[] { chrome.Downscale(2), native.Downscale(2) }, new[] { "CHROME " + name, "NATIVE RIG " + name }));
}
return Save(rows, a[1]);

static int Save(List<GateImage> rows, string path)
{
    int w = rows.Max(r => r.Width), h = rows.Sum(r => r.Height + 4);
    var rgb = new byte[w * h * 3];
    int y0 = 0;
    foreach (var r in rows)
    {
        for (int y = 0; y < r.Height; y++) for (int x = 0; x < r.Width; x++)
        {
            var p = r[x, y]; int o = ((y0 + y) * w + x) * 3;
            rgb[o] = p.R; rgb[o + 1] = p.G; rgb[o + 2] = p.B;
        }
        y0 += r.Height + 4;
    }
    GateImage.FromRgb(w, h, rgb).SavePng(path);
    Console.WriteLine($"board {w}x{h} → {path}");
    return 0;
}
