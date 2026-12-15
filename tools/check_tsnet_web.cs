#:project GateKit/GateKit.csproj
// tsnet web gate: TypeScript web games, compiled whole by tsnet, run in the engine's web host like in Chrome.
//
//   dotnet run tools/check_tsnet_web.cs                  (from the repo root; needs Node ≥ 22 on PATH)
//   dotnet run tools/check_tsnet_web.cs -- --quick       (part 1 + Netherreign menu / quick start only)
//   dotnet run tools/check_tsnet_web.cs -- --parts 7,8   (only those parts; combines with --quick)
//   dotnet run tools/check_tsnet_web.cs -- --parts 10 --flows dive-or-die,cult-lamb   (part 10: only those games' flows)
//
// Part 1 — fixture tools/tsnet/tests/web/assets through `tools/tsnet/tsnet run` (compile + web host, headless): Vite's
//          non-script imports — stylesheets injected in ES-module order, JSON modules (one shared object), ?raw, ?url,
//          image URLs from src/ and public/, dynamic import() evaluated in a later task, import.meta.env.
// Part 2 — Netherreign (the unmodified TS original: index.html + src/, 319 modules) compiled with 0 errors and booted
//          headless with the deterministic protocol of tools/tsnet/web/chrome_shots.mjs (--vt: seeded Math.random and
//          three uuids, virtual clock, paused game clock). The title menu and the ?quick=1&seed=7 start must reach
//          Chrome's checkpoints exactly (Math.random call counts, the sim digest, world counts), and the screenshots must
//          be close to the stored Chrome references (tools/baselines/tsnet/netherreign_*_chrome.png, half resolution).
//          Without --quick also: 600 calm frames, and 6 / 16 game hours stepped (day, night) — checkpoints only.
//          Skipped when the Netherreign sources are absent (NETHERREIGN_DIR, default ~/Desktop/Work/bdv-architect/netherreign).
// Part 3 — Darker Below (243 modules: three + EffectComposer/UnrealBloom/ShaderPass/OutputPass, SVG-heavy DOM UI, dynamic
//          imports) under the same protocol (tools/tsnet/web/chrome_page.mjs on the Chrome side): the title menu over the
//          3D lobby (Math.random counts, screenshot) and, without --quick, ?quick=crypts (the generated dungeon's random
//          count when the raid starts, screenshot). DARKER_BELOW_DIR overrides the location.
// Part 4 — Delvehold (237 modules; 4 TypeScript errors in its source, compiled through like Vite): the title menu,
//          ?quick=1&seed=1234 (Math.random counts, screenshot) and, without --quick, an expedition into a generated dungeon
//          (dbg.expedition after 60 frames, 900 frames of play). DELVEHOLD_DIR overrides the location.
// Part 5 — Rocket Shop (268 modules: GTAOPass / OutlinePass / an ink pass on an MSAA + depth-texture target, SVG-heavy DOM UI,
//          a Proxy, getters in `any` literals, a class extending Pass): the title, ?quick=1 (the street), and without --quick the campervan
//          interior, a machine on the bench (GTAO + outline + bloom) and the job flow. ROCKET_SHOP_DIR overrides the location.
// Part 6 — Pummel Quest (220 modules: Canvas2D pixel art only, DOM input, Web Audio synthesis, import.meta.glob content):
//          the title, ?quick=1&bot=1&seed=7, the shop, and without --quick a boss fight, death → results and the audio
//          engine's offline analysis vs Chrome's. PUMMEL_QUEST_DIR overrides the location.
// Part 7 — Fold of the Lamb (three.js cards with alpha-to-coverage on an MSAA composer target, painted canvases, DOM menus
//          with backdrop-filter, a synth worker): PLAYED with scripted input (`--vt "…;input=…"` = chrome_page.mjs --input,
//          start=ready, virtual audio clock, virtual timers): title → New Game → slot → difficulty by mouse clicks, the intro,
//          the base (walk, Tab, Esc, B), a combat room (walk, attacks, roll, heavy), the door room (walk + interact) and
//          the Lurgo fight. Each row checks the game state the input produced (player / boss positions, open screens, damage)
//          against Chrome's, the Math.random count and the screenshot. CULT_LAMB_DIR overrides the location.
// Part 8 — Dive or Die (2D side view on three.js, DOM camp and HUD, WebAudio synthesis): the camp (keys + a building opened
//          by a click), camp → Dive (clicks) → the dive HUD, a dive (swim, dash, lantern, tools, inventory), holding Space at
//          the exit → the diving report, and the test tank. At dpr 2 (a Retina window): the page sees devicePixelRatio 2
//          from its first script on, and the dive's render CPU stays small. DIVE_OR_DIE_DIR overrides the location.
//          (The audio hooks of both games run on a virtual AudioContext clock; their boot takes ~13–17 frames longer in
//          Chrome before window.__ready, which shifts the absolute audio time — music on a beat grid, the synth worker of
//          Fold of the Lamb — so some rows allow a small Math.random difference: the gameplay probes must be equal.)
// Part 9 — graceful engine gaps (docs/TSNET.md §12): the fixture tools/tsnet/tests/web/gaps uses web APIs / built-ins the
//          engine lacks (navigator.vibrate, navigator.webdriver, window.speechSynthesis, a number as a canvas colour, a
//          built-in method no runtime has): it compiles with 0 errors and 8 gap warnings at their file:line:col, runs (the
//          missing method throws JS's TypeError only when called; reads give undefined), the run-time report lists each site
//          once with its hit count and outcome (plus the uncaught error and console.error / warn), and --strict refuses it.
//          Every game the other parts ran must show 0 gaps at compile time and 0 gap sites hit at run time.
// Part 10 — failure and transition flows ("flows"): each game played natively through what follows a death, a game over, the
//          end of a day, the end of a run and a save → reload → load (docs/TSNET.md §14). A row passes when the run exits
//          cleanly, its run-time console reports 0 errors and 0 gap sites hit (no uncaught error or unhandled rejection —
//          Dive or Die's diver death once left a black screen that way), and the probes show the screen / state the flow
//          must end on (the values Chrome reaches on the same flow). Save → load rows run twice on one localStorage (+
//          IndexedDB) file: the first process saves, a second one loads it. Nova Roma's flows are here too.
// Part 11 — MALLEUS (three r186 SunLight / ShaderLib / 3D render targets, module workers, IndexedDB in workers, meshoptimizer's
//          WebAssembly): played vs Chrome — walk + Bible, Ledger → condemn → dawn → the pyre, a stormy night, sleeping, the
//          forest, the title. MALLEUS_DIR overrides the location.
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using GateKit;

string root = Gate.Root;
string tsnet = Path.Combine(root, "tools/tsnet/tsnet");
string tmp = Path.Combine(Path.GetTempPath(), "bdv_check_tsnet_web_" + Environment.ProcessId);
Directory.CreateDirectory(tmp);
bool quick = args.Contains("--quick");
// --parts 7,8: run only those parts (part 1 is the fixture)
int pi = Array.IndexOf(args, "--parts");
var parts = pi >= 0 && pi + 1 < args.Length ? args[pi + 1].Split(',').Select(int.Parse).ToHashSet() : null;
bool Part(int n) => parts == null || parts.Contains(n);
// Rocket Shop's title: its 8 Google Fonts are not installed (system fallbacks) — the logo lettering is most of the difference
const double RocketTitleMax = 14.0;

// every game run of parts 2–8 (part 9 checks that none of them reported a gap)
var gameRuns = new List<(string Dir, string Out)>();
(int Code, string Out) Run(string exe, IEnumerable<string> argv, int timeoutS = 900, IDictionary<string, string>? env = null)
{
    var psi = new ProcessStartInfo(exe) { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var a in argv) psi.ArgumentList.Add(a);
    if (env != null) foreach (var (k, v) in env) psi.Environment[k] = v;
    using var p = Process.Start(psi)!;
    var o = p.StandardOutput.ReadToEndAsync();
    var e = p.StandardError.ReadToEndAsync();
    if (!p.WaitForExit(timeoutS * 1000))
    {
        // the run's whole tree (node → dotnet runner): collected before anything is killed — a runner whose parent dies
        // first is re-parented and Kill(true) no longer sees it; it would keep the output open and the gate waiting forever
        KillTree(p.Id);
        o.Wait(10_000); e.Wait(10_000);
        string partial = (o.IsCompleted ? o.Result : "") + (e.IsCompleted ? e.Result : "");
        Console.WriteLine($"  [gate] TIMEOUT after {timeoutS} s: {string.Join(' ', argv.Take(2))} — process tree stopped");
        return (-1, "TIMEOUT\n" + partial);
    }
    var list = argv.ToList();
    if (list.Count > 1 && list[0] == "run" && !list[1].Contains("tools/tsnet/tests/web")) gameRuns.Add((list[1], o.Result + e.Result));
    return (p.ExitCode, o.Result + e.Result);
}

// Stop process <paramref name="root"/> and every descendant (children first): only processes this gate started.
void KillTree(int rootPid)
{
    var children = new Dictionary<int, List<int>>();
    try
    {
        var psi = new ProcessStartInfo("ps", "-A -o pid= -o ppid=") { RedirectStandardOutput = true };
        using var ps = Process.Start(psi)!;
        foreach (var line in ps.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length == 2 && int.TryParse(f[0], out int pid) && int.TryParse(f[1], out int ppid))
                (children.TryGetValue(ppid, out var l) ? l : children[ppid] = new List<int>()).Add(pid);
        }
        ps.WaitForExit();
    }
    catch { }
    var order = new List<int>();
    void Walk(int pid) { if (children.TryGetValue(pid, out var l)) foreach (var c in l) Walk(c); order.Add(pid); }
    Walk(rootPid);
    foreach (var pid in order) { try { Process.GetProcessById(pid).Kill(); } catch { } }
}

// ── part 1: asset imports ─────────────────────────────────────────────────────────────────
if (!Part(1)) Console.WriteLine("tsnet web gate — part 1: skipped (--parts)");
else
{
    Console.WriteLine("tsnet web gate — part 1: Vite asset imports (tools/tsnet/tests/web/assets)");
    string fx = Path.Combine(root, "tools/tsnet/tests/web/assets"), png = Path.Combine(tmp, "assets.png");
    var (c, o) = Run(tsnet, new[] { "run", fx, "--out", Path.Combine(tmp, "assets_gen"), "--rebuild",
        "--shot", png, "--frames", "5", "--size", "400x300", "--offscreen", "--nostats", "--fixed-dt", "0.016667" });
    Gate.Check("compiles and runs", c == 0 && File.Exists(png), c == 0 ? Gate.Text(o, @"tsnet: (\d+ modules, \d+ errors)") ?? "ok" : $"exit {c}: " + string.Join(" | ", o.Split('\n').Where(l => l.Contains("error")).Take(3)));
    Gate.Check("stylesheets in ES-module order", Gate.Has(o, "css width=10px height=20px color=rgb(0, 128, 0) bg=true\n") && Gate.Has(o, "styles 4\n"), Gate.Text(o, @"(css [^\n]*)") ?? "no css line");
    Gate.Check("JSON modules (default + named)", Gate.Has(o, "json items=3 second=second sum=6 title=Assets fixture nested=true\n"), Gate.Text(o, @"(json [^\n]*)") ?? "no json line");
    Gate.Check("?raw text and ?url / asset URLs", Gate.Has(o, "raw \"line one\\nline \\\"two\\\"\" lines=2\n") && Gate.Has(o, "url logo=/src/logo.svg note=/src/note.txt icon=/icon.png\n") && Gate.Has(o, "rawcss true\n"),
        Gate.Text(o, @"(url [^\n]*)") ?? "no url line");
    Gate.Check("dynamic import(): later task, one module", Gate.Has(o, "lazy first+4 items=4\n") && o.IndexOf("styles 4", StringComparison.Ordinal) < o.IndexOf("lazy first", StringComparison.Ordinal),
        Gate.Text(o, @"(lazy [^\n]*)") ?? "no lazy line");
    Gate.Check("import.meta.env", Gate.Has(o, "env mode=production prod=true base=/\n"), Gate.Text(o, @"(env [^\n]*)") ?? "no env line");
    Gate.Check("SVG element `as HTMLElement`", Gate.Has(o, "svg html=false svgEl=true el=true div=true width=12px\n"), Gate.Text(o, @"(svg html=[^\n]*)") ?? "no svg line");
    Gate.Check("worker: messages, uncaught error → onerror ErrorEvent", Gate.Has(o, "worker reply 42\n") && Gate.Has(o, "worker onerror true Uncaught Error: boom -1 prevented=true\n"),
        Gate.Text(o, @"(worker onerror[^\n]*)") ?? "no worker onerror line");
    Gate.Check("globalThis / window: one global object", Gate.Has(o, "global fx 7\n"), Gate.Text(o, @"(global [^\n]*)") ?? "no global line");
    Gate.Check("web constructors on the global object", Gate.Has(o, "ctors function true true true true false\n"), Gate.Text(o, @"(ctors [^\n]*)") ?? "no ctors line");
    Gate.Check("requestIdleCallback order (timers, rAF, idle; posted while idle → next period)", Gate.Has(o, "idle timer1,raf,idle1 true false,timer2,idle2\n"), Gate.Text(o, @"(idle [^\n]*)") ?? "no idle line");
    Gate.Check("DOM mixin types (ChildNode, ParentNode)", Gate.Has(o, "mixins 2 mixins one 3 true 2\n"), Gate.Text(o, @"(mixins [^\n]*)") ?? "no mixins line");
    Gate.Check("window.setTimeout & co = the global timers (one queue, one id space)", Gate.Has(o, "timers w4,wi,g10,wi\n"), Gate.Text(o, @"(timers [^\n]*)") ?? "no timers line");
    Gate.Check("innerText = Chrome's rendered text (blocks, <p>, tables, hidden, pre)", Gate.Has(o, "innerText \"Title\\n\\nThe days ran out before.\\n\\n1\\nDays\\n2\\nIdols\\n\\nNote inline text\\nsecond line\\n\\na\\tb\\nc\\td\\nabs\\ntail bold\\n  pre  text \"\n"),
        Gate.Text(o, @"(innerText [^\n]*)") ?? "no innerText line");
}

