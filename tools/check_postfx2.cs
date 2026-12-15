#:project GateKit/GateKit.csproj
// [wyrdmark-post] Post-2 gate: froxel volumetric fog, GTAO, bokeh DOF, TAA, histogram auto-exposure, the baked 3D-LUT grade
// and the screen-space sun shafts each do their own job, measurably — on the WYRDMARK-like test rig of
// sketches/postfx2_test.cs (placeholder geometry). docs/native/postfx2.md.
//
//   ~/dev/bdv-mal/tools/onelock.sh game dotnet run tools/check_postfx2.cs              # OpenGL 4.1 (the fragment fallbacks)
//   ~/dev/bdv-mal/tools/onelock.sh game dotnet run tools/check_postfx2.cs -- --webgpu  # WebGPU (compute)
//
// Every check compares two renders that differ in ONE flag (fixed time step, fixed time of day, static camera), so a
// difference is that flag's doing.
using GateKit;

const string Size = "960x540";
var cache = new Dictionary<string, (GateImage img, string log)>();
var batches = new Dictionary<string, string>();

// ── volumetric fog ──
var baseF = R("base", "--sunaz", "126");
var noFog = R("nofog", "--sunaz", "126", "--nofog");
var scat = R("scat", "--sunaz", "126", "--debug", "2", "--noao", "--nodof", "--noshafts");
var scatNoSh = R("scatnosh", "--sunaz", "126", "--debug", "2", "--noao", "--nodof", "--noshafts", "--nofogshadow");
var trans = R("trans", "--sunaz", "126", "--debug", "1", "--noao", "--nodof", "--noshafts");
double fogDiff = 100.0 * GateImage.CountDiffering(baseF.img, noFog.img, 8) / baseF.img.PixelCount;
// transmittance (debug 1): the near ground (bottom) stays clear, the sky band / far trees are fogged
double tNear = Region(trans.img, .3f, .9f, .7f, .99f), tFar = Region(trans.img, .3f, .35f, .7f, .55f);
// in-scatter with the sun shadowed through the canopy is lower than unshadowed (shafts = lit air between shadows)
double sSh = scat.img.MeanBrightness(), sNoSh = scatNoSh.img.MeanBrightness();
int shaftPixels = GateImage.CountDiffering(scat.img, scatNoSh.img, 4);

// point light in the fog: the campfire's in-scatter at night
var campS = R("camps", "--scene", "camp", "--debug", "2", "--noao", "--nodof", "--noshafts");
var campSNo = R("campsno", "--scene", "camp", "--debug", "2", "--noao", "--nodof", "--noshafts", "--nolightfog");
double fire = Region(campS.img, .42f, .55f, .58f, .8f), fireNo = Region(campSNo.img, .42f, .55f, .58f, .8f);

// mist + a cleared bubble (a lantern): the bubble is clearer than the same mist without it
var mist = R("mist", "--biome", "veil", "--mist", "0.15", "--misttop", "6", "--debug", "1", "--noao", "--nodof", "--noshafts");
var mistL = R("mistl", "--biome", "veil", "--mist", "0.15", "--misttop", "6", "--debug", "1", "--noao", "--nodof", "--noshafts", "--lantern", "9");
double tMist = Region(mist.img, .35f, .6f, .65f, .9f), tLantern = Region(mistL.img, .35f, .6f, .65f, .9f);

// transparent surfaces fog like opaque ones (applyFog in every surface shader): a red glass pane 13 m away in thick fog —
// its contrast against the same view without it falls with the fog (it is fogged like the world behind it)
var glass = R("glass"); var glassRef = R("glassref"); var glassNo = R("glassno"); var glassNoRef = R("glassnoref");
double cFog = RegionDiff(glass.img, glassRef.img, .46f, .47f, .54f, .57f), cClear = RegionDiff(glassNo.img, glassNoRef.img, .46f, .47f, .54f, .57f);

// temporal reprojection: consecutive frames of a static view barely differ (the jitter averages out)
var f60 = R("f60", "--sunaz", "126", "--frames", "60", "--noao", "--nodof");
var f61 = R("f61", "--sunaz", "126", "--frames", "61", "--noao", "--nodof");
var noTemp60 = R("nt60", "--sunaz", "126", "--frames", "60", "--noao", "--nodof", "--notemporal");
var noTemp61 = R("nt61", "--sunaz", "126", "--frames", "61", "--noao", "--nodof", "--notemporal");
double flick = 100.0 * GateImage.CountDiffering(f60.img, f61.img, 3) / f60.img.PixelCount;
double flickNoT = 100.0 * GateImage.CountDiffering(noTemp60.img, noTemp61.img, 3) / f60.img.PixelCount;

