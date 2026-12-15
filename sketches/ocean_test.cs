#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property AllowUnsafeBlocks=true
// [wyrdmark-ocean] The engine ocean's sketch + gate scenes (tools/check_ocean.cs).
//
//   dotnet run sketches/ocean_test.cs -- --scene noon --shot /tmp/o.png --size 1600x900 --nostats
//   scenes: noon | golden | night | storm | calm | shallows | boat | under | far
//   flags: --sea S (0..1 sea state)  --t SECONDS (wave clock)  --gate (print [ocean] stats)  --nohull  --noisland
using BdvEngine;
using System;
using System.Globalization;
using System.Numerics;
using System.Linq;
using BdvEngine.Physics3D;

var cli = Environment.GetCommandLineArgs();
string scene = Arg("--scene") ?? "noon";
int frame = 0;
int hullN = 0, hullWet = 0; float hullMaxTilt = 0, hullSub = 0;
double abA = 0, abB = 0; int abNA = 0, abNB = 0;
double bCpu = 0, bSel = 0, bEval = 0, bComp = 0, bGpu = 0, bCpuT = 0; long bAlloc0 = 0, bWaits0 = 0; int bN = 0;
OceanComponent ocean = null!;
Material? oceanMat = null;
SimObject? hull = null;
Hull? boat = null;