// ── part 2: Netherreign ───────────────────────────────────────────────────────────────────
string games = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop/Work/bdv-architect");
string nr = Environment.GetEnvironmentVariable("NETHERREIGN_DIR") ?? Path.Combine(games, "netherreign");
string db = Environment.GetEnvironmentVariable("DARKER_BELOW_DIR") ?? Path.Combine(games, "darker-below");
static bool HasGame(string dir) => File.Exists(Path.Combine(dir, "index.html")) && Directory.Exists(Path.Combine(dir, "node_modules/three"));
const string Seeds = "seed=1;uuidSeed=0x5eed;";

// fixedDt: page timers on the engine's fixed step too. Without it (Darker Below) the page's startup timers run in real
// time before the first frame, as in Chrome while it loads the fonts — the clock then starts where Chrome's does.
(int Code, string Out, string Png) PageOf(string dir, string gen, string name, string vt, bool rebuild, bool fixedDt, params string[] appArgs)
{
    string png = Path.Combine(tmp, name + ".png");
    var argv = new List<string> { "run", dir, "--out", gen };
    if (rebuild) argv.Add("--rebuild");
    argv.AddRange(new[] { "--shot", png, "--frames", "4000", "--size", "1600x900", "--offscreen", "--nostats" });
    if (fixedDt) argv.AddRange(new[] { "--fixed-dt", "0.016667" });
    argv.AddRange(new[] { "--vt", Seeds + vt });
    if (appArgs.Length > 0) { argv.Add("--"); argv.AddRange(appArgs); }
    var (c, o) = Run(tsnet, argv, 1200);
    return (c, o, png);
}
(int Code, string Out, string Png) Page(string name, string vt, bool rebuild, params string[] appArgs) => PageOf(nr, Path.Combine(tmp, "nr_gen"), name, vt, rebuild, true, appArgs);

// [vt] {"mark":"settled60",…,"random":17822,…,"world":{"chars":91,…,"stepHash":2295625732}}
long Num(string o, string mark, string key) => long.TryParse(Gate.Text(o, "\"mark\":\"" + mark + "\"[^\\n]*?\"" + key + "\":(\\d+)"), out var v) ? v : -1;

// half-resolution mean |Δ| (0–255, RGB averaged) of a capture against a stored half-resolution Chrome reference
(double all, double region) Diff(string png, string reference, (int x0, int y0, int x1, int y1)? region = null)
{
    var a = GateImage.Load(png);
    var b = GateImage.Load(reference);
    double sum = 0, rsum = 0; long n = 0, rn = 0;
    for (int y = 0; y < b.Height; y++)
        for (int x = 0; x < b.Width; x++)
        {
            int r = 0, g = 0, bl = 0;
            for (int q = 0; q < 4; q++) { var p = a[Math.Min(a.Width - 1, 2 * x + (q & 1)), Math.Min(a.Height - 1, 2 * y + (q >> 1))]; r += p.R; g += p.G; bl += p.B; }
            var c = b[x, y];
            double d = (Math.Abs(r / 4.0 - c.R) + Math.Abs(g / 4.0 - c.G) + Math.Abs(bl / 4.0 - c.B)) / 3;
            sum += d; n++;
            if (region is { } R && x >= R.x0 && x < R.x1 && y >= R.y0 && y < R.y1) { rsum += d; rn++; }
        }
    return (sum / n, rn > 0 ? rsum / rn : double.NaN);
}

string Base(string name) => Path.Combine(root, "tools/baselines/tsnet", $"netherreign_{name}_chrome.png");
static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

Gate.Blank();
if (!Part(2)) Console.WriteLine("tsnet web gate — part 2: skipped (--parts)");
else if (!HasGame(nr)) Console.WriteLine($"tsnet web gate — part 2: skipped (no Netherreign sources with node_modules at {nr})");
else
{
    Console.WriteLine($"tsnet web gate — part 2: Netherreign ({nr}) vs Chrome");
    {
        var (c, o, png) = Page("menu", "start=fonts;frames=120;maxFrames=600", rebuild: true);
        var mods = Gate.Text(o, @"tsnet: (\d+) modules, 0 errors");
        Gate.Check("compiles whole (0 errors)", mods != null, mods != null ? $"{mods} modules, {Gate.Text(o, @"(\d+ dynamic fallbacks)")}" : Gate.Text(o, @"(tsnet: \d+ modules, \d+ errors)") ?? $"exit {c}");
        Gate.Check("fonts: Chrome glyph atlases", Gate.Has(o, "[web] font 'Cinzel' 600,700,900 → Chrome glyph atlas"), Gate.Text(o, @"\[web\] font 'Cinzel' [^→]*→ ([^\n(]*)") ?? "no font line");
        Gate.Check("menu: Math.random = Chrome", Num(o, "clockStart", "random") == 17342 && Num(o, "settled120", "random") == 17367,
            $"{Num(o, "clockStart", "random")} at clock start, {Num(o, "settled120", "random")} after 120 frames (Chrome 17342 / 17367)");
        if (File.Exists(png))
        {
            var img = GateImage.Load(png);
            var (d, _) = Diff(png, Base("menu"));
            Gate.Check("menu: screenshot vs Chrome", img.MeanBrightness() > 10 && d <= 1.5, $"half-res mean |Δ| {F(d)} (≤ 1.5), brightness {F(img.MeanBrightness())}");
        }
        else Gate.Check("menu: screenshot vs Chrome", false, $"no capture (exit {c})");
    }
    {
        var (c, o, png) = Page("quick_s7", "frames=60;hold=420;maxFrames=1500", false, "--quick", "1", "--seed", "7");
        bool playing = Gate.Has(o, "\"mark\":\"settled60\"") && Gate.Text(o, "\"mark\":\"settled60\"[^\\n]*?\"mode\":\"(\\w+)\"") == "playing";
        Gate.Check("quick start reaches gameplay", playing, Gate.Text(o, "\"mark\":\"settled60\"[^\\n]*?\"(mode\":\"\\w+)\"") ?? $"no settle mark (exit {c})");
        Gate.Check("quick: world gen + sim = Chrome", Num(o, "paused", "random") == 17343 && Num(o, "settled60", "random") == 17822 && Num(o, "settled60", "stepHash") == 2295625732
                                                      && Num(o, "settled60", "chars") == 91 && Num(o, "settled60", "objects") == 2129 && Num(o, "settled60", "structures") == 49,
            $"random {Num(o, "paused", "random")} → {Num(o, "settled60", "random")}, stepHash {Num(o, "settled60", "stepHash")}, {Num(o, "settled60", "chars")} chars / {Num(o, "settled60", "objects")} objects (Chrome 17343 → 17822, 2295625732, 91 / 2129)");
        if (File.Exists(png))
        {
            var (d, world) = Diff(png, Base("quick_s7"), (210, 90, 625, 320));
            Gate.Check("quick: screenshot vs Chrome", d <= 3.0 && world <= 1.5, $"half-res mean |Δ| {F(d)} (≤ 3), map region {F(world)} (≤ 1.5)");
        }
        else Gate.Check("quick: screenshot vs Chrome", false, $"no capture (exit {c})");
    }
    if (!quick)
    {
        foreach (var (name, vt, mark, want, hash) in new[]
        {
            ("calm", "frames=600;hold=420;maxFrames=3000", "settled600", 18416L, 2295625732L),
            ("day", "pre=1;frames=60;hold=420;maxFrames=3000;eval=game.settings.noShake = true; dbg.step(6); dbg.focus(92, 42, 56)", "settled61", 48585L, 102259001L),
            ("night", "pre=1;frames=60;hold=420;maxFrames=3000;eval=game.settings.noShake = true; dbg.step(16); dbg.focus(92, 42, 56)", "settled61", 91645L, 2015501192L),
        })
        {
            var (c, o, _) = Page("quick_s7_" + name, vt, false, "--quick", "1", "--seed", "7");
            long r = Num(o, mark, "random"), h = Num(o, mark, "stepHash");
            Gate.Check($"{name}: sim + VFX randomness = Chrome", r == want && h == hash, $"{r} Math.random calls, stepHash {h} (Chrome {want}, {hash}){(c != 0 ? $", exit {c}" : "")}");
        }
    }
}

// ── part 3: Darker Below ──────────────────────────────────────────────────────────────────
Gate.Blank();
if (!Part(3)) Console.WriteLine("tsnet web gate — part 3: skipped (--parts)");
else if (!HasGame(db)) Console.WriteLine($"tsnet web gate — part 3: skipped (no Darker Below sources with node_modules at {db})");
else
{
    Console.WriteLine($"tsnet web gate — part 3: Darker Below ({db}) vs Chrome");
    string dgen = Path.Combine(tmp, "db_gen");
    string DBase(string name) => Path.Combine(root, "tools/baselines/tsnet", $"darkerbelow_{name}_chrome.png");
    {
        var (c, o, png) = PageOf(db, dgen, "db_menu", "start=fonts;frames=180;maxFrames=900", true, false);
        var mods = Gate.Text(o, @"tsnet: (\d+) modules, 0 errors");
        Gate.Check("compiles whole (0 errors)", mods != null, mods != null ? $"{mods} modules, {Gate.Text(o, @"(\d+ dynamic fallbacks)")}" : Gate.Text(o, @"(tsnet: \d+ modules, \d+ errors)") ?? $"exit {c}");
        Gate.Check("menu: Math.random = Chrome", Num(o, "clockStart", "random") == 67 && Num(o, "settled180", "random") == 67 && !Gate.Has(o, "uncaught error"),
            $"{Num(o, "clockStart", "random")} at clock start, {Num(o, "settled180", "random")} after 180 frames (Chrome 67 / 67){(Gate.Has(o, "uncaught error") ? ", uncaught errors" : "")}");
        if (File.Exists(png))
        {
            var (d, _) = Diff(png, DBase("menu"));
            Gate.Check("menu (lobby + EffectComposer): screenshot vs Chrome", d <= 2.0, $"half-res mean |Δ| {F(d)} (≤ 2)");
        }
        else Gate.Check("menu (lobby + EffectComposer): screenshot vs Chrome", false, $"no capture (exit {c})");
    }
    if (!quick)
    {
        var (c, o, png) = PageOf(db, dgen, "db_raid", "start=fonts;frames=300;maxFrames=3000", false, false, "--quick", "crypts");
        bool clean = !Gate.Has(o, "Raid build failed") && !Gate.Has(o, "uncaught error") && Gate.Has(o, "\"mark\":\"settled300\"");
        Gate.Check("raid ?quick=crypts: dungeon = Chrome", clean && Num(o, "clockStart", "random") == 3961,
            $"{Num(o, "clockStart", "random")} Math.random calls when the raid starts (Chrome 3961){(clean ? "" : ", errors / no settle (exit " + c + ")")}");
        if (File.Exists(png))
        {
            var (d, _) = Diff(png, DBase("raid"));
            Gate.Check("raid: screenshot vs Chrome", d <= 2.5, $"half-res mean |Δ| {F(d)} (≤ 2.5)");
        }
        else Gate.Check("raid: screenshot vs Chrome", false, $"no capture (exit {c})");
    }
}