Gate.Info($"fog changes                : {fogDiff:F1}% of pixels");
Gate.Info($"transmittance near / far   : {tNear:F0} / {tFar:F0} (debug 1, brighter = clearer)");
Gate.Info($"sun in-scatter shadowed    : {sSh:F1} vs unshadowed {sNoSh:F1} ({100.0 * shaftPixels / scat.img.PixelCount:F1}% px differ)");
Gate.Info($"campfire in-scatter        : {fire:F1} with the light, {fireNo:F1} without");
Gate.Info($"mist transmittance         : {tMist:F0} → {tLantern:F0} inside the lantern's bubble");
Gate.Info($"glass pane contrast        : {cClear:F1} clear → {cFog:F1} in fog");
Gate.Info($"frame-to-frame change      : {flick:F2}% temporal, {flickNoT:F2}% without reprojection");
Gate.Blank();
Gate.Check("fog: changes the frame", fogDiff > 20, $"{fogDiff:F1}% of pixels differ");
Gate.Check("fog: clear near, dense far", tNear > tFar + 25, $"T near {tNear:F0} vs far {tFar:F0}");
Gate.Check("fog: sun shadowed through the CSM (shafts)", sNoSh > sSh + 0.5 && shaftPixels > scat.img.PixelCount / 50, $"in-scatter {sSh:F1} < {sNoSh:F1}");
Gate.Check("fog: point lights scatter", fire > fireNo + 6, $"{fireNo:F1} → {fire:F1}");
Gate.Check("fog: clear volumes clear the mist", tLantern > tMist + 15, $"T {tMist:F0} → {tLantern:F0}");
// [wyrdmark-fp-look] FogVolume.Glow: the Wisplantern's bubble lights its mist wall (blue light added where the wall is, none far off)
var mg0 = R("mistg0"); var mg = R("mistg");
double glowNear = BlueGain(mg.img, mg0.img, .2f, .25f, .8f, .9f), glowAll = mg.img.MeanBrightness() - mg0.img.MeanBrightness();
Gate.Info($"bubble glow (Glow on)      : +{glowNear:F1} blue round the bubble, frame +{glowAll:F1}");
Gate.Check("fog: a clear volume's glow lights its mist wall", glowNear > 3 && glowAll > 0.5, $"blue +{glowNear:F1}, frame +{glowAll:F1}");
Gate.Check("fog: transparent surfaces are fogged", cFog < cClear * 0.8 && cFog > 1 && cClear > 8, $"pane contrast {cClear:F1} → {cFog:F1}");
Gate.Check("fog: temporally stable", flick < 2.5 && flick < flickNoT + 0.5, $"{flick:F2}% px change per frame (no reprojection: {flickNoT:F2}%)");

// ── GTAO ──
var ao = R("ao", "--sunaz", "126", "--nofog", "--nodof", "--noshafts", "--noae");
var noAo = R("noao", "--sunaz", "126", "--nofog", "--nodof", "--noshafts", "--noae", "--noao");
double crateAo = Region(ao.img, .27f, .76f, .36f, .82f), crateNo = Region(noAo.img, .27f, .76f, .36f, .82f);   // ground at the crate's foot
double skyAo = Region(ao.img, .4f, .02f, .6f, .1f), skyNo = Region(noAo.img, .4f, .02f, .6f, .1f);
Gate.Info($"GTAO at the crate's foot   : {crateNo:F1} → {crateAo:F1}; sky {skyNo:F1} → {skyAo:F1}");
Gate.Check("gtao: darkens contacts", crateNo - crateAo > 2, $"{crateNo:F1} → {crateAo:F1}");
Gate.Check("gtao: leaves the sky alone", Math.Abs(skyAo - skyNo) < 1, $"Δ {skyAo - skyNo:F2}");
var aoPost = R("aopost", "--sunaz", "126", "--nofog", "--nodof", "--noshafts", "--noae", "--aopost");
double cratePost = Region(aoPost.img, .27f, .76f, .36f, .82f), postVsIn = MeanDiff(aoPost.img, ao.img);
Gate.Info($"GTAO in the post chain     : {crateNo:F1} → {cratePost:F1} (mean |Δ| to the in-pass placement {postVsIn:F2})");
Gate.Check("gtao: post placement matches", crateNo - cratePost > 2 && postVsIn < 2.0, $"{crateNo:F1} → {cratePost:F1}, |Δ| {postVsIn:F2}");