Sketch.Run(setup: w =>
{
    var cam = w.Camera;
    cam.Perspective(fovDegrees: 55, near: 0.2f, far: 9000f);
    var env = w.Environment;
    var rp = env.Pipeline;
    rp.Enabled = true; rp.OpaqueGrab = !Has("--nograb"); rp.Msaa = (int)Num("--msaa", 4);   // (--nograb / --msaa N: separate-process A/B)
    rp.TransparentAfterResolve = !Has("--notar");   // the transparent lane (the ocean) single-sampled after the MSAA resolve
    if (Has("--post"))   // WYRDMARK's E6 effects with the sea: TAA (first), GTAO in the world pass after the opaque lane, the froxel fog
    {
        rp.Post.Add(new TaaEffect());
        if (!Has("--noao")) rp.Post.Add(new GtaoEffect { Radius = 1.15f, Strength = 0.8f, Steps = 8 });
        var vf = rp.VolumetricFog;
        vf.Enabled = true; vf.DistanceDensity = 0.0004f; vf.HeightDensity = 0.0015f; vf.HeightFalloff = 0.08f; vf.Range = 220f;
    }
    rp.Post.Add(new BloomEffect { Strength = 0.18f, Threshold = 1.4f, Radius = 0.5f });
    rp.Post.Add(new ToneMapEffect { Curve = TonemapMode.AgX, Exposure = 1.0f });
    env.Shadows.Enabled = true; env.Shadows.Cascades = 3; env.Shadows.MaxDistance = 220f;   // (WYRDMARK: CSM, 3 cascades)
    env.Fog.Enabled = true; env.Fog.UseSkyColor = true; env.Fog.Density = 0.00035f;
    env.SkyGradient.Enabled = true;

    rp.Stats.FrameGpuTiming = (Has("--ocbench") || Has("--ab")) && !Has("--passstats") && !Has("--notiming");
    rp.Stats.GpuTiming = Has("--passstats");
    var oceanNode = new SimObject(w.NextId(), "ocean");
    ocean = new OceanComponent(new OceanWaves(7, cpuResolution: (int)Num("--cpures", 128), cpuBand: (float)Num("--cpuband", 0.5)));
    ocean.TimeGpu = Has("--ocbench") && Has("--computetime");
    if (Has("--nossr")) ocean.Look.ScreenSpaceReflections = false;
    if (Has("--tslook"))   // WYRDMARK's surface.ts lighting on the engine ocean (painted ripples, soft foam light, two-lobe glitter: self-lit)
    {
        ocean.Look.RippleNormals = 1; ocean.Look.DetailNormals = 0; ocean.Look.FoamSceneLit = false; ocean.Look.TwoLobeGlitter = true;
        ocean.SunGlow = 1; ocean.SunGlowCore = 0;
        ocean.Look.SunShadow = false; ocean.Look.ObjectGrid = 33f;   // [ocean4] surface.ts: no shadow on the water, objFac on its 33 m map grid
    }
    if (Has("--ridgetest"))   // [ocean4] a land ridge 40 m high between the camera and the sea beyond it: that sea is hidden
    {
        var lm = new OceanShoreMap(64, 64, new Vector2(-2600, -2600), 50f);
        Array.Fill(lm.Depth, 20f);
        for (int z = 0; z < 64; z++) for (int x = 0; x < 64; x++) { float wx = -2600 + x * 50f; if (wx >= -1100 && wx <= -1000) lm.Depth[z * 64 + x] = -40f; }
        lm.Version++;
        ocean.LandMap = lm;
        if (Has("--noocc")) ocean.Occlusion = false;
    }
    if (Has("--landtest"))   // a land map that is all land around (-1000, -1000): the sea there is culled — no patch, no GPU work
    {
        var lm = new OceanShoreMap(64, 64, new Vector2(-2600, -2600), 50f);
        Array.Fill(lm.Depth, -60f); lm.Version++;
        ocean.LandMap = lm;
    }
    if (Has("--nowakes")) ocean.Wakes = false;
    if (Has("--novcr")) ocean.VertexCatmullRom = false;
    if (Has("--oceanhidden")) ocean.Visible = false;
    if (Arg("--finest") != null) ocean.FinestSpacing = (float)Num("--finest", 0.25);
    if (Arg("--rangescale") != null) ocean.RangeScale = (float)Num("--rangescale", 2.4);
    if (!Has("--noocean")) { oceanNode.AddComponent(ocean); w.Scene.AddObject(oceanNode); oceanMat = ocean.Material; if (Has("--noshadowrecv")) oceanMat.ReceiveShadows = false; }

    float S = (float)Num("--sea", scene switch { "storm" => 0.85, "calm" => 0.1, "night" => 0.25, "golden" => 0.3, "boat" => 0.2, "shallows" => 0.18, _ => 0.2 });
    ocean.Sea.CopyFrom(OceanSeaState.FromSeaState(S, 0.6f));
    ocean.Clock = Num("--t", 30);
    Light(w, Arg("--light") ?? (Has("--golden") ? "golden" : Has("--night") ? "night" : scene));

    if (!Has("--noisland")) Island(w);
    if (Arg("--region") is string rgn) Region(rgn, new Vector3(2, 0, 31));   // (the region scenes' views look at it)
    Hull.AddedMassArg = (float)Num("--addedmass", 0);
    Hull.Model = Arg("--hullmodel") ?? "shape";
    if (!Has("--nohull")) { boat = new Hull(w, ocean, new Vector3(0, 0.2f, 30), Arg("--ship")); hull = boat.Node; }

    switch (scene)
    {
        case "storm": cam.Position = new Vector3(-30, 9, 70); cam.Target = new Vector3(20, 2, 0); break;
        case "golden": cam.Position = new Vector3(-20, 6, 60); cam.Target = new Vector3(60, 0, -120); break;
        case "night": cam.Position = new Vector3(-20, 5, 60); cam.Target = new Vector3(40, 0, -80); break;
        case "shallows": cam.Position = new Vector3(150, 9, 95); cam.Target = new Vector3(185, 0, 40); break;
        case "under": cam.Position = new Vector3(5, -2.5f, 40); cam.Target = new Vector3(5, 0.5f, 10); break;
        case "far": cam.Position = new Vector3(0, 60, 120); cam.Target = new Vector3(0, 0, -600); break;
        case "boat": cam.Position = new Vector3(-12, 5, 44); cam.Target = new Vector3(0, 0.5f, 30); break;
        default: cam.Position = new Vector3(-18, 7, 62); cam.Target = new Vector3(10, 0, 0); break;
    }
    if (Arg("--region") is string rg2)
    {
        // WYRDMARK's ocean viewer scenes (src/ocean/view.ts): fen dist 16 pitch 0.3 at a pool, cinder / frost dist 40 pitch 0.15–0.18
        switch (rg2)
        {
            case "fen": cam.Position = new Vector3(4, 4.8f, 46); cam.Target = new Vector3(4, 0.4f, 31); break;
            case "river": case "lake": cam.Position = new Vector3(0, 5.5f, 52); cam.Target = new Vector3(0, 0.3f, 30); break;
            default: cam.Position = new Vector3(0, 7f, 70); cam.Target = new Vector3(0, 0.5f, 31); break;
        }
    }
    if (Arg("--cam") is string cp && Arg("--look") is string lp)
    {
        var a = cp.Split(',').Select(v => float.Parse(v, CultureInfo.InvariantCulture)).ToArray(); var b = lp.Split(',').Select(v => float.Parse(v, CultureInfo.InvariantCulture)).ToArray();
        cam.Position = new Vector3(a[0], a[1], a[2]); cam.Target = new Vector3(b[0], b[1], b[2]);
    }
}, update: (w, dt) =>
{
    frame++;
    boat?.Step(ocean, (float)dt, frame);
    if (boat != null && (scene == "boat" || scene == "wake"))
    {
        var bp = boat.Node.Transform.Position; var f = boat.Forward; var sd = new Vector3(-f.Z, 0, f.X);
        w.Camera.Target = bp - f * 6f + new Vector3(0, 0.5f, 0);
        w.Camera.Position = bp + (scene == "wake" ? -f * 34f + sd * 10f + new Vector3(0, 14f, 0) : -f * 16f + sd * 13f + new Vector3(0, 5.5f, 0));
    }
    if (Has("--gate") && frame % 10 == 0) Console.WriteLine($"[ocean] frame={frame} " + ocean.Stats);
    if (boat != null && frame > 120)
    {
        var up = Vector3.Transform(Vector3.UnitY, boat.Node.Transform.Orientation);
        float tilt = MathF.Acos(Math.Clamp(up.Y, -1, 1)) * 180 / MathF.PI;
        hullN++; if (boat.Submerged > 0) hullWet++; hullMaxTilt = MathF.Max(hullMaxTilt, tilt); hullSub += boat.Submerged;
        if (frame == (int)Num("--frames", 30) - 1)
            Console.WriteLine(FormattableString.Invariant($"[hull] submerged={hullSub / hullN:F3} wet={hullWet / (float)hullN:F3} tilt={hullMaxTilt:F1} y={boat.Node.Transform.Position.Y:F2}"));
    }
    if (Has("--verify") && frame == (int)Num("--verify-frame", 20)) Verify();
    if (Has("--noocean")) { ocean.Update(dt); }   // (the CPU half still runs: buoyancy needs it; only the GPU half is absent)
    Bench(w);
    BenchAB(w);
    if (Has("--passstats") && frame == (int)Num("--frames", 120) - 2) Console.WriteLine("[pipe] " + w.Environment.Pipeline.Stats);
});