// ── part 4: Delvehold ─────────────────────────────────────────────────────────────────────
string dh = Environment.GetEnvironmentVariable("DELVEHOLD_DIR") ?? Path.Combine(games, "delvehold");
Gate.Blank();
if (!Part(4)) Console.WriteLine("tsnet web gate — part 4: skipped (--parts)");
else if (!HasGame(dh)) Console.WriteLine($"tsnet web gate — part 4: skipped (no Delvehold sources with node_modules at {dh})");
else
{
    Console.WriteLine($"tsnet web gate — part 4: Delvehold ({dh}) vs Chrome");
    string hgen = Path.Combine(tmp, "dh_gen");
    string HBase(string name) => Path.Combine(root, "tools/baselines/tsnet", $"delvehold_{name}_chrome.png");
    void Shot(string what, string png, int c, string reference, double max)
    {
        if (!File.Exists(png)) { Gate.Check($"{what}: screenshot vs Chrome", false, $"no capture (exit {c})"); return; }
        var (d, _) = Diff(png, reference);
        Gate.Check($"{what}: screenshot vs Chrome", d <= max, $"half-res mean |Δ| {F(d)} (≤ {F(max)})");
    }
    {
        // the source has 4 TypeScript errors (Vite never type-checks): `tsnet run` compiles through them
        var (c, o, png) = PageOf(dh, hgen, "dh_menu", "start=fonts;frames=180;maxFrames=900", true, false);
        var mods = Gate.Text(o, @"tsnet: (\d+) modules, 0 errors");
        Gate.Check("compiles whole through its TypeScript errors (0 errors)", mods != null && Gate.Has(o, "compiling anyway"),
            mods != null ? $"{mods} modules, {Gate.Text(o, @"(\d+ dynamic fallbacks)")}, {Regex.Matches(o, @": TS\d+: ").Count} TS errors compiled through" : Gate.Text(o, @"(tsnet: \d+ modules, \d+ errors)") ?? $"exit {c}");
        // (Chrome makes its one call while the fonts load, before the clock starts; the engine in the first frame)
        Gate.Check("menu: Math.random = Chrome", Num(o, "settled180", "random") == 1 && !Gate.Has(o, "uncaught error"),
            $"{Num(o, "settled180", "random")} after 180 frames (Chrome 1){(Gate.Has(o, "uncaught error") ? ", uncaught errors" : "")}");
        Shot("menu (pixel-art backdrop + DOM menu)", png, c, HBase("menu"), 1.5);
    }
    {
        var (c, o, png) = PageOf(dh, hgen, "dh_quick", "start=playing;frames=120;maxFrames=1500", false, false, "--quick", "1", "--seed", "1234");
        Gate.Check("quick ?quick=1&seed=1234: colony sim + VFX randomness = Chrome", Num(o, "clockStart", "random") == 11 && Num(o, "settled120", "random") == 247 && !Gate.Has(o, "uncaught error"),
            $"{Num(o, "clockStart", "random")} when playing starts, {Num(o, "settled120", "random")} after 120 frames (Chrome 11 / 247)");
        Shot("quick (world + DOM HUD)", png, c, HBase("quick"), 1.5);
    }
    if (!quick)
    {
        // gameplay: 60 frames, the party leaves through the portal (dbg.expedition), 900 frames in the generated dungeon
        var (c, o, png) = PageOf(dh, hgen, "dh_exp", "start=playing;pre=60;frames=900;maxFrames=4000;eval=dbg.expedition('veil', 3)", false, false, "--quick", "1", "--seed", "1234");
        Gate.Check("expedition (dungeon generation + 900 frames of play): randomness = Chrome", Num(o, "beforeEval", "random") == 129 && Num(o, "settled960", "random") == 1072 && Gate.Has(o, "eval dbg.expedition('veil', 3) → true"),
            $"{Num(o, "beforeEval", "random")} before the expedition, {Num(o, "settled960", "random")} after 900 frames in the dungeon (Chrome 129 / 1072)");
        Shot("expedition: dungeon view", png, c, HBase("exp"), 1.5);
    }
}

// ── part 5: Rocket Shop ───────────────────────────────────────────────────────────────────
string rs = Environment.GetEnvironmentVariable("ROCKET_SHOP_DIR") ?? Path.Combine(games, "rocket-shop");
Gate.Blank();
if (!Part(5)) Console.WriteLine("tsnet web gate — part 5: skipped (--parts)");
else if (!HasGame(rs)) Console.WriteLine($"tsnet web gate — part 5: skipped (no Rocket Shop sources with node_modules at {rs})");
else
{
    Console.WriteLine($"tsnet web gate — part 5: Rocket Shop ({rs}) vs Chrome");
    string rgen = Path.Combine(tmp, "rs_gen");
    string RBase(string name) => Path.Combine(root, "tools/baselines/tsnet", $"rocketshop_{name}_chrome.png");
    void Shot(string what, string png, int c, string reference, double max)
    {
        if (!File.Exists(png)) { Gate.Check($"{what}: screenshot vs Chrome", false, $"no capture (exit {c})"); return; }
        var (d, _) = Diff(png, reference);
        Gate.Check($"{what}: screenshot vs Chrome", d <= max, $"half-res mean |Δ| {F(d)} (≤ {F(max)})");
    }
    {
        // title: the SVG / CSS logo, sparkles and skyline (Math.random: the logo's sparkles, the city windows)
        var (c, o, png) = PageOf(rs, rgen, "rs_title", "start=fonts;frames=180;maxFrames=900", true, false);
        var mods = Gate.Text(o, @"tsnet: (\d+) modules, 0 errors");
        Gate.Check("compiles whole (0 errors)", mods != null, mods != null ? $"{mods} modules, {Gate.Text(o, @"(\d+ dynamic fallbacks)")}" : Gate.Text(o, @"(tsnet: \d+ modules, \d+ errors)") ?? $"exit {c}");
        Gate.Check("title: Math.random = Chrome", Num(o, "clockStart", "random") == 4093 && Num(o, "settled180", "random") == 4204 && !Gate.Has(o, "uncaught error"),
            $"{Num(o, "clockStart", "random")} at clock start, {Num(o, "settled180", "random")} after 180 frames (Chrome 4093 / 4204)");
        Shot("title (SVG logo + DOM menu over the skyline)", png, c, RBase("title"), RocketTitleMax);
    }
    {
        // ?quick=1: a new run, the street (station look: MSAA scene + depth-texture ink outlines, bloom, grade) + HUD
        var (c, o, png) = PageOf(rs, rgen, "rs_quick", "start=fonts;frames=300;maxFrames=1500", false, false, "--quick", "1");
        Gate.Check("quick: the street, randomness = Chrome", Num(o, "clockStart", "random") == 3939 && Num(o, "settled300", "random") == 4158 && Gate.Has(o, "\"mode\":\"station\"") && !Gate.Has(o, "uncaught error"),
            $"{Num(o, "clockStart", "random")} → {Num(o, "settled300", "random")} Math.random calls (Chrome 3939 → 4158)");
        Shot("quick: station look", png, c, RBase("quick"), 3.0);
    }
    if (!quick)
    {
        // an interior (the campervan bedroom: its own mood, props, characters)
        var (c, o, png) = PageOf(rs, rgen, "rs_interior", "start=fonts;pre=240;frames=180;maxFrames=2000;eval=dbg.interact('bed')", false, false, "--quick", "1");
        Gate.Check("interior (campervan): build + randomness = Chrome", Num(o, "settled420", "random") == 8024 && !Gate.Has(o, "build bedroom failed") && !Gate.Has(o, "uncaught error"),
            $"{Num(o, "settled420", "random")} Math.random calls after entering (Chrome 8024)");
        Shot("interior: station look indoors", png, c, RBase("interior"), 2.0);
    }
    if (!quick)
    {
        // the bench look on a machine (GTAO + OutlinePass + UnrealBloom + grade, the DOM side panel)
        var (c, o, png) = PageOf(rs, rgen, "rs_machine", "start=fonts;pre=240;frames=240;maxFrames=2000;eval=dbg.machine('refuel_station')", false, false, "--quick", "1");
        Gate.Check("bench: refuel station close-up = Chrome", Num(o, "settled480", "random") == 4113 && Gate.Has(o, "\"mode\":\"bench\"") && !Gate.Has(o, "uncaught error"),
            $"{Num(o, "settled480", "random")} Math.random calls (Chrome 4113)");
        Shot("bench: GTAO + outline + bloom", png, c, RBase("machine"), 2.5);
    }
    if (!quick)
    {
        // a job: clock in, accept the first offer, open its first module on the bench (the offers depend on wall-clock
        // timing in Chrome too, so this checks the flow, not a picture)
        var (c, o, _) = PageOf(rs, rgen, "rs_job", "start=fonts;pre=240;frames=240;maxFrames=2000;end=dbg.state();eval=dbg.clockIn(); dbg.accept(0); dbg.open(0)", false, false, "--quick", "1");
        var st = Gate.Text(o, @"eval dbg\.state\(\) → ([^\n]*)") ?? "";
        Gate.Check("job: accept an offer, its module on the bench", st.Contains("\"mode\":\"bench\"") && st.Contains("\"phase\":\"work\"") && st.Contains("\"job\":{") && !Gate.Has(o, "uncaught error"),
            st.Length > 160 ? st[..160] + "…" : st.Length > 0 ? st : $"no state (exit {c})");
    }
}

// ── part 6: Pummel Quest ──────────────────────────────────────────────────────────────────
string pq = Environment.GetEnvironmentVariable("PUMMEL_QUEST_DIR") ?? Path.Combine(games, "punch-quest");
Gate.Blank();
if (!Part(6)) Console.WriteLine("tsnet web gate — part 6: skipped (--parts)");
else if (!File.Exists(Path.Combine(pq, "index.html")) || !Directory.Exists(Path.Combine(pq, "node_modules"))) Console.WriteLine($"tsnet web gate — part 6: skipped (no Pummel Quest sources with node_modules at {pq})");
else
{
    Console.WriteLine($"tsnet web gate — part 6: Pummel Quest ({pq}) vs Chrome");
    string pgen = Path.Combine(tmp, "pq_gen");
    string PBase(string name) => Path.Combine(root, "tools/baselines/tsnet", $"pummelquest_{name}_chrome.png");
    void Shot(string what, string png, int c, string reference, double max)
    {
        if (!File.Exists(png)) { Gate.Check($"{what}: screenshot vs Chrome", false, $"no capture (exit {c})"); return; }
        var (d, _) = Diff(png, reference);
        Gate.Check($"{what}: screenshot vs Chrome", d <= max, $"half-res mean |Δ| {F(d)} (≤ {F(max)})");
    }
    {
        // Canvas2D only (pixel art on a 640×360 GPU canvas scaled up by CSS), lazy content modules (import.meta.glob)
        var (c, o, png) = PageOf(pq, pgen, "pq_title", "start=load;frames=120", true, false);
        var mods = Gate.Text(o, @"tsnet: (\d+) modules, 0 errors");
        Gate.Check("compiles whole (0 errors)", mods != null, mods != null ? $"{mods} modules, {Gate.Text(o, @"(\d+ dynamic fallbacks)")}" : Gate.Text(o, @"(tsnet: \d+ modules, \d+ errors)") ?? $"exit {c}");
        Gate.Check("title: Math.random = Chrome", Num(o, "settled120", "random") == 4 && !Gate.Has(o, "uncaught error"), $"{Num(o, "settled120", "random")} after 120 frames (Chrome 4)");
        Shot("title (torch-lit backdrop + menu)", png, c, PBase("title"), 0.3);
    }
    {
        var (c, o, png) = PageOf(pq, pgen, "pq_quick", "start=load;frames=240", false, false, "--quick", "1", "--bot", "1", "--seed", "7");
        Gate.Check("quick bot run ?quick=1&bot=1&seed=7: randomness = Chrome", Num(o, "settled240", "random") == 2714 && !Gate.Has(o, "uncaught error"), $"{Num(o, "settled240", "random")} after 240 frames (Chrome 2714)");
        Shot("quick (run + HUD)", png, c, PBase("quick"), 0.3);
    }
    {
        var (c, o, png) = PageOf(pq, pgen, "pq_shop", "start=load;frames=120", false, false, "--screen", "shop");
        Gate.Check("shop menu: randomness = Chrome", Num(o, "settled120", "random") == 4 && !Gate.Has(o, "uncaught error"), $"{Num(o, "settled120", "random")} (Chrome 4)");
        Shot("shop (tiles, item icons)", png, c, PBase("shop"), 0.3);
    }
    if (!quick)
    {
        // a boss fight queued by the director after 60 frames, 1200 frames of bot play
        var (c, o, png) = PageOf(pq, pgen, "pq_boss", "start=load;pre=60;frames=1200;eval=dbg.queue('boss_cyclops')", false, false, "--quick", "1", "--bot", "1", "--seed", "7");
        Gate.Check("boss (cyclops, 1200 frames of bot play): randomness = Chrome", Num(o, "beforeEval", "random") == 449 && Num(o, "settled1260", "random") == 10874 && !Gate.Has(o, "uncaught error"),
            $"{Num(o, "beforeEval", "random")} → {Num(o, "settled1260", "random")} (Chrome 449 → 10874)");
        Shot("boss fight", png, c, PBase("boss"), 0.2);
    }
    if (!quick)
    {
        // no bot: one hit point left after 600 frames → death → the results screen (stats, panels over the frozen run)
        var (c, o, png) = PageOf(pq, pgen, "pq_death", "start=load;pre=600;frames=1200;eval=__run.hero.hp = 1", false, false, "--quick", "1");
        Gate.Check("death → results: randomness = Chrome", Num(o, "beforeEval", "random") == 2055 && Num(o, "settled1800", "random") == 2469 && !Gate.Has(o, "uncaught error"),
            $"{Num(o, "beforeEval", "random")} → {Num(o, "settled1800", "random")} (Chrome 2055 → 2469)");
        Shot("results screen", png, c, PBase("death"), 0.2);
    }
    if (!quick)
    {
        // the audio engine (every SFX / music voice synthesized in JS into AudioBuffers, a compressor + soft-clip chain)
        // rendered offline by the game's own analysis: levels, loudness, spectra = Chrome's
        const string ev = "__audio.analyze({\"sfx\":[\"coin\",\"hit_solid\",\"explosion\",\"whoosh_jab\",\"level_up\",\"combo_bust\"],\"music\":[\"ruins\",\"dungeon\"],\"secs\":4})";
        var (c, o, _) = PageOf(pq, pgen, "pq_audio", "start=load;pre=2;frames=900;eval=" + ev, false, false, "--screen", "options");
        var got = Gate.Text(o, @"\(resolved\) (\{[^\n]*\})");
        int fields = 0; var bad = new List<string>();
        if (got != null)
        {
            using var je = System.Text.Json.JsonDocument.Parse(got);
            using var jc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "tools/baselines/tsnet/pummelquest_audio_chrome.json")));
            void Cmp(System.Text.Json.JsonElement a, System.Text.Json.JsonElement b, string path)
            {
                if (a.ValueKind == System.Text.Json.JsonValueKind.Number && b.ValueKind == System.Text.Json.JsonValueKind.Number)
                { fields++; if (Math.Abs(a.GetDouble() - b.GetDouble()) > 0.011) bad.Add($"{path} {a.GetDouble()} (Chrome {b.GetDouble()})"); return; }
                if (a.ValueKind != b.ValueKind) { bad.Add(path + " kind"); return; }
                if (a.ValueKind == System.Text.Json.JsonValueKind.Object) { foreach (var p in b.EnumerateObject()) { if (a.TryGetProperty(p.Name, out var av)) Cmp(av, p.Value, path + "." + p.Name); else bad.Add(path + "." + p.Name + " missing"); } return; }
                if (a.ValueKind == System.Text.Json.JsonValueKind.Array) { var aa = a.EnumerateArray().ToList(); var bb = b.EnumerateArray().ToList(); if (aa.Count != bb.Count) { bad.Add(path + " length"); return; } for (int i = 0; i < aa.Count; i++) Cmp(aa[i], bb[i], $"{path}[{i}]"); return; }
                if (a.ToString() != b.ToString()) bad.Add($"{path} {a} (Chrome {b})");
            }
            Cmp(je.RootElement, jc.RootElement, "");
        }
        Gate.Check("audio: offline renders of SFX / music = Chrome (game's own analysis)", got != null && bad.Count == 0 && fields >= 80,
            got == null ? $"no result (exit {c})" : bad.Count == 0 ? $"{fields} values equal (peak / RMS / loudness dB, durations, centroids, similarity)" : string.Join("; ", bad.Take(3)));
    }
}