// ── [look2] SAO (GtaoEffect.Method = Sao, WYRDMARK's TS AO_FS) ──
var aoSao = R("aosao");
double crateSao = Region(aoSao.img, .27f, .76f, .36f, .82f), skySao = Region(aoSao.img, .4f, .02f, .6f, .1f);
Gate.Info($"SAO at the crate's foot    : {crateNo:F1} → {crateSao:F1}; sky Δ {skySao - skyNo:F2}; mean |Δ| to GTAO {MeanDiff(aoSao.img, ao.img):F2}");
Gate.Check("sao: darkens contacts", crateNo - crateSao > 2, $"{crateNo:F1} → {crateSao:F1}");
Gate.Check("sao: leaves the sky alone", Math.Abs(skySao - skyNo) < 1, $"Δ {skySao - skyNo:F2}");

// ── [look2] the sun march (VolumetricFogSettings.SunMarch + VolumetricSunEffect) ──
var smD = R("sunmdbg"); var smDn = R("sunmdbgnosh");
var sm = R("sunm"); var sf = R("sunfro"); var s0 = R("sunnone");
double mLit = smD.img.MeanBrightness(), mLitNoSh = smDn.img.MeanBrightness();
int mPx = GateImage.CountDiffering(smD.img, smDn.img, 4);
double addMarch = sm.img.MeanBrightness() - s0.img.MeanBrightness(), addFroxel = sf.img.MeanBrightness() - s0.img.MeanBrightness();
Gate.Info($"sun march light (debug)    : {mLit:F1} shadowed vs {mLitNoSh:F1} unshadowed ({100.0 * mPx / smD.img.PixelCount:F1}% px differ)");
Gate.Info($"sun light added to the frame: march +{addMarch:F2} vs froxels +{addFroxel:F2}");
Gate.Check("sun march: shadowed through the cascades (shafts)", mLit > 1 && mLitNoSh > mLit + 0.5 && mPx > smD.img.PixelCount / 50, $"{mLit:F1} < {mLitNoSh:F1}");
Gate.Check("sun march: replaces the froxels' sun (counted once)", addMarch > 0.3 && addFroxel > 0.3 && addMarch < addFroxel * 2.5 && addMarch > addFroxel * 0.4, $"+{addMarch:F2} vs +{addFroxel:F2}");

// ── DOF ──
var dof = R("dof");
var noDof = R("nodof", "--scene", "camp", "--nodof", "--noao");
double sharpFar = Detail(noDof.img, .62f, .15f, .95f, .5f), blurFar = Detail(dof.img, .62f, .15f, .95f, .5f);   // trees 20–40 m
double sharpNear = Detail(noDof.img, .26f, .58f, .37f, .82f), keptNear = Detail(dof.img, .26f, .58f, .37f, .82f);  // the crates, 9.5 m
Gate.Info($"DOF detail far / near      : {sharpFar:F2} → {blurFar:F2} / {sharpNear:F2} → {keptNear:F2}");
Gate.Check("dof: blurs the far field", blurFar < sharpFar * 0.75, $"local contrast {sharpFar:F2} → {blurFar:F2}");
Gate.Check("dof: keeps the focus sharp", keptNear > sharpNear * 0.8, $"local contrast {sharpNear:F2} → {keptNear:F2}");
// [wyrdmark-fp-look] Material.BeforeOpaqueGrab: far bright points (DOF-blurred) under a dark alpha veil. In the transparent lane
// the veil is kept sharp and the DOF composites c + (blur − opaque) over it — the points' sharp cores are subtracted at full
// weight through a veil that only let 20 % of them in: dark-cored rings (WYRDMARK's eclipse stars). Drawn with the world (the
// flag), the veil is part of the DOF's source like three's main-scene transparents: soft points, nothing darker than the veil.
var dvRef = R("dofveilref"); var dvLane = R("dofveil"); var dvWorld = R("dofveilw");
var (bgL, darkL, peakL) = VeilStats(dvLane.img); var (bgW, darkW, peakW) = VeilStats(dvWorld.img);
double veilRef = Region(dvRef.img, .3f, .08f, .7f, .32f), veilW = Region(dvWorld.img, .3f, .08f, .7f, .32f);
Gate.Info($"DOF + veil over far points : lane bg {bgL} / {darkL} px under it / peak {peakL}; world bg {bgW} / {darkW} px under it / peak {peakW}; region {veilRef:F1} → {veilW:F1}");
Gate.Check("dof: a world-layer veil blurs with the world (no dark-cored points)", darkW <= 6 && darkL > 4 * Math.Max(1, darkW) && peakW > bgW + 8 && veilW < veilRef - 4,
           $"{darkW} px darker than the veil (lane: {darkL}), points +{peakW - bgW} over it, veil {veilRef:F1} → {veilW:F1}");