// --ab N [--abflag ssr|foam|detail|wakes|ocean]: from frame N, alternate 40-frame blocks A (everything) / B (the flag off;
// default: the whole ocean hidden), averaging the frame's GPU time over the last 30 frames of each block (timestamps land a
// few frames late) — the cost of the ocean (or of one feature) under the same GPU contention, in one process
void BenchAB(World w)
{
    if (Arg("--ab") is not string abs) return;
    int b0 = int.Parse(abs), end = (int)Num("--frames", 400) - 2;
    if (frame < b0) return;
    int blk = (frame - b0) / 40, inBlk = (frame - b0) % 40;
    bool b = (blk & 1) == 1;
    string flag = Arg("--abflag") ?? "ocean";
    ocean.Visible = !(b && flag == "ocean");
    ocean.Look.ScreenSpaceReflections = !(b && flag == "ssr");
    ocean.Look.Foam = b && flag == "foam" ? 0 : 1;
    ocean.Look.DetailNormals = b && flag == "detail" ? 0 : 1;
    ocean.Wakes = !(b && flag == "wakes");
    w.Environment.Pipeline.OpaqueGrab = !(b && flag == "grab");
    ocean.VertexCatmullRom = !(b && flag == "vcr") && !Has("--novcr");
    if (oceanMat != null) { oceanMat.ReceiveShadows = !(b && flag == "shadow"); oceanMat.FastShadowFilter = !(b && flag == "pcss"); }
    if (inBlk >= 10 && frame < end)
    {
        double g = w.Environment.Pipeline.Stats.FrameGpuMs;
        if (b) { abB += g; abNB++; } else { abA += g; abNA++; }
    }
    if (frame == end) Console.WriteLine(FormattableString.Invariant($"[ab] flag={flag} gpuA={abA / Math.Max(1, abNA):F3} gpuB={abB / Math.Max(1, abNB):F3} delta={abA / Math.Max(1, abNA) - abB / Math.Max(1, abNB):F3} blocks={abNA / 30}+{abNB / 30} stats={ocean.Stats}"));
}

// --bench N: average over frames [N, --frames − 2): the ocean's CPU update, CDLOD selection, CPU wave evaluation (its own
// thread), compute GPU ms (--computetime), the whole frame's GPU ms, patches / triangles, managed bytes allocated per frame
void Bench(World w)
{
    if (!Has("--ocbench")) return;   // (its own flag: the engine's --bench ends the run after its own sample — before frame N on a loaded machine)
    int b0 = (int)Num("--ocbench", 60), b1 = (int)Num("--frames", 240) - 2;
    if (frame == b0) { bAlloc0 = GC.GetAllocatedBytesForCurrentThread(); bWaits0 = ocean.Waves.SyncWaits; }
    if (frame > b0 && frame <= b1)
    {
        bCpu += ocean.Stats.CpuUpdateMs; bCpuT += ocean.Stats.CpuUpdateThreadMs; bSel += ocean.Stats.SelectMs; bEval += ocean.Waves.LastEvalMs; bComp += ocean.Stats.ComputeGpuMs;
        bGpu += w.Environment.Pipeline.Stats.FrameGpuMs; bN++;
    }
    if (frame == b1)
    {
        long alloc = GC.GetAllocatedBytesForCurrentThread() - bAlloc0;
        Console.WriteLine(FormattableString.Invariant($"[bench] ocean={(!Has("--noocean"))} frames={bN} cpuUpdateMs={bCpu / bN:F3} cpuThreadMs={bCpuT / bN:F3} waveWaits={ocean.Waves.SyncWaits - bWaits0} selectMs={bSel / bN:F3} waveEvalMs={bEval / bN:F3} computeGpuMs={bComp / bN:F3} frameGpuMs={bGpu / bN:F3} patches={ocean.Stats.Patches} tris={ocean.Stats.Triangles} allocBytesPerFrame={alloc / (double)bN:F1} oceanUpdateAllocB={ocean.Stats.UpdateAllocBytes} interactionMs={ocean.Stats.InteractionMs:F3} fieldMs={ocean.Stats.FieldMs:F3} glUploadMs={ocean.Stats.GlUploadMs:F3} glMipMs={ocean.Stats.GlMipMs:F3} matMs={ocean.Stats.GpuUpdateMs - ocean.Stats.FieldMs - ocean.Stats.InteractionMs:F3} evals={ocean.Waves.Evaluations}"));
    }
}