// ── parts 7 / 8: Fold of the Lamb, Dive or Die — played with scripted input ─────────────────────────────────────────────
// the deterministic play protocol: start=ready (frames counted from window.__ready), a virtual AudioContext clock,
// page timers on the fixed step, trusted input at given frames, probes once every frame ran (end=a|b|…)
(int Code, string Out, string Png) Play(string dir, string gen, string name, int frames, string input, string probes, bool rebuild, params string[] appArgs)
{
    string png = Path.Combine(tmp, name + ".png");
    var argv = new List<string> { "run", dir, "--out", gen };
    if (rebuild) argv.Add("--rebuild");
    var vt = $"{Seeds}start=ready;vaudio=1;frames={frames}" + (input.Length > 0 ? ";input=" + input.Replace("; ", ",") : "") + ";end=" + probes;
    argv.AddRange(new[] { "--shot", png, "--size", "1280x720", "--offscreen", "--nostats", "--mute", "--fixed-dt", "0.016667", "--vt", vt });
    if (appArgs.Length > 0) { argv.Add("--"); argv.AddRange(appArgs); }
    // (a played row takes 1–4 min, plus the build on a rebuild; a stuck one fails loudly instead of holding the gate)
    var (c, o) = Run(tsnet, argv, rebuild ? 1200 : 600);
    return (c, o, png);
}
long Settled(string o) => long.TryParse(Gate.Text(o, "\"mark\":\"settled\\d+\"[^\\n]*?\"random\":(\\d+)"), out var v) ? v : -1;
string[] Probes(string o) => Regex.Matches(o, @"\[vt\] eval .*? → ([^\n]*)").Select(m => m.Groups[1].Value.Trim()).ToArray();
// one played row: the probes = Chrome's, Math.random = Chrome's (or within tolPct %), the screenshot ≤ max
void PlayRow(string what, (int Code, string Out, string Png) r, string[] want, long chromeRandom, double tolPct, string reference, double max)
{
    var got = Probes(r.Out);
    long rnd = Settled(r.Out);
    bool uncaught = Gate.Has(r.Out, "Uncaught") || Gate.Has(r.Out, "uncaught error");
    bool probesOk = got.Length == want.Length && got.Zip(want).All(p => p.First == p.Second);
    bool rndOk = rnd >= 0 && (tolPct == 0 ? rnd == chromeRandom : Math.Abs(rnd - chromeRandom) <= chromeRandom * tolPct / 100.0);
    Gate.Check($"{what}: state = Chrome", probesOk && rndOk && !uncaught,
        $"[{string.Join(", ", got)}]{(probesOk ? "" : $" (Chrome [{string.Join(", ", want)}])")}, Math.random {rnd} (Chrome {chromeRandom}{(tolPct > 0 ? $", ±{F(tolPct)} %" : "")}){(uncaught ? ", uncaught errors" : "")}{(r.Code != 0 ? $", exit {r.Code}" : "")}");
    if (!File.Exists(r.Png)) { Gate.Check($"{what}: screenshot vs Chrome", false, $"no capture (exit {r.Code})"); return; }
    var (d, _) = Diff(r.Png, reference);
    Gate.Check($"{what}: screenshot vs Chrome", d <= max, $"half-res mean |Δ| {F(d)} (≤ {F(max)})");
}

string cl = Environment.GetEnvironmentVariable("CULT_LAMB_DIR") ?? Path.Combine(games, "cult-lamb");
Gate.Blank();
if (!Part(7)) Console.WriteLine("tsnet web gate — part 7: skipped (--parts)");
else if (!HasGame(cl)) Console.WriteLine($"tsnet web gate — part 7: skipped (no Fold of the Lamb sources with node_modules at {cl})");
else
{
    Console.WriteLine($"tsnet web gate — part 7: Fold of the Lamb ({cl}) played vs Chrome");
    string lgen = Path.Combine(tmp, "cl_gen");
    string LBase(string name) => Path.Combine(root, "tools/baselines/tsnet", $"foldlamb_{name}_chrome.png");
    {
        // title → New Game (click) → slot 1 (click): the difficulty screen over the save slots (backdrop-filter blur)
        var r = Play(cl, lgen, "cl_newgame", 220, "60:click 295 368; 120:click 300 380",
            "document.querySelectorAll('.mn-screen').length|document.querySelectorAll('.mn-screen').item(2).className", true);
        var mods = Gate.Text(r.Out, @"tsnet: (\d+) modules, 0 errors");
        Gate.Check("compiles whole (0 errors)", mods != null, mods != null ? $"{mods} modules, {Gate.Text(r.Out, @"(\d+ dynamic fallbacks)")}" : Gate.Text(r.Out, @"(tsnet: \d+ modules, \d+ errors)") ?? $"exit {r.Code}");
        PlayRow("title → New Game → slot (mouse clicks)", r, new[] { "3", "mn-screen mn-difficulty" }, 252, 0, LBase("newgame"), 1.5);
    }
    {
        // ?quick=base: walk right / down, Tab (menu), Esc, B (build menu)
        var r = Play(cl, lgen, "cl_base", 320, "30:keydown KeyD; 90:keyup KeyD; 100:keydown KeyS; 140:keyup KeyS; 160:key Tab; 220:key Escape; 250:key KeyB",
            "dbg.scene().player.x.toFixed(2)|dbg.scene().player.z.toFixed(2)|document.querySelectorAll('.mn-screen').item(0).className", false, "--quick", "base");
        PlayRow("base: walk, Tab, Esc, B → build menu", r, new[] { "0.82", "-21.20", "mn-screen mn-build" }, 157, 0, LBase("base"), 1.5);
    }
    if (!quick)
    {
        // the new game itself: difficulty (click) → the intro text → Enter → the execution scene (alpha-to-coverage candles)
        var r = Play(cl, lgen, "cl_intro", 760, "60:click 295 368; 120:click 300 380; 180:click 502 380; 420:key Enter",
            "dbg.scene().kind|dbg.scene().player.z.toFixed(2)", false);
        PlayRow("new game → intro scene", r, new[] { "intro", "14.60" }, 705, 2, LBase("intro"), 1.5);
    }
    if (!quick)
    {
        // a Gloomwood combat room: walk, three-hit combo, roll, walk, attacks, heavy attack
        var r = Play(cl, lgen, "cl_dungeon", 300, "30:keydown KeyW; 70:keyup KeyW; 80:key KeyK; 95:key KeyK; 110:key KeyK; 130:key Space; 150:keydown KeyD; 190:keyup KeyD; 200:key KeyK; 215:key KeyK; 240:keydown ShiftLeft; 270:keyup ShiftLeft",
            "dbg.scene().player.x.toFixed(2)|dbg.scene().player.z.toFixed(2)|dbg.run().damageTaken|dbg.scene().enemiesAlive()", false,
            "--quick", "dungeon", "--biome", "gloomwood", "--level", "1", "--room", "combat");
        PlayRow("combat room: walk, combo, roll, heavy", r, new[] { "5.61", "-4.79", "1", "4" }, 1890, 0, LBase("dungeon"), 3.0);
    }
    if (!quick)
    {
        // the door room: walk up-left to the Bogmire door, hold E (it needs 7 followers)
        var r = Play(cl, lgen, "cl_doorroom", 340, "20:keydown KeyW; 20:keydown KeyA; 100:keyup KeyA; 150:keyup KeyW; 160:keydown KeyE; 250:keyup KeyE",
            "dbg.scene().player.x.toFixed(2)|dbg.scene().player.z.toFixed(2)", false, "--quick", "doorroom");
        PlayRow("door room: walk + interact", r, new[] { "-4.53", "-1.51" }, 179, 0, LBase("doorroom"), 3.0);
    }
    if (!quick)
    {
        // Lurgo: the intro dialogue (Enter), then walk, combos, roll, heavy — the boss takes a hit
        var enter = string.Join("; ", Enumerable.Range(0, 34).Select(i => $"{30 + i * 20}:key Enter"));
        var r = Play(cl, lgen, "cl_boss", 1000, enter + "; 720:keydown KeyW; 760:keyup KeyW; 770:key KeyK; 785:key KeyK; 800:key KeyK; 820:key Space; 850:key KeyK; 865:key KeyK; 880:key KeyK; 900:keydown ShiftLeft; 930:keyup ShiftLeft; 950:key KeyK; 965:key KeyK",
            "dbg.scene().boss.hp.toFixed(2)|dbg.scene().boss.x.toFixed(2)|dbg.scene().boss.z.toFixed(2)|dbg.run().damageTaken", false, "--quick", "boss", "--boss", "lurgo");
        PlayRow("boss (Lurgo): dialogue, then the fight", r, new[] { "118.59", "4.75", "-7.25", "0" }, 3898, 3, LBase("boss"), 8.0);
    }
}