// ── TAA ──
var taa = R("taa", "--sunaz", "126", "--taa", "--noao", "--nodof", "--noshafts", "--frames", "48");
var noAa = R("noaa", "--sunaz", "126", "--msaa", "0", "--noao", "--nodof", "--noshafts", "--frames", "48");
var msaa = R("msaa", "--sunaz", "126", "--msaa", "4", "--noao", "--nodof", "--noshafts", "--frames", "48");
double dTaa = MeanDiff(taa.img, msaa.img), dNo = MeanDiff(noAa.img, msaa.img);
double jTaa = Jaggies(taa.img), jNo = Jaggies(noAa.img), jMsaa = Jaggies(msaa.img);
Gate.Info($"TAA vs MSAA×4 reference    : mean |Δ| {dTaa:F3} (no AA {dNo:F3}); edge steps {jTaa:F3} (no AA {jNo:F3}, MSAA {jMsaa:F3})");
Gate.Check("taa: anti-aliases edges", jTaa < jNo * 0.8, $"edge-step energy {jNo:F3} → {jTaa:F3}");
Gate.Check("taa: stays with the supersampled image", dTaa < 2.0, $"mean |Δ| to MSAA×4 {dTaa:F3} (no AA {dNo:F3})");

// ── exposure + LUT ──
var aeDay = R("aeday", "--sunaz", "126", "--aeread", "--stats", "--aestrength", "1", "--aemin", "0.05", "--aemax", "20", "--frames", "90");
var aeNight = R("aenight", "--scene", "camp", "--aeread", "--stats", "--aestrength", "1", "--aemin", "0.05", "--aemax", "20", "--frames", "90");
var aeCap = R("aecap", "--scene", "camp", "--aeread", "--stats", "--aestrength", "1", "--aemin", "0.05", "--aemax", "1.3", "--frames", "90");
float eDay = Exposure(aeDay.log, "aeday"), eNight = Exposure(aeNight.log, "aenight"), eCap = Exposure(aeCap.log, "aecap");
Gate.Info($"auto-exposure              : day ×{eDay:F2}, night ×{eNight:F2}, night capped at 1.3 → ×{eCap:F2}");
Gate.Check("exposure: adapts (darker scene → more exposure)", eNight > eDay * 1.5, $"day {eDay:F2}, night {eNight:F2}");
Gate.Check("exposure: limits hold (per-biome min / max)", eCap <= 1.3001f && eCap > 1.2f, $"capped ×{eCap:F3}");

var lutN = R("lutn", "--sunaz", "126", "--noae", "--lutneutral", "--novignette", "--nobloom");
var curve = R("curve", "--sunaz", "126", "--noae", "--nolut", "--novignette", "--nobloom");
var lutL = R("lutl", "--sunaz", "126", "--noae", "--lutlayer", "invert:0.5", "--frames", "40");
var lutL0 = R("lutl0", "--sunaz", "126", "--noae", "--lutlayer", "invert:0", "--frames", "40");
var lutC = R("lutc", "--sunaz", "126", "--noae", "--lutlayer", "cube:1", "--frames", "40");
double dLut = MeanDiff(lutN.img, curve.img); int pLut = GateImage.PeakDelta(lutN.img, curve.img);
double dLayer = MeanDiff(lutL.img, lutL0.img), spreadInv = lutL.img.ChannelSpread();
double dCube = MeanDiff(lutC.img, lutL0.img);
Gate.Info($"LUT (32³, log2) vs analytic: mean |Δ| {dLut:F3}, peak {pLut}; invert layer ×0.5: Δ {dLayer:F1}; .cube layer: Δ {dCube:F1}");
Gate.Check("lut: the baked grade equals the analytic curve", dLut < 1.0 && pLut <= 12, $"mean {dLut:F3} / peak {pLut}");
Gate.Check("lut: authored layers blend by weight", dLayer > 20 && dCube > 5, $"half-inverted Δ {dLayer:F1}, cube Δ {dCube:F1}");