// CPU queries vs the GPU field that is drawn: the displacement textures read back (mip 0, bilinear like the vertex shader)
// against OceanWaves at the same wave time, at rest points and as surface heights at world points.
void Verify()
{
    var waves = ocean.Waves;
    double t = ocean.GpuFieldTime;
    waves.Evaluate(t);
    int N = ocean.GpuResolution;
    var tex = new float[3][];
    for (int c = 0; c < 3; c++) tex[c] = ocean.DebugReadDisplacement(c) ?? throw new Exception("no readback");
    Vector3 Gpu(float px, float pz)
    {
        var d = Vector3.Zero;
        for (int c = 0; c < 3; c++)
        {
            if ((waves.DebugCascadeMask & (1 << c)) == 0) continue;
            float L = OceanSpectrum.Sizes[c];
            float u = px / L * N, v = pz / L * N;
            int i0 = (int)MathF.Floor(u), j0 = (int)MathF.Floor(v); float fu = u - i0, fv = v - j0;
            Vector3 T(int i, int j) { i = ((i % N) + N) % N; j = ((j % N) + N) % N; int o = (j * N + i) * 4; return new Vector3(tex[c][o], tex[c][o + 1], tex[c][o + 2]); }
            if (c < 2 && !Has("--bilinear"))
            {   // the vertex shader's Catmull-Rom (oceanCR)
                float W(int k, float t) { float t2 = t * t, t3 = t2 * t; return k switch { 0 => -0.5f * t3 + t2 - 0.5f * t, 1 => 1.5f * t3 - 2.5f * t2 + 1f, 2 => -1.5f * t3 + 2f * t2 + 0.5f * t, _ => 0.5f * t3 - 0.5f * t2 }; }
                for (int j = 0; j < 4; j++) for (int i = 0; i < 4; i++) d += T(i0 - 1 + i, j0 - 1 + j) * (W(i, fu) * W(j, fv));
            }
            else d += Vector3.Lerp(Vector3.Lerp(T(i0, j0), T(i0 + 1, j0), fu), Vector3.Lerp(T(i0, j0 + 1), T(i0 + 1, j0 + 1), fu), fv);
        }
        return d;
    }
    // the drawn surface's height above (x, z): Newton on the GPU field (numerical Jacobian); NaN when it did not converge
    float GpuHeight(float x, float z)
    {
        float px = x, pz = z; const float e = 0.05f;
        for (int it = 0; it < 12; it++)
        {
            var d = Gpu(px, pz); float fx = px + d.X - x, fz = pz + d.Z - z;
            if (fx * fx + fz * fz < 1e-8f) break;
            var dx = (Gpu(px + e, pz) - Gpu(px - e, pz)) / (2 * e); var dz = (Gpu(px, pz + e) - Gpu(px, pz - e)) / (2 * e);
            float a = 1 + dx.X, b = dz.X, c = dx.Z, dd = 1 + dz.Z, det = a * dd - b * c;
            if (MathF.Abs(det) < 0.05f) { px -= fx * 0.5f; pz -= fz * 0.5f; continue; }
            px -= (dd * fx - b * fz) / det; pz -= (a * fz - c * fx) / det;
        }
        var g = Gpu(px, pz);
        return MathF.Abs(px + g.X - x) + MathF.Abs(pz + g.Z - z) < 1e-3f ? g.Y : float.NaN;
    }
    waves.DebugCascadeMask = (int)Num("--casmask", 7);
    var rng = new Random(5);
    double e2 = 0, ex2 = 0, sig = 0, emax = 0, h2 = 0, hmax = 0, hOk2 = 0, hInd2 = 0; int n = 3000, hOkN = 0, hIndN = 0;
    for (int i = 0; i < n; i++)
    {
        float px = (float)(rng.NextDouble() * 500 - 900), pz = (float)(rng.NextDouble() * 500 - 250);
        var g = Gpu(px, pz); var cpu = waves.DisplacementAtRest(px, pz, t);
        double e = g.Y - cpu.Y; e2 += e * e; emax = Math.Max(emax, Math.Abs(e)); sig += g.Y * g.Y;
        ex2 += (g.X - cpu.X) * (g.X - cpu.X) + (g.Z - cpu.Z) * (g.Z - cpu.Z);
        if (i < 600)
        {
            // the CPU's answer for world (px, pz): a rest point + a height. Does the drawn surface pass through it? The GPU field
            // at that rest point must displace onto (px, pz) and lift to that height (no second root-finder: at a folding
            // crest the surface has several sheets above one point and two solvers may pick different ones)
            waves.Sample(px, pz, t, out var cs);
            float rx = px - cs.Displacement.X, rz = pz - cs.Displacement.Z;
            var gd = Gpu(rx, rz);
            double he = gd.Y - (cs.Height - waves.SeaLevel);
            double hz = Math.Sqrt((rx + gd.X - px) * (rx + gd.X - px) + (rz + gd.Z - pz) * (rz + gd.Z - pz));
            h2 += he * he; hmax = Math.Max(hmax, Math.Abs(he));
            hOk2 += hz * hz; hOkN++;
            float gh = GpuHeight(px, pz);   // (kept: an independent GPU-side inversion, reported where it converges)
            if (float.IsFinite(gh) && cs.Jacobian >= 0.3f) { var d2 = gh - (cs.Height - waves.SeaLevel); hInd2 += d2 * d2; hIndN++; }
        }
    }
    Console.WriteLine(FormattableString.Invariant($"[verify] backend={(ocean.GpuCompute ? "compute" : "cpu-upload")} res={N} signalRms={Math.Sqrt(sig / n):F4} restDyRms={Math.Sqrt(e2 / n):F4} restDyMax={emax:F4} restDxzRms={Math.Sqrt(ex2 / n):F4} heightRms={Math.Sqrt(h2 / 600):F4} heightMax={hmax:F4} horizRms={Math.Sqrt(hOk2 / Math.Max(1, hOkN)):F4} indepHeightRms={Math.Sqrt(hInd2 / Math.Max(1, hIndN)):F4} indepPoints={hIndN}"));
    if (Has("--dtscan"))
        for (int k = -3; k <= 3; k++)
        {
            double tt = t + k / 60.0, ee = 0; var r2 = new Random(9);
            for (int i = 0; i < 800; i++) { float px = (float)(r2.NextDouble() * 500 - 900), pz = (float)(r2.NextDouble() * 500 - 250); var g = Gpu(px, pz); var c = waves.DisplacementAtRest(px, pz, tt); ee += (g.Y - c.Y) * (g.Y - c.Y); }
            Console.WriteLine(FormattableString.Invariant($"[verify] dt={k}/60 restDyRms={Math.Sqrt(ee / 800):F4}"));
        }
    if (Has("--diag"))
    {
        var r3 = new Random(11); double gc = 0, cc = 0, gg = 0;
        for (int i = 0; i < 1500; i++) { float px = (float)(r3.NextDouble() * 500 - 900), pz = (float)(r3.NextDouble() * 500 - 250); var g = Gpu(px, pz); var c = waves.DisplacementAtRest(px, pz, t); gc += g.Y * c.Y; cc += c.Y * c.Y; gg += g.Y * g.Y; }
        Console.WriteLine(FormattableString.Invariant($"[verify] slope gpu/cpu={gc / cc:F4} corr={gc / Math.Sqrt(cc * gg):F5}"));
        foreach (var (ox, oz) in new[] { (0.25f, 0f), (-0.25f, 0f), (0f, 0.25f), (0f, -0.25f), (1f, 0f), (0f, 1f) })
        {
            var r4 = new Random(11); double ee = 0;
            for (int i = 0; i < 800; i++) { float px = (float)(r4.NextDouble() * 500 - 900), pz = (float)(r4.NextDouble() * 500 - 250); var g = Gpu(px, pz); var c = waves.DisplacementAtRest(px + ox, pz + oz, t); ee += (g.Y - c.Y) * (g.Y - c.Y); }
            Console.WriteLine(FormattableString.Invariant($"[verify] shift ({ox},{oz}) restDyRms={Math.Sqrt(ee / 800):F4}"));
        }
        // a texel of cascade 2 only: GPU texel vs CPU direct sum of cascade-2-free total? print raw spectra sizes instead
        Console.WriteLine(FormattableString.Invariant($"[verify] applied v={waves.AppliedVersion} wind={waves.Applied.WindSpeed:F2} amp={waves.AppliedParams.AmpScale:F4}"));
    }
    // CPU FFT vs a direct sum over the CPU's modes (the FFT, the packing, the time phases)
    double f2 = 0, fmax = 0;
    for (int i = 0; i < 8; i++)
    {
        int gx = rng.Next(128), gz = rng.Next(128);
        float px = gx * OceanSpectrum.Sizes[2] / 128f, pz = gz * OceanSpectrum.Sizes[2] / 128f;
        var a = waves.DisplacementAtRest(px, pz, t); var b = waves.DirectDisplacement(px, pz, t);
        double e = (a - b).Length(); f2 += e * e; fmax = Math.Max(fmax, e);
    }
    Console.WriteLine(FormattableString.Invariant($"[verify] fftVsDirect rms={Math.Sqrt(f2 / 8):F5} max={fmax:F5}"));
}