string dd = Environment.GetEnvironmentVariable("DIVE_OR_DIE_DIR") ?? Path.Combine(games, "dive-or-die");
Gate.Blank();
if (!Part(8)) Console.WriteLine("tsnet web gate — part 8: skipped (--parts)");
else if (!HasGame(dd)) Console.WriteLine($"tsnet web gate — part 8: skipped (no Dive or Die sources with node_modules at {dd})");
else
{
    Console.WriteLine($"tsnet web gate — part 8: Dive or Die ({dd}) played vs Chrome");
    string vgen = Path.Combine(tmp, "dd_gen");
    string VBase(string name) => Path.Combine(root, "tools/baselines/tsnet", $"diveordie_{name}_chrome.png");
    {
        // the camp on day 3: F / G breakdowns, Esc, O (objectives), a click on the Diving Deck icon
        var r = Play(dd, vgen, "dd_camp", 300, "40:key KeyF; 90:key Escape; 120:key KeyG; 160:key Escape; 190:key KeyO; 220:click 38 152",
            "dbg.ui.top()|dbg.state().day", true, "--quick", "camp", "--day", "3");
        var mods = Gate.Text(r.Out, @"tsnet: (\d+) modules, 0 errors");
        Gate.Check("compiles whole (0 errors)", mods != null, mods != null ? $"{mods} modules, {Gate.Text(r.Out, @"(\d+ dynamic fallbacks)")}" : Gate.Text(r.Out, @"(tsnet: \d+ modules, \d+ errors)") ?? $"exit {r.Code}");
        PlayRow("camp: keys + a building opened by a click", r, new[] { "building:diving_deck", "3" }, 4246, 0.5, VBase("camp"), 2.5);
    }
    {
        // the test tank: swim right, lantern, swim up (the dive's fixed-step accumulator starts at a boot-time-dependent
        // phase, so a swim may take one 1/60 s step more or less than in Chrome: positions to 1 m, breath bubbles ±8 %)
        var r = Play(dd, vgen, "dd_tank", 240, "30:keydown KeyD; 90:keyup KeyD; 100:key KeyF; 120:keydown KeyW; 160:keyup KeyW",
            "dbg.app.dive.diver.x.toFixed(0)|dbg.app.dive.diver.y.toFixed(0)|dbg.app.dive.diver.lightOn|dbg.app.dive.entities.length", false, "--quick", "tank");
        PlayRow("tank: swim, lantern", r, new[] { "-16", "-37", "false", "3" }, 188, 8, VBase("tank"), 3.5);
    }
    if (!quick)
    {
        // camp → Diving Deck (click) → Dive (click) → the dive starts; swim right
        var r = Play(dd, vgen, "dd_campdive", 420, "40:click 38 152; 100:click 574 666; 300:keydown KeyD; 340:keyup KeyD",
            "dbg.ui.top()|dbg.app.dive.diver.x.toFixed(1)|dbg.app.dive.diver.y.toFixed(1)|dbg.app.dive.entities.length", false, "--quick", "camp", "--day", "3");
        PlayRow("camp → Dive (clicks) → the dive", r, new[] { "dive-hud", "-117.6", "-2.2", "207" }, 13959, 1, VBase("campdive"), 5.5);
    }
    if (!quick)
    {
        // a dive: swim, dash, lantern, next / previous tool, inventory
        var r = Play(dd, vgen, "dd_dive", 300, "20:keydown KeyD; 80:keyup KeyD; 85:keydown KeyS; 130:keyup KeyS; 140:key KeyF; 150:keydown ShiftLeft; 151:keydown KeyA; 190:keyup KeyA; 191:keyup ShiftLeft; 200:key KeyE; 210:key KeyE; 220:key KeyQ; 250:key Tab",
            "dbg.app.dive.diver.x.toFixed(0)|dbg.app.dive.diver.y.toFixed(0)|dbg.app.dive.diver.lightOn|dbg.ui.top()|dbg.app.dive.entities.length", false, "--quick", "dive");
        PlayRow("dive: swim, dash, lantern, tools, inventory", r, new[] { "-123", "-5", "false", "inventory", "208" }, 12670, 1, VBase("dive"), 5.0);
    }
    if (!quick)
    {
        // hold Space at the exit ("Hold to head back") → the diving report
        var r = Play(dd, vgen, "dd_exit", 260, "30:keydown Space; 170:keyup Space", "dbg.app.kind|dbg.ui.top()|dbg.app.dive.result", false, "--quick", "dive");
        PlayRow("dive exit (hold Space) → diving report", r, new[] { "dive", "dive-result", "surface" }, 10831, 1, VBase("exit"), 1.5);
    }
    {
        // a Retina window (dpr 2): the page sees devicePixelRatio 2 from its first script on, like Chrome's (the game caps
        // its pixel ratio at 1.5: 1920×1080 targets for 1280×720 CSS px), and a frame costs what its pixels do — the DOM
        // HUD's large blurred text (the zone title) once overflowed the glyph atlas and re-rasterised every glyph in every
        // frame (75 ms of render CPU a frame; 0.3 ms at dpr 1)
        string png = Path.Combine(tmp, "dd_dpr2.png");
        var (c, o) = Run(tsnet, new[] { "run", dd, "--out", vgen, "--shot", png, "--size", "1280x720", "--dpr", "2", "--offscreen", "--nostats", "--mute",
            "--fixed-dt", "0.016667", "--vt", $"{Seeds}start=ready;vaudio=1;frames=120;end=window.devicePixelRatio|dbg.app.gfx.pr|dbg.app.gfx.w|dbg.app.gfx.h", "--", "--quick", "dive" }, 1200);
        var got = Probes(o);
        Gate.Check("dpr 2: devicePixelRatio from the first script on (the game's 1.5× targets)", c == 0 && got.SequenceEqual(new[] { "2", "1.5", "1920", "1080" }),
            c != 0 ? $"exit {c}" : string.Join(" ", got) + " (want 2 1.5 1920 1080)");
        var (cb, ob) = Run(tsnet, new[] { "run", dd, "--out", vgen, "--bench", "120", "--bench-warm-frames", "90", "--size", "1280x720", "--dpr", "2", "--nostats", "--mute",
            "--vt", $"{Seeds}start=ready;vaudio=1;frames=1000000", "--", "--quick", "dive" }, 1200);
        double render = double.TryParse(Gate.Text(ob, "\"render\":\\{\"median\":([0-9.]+)"), NumberStyles.Float, CultureInfo.InvariantCulture, out var rv) ? rv : -1;
        double interval = double.TryParse(Gate.Text(ob, "\"interval\":\\{\"median\":([0-9.]+)"), NumberStyles.Float, CultureInfo.InvariantCulture, out var iv) ? iv : -1;
        Gate.Check("dpr 2: the dive's render CPU stays small (no per-frame glyph re-rasterisation)", cb == 0 && render >= 0 && render < 8,
            render < 0 ? $"no [bench] line (exit {cb})" : $"render {render:F2} ms, frame {interval:F2} ms at 2560×1440 (limit 8 ms render; was 75)");
    }
}

// ── part 9: graceful engine gaps ─────────────────────────────────────────────────────────────────────────────────────
if (!Part(9)) Console.WriteLine("tsnet web gate — part 9: skipped (--parts)");
else
{
    Console.WriteLine("tsnet web gate — part 9: graceful engine gaps (tools/tsnet/tests/web/gaps)");
    string fx = Path.Combine(root, "tools/tsnet/tests/web/gaps"), png = Path.Combine(tmp, "gaps.png");
    string cr = Path.Combine(tmp, "gaps_compile.json"), rr = Path.Combine(tmp, "gaps_runtime.json");
    var (c, o) = Run(tsnet, new[] { "run", fx, "--out", Path.Combine(tmp, "gaps_gen"), "--rebuild", "--gaps-report", cr,
        "--shot", png, "--frames", "10", "--size", "640x400", "--offscreen", "--nostats", "--fixed-dt", "0.016667", "--runtime-report", rr });
    Gate.Check("compiles: 0 errors, the 8 gaps as warnings", Gate.Has(o, " 0 errors, 8 gaps "), Gate.Text(o, @"tsnet: (\d+ modules, \d+ errors, \d+ gaps?)") ?? $"exit {c}");
    string[] sites = { "14:7: Navigator.vibrate is missing", "16:23: Navigator.vibrate is missing", "18:19: Navigator.webdriver is missing",
        "20:23: Window.speechSynthesis is missing", "25:17: conversion double → CanvasStyle", "29:21: unsupported property access '.shout' on string",
        "32:37: Navigator.vibrate is missing", "37:20: Navigator.vibrate is missing" };
    var missing = sites.Where(x => !Gate.Has(o, "tsnet: gap: tools/tsnet/tests/web/gaps/src/main.ts:" + x)).ToList();
    Gate.Check("each gap printed at its file:line:col", missing.Count == 0, missing.Count == 0 ? $"{sites.Length} sites" : "missing: " + string.Join(" | ", missing));
    int nCompile = -1;
    try { nCompile = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(cr))!["gaps"]!.GetValue<int>(); } catch { }
    Gate.Check("--gaps-report lists them", nCompile == 8, $"{nCompile} sites");
    Gate.Check("runs: an uncaught gap TypeError does not stop the page", File.Exists(png) && Gate.Has(o, "after uncaught\n") && Gate.Has(o, "Uncaught TypeError: navigator.vibrate is not a function"),
        Gate.Text(o, @"(after uncaught)") ?? "no 'after uncaught' line");
    Gate.Check("a missing method throws JS's TypeError when called", Gate.Has(o, "vibrate TypeError: navigator.vibrate is not a function\n") && Gate.Has(o, "loop 5\n"), Gate.Text(o, @"(vibrate [^\n]*)") ?? "no vibrate line");
    Gate.Check("missing members read undefined", Gate.Has(o, "detect undefined\n") && Gate.Has(o, "webdriver undefined\n") && Gate.Has(o, "speech undefined\n"),
        string.Join(" | ", new[] { "detect", "webdriver", "speech" }.Select(k => Gate.Text(o, "(" + k + @" [^\n]*)") ?? k + " ?")));
    Gate.Check("a conversion made at run time (a number as a colour: ignored, like Chrome)", Gate.Has(o, "fillStyle #000000\n"), Gate.Text(o, @"(fillStyle [^\n]*)") ?? "no fillStyle line");
    Gate.Check("a built-in method no runtime has", Gate.Has(o, "shout TypeError: s.shout is not a function\n"), Gate.Text(o, @"(shout [^\n]*)") ?? "no shout line");
    Gate.Check("run-time summary on exit", Gate.Has(o, "tsnet: run-time console: 8 gap sites hit (12 hits), 2 errors, 1 warning"), Gate.Text(o, @"(tsnet: run-time console: [^\n;]*)") ?? "no summary");
    System.Text.Json.Nodes.JsonNode? rj = null;
    try { rj = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rr))!["console"]; } catch { }
    var loop = rj?["entries"]?.AsArray().FirstOrDefault(e => e?["line"]?.GetValue<int>() == 32 && e?["level"]?.ToString() == "gap");
    Gate.Check("--runtime-report: each site once, hit counts, outcomes, errors and warnings",
        rj?["gaps"]?.GetValue<int>() == 8 && rj?["gapHits"]?.GetValue<int>() == 12 && rj?["errors"]?.GetValue<int>() == 2 && rj?["warnings"]?.GetValue<int>() == 1
        && loop?["count"]?.GetValue<int>() == 5 && loop?["note"]?.ToString() == "TypeError: navigator.vibrate is not a function",
        rj == null ? "no report" : $"gaps {rj["gaps"]} hits {rj["gapHits"]} errors {rj["errors"]} warnings {rj["warnings"]}; line 32: ×{loop?["count"]} {loop?["note"]}");
    var (c2, o2) = Run(tsnet, new[] { "run", fx, "--out", Path.Combine(tmp, "gaps_strict"), "--rebuild", "--strict", "--shot", Path.Combine(tmp, "gaps_strict.png"), "--frames", "2", "--offscreen" });
    Gate.Check("--strict refuses them (8 errors)", c2 != 0 && Gate.Has(o2, " 8 errors") && !File.Exists(Path.Combine(tmp, "gaps_strict.png")), Gate.Text(o2, @"tsnet: (\d+ modules, \d+ errors)") ?? $"exit {c2}");
    // the games of parts 2–8: no gap at compile time, none hit at run time
    var withGaps = gameRuns.Where(r => Regex.IsMatch(r.Out, @"\d+ errors, [1-9]\d* gaps?") || Regex.IsMatch(r.Out, @"run-time console: [1-9]\d* gap sites? hit") || Regex.IsMatch(r.Out, @"tsnet: [1-9]\d* gaps? \(graceful")).Select(r => Path.GetFileName(r.Dir)).Distinct().ToList();
    Gate.Check("the games: 0 gaps (compile time and run time)", withGaps.Count == 0,
        withGaps.Count == 0 ? $"{gameRuns.Select(r => Path.GetFileName(r.Dir)).Distinct().Count()} games, {gameRuns.Count} runs" : "gaps in: " + string.Join(", ", withGaps));
}