// ── sun shafts ──
var sh = R("shafts", "--sunaz", "126", "--noao", "--nodof");
var noSh = R("noshafts", "--sunaz", "126", "--noao", "--nodof", "--noshafts");
double shaftAdd = Region(sh.img, .35f, .05f, .6f, .45f) - Region(noSh.img, .35f, .05f, .6f, .45f);
Gate.Info($"screen-space sun shafts    : +{shaftAdd:F2} toward the sun");
Gate.Check("shafts: brighten toward the sun", shaftAdd > 0.5, $"+{shaftAdd:F2}");

// ── costs (GPU ms per effect at the gate's size; a shared machine: indicative) ──
Gate.Blank();
foreach (var (sc, log) in batches)
{
    var fogMs = Gate.Text(log, @"\[batch\] base fogGpuMs=([0-9.]+) compute=(\w+)");
    var aoMs = Gate.Text(log, @"\[batch\] ao fogGpuMs=[0-9.]+ compute=\w+ gtaoMs=([0-9.]+)");
    if (fogMs != null) Gate.Info($"[{Gate.Backend}] {sc}: fog GPU {fogMs} ms (compute {Gate.Text(log, @"\[batch\] base fogGpuMs=[0-9.]+ compute=(\w+)")}), GTAO {aoMs} ms");
}
return Gate.Report($"POSTFX2 PASS [{Gate.Backend}] — volumetric fog, GTAO, DOF, TAA, auto-exposure, LUT grade, sun shafts each do their job",
                   $"POSTFX2 FAIL [{Gate.Backend}]");

(GateImage img, string log) R(string name, params string[] extra)
{
    // every variant comes from one of three batch runs (sketches/postfx2_test.cs --batch): the scene's process renders all
    // its variants, toggling settings at run time
    string sc = name is "camps" or "campsno" or "dof" or "nodof" or "aenight" or "aecap" or "dofveilref" or "dofveil" or "dofveilw" ? "camp" : name is "mist" or "mistl" or "mistg0" or "mistg" ? "veil" : "forest";
    if (!batches.TryGetValue(sc, out var log))
    {
        string dir = Gate.TempFile("pfx2_" + sc);
        Directory.CreateDirectory(dir);
        var args = new List<string> { "--batch", dir, "--shot", Path.Combine(dir, "last.png"), "--size", Size, "--dpr", "1", "--nostats",
                                      "--frames", sc == "forest" ? "800" : sc == "camp" ? "270" : "200" };
        if (sc == "forest") args.AddRange(new[] { "--sunaz", "126" });
        if (sc == "camp") args.AddRange(new[] { "--scene", "camp" });
        if (sc == "veil") args.AddRange(new[] { "--scene", "open", "--biome", "veil" });
        log = Gate.RunSketch("sketches/postfx2_test.cs", args.ToArray());
        batches[sc] = log;
        if (!Gate.Has(log, "[batch] done")) { Console.Error.WriteLine($"  batch {sc}: did not finish\n{log}"); Environment.Exit(1); }
    }
    string ppm = Path.Combine(Gate.TempFile("pfx2_" + sc), name + ".ppm");
    if (!File.Exists(ppm)) { Console.Error.WriteLine($"  {name}: no picture ({ppm})\n{log}"); Environment.Exit(1); }
    var r = (LoadPpm(ppm), log);
    cache[name] = r;
    return r;
}

static GateImage LoadPpm(string path)
{
    var b = File.ReadAllBytes(path);
    int pos = 0;
    string Tok() { while (char.IsWhiteSpace((char)b[pos])) pos++; int s0 = pos; while (!char.IsWhiteSpace((char)b[pos])) pos++; return System.Text.Encoding.ASCII.GetString(b, s0, pos - s0); }
    if (Tok() != "P6") throw new FormatException(path);
    int w = int.Parse(Tok()), h = int.Parse(Tok()); Tok(); pos++;
    return GateImage.FromRgb(w, h, b[pos..(pos + w * h * 3)]);
}