void Light(World w, string sc)
{
    var env = w.Environment;
    var sky = env.SkyGradient;
    switch (sc)
    {
        case "golden":
            w.Add(new DirectionalLight(new Vector3(-0.55f, -0.16f, 0.82f), new Vector3(1.0f, 0.62f, 0.34f) * 3.2f));
            sky.Zenith = new Vector3(0.22f, 0.28f, 0.48f); sky.Horizon = new Vector3(1.0f, 0.62f, 0.38f); sky.SunGlow = 1.6f;
            env.Ambient = new Vector3(0.32f, 0.26f, 0.26f); break;
        case "night":
            w.Add(new DirectionalLight(new Vector3(0.3f, -0.45f, 0.85f), new Vector3(0.45f, 0.55f, 0.8f) * 0.35f));
            sky.Zenith = new Vector3(0.006f, 0.01f, 0.025f); sky.Horizon = new Vector3(0.02f, 0.03f, 0.06f); sky.SunGlow = 0.3f;
            env.Ambient = new Vector3(0.025f, 0.03f, 0.05f); ocean.Night = 1; break;
        case "storm":
            w.Add(new DirectionalLight(new Vector3(0.2f, -0.8f, 0.5f), new Vector3(0.6f, 0.65f, 0.72f) * 1.2f));
            sky.Zenith = new Vector3(0.22f, 0.25f, 0.29f); sky.Horizon = new Vector3(0.36f, 0.39f, 0.43f); sky.SunGlow = 0.1f;
            env.Ambient = new Vector3(0.38f, 0.40f, 0.45f); env.Fog.Density = 0.0018f; ocean.Rain = 0.8f; break;
        // the region scenes' weather (WYRDMARK: fen_rain, cinder_clear, frost_clear)
        case "fen":
            w.Add(new DirectionalLight(new Vector3(-0.3f, -0.8f, -0.5f), new Vector3(0.75f, 0.8f, 0.62f) * 0.6f));
            sky.Zenith = new Vector3(0.16f, 0.19f, 0.13f); sky.Horizon = new Vector3(0.21f, 0.25f, 0.17f); sky.SunGlow = 0.02f;
            env.Ambient = new Vector3(0.20f, 0.23f, 0.16f); env.Fog.Density = 0.012f; break;
        case "cinder":
            w.Add(new DirectionalLight(new Vector3(-0.4f, -0.7f, -0.5f), new Vector3(1.0f, 0.9f, 0.82f) * 2.2f));
            sky.Zenith = new Vector3(0.42f, 0.48f, 0.56f); sky.Horizon = new Vector3(0.70f, 0.74f, 0.76f); sky.SunGlow = 0.2f;
            env.Ambient = new Vector3(0.40f, 0.42f, 0.46f); env.Fog.Density = 0.0012f; break;
        case "frost":
            w.Add(new DirectionalLight(new Vector3(-0.35f, -0.6f, -0.6f), new Vector3(0.9f, 0.94f, 1.0f) * 2.0f));
            sky.Zenith = new Vector3(0.48f, 0.56f, 0.66f); sky.Horizon = new Vector3(0.78f, 0.80f, 0.82f); sky.SunGlow = 0.15f;
            env.Ambient = new Vector3(0.46f, 0.50f, 0.56f); env.Fog.Density = 0.0008f; break;
        default:
            w.Add(new DirectionalLight(new Vector3(-0.35f, -0.85f, -0.4f), new Vector3(1.0f, 0.96f, 0.88f) * 3.4f));
            sky.Zenith = new Vector3(0.18f, 0.36f, 0.75f); sky.Horizon = new Vector3(0.62f, 0.74f, 0.88f); sky.SunGlow = 0.8f;
            env.Ambient = new Vector3(0.42f, 0.47f, 0.56f); break;
    }
    env.Sky = sky.Horizon;
}