// ── part 10: failure and transition flows ─────────────────────────────────────────────────────────────────────────────
// Flow(): a native run under the deterministic protocol (seeded Math.random, virtual clock and timers; `vt` adds start / frames /
// input — `input=400:eval dbg.kill()` runs a game action at a frame — and `end=` probes). store: a localStorage file kept
// between runs (storage=1, BDV_LOCALSTORAGE; IndexedDB beside it) — a save made by one process, loaded by the next.
string flowDir = Path.Combine(tmp, "flows");
Directory.CreateDirectory(flowDir);
string Store(string name) { var f = Path.Combine(flowDir, name + ".localStorage.json"); return f; }
void FreshStore(string file) { try { File.Delete(file); } catch { } try { Directory.Delete(Path.ChangeExtension(file, null) + ".indexeddb", true); } catch { } }
(int Code, string Out, string Png) Flow(string dir, string gen, string name, string vt, string? store = null, string size = "1280x720", bool fixedDt = true, params string[] appArgs)
{
    string png = Path.Combine(flowDir, name + ".png");
    var argv = new List<string> { "run", dir, "--out", gen, "--shot", png, "--size", size, "--offscreen", "--nostats", "--mute" };
    if (fixedDt) argv.AddRange(new[] { "--fixed-dt", "0.016667" });
    // (vtimers=1: page timers on the virtual clock, input / eval steps between frames before their timers — chrome_page.mjs
    // --vtimers 1, the protocol the flows' Chrome values were taken with)
    argv.AddRange(new[] { "--vt", Seeds + "vtimers=1;" + (store != null ? "storage=1;" : "") + vt });
    if (appArgs.Length > 0) { argv.Add("--"); argv.AddRange(appArgs); }
    var env = store != null ? new Dictionary<string, string> { ["BDV_LOCALSTORAGE"] = store } : null;
    var (c, o) = Run(tsnet, argv, 1200, env);
    if (Environment.GetEnvironmentVariable("BDV_GATE_KEEP") == "1") File.WriteAllText(Path.Combine(flowDir, name + ".log"), o);
    return (c, o, png);
}
// one flow row: exit 0, the run-time console's summary with 0 errors and 0 gap sites hit, no uncaught error, the probes
// (`end=a|b|…`) equal to `want` ("*" accepts any value)
void FlowRow(string what, (int Code, string Out, string Png) r, params string[] want)
{
    // (the end= probes are the last eval lines: `input=N:eval …` steps print theirs before)
    var all = Probes(r.Out).Where(v => !v.StartsWith("(resolved)") && !v.StartsWith("(rejected)")).ToArray();   // (an input eval's promise settling)
    var got = all.Length > want.Length ? all[^want.Length..] : all;
    var sum = Gate.Text(r.Out, @"tsnet: run-time console: ([^\n;]*)");
    int gapsHit = int.TryParse(Gate.Text(r.Out, @"run-time console: (\d+) gap sites? hit"), out var gh) ? gh : -1;
    int errs = int.TryParse(Gate.Text(r.Out, @"run-time console: [^\n]*?, (\d+) errors?"), out var er) ? er : -1;
    bool uncaught = Gate.Has(r.Out, "Uncaught");
    bool probesOk = got.Length == want.Length && got.Zip(want).All(p => p.Second == "*" || p.First == p.Second);
    // the first error the run-time console listed (its summary's entries follow it), else the first uncaught line
    var firstErr = Gate.Text(r.Out, @"run-time console: [^\n]*\n(?:[^\n]*\n)*?\s+(error\s[^\n]*)") ?? r.Out.Split('\n').FirstOrDefault(l => l.Contains("Uncaught"));
    Gate.Check(what, r.Code == 0 && sum != null && gapsHit == 0 && errs == 0 && !uncaught && probesOk,
        $"[{string.Join(", ", got)}]{(probesOk ? "" : $" (want [{string.Join(", ", want)}])")}; {sum ?? "no run-time summary"}{(r.Code != 0 ? $"; exit {r.Code}" : "")}{(firstErr != null && (errs != 0 || uncaught) ? "; " + firstErr.Trim()[..Math.Min(160, firstErr.Trim().Length)] : "")}");
}
string Gen(string key) => Path.Combine(tmp, key + "_gen");   // the parts above compiled into these: no second compile
// --flows dive-or-die,cult-lamb: only those games' flows (with --parts 10)
int fi = Array.IndexOf(args, "--flows");
var flowGames = fi >= 0 && fi + 1 < args.Length ? args[fi + 1].Split(',').ToHashSet() : null;
bool FlowsOf(string game, string dir)
{
    if (flowGames != null && !flowGames.Contains(game)) return false;
    if (File.Exists(Path.Combine(dir, "index.html")) && Directory.Exists(Path.Combine(dir, "node_modules"))) { Console.WriteLine($"  {game}:"); return true; }
    Console.WriteLine($"  {game}: skipped (no sources with node_modules at {dir})");
    return false;
}
Gate.Blank();
if (!Part(10)) Console.WriteLine("tsnet web gate — part 10: skipped (--parts)");
else
{
    Console.WriteLine("tsnet web gate — part 10: failure and transition flows (death, game over, next day, run end, save → load)");
    // ── flows: netherreign ──
    if (FlowsOf("netherreign", nr))
    {
        // the villagers' path to a defeat: a Divine Retribution wave (the game's own `retaliation` event) smites the Portal
        // (hp set to 1 to be quick) → structure destroyed → game over → the defeat screen 2.5 s later. Chrome: 40 786 calls.
        var r = Flow(nr, Gen("nr"), "nr_lose", "start=playing;frames=220;input=10:eval game.world.bus.emit('retaliation', {\"wave\":3}),11:eval game.world.structures.get(2458).hp = 1,12:eval dbg.step(24);end=game.mode|game.sim.over.title|document.querySelector('.go').className",
            null, "1600x900", true, "--quick", "1", "--seed", "7");
        FlowRow("netherreign: the Portal destroyed → defeat screen", r, "undefined", "7:16 AM", "over", "The Portal Has Fallen", "go def");
        Gate.Check("netherreign: defeat — Math.random = Chrome (40 786)", Settled(r.Out) == 40786, $"{Settled(r.Out)}");
        // a progression win (Portal level 7, the hourly victory check) → the victory screen → Keep Playing (a click) → sandbox
        // play goes on (sim digest = Chrome's; Chrome's Math.random differs after a trusted click: its audio starts)
        r = Flow(nr, Gen("nr"), "nr_win", "start=playing;frames=300;input=10:eval game.sim.player.portalLevel = 7,12:eval dbg.step(2),219:eval document.querySelector('.go h1').textContent,220:click 657 710,240:eval dbg.step(1);end=game.mode|game.sim.player.sandbox|document.querySelector('.go')==null",
            null, "1600x900", true, "--quick", "1", "--seed", "7", "--mode", "progression");
        FlowRow("netherreign: victory screen → Keep Playing → sandbox", r, "8:00 AM", "The Ruinarch Awakens", "9:00 AM", "playing", "true", "true");
        Gate.Check("netherreign: after the victory — sim digest = Chrome (4 022 154 787)", Gate.Has(r.Out, "\"stepHash\":4022154787}"), Gate.Text(r.Out, "\"stepHash\":(\\d+)") ?? "no digest");
        // save → reload → load (IndexedDB): Escape → Save Game → Slot 1 by clicks; a new process: the title's Continue loads
        // it (Map / Set / typed-array fields and EntityRef unions revived), then an hour is stepped — digest = Chrome's
        var st = Store("nr_save");
        FreshStore(st);
        r = Flow(nr, Gen("nr"), "nr_save", "start=playing;frames=180;input=10:eval dbg.step(5),30:key Escape,50:click 800 440,70:click 800 411;end=document.querySelector('.pause').textContent",
            st, "1600x900", true, "--quick", "1", "--seed", "7");
        FlowRow("netherreign: save to Slot 1 through the pause menu", r, "12:00 PM", "PausedResumeSave GameLoad GameSettingsQuit to Main Menu");
        r = Flow(nr, Gen("nr"), "nr_load", "start=load;frames=240;input=60:click 294 381,200:eval dbg.step(1);end=game.mode|dbg.summary().alive|game.world.logs.length",
            st, "1600x900", true);
        FlowRow("netherreign: reload → Continue loads the save", r, "1:00 PM", "playing", "36", "29");
        Gate.Check("netherreign: loaded + 1 h — Math.random and sim digest = Chrome (17 660, 3 152 580 436)", Settled(r.Out) == 17660 && Gate.Has(r.Out, "\"stepHash\":3152580436}"),
            $"{Settled(r.Out)}, {Gate.Text(r.Out, "\"stepHash\":(\\d+)") ?? "no digest"}");
    }
    // ── flows: nova-roma ──
    string nv = Environment.GetEnvironmentVariable("NOVA_ROMA_DIR") ?? Path.Combine(games, "nova-roma");
    if (FlowsOf("nova-roma", nv))
    {
        // the player dies (a 9 999 hit through takeDamage) → "You have fallen" 1.6 s later → Rise Again (a click): respawned
        // at the start, 10 % of the denarii lost. Chrome: the same probes, 8 248 Math.random calls.
        var r = Flow(nv, Gen("nv"), "nv_death", "start=playing;frames=300;input=30:eval game.player.takeDamage({\"amount\":9999,\"type\":\"physical\",\"unblockable\":true}),199:eval document.querySelector('.nr-death .cause').textContent,200:click 570 449;end=game.mode|game.player.hp|game.state.player.deaths|game.state.player.denarii|document.querySelector('.nr-death')==null",
            null, "1280x720", true, "--quick", "1");
        FlowRow("nova-roma: death → death screen → Rise Again", r, "9258.333333333334", "The Fallen claim another soul… but the gods are not done with you.", "playing", "100", "1", "9", "true");
        Gate.Check("nova-roma: death → respawn — Math.random = Chrome (8 248)", Settled(r.Out) == 8248, $"{Settled(r.Out)}");
        // a night raid on a town core (built through the game's own place / addWork): day 2 after 20:00 → the raid horn →
        // 6 Fallen rise (raid music); dawn (the clock set past 06:00) → a new day, the Fallen crumble in the sunlight → "The
        // raid is repelled". (A Creature hit by the sunlight went through `(a as Citizen).st`, a hard C# cast that threw.)
        r = Flow(nv, Gen("nv"), "nv_raid", "start=playing;frames=600;input=30:eval game.buildings.place('town_core', 221.5, 527.9, 0).state.id,30:eval game.buildings.list.0.state.delivered = {\"log\":4,\"stone\":15,\"flint\":5},30:eval game.buildings.addWork(game.buildings.list.0, 999, null),40:eval game.state.day = 2,40:eval game.state.time01 = 0.86,420:eval game.spawner.raidCount,430:eval game.state.time01 = 0.2499,440:eval game.state.time01 = 0.3;end=game.state.day|game.spawner.raidActive|game.state.stats.raidsSurvived|game.spawner.raidCount",
            null, "1280x720", true, "--quick", "1");
        FlowRow("nova-roma: night raid → dawn → raid repelled, day 3", r, "b1", "true", "6", "3", "false", "1", "0");
        Gate.Check("nova-roma: raid → dawn — Math.random = Chrome (122 893)", Settled(r.Out) == 122893, $"{Settled(r.Out)}");
        // victory (the `victory` flag the Eternal Flame offering sets) → 7 s later the victory screen
        r = Flow(nv, Gen("nv"), "nv_victory", "start=playing;frames=500;input=30:eval game.onFlag('victory');end=game.mode|document.querySelector('.nr-scr').className",
            null, "1280x720", true, "--quick", "1");
        FlowRow("nova-roma: victory → Roma Resurgit screen", r, "undefined", "victory", "nr-scr nr-victory");
        Gate.Check("nova-roma: victory — Math.random = Chrome (11 132)", Settled(r.Out) == 11132, $"{Settled(r.Out)}");
        // sleep at night (game.sleep: fade → dawn → a new day → autosave) + F5 (quick save) → a new process: the title's
        // Continue loads the save (IndexedDB) — day 2, the town core built, the `rested` status
        var st = Store("nv_save");
        FreshStore(st);
        r = Flow(nv, Gen("nv"), "nv_save", "start=playing;frames=300;input=30:eval game.buildings.place('town_core', 221.5, 527.9, 0).state.id,30:eval game.buildings.list.0.state.delivered = {\"log\":4,\"stone\":15,\"flint\":5},30:eval game.buildings.addWork(game.buildings.list.0, 999, null),40:eval game.state.time01 = 0.95,60:eval game.sleep(),200:key F5;end=game.state.day|game.hour|game.player.statuses.*.id",
            st, "1280x720", true, "--quick", "1");
        FlowRow("nova-roma: sleep → next day (autosave) + F5", r, "b1", "true", "undefined", "2", "6", "[\"rested\"]");
        r = Flow(nv, Gen("nv"), "nv_load", "start=load;frames=400;input=60:click 640 336;end=game.mode|game.state.day|game.buildings.townCore==null|game.player.statuses.*.id",
            st, "1280x720", true);
        FlowRow("nova-roma: reload → Continue loads the save", r, "playing", "2", "false", "[\"rested\"]");
    }
    // ── flows: darker-below ──
    if (FlowsOf("darker-below", db))
    {
        // a real profile (not ?quick, whose profile is never saved): an adventurer created, a stash item right-clicked into the
        // bag, Enter the Dungeon (clicks) → killed in the raid → "You have died" results 3.2 s later → Continue → the tavern:
        // the bag and the equipment are lost, the stash kept, one death — saved to localStorage. Chrome: the same probes and
        // the same saved character (but the time-based ids).
        var st = Store("db_profile");
        FreshStore(st);
        var r = Flow(db, Gen("db"), "db_death", "start=ready;frames=560;input=10:eval __game.createCharacter('Tester', 'fighter', {\"skinTone\":14198920,\"hairStyle\":1,\"beard\":2,\"hairColor\":3810324}),60:click 491 29,80:click 852 357 2,90:eval __game.char().stash.0.items.length,100:click 370 29,120:click 1030 676,130:eval __game.state,200:eval __game.raidInst.onDeath(__game.raidInst.player, null, {\"sourceName\":\"a falling rock\"}),479:eval document.querySelector('.dbu-summary.on')==null,480:click 640 517;end=__game.state|__game.char().record.deaths|__game.char().record.raids|__game.char().inventory.items.length|__game.char().stash.0.items.length|__game.char().equipment",
            st, "1280x720", true);
        FlowRow("darker-below: death in a raid → results → tavern (saved)", r, "undefined", "2", "raid", "undefined", "false", "lobby", "1", "1", "0", "2", "{}");
        // a new process: Play → Enter the Tavern loads the saved adventurer; the free kit claimed (stash), two items right-clicked
        // into the bag, a raid: the escape portals opened (the circle's first phase), the player walks in → 3 s channel →
        // "Escaped" results → Continue → the tavern: the bag kept, one extraction, +40 xp (Chrome: the same, also on the
        // engine's save loaded in Chrome and the other way round)
        r = Flow(db, Gen("db"), "db_extract", "start=ready;frames=540;input=30:click 640 444,60:click 1114 672,70:click 491 29,90:click 138 681,100:click 852 357 2,105:click 1022 357 2,110:eval __game.char().inventory.items.*.item.defId,120:click 370 29,140:click 1030 676,190:eval __game.raidInst.circle.phaseT = 99999,200:eval __game.raidInst.interactables.at(-1).portalKind,201:eval __game.raidInst.player.pos.copy(__game.raidInst.interactables.at(-1).pos).x,460:eval __game.raidInst.endOutcome,499:eval document.querySelector('.dbu-summary.on')==null,500:click 640 517;end=__game.state|__game.char().record.extractions|__game.char().record.deaths|__game.char().inventory.items.*.item.defId|__game.char().xp",
            st, "1280x720", true);
        FlowRow("darker-below: reload → saved adventurer → extraction → results → tavern", r, "[\"arming_sword\",\"padded_tunic\"]", "blue", "*", "extracted", "false", "lobby", "1", "1", "[\"arming_sword\",\"padded_tunic\"]", "40");
    }
    // ── flows: delvehold ──
    if (FlowsOf("delvehold", dh))
    {
        // an expedition wiped out (all three near death → the wipe system kills them, "Expedition Failed"): back at the base
        // the Portal panel lists the dead party (it stayed empty: `{ ...s, dead }` spread copies filtered by a type guard were
        // hard-cast to MemberSummary and the UI caught the InvalidCastException as a console.warn). Chrome: 1 453 calls.
        var r = Flow(dh, Gen("dh"), "dh_wipe", "start=playing;frames=600;input=60:eval dbg.expedition('veil', 3),121:eval game.w.members().0.m.nearDeath = 30,121:eval game.w.members().1.m.nearDeath = 30,121:eval game.w.members().2.m.nearDeath = 30;end=game.w.data.lastResult.success|game.w.data.lastResult.dead|game.w.livingMembers().length|document.querySelector('.dh-portal .mh').textContent",
            null, "1280x720", true, "--quick", "1", "--seed", "1234");
        FlowRow("delvehold: expedition wiped → Expedition Failed, the Portal panel lists the dead", r, "true", "false", "[\"Lowell\",\"Liana\",\"Kragas\"]", "0", "Member(0/3)");
        Gate.Check("delvehold: wipe — Math.random = Chrome (1 453), no UI warning", Settled(r.Out) == 1453 && Gate.Has(r.Out, " 0 warnings"), $"{Settled(r.Out)}; {Gate.Text(r.Out, @"run-time console: [^\n]*?(\d+ warnings?)") ?? "?"}");
        r = Flow(dh, Gen("dh"), "dh_result", "start=playing;frames=700;input=60:eval dbg.expedition('veil', 3),121:eval game.w.members().0.m.nearDeath = 30,121:eval game.w.members().1.m.nearDeath = 30,121:eval game.w.members().2.m.nearDeath = 30,600:click 640 610;end=document.querySelector('.dh-result')==null|document.querySelector('.dh-result .xr.dead b').textContent",
            null, "1280x720", true, "--quick", "1", "--seed", "1234");
        FlowRow("delvehold: To the Dungeon Result (a click) → the result page", r, "true", "false", "Dead");
        // the base attacked (two chimeras next to Lowell, speed 3): the three founders fall near death, then die (permadeath)
        // 12 hours on — the members' auto-skills (`m.autoCast[id] === false` on a missing key read false: every skill was
        // skipped) and the fight equal Chrome's call for call
        r = Flow(dh, Gen("dh"), "dh_basefight", "start=playing;frames=800;input=60:eval dbg.spawn('chimera', 2, 'Lowell'),61:eval dbg.speed(3),700:eval dbg.step(12).day;end=game.w.members().*.alive|dbg.summary().notices|dbg.summary().clock",
            null, "1280x720", true, "--quick", "1", "--seed", "1234");
        FlowRow("delvehold: base attacked → heroes near death → dead (permadeath)", r, "[514,515]", "undefined", "0", "[false,false,false]",
            "[\"Lowell is near death!\",\"Liana is near death!\",\"Kragas is near death!\",\"Lowell has died.\",\"Liana has died.\",\"Kragas has died.\"]", "21:39");
        Gate.Check("delvehold: base fight — Math.random = Chrome (19 622)", Settled(r.Out) == 19622, $"{Settled(r.Out)}");
        // a day passes (autosave), Escape → Save Game → slot (clicks) → a new process: the title's Continue loads it
        var st = Store("dh_save");
        FreshStore(st);
        r = Flow(dh, Gen("dh"), "dh_save", "start=playing;frames=180;input=60:eval dbg.step(26).day,70:eval dbg.gold(500),80:key Escape,100:click 640 354,130:click 815 288,131:eval game.w.gold;end=game.w.objects.size",
            st, "1280x720", true, "--quick", "1", "--seed", "1234");
        FlowRow("delvehold: a day passes, save through the menu", r, "1", "undefined", "800", "497");
        r = Flow(dh, Gen("dh"), "dh_load", "start=load;frames=320;input=200:click 220 330,260:eval game.w.day,261:eval game.w.gold,262:eval game.w.objects.size,263:eval dbg.summary().clock;end=game.mode|game.w.members().*.name",
            st, "1280x720", true);
        FlowRow("delvehold: reload → Continue loads the save", r, "1", "800", "497", "10:04", "playing", "[\"Lowell\",\"Liana\",\"Kragas\"]");
    }
    // ── flows: rocket-shop ──
    if (FlowsOf("rocket-shop", rs))
    {
        string Es(int from, int to) => string.Join(",", Enumerable.Range(0, (to - from) / 60 + 1).Select(i => $"{from + i * 60}:key KeyE"));
        const string Rs = "dateNow=1700000000000;start=ready;vaudio=1;";   // (a new run seeds from Date.now())
        // the player blows up (dbg.kill('explosion')) → Limbo (the Limbo god's lines, E) → "KA-BOOM." (the death screen, E) →
        // a new run on day 1
        var r = Flow(rs, Gen("rs"), "rs_death", $"{Rs}frames=1400;input=60:eval dbg.kill('explosion'),{Es(250, 1030)},1150:key KeyE;end=game.mode|dbg.state().day|dbg.state().phase|game.meta.deaths|game.meta.runs",
            null, "1280x720", true, "--quick", "1");
        FlowRow("rocket-shop: explosion → Limbo → death screen → a new run", r, "station", "1", "morning", "1", "2");
        // R.E.N.T. day 6 unpaid: clock in / out, sleep → Uncle Gammon's punishment → "EVICTED." (the death screen)
        r = Flow(rs, Gen("rs"), "rs_rent", $"{Rs}frames=1720;input=30:eval dbg.clockIn(),60:eval dbg.clockOut(),90:eval dbg.sleep(),{Es(400, 1600)};end=game.mode|document.querySelector('.ug-death .hl').textContent|dbg.state().day|game.meta.deaths",
            null, "1280x720", true, "--quick", "1", "--day", "6");
        FlowRow("rocket-shop: unpaid R.E.N.T. → EVICTED", r, "cutscene", "EVICTED.", "6", "1");
        // the last day (11): sleep → the shift report → the botched-ascension ending (its slides, E) → the title
        r = Flow(rs, Gen("rs"), "rs_end", $"{Rs}frames=1400;input=30:eval dbg.clockIn(),60:eval dbg.clockOut(),90:eval dbg.sleep(),{Es(150, 1230)};end=game.mode|game.run|game.meta.endings.0|document.querySelectorAll('.ug-title').length",
            null, "1280x720", true, "--quick", "1", "--day", "11");
        FlowRow("rocket-shop: the end of the run → ending → title", r, "title", "undefined", "botched_ascension", "1");
        // end of day 1 (clock in / out, sleep, the shift report) → day 2 saves the run; a new process: the title's CONTINUE
        var st = Store("rs_save");
        FreshStore(st);
        r = Flow(rs, Gen("rs"), "rs_day", $"{Rs}frames=400;input=30:eval dbg.clockIn(),60:eval dbg.clockOut(),90:eval dbg.sleep(),150:key KeyE;end=dbg.state().day|dbg.state().phase|dbg.state().money|dbg.state().mood",
            st, "1280x720", true, "--quick", "1");
        FlowRow("rocket-shop: end of day → the next morning (saved)", r, "2", "morning", "60", "GREEDY");
        r = Flow(rs, Gen("rs"), "rs_continue", $"{Rs}frames=300;input=60:key KeyE,120:key KeyE;end=game.mode|dbg.state().day|dbg.state().phase|dbg.state().money|game.meta.runs",
            st, "1280x720", true);
        FlowRow("rocket-shop: reload → CONTINUE loads the run", r, "station", "2", "morning", "60", "1");
    }
    // ── flows: punch-quest ──
    if (FlowsOf("punch-quest", pq))
    {
        // the hero at 1 hp takes a hit and dies → the results screen (score, BONKOS, the killer) → R retries: a new run; the
        // profile (BONKOS, stats) is saved — a new process's title shows the BONKOS
        var st = Store("pq_profile");
        FreshStore(st);
        var r = Flow(pq, Gen("pq"), "pq_retry", "start=ready;vaudio=1;frames=1300;input=600:eval __run.hero.hp = 1,1000:key KeyR;end=dbg.app.sceneId|__run.hero.state|__lastRun.score|__lastRun.bonkos|__lastRun.killer|dbg.bonkos(0)",
            st, "1280x720", true, "--quick", "1", "--seed", "7");
        FlowRow("punch-quest: death → results → retry (a new run)", r, "run", "run", "100", "20", "zombie", "20");
        Gate.Check("punch-quest: death → retry — Math.random = Chrome (5 003)", Settled(r.Out) == 5003, $"{Settled(r.Out)}");
        r = Flow(pq, Gen("pq"), "pq_reload", "start=ready;vaudio=1;frames=120;end=dbg.app.sceneId|dbg.bonkos(0)", st, "1280x720", true);
        FlowRow("punch-quest: reload → the title with the saved BONKOS", r, "title", "20");
        // death → results → the Shop (↑ ↑ Enter)
        r = Flow(pq, Gen("pq"), "pq_shop", "start=ready;vaudio=1;frames=1200;input=600:eval __run.hero.hp = 1,1000:key ArrowUp,1010:key ArrowUp,1030:key Enter;end=dbg.app.sceneId|dbg.bonkos(0)",
            null, "1280x720", true, "--quick", "1", "--seed", "7");
        FlowRow("punch-quest: death → results → shop", r, "shop", "20");
    }
    // ── flows: cult-lamb ──
    if (FlowsOf("cult-lamb", cl))
    {
        // the Lamb dies in a crusade room (a killing hit through Player.receiveDamage) → "Martyr'd" (the death screen, Enter) →
        // the crusade's results (Enter) → back to the Fold (the first death's Beyond scene); the run is lost (faith −10)
        var r = Flow(cl, Gen("cl"), "cl_death", "start=ready;vaudio=1;frames=800;input=60:eval dbg.scene().player.receiveDamage({\"amount\":99}),420:key Enter,600:key Enter;end=dbg.scene().kind|document.querySelectorAll('.mn-screen').length|dbg.state().lastRun.flags.result|dbg.state().cult.faith|dbg.state().day",
            null, "1280x720", true, "--quick", "dungeon", "--biome", "gloomwood", "--level", "1", "--room", "combat");
        FlowRow("cult-lamb: Lamb death in a crusade → Martyr'd → results → the Fold", r, "beyond", "0", "death", "64.70588235294117", "1");
        // a follower's old age: an elder (recruited old) whose time ran out dies — corpse, faith −20, the others stay normal
        // (a follower record filled with `elderDay ??= null` once made every follower an elder: NaN)
        r = Flow(cl, Gen("cl"), "cl_oldage", "start=ready;vaudio=1;frames=240;input=20:eval dbg.action('cult.recruit', {\"instant\":true,\"condition\":\"old\"}),21:eval dbg.action('cult.recruit', {\"instant\":true}),22:eval dbg.action('cult.recruit', {\"instant\":true}),41:eval dbg.state().followers.0.elderDay = -10;end=dbg.state().followers.length|dbg.state().dead.length|dbg.state().dead.0.cause|dbg.state().dead.0.corpse|dbg.state().cult.faith|dbg.state().followers.0.state",
            null, "1280x720", true, "--quick", "base");
        FlowRow("cult-lamb: a follower dies of old age", r, "2", "1", "old_age", "true", "41.17647058823529", "normal");
        // dusk → night → the next dawn at the base (the day's rollover: weather, regrowth, the dawn autosave) → a new process
        // loads slot 0 (?slot=0): the same day, followers and module data (written through moduleData<T>: once lost on load)
        var st = Store("cl_save");
        FreshStore(st);
        r = Flow(cl, Gen("cl"), "cl_daypass", "start=ready;vaudio=1;frames=300;input=20:eval dbg.action('cult.recruit', {\"instant\":true}),21:eval dbg.action('cult.recruit', {\"instant\":true}),22:eval dbg.time(0.79),150:eval dbg.time(0.997);end=dbg.state().day|__clock.phase()|dbg.state().followers.length|dbg.state().followers.0.state|dbg.state().modules.grounds.weather.day|dbg.state().cult.faith",
            st, "1280x720", true, "--quick", "base");
        FlowRow("cult-lamb: night → the next dawn (autosave)", r, "2", "dawn", "2", "normal", "2", "64.11764705882352");
        r = Flow(cl, Gen("cl"), "cl_load", "start=ready;vaudio=1;frames=60;end=dbg.scene().kind|dbg.state().day|dbg.state().followers.length|dbg.state().followers.0.state|dbg.state().modules.grounds.weather.day|dbg.state().modules.grounds.lastRegrowDay",
            st, "1280x720", true, "--slot", "0");
        FlowRow("cult-lamb: reload → slot 0 loads the save", r, "base", "2", "2", "normal", "2", "2");
        Gate.Check("cult-lamb: loaded — Math.random = Chrome loading the same save (133)", Settled(r.Out) == 133, $"{Settled(r.Out)}");
    }
    // ── flows: dive-or-die ──
    if (FlowsOf("dive-or-die", dd))
    {
        string Enters(params int[] at) => string.Join(",", at.Select(f => $"{f}:key Enter"));
        // the diver dies in the Pool (dbg.kill()) → the Diving Report → Next → the day passes: the Camp Report's pages (the
        // day card, today's events, the Nutrition & Morale ledger) → the next morning in the camp. This flow once ended on a
        // black screen (a hard C# cast of `return d as T` threw in the Lighthouse's pass-day step: an unhandled rejection in
        // App.onDiveEnd) and skipped the ledger page (window.setTimeout and clearTimeout were two timer queues). Chrome: the
        // same probes.
        var r = Flow(dd, Gen("dd"), "dd_death", $"start=ready;vaudio=1;frames=1300;input=60:eval dbg.kill(),{Enters(360, 460, 560, 660, 760, 860, 960, 1060, 1160)};end=dbg.app.kind|dbg.ui.top()|dbg.state().day|dbg.state().survivors.0.alive|dbg.state().survivors.0.cause|dbg.state().corpses.length",
            null, "1280x720", true, "--quick", "dive");
        FlowRow("dive-or-die: diver death → Diving Report → Camp Report → the next day", r, "camp", "camp-hud", "2", "false", "Died in the Pool at 2 m", "1");
        // the last diver dies and nobody waits at the Lighthouse (tier 0: no recruits) → the camp is wiped → game over
        r = Flow(dd, Gen("dd"), "dd_wiped", $"start=ready;vaudio=1;frames=800;input=50:eval dbg.state().buildings.lighthouse.tier = 0,60:eval dbg.kill(),{Enters(360, 460, 560, 660)};end=dbg.app.kind|dbg.ui.top()|dbg.state().day|document.querySelectorAll('.sos-screen-game-over').length",
            null, "1280x720", true, "--quick", "dive");
        FlowRow("dive-or-die: the camp wiped → game over", r, "ending", "game-over", "2", "1");
        // the Flood: the countdown runs out on a passed day (the Pass day button) → the Flood cutscene (held Esc skips it) →
        // the credits (Enter) → the ending screen
        r = Flow(dd, Gen("dd"), "dd_flood", $"start=ready;vaudio=1;frames=1250;input=30:eval dbg.state().countdown = 1,60:click 1190 679,{Enters(300, 400, 500, 600, 700)},950:keydown Escape,1050:keyup Escape,1150:key Enter;end=dbg.app.kind|dbg.ui.top()|dbg.state().day|dbg.state().countdown",
            null, "1280x720", true, "--quick", "camp", "--day", "3");
        FlowRow("dive-or-die: the Flood (countdown 0) → cutscene → credits → ending screen", r, "ending", "ending", "4", "0");
        // save → reload → load: passing a day autosaves slot 0 (localStorage); a new process loads it (?slot=0) into the camp —
        // the Fishing Hut's data written through `b.data as FData` is in the save (it was a copy, never saved)
        var st = Store("dd_save");
        FreshStore(st);
        r = Flow(dd, Gen("dd"), "dd_save", $"start=ready;vaudio=1;frames=950;input=60:click 1190 679,{Enters(300, 400, 500, 600, 700, 800)};end=dbg.state().day|dbg.state().countdown|dbg.state().nutrition|dbg.state().morale",
            st, "1280x720", true, "--quick", "camp", "--day", "3");
        FlowRow("dive-or-die: pass a day → autosave", r, "4", "39", "12", "13");
        r = Flow(dd, Gen("dd"), "dd_load", "start=ready;vaudio=1;frames=90;end=dbg.app.kind|dbg.ui.top()|dbg.state().day|dbg.state().countdown|dbg.state().nutrition|dbg.state().morale|dbg.state().buildings.fishing_hut.data.mode",
            st, "1280x720", true, "--slot", "0");
        FlowRow("dive-or-die: reload → slot 0 loads the save into the camp", r, "camp", "camp-hud", "4", "39", "12", "13", "fish");
        Gate.Check("dive-or-die: loaded — Math.random = Chrome loading the same save (1 864)", Settled(r.Out) == 1864, $"{Settled(r.Out)}");
    }
}