static double Region(GateImage im, float x0, float y0, float x1, float y1) => im.Crop(x0, y0, x1, y1).MeanBrightness();
// [wyrdmark-fp-look] mean blue gain of a over b in a region
static double BlueGain(GateImage a, GateImage b, float x0, float y0, float x1, float y1)
{
    var ca = a.Crop(x0, y0, x1, y1); var cb = b.Crop(x0, y0, x1, y1); double s = 0;
    for (int y = 0; y < ca.Height; y++) for (int x = 0; x < ca.Width; x++) s += ca[x, y].B - cb[x, y].B;
    return s / ca.PixelCount;
}
// [wyrdmark-fp-look] the veil over the far points: its level (median luma), the pixels clearly darker than it, the brightest
static (int bg, int dark, int peak) VeilStats(GateImage im)
{
    var c = im.Crop(.3f, .08f, .7f, .32f); var l = new int[c.PixelCount]; int i = 0;
    for (int y = 0; y < c.Height; y++) for (int x = 0; x < c.Width; x++) { var p = c[x, y]; l[i++] = (int)(0.2126 * p.R + 0.7152 * p.G + 0.0722 * p.B); }
    var s = (int[])l.Clone(); Array.Sort(s); int bg = s[s.Length / 2], dark = 0;
    foreach (var v in l) if (v < bg - 8) dark++;
    return (bg, dark, s[^1]);
}
static double Red(GateImage im, float x0, float y0, float x1, float y1)
{
    var c = im.Crop(x0, y0, x1, y1); double s = 0;
    for (int y = 0; y < c.Height; y++) for (int x = 0; x < c.Width; x++) { var p = c[x, y]; s += p.R - (p.G + p.B) * 0.5; }
    return s / c.PixelCount;
}
static double RegionDiff(GateImage a, GateImage b, float x0, float y0, float x1, float y1) => MeanDiff(a.Crop(x0, y0, x1, y1), b.Crop(x0, y0, x1, y1));
static double MeanDiff(GateImage a, GateImage b)
{
    double s = 0;
    for (int y = 0; y < a.Height; y++) for (int x = 0; x < a.Width; x++) { var p = a[x, y]; var q = b[x, y]; s += Math.Abs(p.R - q.R) + Math.Abs(p.G - q.G) + Math.Abs(p.B - q.B); }
    return s / (3.0 * a.PixelCount);
}
// mean absolute Laplacian of luminance (local detail)
static double Detail(GateImage im, float x0, float y0, float x1, float y1)
{
    var c = im.Crop(x0, y0, x1, y1); double s = 0; int n = 0;
    double L(int x, int y) { var p = c[x, y]; return 0.2126 * p.R + 0.7152 * p.G + 0.0722 * p.B; }
    for (int y = 1; y < c.Height - 1; y++) for (int x = 1; x < c.Width - 1; x++) { s += Math.Abs(4 * L(x, y) - L(x - 1, y) - L(x + 1, y) - L(x, y - 1) - L(x, y + 1)); n++; }
    return s / Math.Max(1, n);
}
// aliasing: energy of the second difference along rows where a strong edge is present (staircases are 1-px jumps)
static double Jaggies(GateImage im)
{
    double s = 0; int n = 0;
    double L(int x, int y) { var p = im[x, y]; return 0.2126 * p.R + 0.7152 * p.G + 0.0722 * p.B; }
    for (int y = 2; y < im.Height - 2; y++) for (int x = 2; x < im.Width - 2; x++)
    {
        double gx = L(x + 1, y) - L(x - 1, y), gy = L(x, y + 1) - L(x, y - 1);
        if (gx * gx + gy * gy < 400) continue;
        double d2 = Math.Abs(L(x, y + 1) - 2 * L(x, y) + L(x, y - 1)) + Math.Abs(L(x + 1, y) - 2 * L(x, y) + L(x - 1, y));
        s += d2 * d2; n++;
    }
    return n == 0 ? 0 : Math.Sqrt(s / n) / 255.0;
}
static float Exposure(string log, string step)
{
    var m = System.Text.RegularExpressions.Regex.Match(log, @"\[batch\] " + step + @" exposure=([0-9.]+)");
    return m.Success ? float.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
}