void Island(World w)
{
    // a low sandy island with a gentle beach (shore foam, turquoise shallows) + a rock
    int n = 220; float size = 760f; var cx = 200f; var cz = -10f;
    var verts = new float[(n + 1) * (n + 1) * 8];
    var idx = new uint[n * n * 6];
    float H(float x, float z)
    {
        float r = MathF.Sqrt((x - cx) * (x - cx) + (z - cz) * (z - cz));
        float hgt = 9f * MathF.Exp(-r * r / (2 * 55f * 55f)) - 40.5f + 34f * MathF.Exp(-r * r / (2 * 120f * 120f));
        hgt += 0.6f * MathF.Sin(x * 0.07f) * MathF.Cos(z * 0.05f);
        return hgt;
    }
    for (int j = 0; j <= n; j++)
        for (int i = 0; i <= n; i++)
        {
            float x = cx - size / 2 + size * i / n, z = cz - size / 2 + size * j / n, y = H(x, z);
            float e = 0.5f;
            var nrm = Vector3.Normalize(new Vector3(H(x - e, z) - H(x + e, z), 2 * e, H(x, z - e) - H(x, z + e)));
            int o = (j * (n + 1) + i) * 8;
            verts[o] = x; verts[o + 1] = y; verts[o + 2] = z; verts[o + 3] = nrm.X; verts[o + 4] = nrm.Y; verts[o + 5] = nrm.Z; verts[o + 6] = x / 8; verts[o + 7] = z / 8;
        }
    int k = 0;
    for (int j = 0; j < n; j++)
        for (int i = 0; i < n; i++)
        {
            uint a = (uint)(j * (n + 1) + i), b = a + 1, c = a + (uint)(n + 1), d = c + 1;
            idx[k++] = a; idx[k++] = c; idx[k++] = b; idx[k++] = b; idx[k++] = c; idx[k++] = d;
        }
    var sand = Materials.New("isle.sand", new Color(196, 178, 140)).WithPhysical(0, 0.9f);
    w.Add(new Mesh(verts, idx), sand);
    var rock = Materials.New("isle.rock", new Color(110, 108, 104)).WithPhysical(0, 0.8f);
    w.Add(Primitives.Sphere(20, 14).Mesh, rock).At(cx - 20, 2, cz + 10).Scale(14, 9, 11);
    // the ocean knows the seabed: long swell dies on the shelf
    var shore = new OceanShoreMap(160, 160, new Vector2(cx - 400, cz - 400), 5f);
    shore.Bake(H, 0f);
    ocean.Shore = shore;
    // a seabed far below for the open sea (deep navy, not sky through the water)
    var bed = Materials.New("seabed", new Color(60, 70, 60)).WithPhysical(0, 1f);
    w.Add(Primitives.Plane(4000).Mesh, bed).At(0, -40, 0);
}

// --region fen|cinder|frost|river|lake [--regionr R]: that region look (OceanRegionLook presets: WYRDMARK's biome waters) within R m
// of the view's target, a 120 m soft border to the open sea; fens and rivers are still water (the shore map's openness)
void Region(string name, Vector3 at)
{
    var look = name switch { "fen" => OceanRegionLook.Rotfen, "cinder" => OceanRegionLook.Cinderwaste, "frost" => OceanRegionLook.Frostmark, "river" => OceanRegionLook.River, _ => OceanRegionLook.Lake };
    ocean.Regions[0] = look;
    float r0 = (float)Num("--regionr", 260);
    var c = new Vector2(at.X, at.Z);
    float Wt(float x, float z) { float d = Vector2.Distance(new Vector2(x, z), c); float t = Math.Clamp((d - (r0 - 60)) / 120f, 0, 1); return 1 - t * t * (3 - 2 * t); }
    var map = new OceanRegionMap(160, 160, c - new Vector2(800, 800), 10f);
    map.Bake((x, z) => new Vector4(Wt(x, z), 0, 0, 0));
    ocean.RegionMap = map;
    float calm = name switch { "fen" => 0.92f, "river" => 0.85f, "lake" => 0.8f, _ => 0f };
    if (calm > 0)
    {
        var sh = ocean.Shore ?? new OceanShoreMap(160, 160, c - new Vector2(800, 800), 10f);
        for (int j = 0; j < sh.Height; j++)
            for (int i = 0; i < sh.Width; i++)
                sh.Openness[j * sh.Width + i] *= 1 - calm * Wt(sh.Origin.X + i * sh.CellSize, sh.Origin.Y + j * sh.CellSize);
        sh.Version++;
        ocean.Shore = sh;
    }
    if (name == "fen") ocean.Rain = 0.5f;
}

bool Has(string f) => Array.IndexOf(cli, f) >= 0;
string? Arg(string f) { int i = Array.IndexOf(cli, f); return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : null; }
double Num(string f, double d) => Arg(f) is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : d;