// ── part 11: MALLEUS ───────────────────────────────────────────────────────────────────────────────────────────────────
// MALLEUS (bdv-architect/malleus: three r186 + SunLight cascades, ShaderLib / ShaderChunk patches, WebGL3DRenderTarget clouds,
// EffectComposer, 11 kinds of module Web Workers, IndexedDB in workers, meshoptimizer's WebAssembly, 502 modules) PLAYED with
// scripted input against Chrome (tools/baselines/tsnet/malleus_*_chrome.png, chrome_page.mjs at 1280×720 with --vaudio 1 and
// the same --input): the briefing closed by its button, a walk + the Bible (R); the Ledger (L) → Condemn → Escape → dawn →
// the pyre on the green; a villager's dialogue; a stormy night with the torch (F); sleeping in the priest's bed; the forest; the title screen. Rows
// check the probes Chrome reached, Math.random within 2 % (workers deliver their meshes at different frames; 15 % for the
// night slept through, 30 % for the title's ambient effects, which depend on the boot's length) and the
// screenshot; the build must report 0 gaps and every run 0 errors / 0 gap sites hit. MALLEUS_DIR overrides the location.
string ml = Environment.GetEnvironmentVariable("MALLEUS_DIR") ?? Path.Combine(games, "malleus");
Gate.Blank();
if (!Part(11)) Console.WriteLine("tsnet web gate — part 11: skipped (--parts)");
else if (!HasGame(ml)) Console.WriteLine($"tsnet web gate — part 11: skipped (no MALLEUS sources with node_modules at {ml})");
else
{
    Console.WriteLine($"tsnet web gate — part 11: MALLEUS ({ml}) played vs Chrome");
    string mgen = Path.Combine(tmp, "ml_gen");
    string MBase(string name) => Path.Combine(root, "tools/baselines/tsnet", $"malleus_{name}_chrome.png");
    const string Begin = "50:eval document.querySelector('.m-btn').click()";
    bool Clean(string o) => Gate.Has(o, "run-time console: 0 gap sites hit (0 hits), 0 errors");
    // (the input's `eval` steps print too: the row's probes are the last ones)
    void MRow(string what, (int Code, string Out, string Png) r, string[] want, long chromeRandom, string reference, double max, double tolPct = 2)
    {
        var all = Probes(r.Out);
        var lines = r.Out.Split('\n').Where(l => !l.Contains("[vt] eval ")).ToList();
        lines.AddRange(all.Skip(Math.Max(0, all.Length - want.Length)).Select(v => "[vt] eval probe → " + v));
        PlayRow(what, (r.Code, string.Join("\n", lines), r.Png), want, chromeRandom, tolPct, reference, max);
        Gate.Check($"{what}: 0 errors, 0 gap sites hit", Clean(r.Out), Gate.Text(r.Out, @"(run-time console: [^\n]*)") ?? $"exit {r.Code}");
    }
    {
        var r = Play(ml, mgen, "ml_village", 300, $"{Begin}; 90:keydown KeyW; 210:keyup KeyW; 230:key KeyR",
            "dbg.shot().pos.0.toFixed(2)|dbg.shot().pos.2.toFixed(2)|dbg.shot().weather", true, "--quick", "village", "--title", "0", "--hour", "10");
        var mods = Gate.Text(r.Out, @"tsnet: (\d+) modules, 0 errors");
        Gate.Check("compiles whole (0 errors, 0 gaps)", mods != null && Gate.Has(r.Out, " 0 errors, 0 gaps"), mods != null ? $"{mods} modules, {Gate.Text(r.Out, @"(\d+ dynamic fallbacks)")}" : Gate.Text(r.Out, @"(tsnet: \d+ modules, \d+ errors[^\n]*)") ?? $"exit {r.Code}");
        MRow("village: the briefing closed, walk (W), the Bible (R)", r, new[] { "224.17", "12.81", "mist" }, 649229, MBase("village"), 9);
    }
    if (!quick)
    {
        var r = Play(ml, mgen, "ml_pyre", 1300, $"{Begin}; 100:key KeyL; 160:eval document.querySelectorAll('.ses-row button').item(6).click(); 190:key Escape; 220:eval dbg.session.dawn(); 260:eval dbg.tp(197.5, 7); 270:eval dbg.timescale(20); 1150:eval dbg.timescale(1); 1200:eval dbg.weather('overcast')",
            "dbg.session.state().executions.0.name|dbg.villagers._m.allMobs().0.phase|dbg.villagers._m.allMobs().0.pyre.x.toFixed(3)", false, "--quick", "village", "--title", "0", "--hour", "10");
        MRow("the Ledger → Condemn → dawn → the pyre on the green", r, new[] { "Barbara Beckin", "pyre", "197.514" }, 710335, MBase("pyre"), 14);
    }
    if (!quick)
    {
        // a villager's dialogue (the scene's interact → openDialogue): its menu, two topics and back — the menu once
        // recursed without end (menu → lazy → back → menu): Chrome threw a RangeError, the native build must too (JsStack)
        // (the news is a random rumour — its length decides when the menu shows again — so the row ends after "strange?")
        var r = Play(ml, mgen, "ml_talk", 450, $"{Begin}; 102:eval dbg.tp(185.5, -21.5); 104:eval dbg.look(187.03, 47.4, -19.78); 110:eval dbg.villagers._m.sim.talkOpen(dbg.villagers._m.sim.get('p:v0:9.2')); 140:key KeyE; 170:key KeyE; 230:key Digit1; 260:key KeyE; 290:key KeyE; 350:key Digit2; 380:key KeyE; 410:key KeyE",
            "document.querySelectorAll('.hud-dlg .opt').length|document.querySelector('.hud-dlg .who').textContent", false, "--quick", "village", "--title", "0", "--hour", "10");
        MRow("a villager's dialogue: two topics and back", r, new[] { "3", "Gerdrut Hoferin" }, 653844, MBase("talk"), 8);
    }
    if (!quick)
    {
        var r = Play(ml, mgen, "ml_storm", 200, $"{Begin}; 90:key KeyF", "dbg.shot().weather|dbg.shot().day", false,
            "--quick", "village", "--title", "0", "--weather", "storm", "--hour", "22");
        MRow("a stormy night, the torch (F)", r, new[] { "storm", "1" }, 670771, MBase("storm"), 8);
    }
    if (!quick)
    {
        var r = Play(ml, mgen, "ml_sleep", 600, $"{Begin}; 90:eval dbg.church.go('house'); 150:eval dbg.church.sleep(6.5)", "dbg.shot().day|dbg.shot().hour.toFixed(1)", false,
            "--quick", "church", "--title", "0", "--hour", "21");
        MRow("the priest's bed: sleep until dawn", r, new[] { "2", "6.6" }, 127888, MBase("sleep"), 8, 15);
    }
    if (!quick)
    {
        var r = Play(ml, mgen, "ml_forest", 150, Begin, "dbg.shot().pos.2.toFixed(2)|dbg.shot().weather", false, "--quick", "forest", "--title", "0", "--hour", "10");
        MRow("the forest", r, new[] { "75.00", "mist" }, 67016, MBase("forest"), 9);
    }
    {
        var r = Play(ml, mgen, "ml_title", 120, "", "document.title", false);
        MRow("the title screen", r, new[] { "MALLEUS" }, 81020, MBase("title"), 6, 30);
    }
}

// BDV_GATE_KEEP=1 keeps the captures and logs (as in the other gates) for a look at a failure
if (Environment.GetEnvironmentVariable("BDV_GATE_KEEP") == "1") Console.WriteLine($"  (kept: {tmp})");
else try { Directory.Delete(tmp, true); } catch { }
return Gate.Report("TSNET WEB PASS", "TSNET WEB FAIL");