/// <summary>A floating hull. <c>--ship karve|longship|drakkar|raft</c>: the REAL WYRDMARK ship exported by port-assets
/// (wyrdmark/port-assets/glb/ships/*.glb drawn; its hull piece, glb/pieces/*.glb, measured for the physics) sailed with
/// WYRDMARK's own parameters (src/sailing/defs.ts + ship.ts forces(): hull drag c1/c2, keel clat, the sail at its centre
/// of effort, a rudder holding the course) as a Physics3D (Jolt) body: OpenHull collision + the hull-shape buoyancy
/// (<c>--hullmodel probe</c>: ship.ts's probe-point model) on the ocean's CPU waves (OceanWater), and the wake
/// (OceanComponent.Wake). Without a ship: the engine test rig's placeholder box (rig shots only).</summary>
sealed class Hull
{
    public readonly SimObject Node; public readonly SimObject? Mast;
    public float Submerged;
    public static float AddedMassArg;
    public static string Model = "shape";
    readonly bool _real;
    readonly float Mass, Len, Beam, Draft, C1, C2, Clat, Vmax, DeckY, Turn;
    readonly Vector3 _ce;
    readonly PhysicsWorld3D _w;
    readonly BodyHandle _b;
    readonly OceanWater _water;
    Vector3 _course;
    public Vector3 Forward { get { var f = Vector3.Transform(_real ? Vector3.UnitZ : -Vector3.UnitZ, _w.GetRotation(_b)); f.Y = 0; return Vector3.Normalize(f); } }
    public PhysicsWorld3D World => _w;
    public BodyHandle Body => _b;
    public Hull(World w, OceanComponent ocean, Vector3 p, string? ship)
    {
        string dir = System.IO.Path.GetFullPath("sketches/assets/wyrdmark-ships");   // copies of wyrdmark/port-assets (exported, never remodelled)
        string? glb = ship != null && System.IO.Directory.Exists(dir) ? System.IO.Directory.GetFiles(dir, ship + ".*.glb").FirstOrDefault() : null;
        string? piece = ship != null && System.IO.Directory.Exists(dir + "/pieces") ? System.IO.Directory.GetFiles(dir + "/pieces", ship + ".*.glb").FirstOrDefault() : null;
        _w = new PhysicsWorld3D(new Physics3DSettings { Threads = 2 });
        _water = new OceanWater(ocean.Waves);
        _w.Water = _water;
        PhysicsShape shape; BuoyancyDesc bd;
        if (glb != null && piece != null)
        {
            _real = true;
            // src/sailing/defs.ts: mass, draft, depthFull, deckY, c1, c2, clat, vmax, turn, mast z, yard y, sail h
            (float L, float B, float mass, float draft, float full, float deck, float c1, float c2, float clat, float vmax, float turn, float mz, float yy, float sh) d = ship switch
            {
                "longship" => (19f, 4.4f, 5200f, 0.55f, 1.05f, 0.68f, 0.06f, 0.009f, 1.8f, 10f, 0.32f, 0.8f, 11.7f, 7.0f),
                _ => (10.6f, 2.9f, 1800f, 0.42f, 0.85f, 0.5f, 0.08f, 0.012f, 1.6f, 8f, 0.45f, 0.45f, 7.0f, 4.3f),
            };
            Mass = d.mass; Len = d.L; Beam = d.B; Draft = d.draft; DeckY = d.deck; C1 = d.c1; C2 = d.c2; Clat = d.clat; Vmax = d.vmax; Turn = d.turn;
            _ce = new Vector3(0, d.deck + (d.yy - d.deck - d.sh * 0.5f) * 0.32f, d.mz);
            Node = w.Load(glb).At(p.X, p.Y, p.Z).Object;
            var pos = GlbPositions(piece);
            var oh = OpenHull.FromMesh(pos, new OpenHullOptions { DeckY = d.deck, MaxHullY = d.deck + 2.1f, Sections = 12, Mass = d.mass, Draft = d.draft, FullDepth = d.full });
            shape = oh.Shape;
            bd = Model == "probe" ? oh.Buoyancy(damping: 2.4f, drag: 0.06f, lateral: 0f, fullDepth: d.full) : oh.ShapeBuoyancy();
            Console.WriteLine(FormattableString.Invariant($"[hull] {ship}: {System.IO.Path.GetFileName(piece)} → {oh.Parts} parts, {oh.Sections!.Count} sections (volume scale {oh.Sections.VolumeScale:F2}), model {Model}"));
        }
        else
        {
            // [engine test rig — placeholder geometry] a karve-sized box
            Mass = 2600f; Len = 11f; Beam = 3f; Draft = 0.4f; DeckY = 0.55f; C1 = 0.08f; C2 = 0.012f; Clat = 1.4f; Vmax = 7f; Turn = 0.45f; _ce = new Vector3(0, 2f, 0);
            var wood = Materials.New("hull.wood", new Color(120, 82, 52)).WithPhysical(0, 0.8f);
            Node = w.Add(Primitives.Cube().Mesh, wood).Scale(Beam, 1.1f, Len).At(p.X, p.Y, p.Z).Object;
            var mast = Materials.New("hull.mast", new Color(90, 64, 40)).WithPhysical(0, 0.8f);
            Mast = w.Add(Primitives.Cube().Mesh, mast).Scale(0.16f, 7f, 0.16f).At(p.X, p.Y + 4, p.Z).Object;
            shape = PhysicsShape.Box(new Vector3(Beam / 2, 0.55f, Len / 2));
            var pts = new System.Collections.Generic.List<Vector3>();
            for (int i = 0; i < 5; i++) for (int sd = -1; sd <= 1; sd += 2) pts.Add(new Vector3(sd * Beam * 0.42f, -0.5f, (i / 4f - 0.5f) * Len * 0.88f));
            bd = BuoyancyDesc.Hull(pts.ToArray(), volume: 9f, fullDepth: 1.1f, damping: 2.2f, drag: 0.5f);
        }
        ocean.Waves.Sample(p.X, p.Z, out var s0);
        // ship.ts initPhysics(): Rapier's additional mass properties — box inertia × 1.5, roll × 1.6 more
        float hh = (_real ? (Len < 15 ? 1.15f : 1.55f) : 1.1f) + 0.5f, kk = 1.5f;
        var inertia = new Vector3(Mass / 12 * (hh * hh + Len * Len) * kk, Mass / 12 * (Beam * Beam + Len * Len) * kk, Mass / 12 * (Beam * Beam + hh * hh) * kk * 1.6f);
        _b = _w.CreateBody(RigidBodyDesc.Dynamic(shape, new Vector3(p.X, s0.Height - Draft + 0.05f, p.Z), Quaternion.Identity, mass: Mass) with { AllowSleep = false, AngularDamping = 0.55f, LinearDamping = 0.02f, Inertia = inertia });
        _w.SetBuoyancy(_b, bd);
        _course = _real ? Vector3.UnitZ : -Vector3.UnitZ;
        _w.PreStep += (pw, dt) => Forces(dt);
    }
    public void Step(OceanComponent ocean, float dt, int frame)
    {
        if (dt <= 0) return;
        _water.ClockOffset = ocean.Clock - _w.Time;   // wave time = the ocean's clock at each physics step
        _w.Advance(dt);
        _w.GetPose(_b, out var pos, out var rot);
        Submerged = _w.GetSubmerged(_b);
        Node.Transform.Position = pos; Node.Transform.UseOrientation = true; Node.Transform.Orientation = rot;
        if (Mast != null) { Mast.Transform.Position = pos + Vector3.Transform(new Vector3(0, 4f, -0.5f), rot); Mast.Transform.UseOrientation = true; Mast.Transform.Orientation = rot; }
        var fwd = Forward;
        var v = _w.GetLinearVelocity(_b);
        float speed = new Vector2(v.X, v.Z).Length();
        var bow = pos + fwd * Len * 0.46f + new Vector3(0, Draft, 0);
        ocean.Wake(bow, fwd, speed, Beam * 0.85f);
    }
    /// <summary>ship.ts forces(): hull drag, keel, a full sail with the wind astern-quartering (the wave direction), the rudder
    /// holding the start course.</summary>
    void Forces(float dt)
    {
        var w = _w; var b = _b;
        float sub = w.GetSubmerged(b);
        float wet = Model == "probe" || !_real ? MathF.Min(1, MathF.Min(1, sub * 2.4f) * 1.5f) : MathF.Min(1, sub);
        var q = w.GetRotation(b);
        var f = Vector3.Transform(_real ? Vector3.UnitZ : -Vector3.UnitZ, q); f.Y = 0; f = f.LengthSquared() < 1e-6f ? Vector3.UnitZ : Vector3.Normalize(f);
        var l = new Vector3(f.Z, 0, -f.X);
        var lv = w.GetLinearVelocity(b);
        var pos = w.GetPosition(b);
        // ship.ts: drag and keel relative to the water (ocean.flowAt: the waves' orbital velocity), × wet
        if (_water.Sample(pos, w.Time, out var wsm) && wsm.Wet) lv -= new Vector3(wsm.Velocity.X, 0, wsm.Velocity.Z) * wet;
        float vf = Vector3.Dot(lv, f), vl = Vector3.Dot(lv, l);
        w.AddForce(b, f * (-Mass * (C1 * vf + C2 * vf * MathF.Abs(vf)) * wet));
        w.AddForce(b, l * (-Mass * Clat * vl * wet), pos + Vector3.Transform(new Vector3(0, 0.1f, 0), q));
        float vt = Vmax * 0.9f;
        if (wet > 0.05f)
        {
            w.AddForce(b, f * (Mass * (C1 * vt + C2 * vt * vt) * wet), pos + Vector3.Transform(_ce, q));
        }
        float err = MathF.Atan2(Vector3.Cross(f, _course).Y, Vector3.Dot(f, _course));
        float rudder = Math.Clamp(-err * 2f, -1, 1);
        float eff = MathF.Min(1, 0.22f + MathF.Abs(vf) / (Vmax * 0.45f));
        float wT = -rudder * Turn * eff * MathF.Max(0.2f, wet);
        float Iy = Mass * (Len * Len + Beam * Beam) / 12f;
        w.AddAngularImpulse(b, new Vector3(0, Iy * (wT - w.GetAngularVelocity(b).Y) * MathF.Min(1, 2.6f * dt) * (wet > 0.05f ? 1 : 0.1f), 0));
    }
    static Vector3[] GlbPositions(string path)
    {
        var bytes = System.IO.File.ReadAllBytes(path);
        int jl = BitConverter.ToInt32(bytes, 12);
        var j = System.Text.Json.JsonDocument.Parse(new ReadOnlyMemory<byte>(bytes, 20, jl)).RootElement;
        int bin = 20 + jl + 8;
        var list = new System.Collections.Generic.List<Vector3>();
        foreach (var mesh in j.GetProperty("meshes").EnumerateArray())
            foreach (var prim in mesh.GetProperty("primitives").EnumerateArray())
            {
                var acc = j.GetProperty("accessors")[prim.GetProperty("attributes").GetProperty("POSITION").GetInt32()];
                var bv = j.GetProperty("bufferViews")[acc.GetProperty("bufferView").GetInt32()];
                int off = bin + (bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0) + (acc.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0);
                int stride = bv.TryGetProperty("byteStride", out var st) ? st.GetInt32() : 12, count = acc.GetProperty("count").GetInt32();
                for (int i = 0; i < count; i++) list.Add(new Vector3(BitConverter.ToSingle(bytes, off + i * stride), BitConverter.ToSingle(bytes, off + i * stride + 4), BitConverter.ToSingle(bytes, off + i * stride + 8)));
            }
        return list.ToArray();
    }
}
