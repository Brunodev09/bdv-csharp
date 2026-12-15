#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-cloth] The engine cloth on WYRDMARK's EXPORTED assets (wyrdmark/port-assets, copied to the gitignored
// sketches/assets/wyrdmark-cloth: hero bodies with their clips, the cape cloth grids + their exported constraint data and
// swatches, the karve, banners). Materials are "raw export, neutral" (the swatch arrays are E11's), except the capes,
// banners and sail, which get their own exported swatch / map PNG.
//
//   dotnet run sketches/cloth_test.cs -- --scene capes --shot /tmp/c.png --size 1600x900 --nostats
//   scenes: capes (9 capes from behind walking into the wind, = viewer.html?view=armor&show=capes)
//           run (5 caped runners circling, = show=run) · clip (one hero: --anim run|jog|roll|swim|jump, --cape <id>)
//           sail (the karve under sail on the ocean, its sail = cloth in the apparent wind) · banners (wall banners + war
//           banner + tapestry in a gusty wind) · rig (engine test rig — placeholder geometry: a code Humanoid + a grid cape)
//   flags: --wind 0..1 --wdir DEG (towards; 270 = WYRDMARK's default) --anim CLIP --body 0|1 --gpu|--cpu --stats
//          --cam x,y,z --look x,y,z --t SECONDS (warm-up before the shot, default 3) --gusts N (fronts/min)
using BdvEngine;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;

var cli = Environment.GetCommandLineArgs();
string scene = Arg("--scene") ?? "capes";
string dir = Path.GetFullPath("sketches/assets/wyrdmark-cloth");
var data = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "capes.json"))).RootElement;
string animName = Arg("--anim") ?? (scene is "run" ? "run" : scene is "clip" ? "run" : scene is "rig" ? "Run" : "walk");
float windS = (float)Num("--wind", scene == "sail" ? 0.45 : scene == "banners" ? 0.5 : 0.55);
float wdir = (float)(Num("--wdir", 270) * Math.PI / 180);
int body = (int)Num("--body", 0);
var heroes = new List<(SimObject Root, Animator Anim)>();
var runners = new List<(SimObject Root, Animator Anim)>();
var cloths = new List<ClothComponent>();
OceanComponent? ocean = null; SimObject? ship = null; ClothComponent? sail = null;
int frame = 0; double clock = 0;
float warm = (float)Num("--t", 3);
string[] CAPES = { "cape_hart", "cape_gloamtroll", "cape_wolf", "cape_woolhorn", "cape_linen", "cape_feather", "cape_ash", "cape_rime", "ashwalker_cloak" };

if (Has("--cpu")) ClothSystem.UseGpu = false;
if (Has("--stats")) ClothGpu.TimeGpu = !Has("--notime");
double frameGpu = 0; int frameGpuN = 0;

Sketch.Run(setup: w =>
{
    var env = w.Environment;
    env.Shadows.Enabled = true; env.Shadows.Cascades = 3; env.Shadows.MaxDistance = 60f;
    env.SkyGradient.Enabled = true;
    w.Add(new DirectionalLight(new Vector3(-0.35f, -0.85f, 0.4f), new Vector3(1.0f, 0.96f, 0.88f) * 3.0f));
    env.SkyGradient.Zenith = new Vector3(0.30f, 0.42f, 0.62f); env.SkyGradient.Horizon = new Vector3(0.72f, 0.76f, 0.80f); env.SkyGradient.SunGlow = 0.6f;
    env.Ambient = new Vector3(0.48f, 0.50f, 0.55f);
    env.Sky = env.SkyGradient.Horizon;
    env.Fog.Enabled = true; env.Fog.UseSkyColor = true; env.Fog.Density = scene == "sail" ? 0.0006f : 0.012f;
    var rp = env.Pipeline; rp.Enabled = true; rp.Msaa = 4;
    rp.Post.Add(new ToneMapEffect { Curve = TonemapMode.AgX, Exposure = 1.0f });

    var wind = WindField.Default;
    wind.Direction = wdir; wind.Strength = windS; wind.GustRate = (float)Num("--gusts", scene == "banners" ? 3 : 0);
    WindShader.Install();

    var cam = w.Camera;
    cam.Perspective(fovDegrees: 50, near: 0.1f, far: 3000f);
    if (scene != "sail" && scene != "all")
    {
        var ground = Materials.New("cloth.ground", new Color(118, 110, 98)).WithPbr(0, 0.92f);
        w.Add(Primitives.Plane(80).Mesh, ground);
    }
    switch (scene)
    {
        case "all":
        {
            // every test in one world (one game slot, many views: --views name@frame;…): the sea with the karve, and a
            // raised stone plinth (top y = 3) with the cape row, the runners, a roller and a swimmer, the banner wall
            var oceanNode = new SimObject(w.NextId(), "ocean");
            ocean = new OceanComponent(seed: 7);
            ocean.Sea.CopyFrom(OceanSeaState.FromSeaState((float)Num("--sea", 0.22), wdir));
            oceanNode.AddComponent(ocean); w.Scene.AddObject(oceanNode);
            rp.OpaqueGrab = true; env.Fog.Density = 0.0012f; env.Shadows.MaxDistance = 90f;
            Wyrd._shipPos = new Vector3(-10, 0, 70);
            (ship, sail) = Wyrd.Karve(w, dir);
            cloths.Add(sail);
            var stone = Materials.New("cloth.plinth", new Color(132, 124, 112)).WithPbr(0, 0.9f);
            w.Add(Primitives.Cube().Mesh, stone).Scale(64f, 6f, 40f).At(2f, 0f, -4f);
            const float Y = 3f;
            for (int i = 0; i < CAPES.Length; i++)
            {
                var h = Wyrd.Hero(w, dir, body, new Vector3((i - (CAPES.Length - 1) / 2f) * 1.45f, Y, 0));
                h.Anim.Play("walk"); h.Anim.Seek(i * 0.29f);
                heroes.Add(h);
                cloths.Add(Wyrd.Cape(w, data, dir, h, CAPES[i] + $"_b{body}_v0", body));
            }
            for (int i = 0; i < 5; i++)
            {
                var h = Wyrd.Hero(w, dir, body, new Vector3(0, Y, -12));
                h.Anim.Play("run"); h.Anim.Seek(i * 0.2f);
                runners.Add(h);
                cloths.Add(Wyrd.Cape(w, data, dir, h, CAPES[(i * 2) % CAPES.Length] + $"_b{body}_v0", body));
            }
            foreach (var (clip, at, capeId) in new[] { ("roll", new Vector3(-15, Y, 3), "cape_linen"), ("swim", new Vector3(-15, Y + 0.6f, -6), "cape_wolf"), ("jump", new Vector3(-21, Y, 3), "cape_feather"), ("sprint_run", new Vector3(-21, Y, -6), "cape_rime") })
            {
                var h = Wyrd.Hero(w, dir, body, at);
                h.Anim.Play(clip == "sprint_run" ? "run" : clip); if (clip == "sprint_run") h.Anim.Speed = 1.35f;
                heroes.Add(h);
                cloths.Add(Wyrd.Cape(w, data, dir, h, capeId + $"_b{body}_v0", body));
            }
            // clothing: the seid / ash robes' front tabards (hero.json equip cloth on the hips) — one pinned to its bone with
            // WYRDMARK's fit, one pinned to ATTACHMENT VERTICES of the skinned hero body (the belt front)
            foreach (var (item, at, byVertex) in new[] { ("chest_seid_0", new Vector3(-27, Y, 6), false), ("chest_ash_0", new Vector3(-29, Y, 6), true) })
            {
                var h = Wyrd.Hero(w, dir, body, at);
                h.Anim.Play("walk");
                heroes.Add(h);
                cloths.Add(Wyrd.Robe(w, data, dir, h, item, body, byVertex));
            }
            var bs = Wyrd.Banners(w, data, dir, origin: new Vector3(18, Y, 2));
            cloths.AddRange(bs);
            cam.Position = new Vector3(0, Y + 2.2f, -8.4f); cam.Target = new Vector3(0, Y + 1.0f, 0);
            break;
        }
        case "capes":
        {
            // = viewer.html?view=armor&show=capes: nine wearers in a row, from behind, walking into the wind
            for (int i = 0; i < CAPES.Length; i++)
            {
                var h = Wyrd.Hero(w, dir, body, new Vector3((i - (CAPES.Length - 1) / 2f) * 1.45f, 0, 0));
                h.Anim.Play(animName); h.Anim.Seek(i * 0.29f);
                heroes.Add(h);
                cloths.Add(Wyrd.Cape(w, data, dir, h, CAPES[i] + $"_b{body}_v0", body));
            }
            cam.Position = new Vector3(0, 2.2f, -8.4f); cam.Target = new Vector3(0, 1.0f, 0);
            break;
        }
        case "run":
        {
            for (int i = 0; i < 5; i++)
            {
                var h = Wyrd.Hero(w, dir, body, Vector3.Zero);
                h.Anim.Play(animName); h.Anim.Seek(i * 0.2f);
                heroes.Add(h);
                cloths.Add(Wyrd.Cape(w, data, dir, h, CAPES[(i * 2) % CAPES.Length] + $"_b{body}_v0", body));
            }
            cam.Position = new Vector3(6.5f, 4.2f, -7.2f); cam.Target = new Vector3(0, 0.8f, 0);
            break;
        }
        case "clip":
        {
            var h = Wyrd.Hero(w, dir, body, Vector3.Zero);
            h.Anim.Play(animName);
            heroes.Add(h);
            cloths.Add(Wyrd.Cape(w, data, dir, h, (Arg("--cape") ?? "cape_wolf") + $"_b{body}_v0", body));
            cam.Position = new Vector3(2.2f, 1.7f, -3.2f); cam.Target = new Vector3(0, 0.95f, 0);
            break;
        }
        case "banners" when Has("--parity"):
        {
            // GPU batch vs CPU: the same banner twice, 3 m apart, in still air without flutter: they must hang alike
            wind.Strength = 0; wind.BaseSpeed = 0; wind.Turbulence = 0; wind.TurbulenceFloor = 0; wind.GustRate = 0;
            var pair = Wyrd.Banners(w, data, dir, only: "banner_ember", count: 2);
            pair[0].Device = ClothDevice.Cpu; pair[1].Device = ClothDevice.Gpu;
            foreach (var c in pair) { c.Params.Flutter = 0; c.Params.AllowSleep = false; }
            cloths.AddRange(pair);
            cam.Position = new Vector3(1.5f, 2.4f, 5.5f); cam.Target = new Vector3(1.5f, 2.6f, 0);
            break;
        }
        case "banners":
        {
            cloths.AddRange(Wyrd.Banners(w, data, dir));
            cam.Position = new Vector3(1.5f, 2.6f, 7.5f); cam.Target = new Vector3(0, 2.0f, 0);
            break;
        }
        case "sail":
        {
            var oceanNode = new SimObject(w.NextId(), "ocean");
            ocean = new OceanComponent(seed: 7);
            ocean.Sea.CopyFrom(OceanSeaState.FromSeaState((float)Num("--sea", 0.25), wdir));
            oceanNode.AddComponent(ocean); w.Scene.AddObject(oceanNode);
            rp.OpaqueGrab = true;
            (ship, sail) = Wyrd.Karve(w, dir);
            cloths.Add(sail);
            break;
        }
        case "rig":
        {
            // [engine test rig — placeholder geometry] a code-built Humanoid wearing a grid cape (WYRDMARK's capeLayout)
            var an = Humanoid.Spawn(w, Vector3.Zero, Materials.Standard(new Color(200, 170, 150)));
            var hum = an.Owner;
            an.Play(Arg("--anim") ?? "Run");
            var asset = ClothAsset.Grid("rig_cape", 7, 10, Wyrd.CapeLayout(0.42f, 0.7f, 1.08f, 1.5f, -0.17f, 0.1f));
            var mat = Materials.New("rig.cape", new Color(150, 40, 36)).WithPbr(0, 0.95f); mat.DoubleSided = true;
            var c = new ClothComponent(asset, mat);
            c.Anchors[0] = an.Joint("chest");
            c.BindRest(hum);
            foreach (var (bone, a, b, r) in Wyrd.RigCapsules) if (an.Joint(bone) is { } j) c.AddCapsuleRest(j, hum, a, b, r);
            var node = new SimObject(w.NextId(), "rig_cape"); node.AddComponent(c); hum.AddChild(node);
            cloths.Add(c);
            heroes.Add((hum, an));
            cam.Position = new Vector3(2.4f, 1.8f, -3.4f); cam.Target = new Vector3(0, 1.0f, 0);
            break;
        }
    }
    if (Arg("--cam") is string cp && Arg("--look") is string lp)
    {
        var a = cp.Split(',').Select(v => float.Parse(v, CultureInfo.InvariantCulture)).ToArray(); var b = lp.Split(',').Select(v => float.Parse(v, CultureInfo.InvariantCulture)).ToArray();
        cam.Position = new Vector3(a[0], a[1], a[2]); cam.Target = new Vector3(b[0], b[1], b[2]);
    }
    foreach (var c in cloths)
    {
        c.Sim.Measure = Has("--stats");
        if (Has("--measure-all")) c.NeedsStats = true;   // (every cloth on the CPU with its penetration measured)
        if (Has("--gpu") && c != sail && c.Device == ClothDevice.Auto) c.Device = ClothDevice.Gpu;
        if (scene == "all") c.FreezeOffscreen = false;   // (every group is shot from its own camera at the end)
    }
    Console.WriteLine($"[cloth] scene {scene}: {cloths.Count} cloths, {heroes.Count} wearers; " + (cloths.Count > 0 ? cloths[0].Asset.ToString() : ""));
}, update: (w, dt) =>
{
    frame++; clock += dt;
    var wind = WindField.Default;
    // WYRDMARK's synthetic gust (armor/view.ts, kernel/env.ts): max(0, sin(0.37 t)·sin(1.13 t + 1.7))·wind
    wind.Gust = MathF.Max(0, MathF.Sin((float)clock * 0.37f) * MathF.Sin((float)clock * 1.13f + 1.7f)) * windS;
    if (scene == "run")
        for (int i = 0; i < heroes.Count; i++)
        {
            float a = (float)clock * 0.9f + i / 5f * MathF.PI * 2, r = 4.2f;
            var root = heroes[i].Root;
            root.Transform.Position = new Vector3(MathF.Cos(a) * r, 0, MathF.Sin(a) * r);
            root.Transform.Rotation = new Vector3(0, -a, 0);
        }
    for (int i = 0; i < runners.Count; i++)
    {
        float a = (float)clock * 0.9f + i / 5f * MathF.PI * 2, r = 4.2f;
        var root = runners[i].Root;
        root.Transform.Position = new Vector3(MathF.Cos(a) * r, 3f, -12 + MathF.Sin(a) * r);
        root.Transform.Rotation = new Vector3(0, -a, 0);
    }
    if ((scene == "sail" || scene == "all") && ship != null && ocean != null) Wyrd.SailStep(w, ship, ocean, (float)dt, (float)clock, frame, follow: scene == "sail");
    // extra views from the same run (one game slot, several angles): --views "x,y,z:lx,ly,lz;…" --viewsat FRAME --viewsout PREFIX
    if (Arg("--views") is string vs && frame == (int)Num("--viewsat", 200))
    {
        var opts = new SnapshotOptions { Output = SnapshotOutput.PostFx, Supersample = 1 };
        string prefix = Arg("--viewsout") ?? Path.Combine(Path.GetTempPath(), "cloth_view");
        int k = 0;
        foreach (var v in vs.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            Vector3 cp, ct; string name = $"{k}";
            var named = Wyrd.NamedView(v, ship);
            if (named is { } nv) { (cp, ct) = nv; name = v; }
            else
            {
                var parts = v.Split(':'); var a = parts[0].Split(',').Select(x => float.Parse(x, CultureInfo.InvariantCulture)).ToArray(); var b = parts[1].Split(',').Select(x => float.Parse(x, CultureInfo.InvariantCulture)).ToArray();
                cp = new Vector3(a[0], a[1], a[2]); ct = new Vector3(b[0], b[1], b[2]);
            }
            var c = new Camera().Perspective(50, 0.1f, 3000f); c.Position = cp; c.Target = ct;
            var rgba = Snapshot.Render(w.Scene, c, w.Environment, 1600, 900, opts);
            Snapshot.SavePng($"{prefix}_{name}.png", rgba, 1600, 900);
            k++;
        }
        Console.WriteLine($"[cloth] views saved: {k} → {prefix}_*.png");
    }
    if (Has("--windcheck") && frame == 120) Wyrd.WindTwin();
    if (Has("--parity") && frame == 200 && cloths.Count == 2)
    {
        var a = cloths[0]; var b = cloths[1]; int n = b.Asset.RenderVertexCount;
        var gp = new Vector3[n];
        bool ok = ClothGpu.ReadPositions(b, gp);
        float err = 0;
        if (ok) for (int v = 0; v < n; v++) { int p = b.Asset.RenderMap?[v] ?? v; err = MathF.Max(err, Vector3.Distance(gp[v] - new Vector3(3, 0, 0), a.Sim.WorldPosition(p))); }
        Console.WriteLine(FormattableString.Invariant($"[cloth] parity maxErr={(ok ? err * 1000 : 99999):F2}mm gpu={ClothGpu.LastCloths}"));
    }
    if (frame == 2 && Has("--stats")) GpuTimer.FrameTiming = true;
    if (Arg("--timeoff") is string to && frame == int.Parse(to)) { ClothGpu.TimeGpu = false; GpuTimer.FrameTiming = false; }
    if (frame > 60 && GpuTimer.FrameMs > 0) { frameGpu += GpuTimer.FrameMs; frameGpuN++; }
    if (frame % 60 == 0 && (Has("--stats") || Has("--gate")))
    {
        if (frameGpuN > 0) Console.WriteLine(FormattableString.Invariant($"[cloth] frame GPU {frameGpu / frameGpuN:F3} ms (mean of {frameGpuN})"));
        float pen = 0; foreach (var c in cloths) pen = MathF.Max(pen, c.Stats.MaxPenetration);
        Console.WriteLine(FormattableString.Invariant($"[cloth] frame={frame} {ClothSystem.Stats} maxPen={pen * 1000:F2}mm aero0={(cloths.Count > 0 ? cloths[0].Stats.AeroForce.Length() : 0):F1}N"));
        if (ClothGpu.LastCloths > 0) Console.WriteLine($"[cloth] gpu dispatch alloc {ClothGpu.LastDispatchAllocBytes} B (timer {(ClothGpu.TimeGpu ? "on" : "off")})");
    }
});

bool Has(string f) => Array.IndexOf(cli, f) >= 0;
string? Arg(string f) { int i = Array.IndexOf(cli, f); return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : null; }
double Num(string f, double d) => Arg(f) is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : d;

/// <summary>WYRDMARK glue for the test (game-side code: what the hero / armor / sailing / building ports will do).</summary>
static class Wyrd
{
    public static (SimObject Root, Animator Anim) Hero(World w, string dir, int body, Vector3 at)
    {
        var h = w.Load(Path.Combine(dir, $"hero_body{body}.glb")).At(at.X, at.Y, at.Z);
        var an = h.Object.GetComponent<Animator>() ?? throw new InvalidOperationException("hero glb has no animator");
        return (h.Object, an);
    }

    static float[] F(JsonElement a) { var r = new float[a.GetArrayLength()]; int i = 0; foreach (var e in a.EnumerateArray()) r[i++] = e.GetSingle(); return r; }
    static int[] I(JsonElement a) { var r = new int[a.GetArrayLength()]; int i = 0; foreach (var e in a.EnumerateArray()) r[i++] = e.GetInt32(); return r; }
    static Vector3 V(JsonElement a) => new(a[0].GetSingle(), a[1].GetSingle(), a[2].GetSingle());

    static MeshComponent FirstMesh(SimObject n)
    {
        foreach (var c in n.Components) if (c is MeshComponent m) return m;
        foreach (var ch in n.Children) { var r = TryMesh(ch); if (r != null) return r; }
        throw new InvalidOperationException("no mesh");
    }
    static MeshComponent? TryMesh(SimObject n)
    {
        foreach (var c in n.Components) if (c is MeshComponent m) return m;
        foreach (var ch in n.Children) { var r = TryMesh(ch); if (r != null) return r; }
        return null;
    }
    static int[] Tris(Mesh m) => !m.Indices32.IsEmpty ? m.Indices32.ToArray().Select(x => (int)x).ToArray() : m.Indices16.ToArray().Select(x => (int)x).ToArray();

    static readonly Dictionary<string, Texture> _tex = new();
    /// <summary>An exported swatch / map PNG (64² swatch: nearest magnification as WYRDMARK's swatch sampler).</summary>
    public static Texture Png(string path, bool nearest, bool flipY = false)
    {
        if (_tex.TryGetValue(path, out var t)) return t;
        var img = RgbaImage.Load(path) ?? throw new FileNotFoundException(path);
        var px = img.Pixels;
        if (flipY)
        {
            var f = new byte[px.Length]; int row = img.Width * 4;
            for (int y = 0; y < img.Height; y++) Array.Copy(px, y * row, f, (img.Height - 1 - y) * row, row);
            px = f;
        }
        var opt = new TextureOptions { Srgb = true, Wrap = TextureWrap.Repeat, MagFilter = nearest ? TextureFilter.Nearest : TextureFilter.Linear };
        t = Texture.Create(Path.GetFileNameWithoutExtension(path), img.Width, img.Height, px, opt);
        _tex[path] = t; return t;
    }

    /// <summary>A WYRDMARK cape on a hero: the exported grid (render template), the exported constraint data, WYRDMARK's
    /// fit (armor/cloth.ts init: rest − REST[anchor], × shoulder / spine proportions) and its body capsules.</summary>
    public static ClothComponent Cape(World w, JsonElement data, string dir, (SimObject Root, Animator Anim) hero, string key, int body)
    {
        var c = data.GetProperty("capes").GetProperty(key);
        var d = c.GetProperty("data");
        int n = d.GetProperty("n").GetInt32();
        var restF = F(d.GetProperty("rest"));
        var rest = new Vector3[n]; for (int i = 0; i < n; i++) rest[i] = new Vector3(restF[i * 3], restF[i * 3 + 1], restF[i * 3 + 2]);
        var pinned = I(d.GetProperty("pinned")).Select(x => (byte)x).ToArray();
        var cons = I(d.GetProperty("cons")); var kind = I(d.GetProperty("kind")).Select(x => (byte)x).ToArray();
        var len = F(d.GetProperty("len")); var lra = F(d.GetProperty("lra"));
        int cols = c.GetProperty("cols").GetInt32(), rows = c.GetProperty("rows").GetInt32();
        var tmplRoot = GlbLoader.Load(Path.Combine(dir, c.GetProperty("glb").GetString()!), w.NextId);
        var tmpl = FirstMesh(tmplRoot);
        var asset = ClothAsset.FromConstraints(key, rest, pinned, cons, kind, len, Tris(tmpl.Mesh), lra, cols, rows);
        // material: the cape's exported swatch (alpha-tested hem), double-sided, rough cloth (armor/cloth.ts clothMaterial)
        var mat = Materials.New("cape." + key, Color.White).WithPbr(0, 0.95f);
        if (c.TryGetProperty("swatchPng", out var sp)) mat.WithMaps(map: Png(Path.Combine(dir, sp.GetString()!), nearest: false));
        mat.DoubleSided = true; mat.Blend = BlendMode.Cutout; mat.AlphaCutoff = 0.5f;
        float weight = c.TryGetProperty("weight", out var we) ? we.GetSingle() : 1f, aero = c.TryGetProperty("aero", out var ae) ? ae.GetSingle() : 1f;
        var p = new ClothParams { Weight = weight };
        p.Drag *= aero; p.LinearDrag *= aero; p.TangentialDrag *= aero;
        var cloth = new ClothComponent(asset, mat, p, tmpl.Mesh);
        var an = hero.Anim;
        cloth.Anchors[0] = an.Joint("chest");
        // WYRDMARK's fit (cloth.ts init): pins relative to the KERNEL rest rig's anchor, scaled by the body's proportions
        var sk = data.GetProperty("bodies").GetProperty(body.ToString()).GetProperty("skeleton");
        var restP = new Dictionary<string, Vector3>(); foreach (var b in sk.EnumerateArray()) restP[b.GetProperty("name").GetString()!] = V(b.GetProperty("restP"));
        float sy = (restP["spine"].Y + restP["chest"].Y + restP["neck"].Y) / 0.54f, sx = (restP["shoulderL"].X + restP["armL"].X) / 0.22f;
        var REST = new Dictionary<string, Vector3>(); foreach (var r in data.GetProperty("rest").EnumerateObject()) REST[r.Name] = V(r.Value);
        string anchor = c.GetProperty("anchor").GetString()!;
        var R = REST[anchor];
        for (int k = 0; k < n; k++) cloth.Sim.SetPinLocal(k, new Vector3((rest[k].X - R.X) * sx, (rest[k].Y - R.Y) * sy, rest[k].Z - R.Z));
        foreach (var col in c.GetProperty("colliders").EnumerateArray())
        {
            string bone = col.GetProperty("bone").GetString()!;
            var j = an.Joint(bone); if (j == null) continue;
            var r0 = REST[bone]; var a = V(col.GetProperty("a")); var b = V(col.GetProperty("b"));
            cloth.AddCapsule(j, new Vector3((a.X - r0.X) * sx, (a.Y - r0.Y) * sy, a.Z - r0.Z), new Vector3((b.X - r0.X) * sx, (b.Y - r0.Y) * sy, b.Z - r0.Z),
                             col.GetProperty("r").GetSingle() * Math.Clamp(sx, 0.8f, 1.3f));
        }
        if (an.Joint("root") is { } root) cloth.AddGround(root, 0.03f);
        // the cape's rigid parts (mantle / fur collar / clasps: hero.json equip file, model space, all on the chest bone):
        // under the chest joint, offset by the chest's inverse bind (the hero composer's job in the port)
        if (c.TryGetProperty("equipGlb", out var eg) && eg.ValueKind == JsonValueKind.String && an.Joint("chest") is { } chestJ)
        {
            var eq = GlbLoader.Load(Path.Combine(dir, eg.GetString()!), w.NextId);
            eq.Transform.Position = ClothComponent.RestInverse(chestJ, hero.Root).Translation;
            chestJ.AddChild(eq);
        }
        var node = new SimObject(w.NextId(), "cape:" + key);
        node.AddComponent(cloth);
        hero.Root.AddChild(node);
        return cloth;
    }

    /// <summary>The GPU twin of the wind (WindShader.KernelGlsl over WindField.Pack) against the CPU's WindField.Sample at
    /// 4096 points (with gust fronts spawned): prints the largest difference.</summary>
    public static void WindTwin()
    {
        if (!ComputeKernel.Supported) { Console.WriteLine("[cloth] wind twin: no compute (GL)"); return; }
        var wf = WindField.Default;
        wf.SpawnGust(0.9f, Vector3.Zero, 1.5f); wf.SpawnGust(0.6f, new Vector3(80, 0, -40), 0.5f); wf.Publish();
        var snap = wf.Current;
        const int N = 4096;
        var pts = new float[N * 4]; var rng = new Random(5);
        for (int i = 0; i < N; i++) { pts[i * 4] = rng.NextSingle() * 400 - 200; pts[i * 4 + 1] = rng.NextSingle() * 12; pts[i * 4 + 2] = rng.NextSingle() * 400 - 200; }
        var src = new MeshAttributeBuffer(pts, 4); var dst = new MeshAttributeBuffer(N * 4, 4, gpuWritten: true);
        var k = new ComputeKernel("windtwin", @"
layout(std140, set = 0, binding = 0) uniform P { vec4 W[19]; };
layout(std430, set = 0, binding = 1) readonly buffer Ib { vec4 IN[]; };
layout(std430, set = 0, binding = 2) buffer Ob { vec4 OUT[]; };
" + WindShader.KernelGlsl + @"
void main() { uint i = gl_GlobalInvocationID.x; if (i >= 4096u) return; OUT[i] = bdvWindK(IN[i].xyz); }", (0, ComputeBinding.Uniform), (1, ComputeBinding.ReadBuffer), (2, ComputeBinding.WriteBuffer));
        var u = new Vector4[WindField.PackedVec4s]; WindField.Pack(snap, u);
        var ub = new byte[u.Length * 16]; System.Runtime.InteropServices.MemoryMarshal.AsBytes(u.AsSpan()).CopyTo(ub);
        k.SetUniforms(ub); k.Bind(1, src); k.Bind(2, dst);
        k.Dispatch(N);
        var outF = ClothGpu.ReadBack(dst, N * 4);
        float err = 0, gerr = 0, mean = 0;
        for (int i = 0; i < N; i++)
        {
            var c = WindField.Sample(snap, new Vector3(pts[i * 4], pts[i * 4 + 1], pts[i * 4 + 2]));
            var g = new Vector3(outF[i * 4], outF[i * 4 + 1], outF[i * 4 + 2]);
            err = MathF.Max(err, Vector3.Distance(c.Velocity, g)); gerr = MathF.Max(gerr, MathF.Abs(c.Gust - outF[i * 4 + 3])); mean += c.Velocity.Length() / N;
        }
        Console.WriteLine(FormattableString.Invariant($"[cloth] wind twin maxErr={err:F4} m/s gustErr={gerr:F5} (mean wind {mean:F2} m/s, {snap.FrontCount} fronts, {N} points)"));
    }

    /// <summary>A robe's front tabard (hero.json equip[chest_seid|chest_ash] cloth, anchored to the hips): on the hips bone with
    /// WYRDMARK's fit, or on the vertex of the skinned body nearest its pinned edge (attachment vertices).</summary>
    public static ClothComponent Robe(World w, JsonElement data, string dir, (SimObject Root, Animator Anim) hero, string key, int body, bool byVertex)
    {
        var c = data.GetProperty("robes").GetProperty(key); var d = c.GetProperty("data");
        int n = d.GetProperty("n").GetInt32(), cols = c.GetProperty("cols").GetInt32(), rows = c.GetProperty("rows").GetInt32();
        var rf = F(d.GetProperty("rest")); var rest = new Vector3[n]; for (int i = 0; i < n; i++) rest[i] = new Vector3(rf[i * 3], rf[i * 3 + 1], rf[i * 3 + 2]);
        var tmpl = FirstMesh(GlbLoader.Load(Path.Combine(dir, c.GetProperty("glb").GetString()!), w.NextId));
        var asset = ClothAsset.FromConstraints(key, rest, I(d.GetProperty("pinned")).Select(x => (byte)x).ToArray(), I(d.GetProperty("cons")),
                                               I(d.GetProperty("kind")).Select(x => (byte)x).ToArray(), F(d.GetProperty("len")), Tris(tmpl.Mesh), F(d.GetProperty("lra")), cols, rows);
        var mat = Materials.New("robe." + key, Color.White).WithPbr(0, 0.95f);
        if (c.TryGetProperty("swatchPng", out var sp)) mat.WithMaps(map: Png(Path.Combine(dir, sp.GetString()!), nearest: false));
        mat.DoubleSided = true; mat.Blend = BlendMode.Cutout; mat.AlphaCutoff = 0.5f;
        var cloth = new ClothComponent(asset, mat, new ClothParams { Weight = c.TryGetProperty("weight", out var we) ? we.GetSingle() : 1f }, tmpl.Mesh);
        var an = hero.Anim;
        var REST = new Dictionary<string, Vector3>(); foreach (var r in data.GetProperty("rest").EnumerateObject()) REST[r.Name] = V(r.Value);
        var sk = data.GetProperty("bodies").GetProperty(body.ToString()).GetProperty("skeleton");
        var restP = new Dictionary<string, Vector3>(); foreach (var b in sk.EnumerateArray()) restP[b.GetProperty("name").GetString()!] = V(b.GetProperty("restP"));
        float sy = (restP["spine"].Y + restP["chest"].Y + restP["neck"].Y) / 0.54f, sx = (restP["shoulderL"].X + restP["armL"].X) / 0.22f;
        string anchor = c.GetProperty("anchor").GetString()!;
        if (byVertex)
        {
            // the skinned body's vertex nearest the tabard's pinned edge centre (model space)
            SkinnedMeshComponent? smc = null;
            void FindS(SimObject o) { foreach (var cc in o.Components) if (cc is SkinnedMeshComponent s2 && smc == null) smc = s2; foreach (var ch in o.Children) FindS(ch); }
            FindS(hero.Root);
            var pc = Vector3.Zero; int pn = 0; for (int i = 0; i < n; i++) if (asset.Pin[i] != 0) { pc += rest[i]; pn++; }
            pc /= Math.Max(1, pn);
            var vd = smc!.Mesh.VertexData; int st = smc.Mesh.Stride; int best = 0; float bd = float.MaxValue;
            for (int v = 0; v < smc.Mesh.VertexCount; v++) { float dd = Vector3.DistanceSquared(new Vector3(vd[v * st], vd[v * st + 1], vd[v * st + 2]), pc); if (dd < bd) { bd = dd; best = v; } }
            cloth.AnchorToVertex(0, smc, best);
            Console.WriteLine($"[cloth] {key}: pinned to vertex {best} of the skinned body ({MathF.Sqrt(bd) * 100:F1} cm from the tabard's pinned edge)");
        }
        else
        {
            cloth.Anchors[0] = an.Joint(anchor);
            var R = REST[anchor];
            for (int k = 0; k < n; k++) cloth.Sim.SetPinLocal(k, new Vector3((rest[k].X - R.X) * sx, (rest[k].Y - R.Y) * sy, rest[k].Z - R.Z));
        }
        foreach (var col in c.GetProperty("colliders").EnumerateArray())
        {
            string bone = col.GetProperty("bone").GetString()!; var j = an.Joint(bone); if (j == null) continue;
            var r0 = REST[bone]; var a = V(col.GetProperty("a")); var b = V(col.GetProperty("b"));
            cloth.AddCapsule(j, new Vector3((a.X - r0.X) * sx, (a.Y - r0.Y) * sy, a.Z - r0.Z), new Vector3((b.X - r0.X) * sx, (b.Y - r0.Y) * sy, b.Z - r0.Z), col.GetProperty("r").GetSingle() * Math.Clamp(sx, 0.8f, 1.3f));
        }
        if (an.Joint("root") is { } root) cloth.AddGround(root, 0.03f);
        var node = new SimObject(w.NextId(), "robe:" + key); node.AddComponent(cloth); hero.Root.AddChild(node);
        return cloth;
    }

    /// <summary>armor/cloth.ts capeLayout (rig test only).</summary>
    public static Func<float, float, Vector3> CapeLayout(float wTop, float wBot, float len, float top, float back, float drape) => (u, v) =>
    {
        float s = u * 2 - 1, wd = wTop + (wBot - wTop) * v, curve = 1 - s * s;
        float z = back * (0.55f + 0.45f * curve) * (1 - v * 0.2f) + (1 - curve) * drape * (1 - v) - v * 0.04f;
        return new Vector3(s * wd * 0.5f, top - v * len, z);
    };
    /// <summary>[engine test rig] WYRDMARK's BODY_CAPSULES on the code Humanoid's joint names (left = +x on both).</summary>
    public static readonly (string, Vector3, Vector3, float)[] RigCapsules =
    {
        ("chest", new(0, 1.26f, 0), new(0, 1.44f, 0), 0.158f), ("chest", new(-0.16f, 1.43f, -0.01f), new(0.16f, 1.43f, -0.01f), 0.115f),
        ("spine", new(0, 1.04f, 0), new(0, 1.24f, 0), 0.145f), ("hips", new(-0.09f, 0.95f, 0), new(0.09f, 0.95f, 0), 0.145f),
        ("thigh_l", new(0.1f, 0.9f, 0), new(0.1f, 0.55f, 0), 0.105f), ("thigh_r", new(-0.1f, 0.9f, 0), new(-0.1f, 0.55f, 0), 0.105f),
        ("shin_l", new(0.1f, 0.5f, 0), new(0.1f, 0.12f, -0.01f), 0.085f), ("shin_r", new(-0.1f, 0.5f, 0), new(-0.1f, 0.12f, -0.01f), 0.085f),
        ("upperarm_l", new(0.235f, 1.44f, 0), new(0.242f, 1.18f, 0), 0.085f), ("upperarm_r", new(-0.235f, 1.44f, 0), new(-0.242f, 1.18f, 0), 0.085f),
    };

    /// <summary>The banner pieces: their exported static part (bracket / pole) and the exported cloth grid (the behaviour's
    /// mesh), pinned along the top row to the piece.</summary>
    public static List<ClothComponent> Banners(World w, JsonElement data, string dir, string? only = null, int count = 1, Vector3 origin = default)
    {
        var list = new List<ClothComponent>();
        var ids = only != null ? Enumerable.Repeat(only, count).ToArray() : new[] { "banner_ember", "banner_fjord", "banner_moss", "banner_ash", "banner_gold", "banner_wyrd", "tapestry", "banner_war" };
        var wall = Materials.New("banner.wall", new Color(96, 74, 56)).WithPbr(0, 0.9f);
        w.Add(Primitives.Cube().Mesh, wall).Scale(17f, 4.2f, 0.25f).At(origin.X - 0.6f, origin.Y + 2.1f, origin.Z - 0.13f);
        for (int i = 0; i < ids.Length; i++)
        {
            string id = ids[i]; bool war = id == "banner_war";
            float x = only != null ? i * 3f : war ? 7.6f : -7.2f + i * 1.9f + (id == "tapestry" ? 0.6f : 0);
            var piece = w.Load(Path.Combine(dir, id + ".glb")).At(origin.X + x, origin.Y + (war ? 0 : 3.6f), origin.Z + (war ? 2.2f : 0)).Object;
            var dyn = GlbLoader.Load(Path.Combine(dir, id + "_dyn.glb"), w.NextId);
            var mc = FirstMesh(dyn);
            var meshNode = mc.Owner;
            var verts = mc.Mesh.VertexData; int stride = mc.Mesh.Stride; int nv = mc.Mesh.VertexCount;
            var pos = new Vector3[nv]; for (int v = 0; v < nv; v++) pos[v] = new Vector3(verts[v * stride], verts[v * stride + 1], verts[v * stride + 2]);
            // the grid: 7 columns × 11 rows (building/furniture.ts clothGeo(cols 6, rows 10)); top row pinned to the piece
            const int cols = 7;
            var asset = ClothAsset.FromMesh(id, pos, Tris(mc.Mesh), (v, p) => (byte)(v < cols ? 1 : 0));
            var sw = data.GetProperty("banners").GetProperty(id).GetProperty("swatches")[0].GetString()!;
            var mat = Materials.New("banner." + id, Color.White).WithPbr(0, 0.9f).WithMaps(map: Png(Path.Combine(dir, sw.Replace('/', '_') + ".png"), nearest: false));
            mat.DoubleSided = true; mat.Blend = BlendMode.Cutout; mat.AlphaCutoff = 0.5f;
            var p = new ClothParams { AreaDensity = id == "tapestry" ? 0.9f : 0.45f, Flutter = 0.6f };
            var cloth = new ClothComponent(asset, mat, p, mc.Mesh);
            // the cloth hangs from the piece's local (0, 0, z0) (furniture.ts): a node at the mesh's exported offset
            var hang = new SimObject(w.NextId(), id + ":cloth");
            var off = meshNode.Transform.Position;
            hang.Transform.Position = off;
            piece.AddChild(hang);
            cloth.Anchors[0] = hang;
            cloth.BindRest(hang);   // rest = the hang node's local space
            if (!war) cloth.AddBox(piece, new Vector3(0, -1.6f, -0.08f), Quaternion.Identity, new Vector3(1.4f, 1.8f, 0.07f));   // the wall behind it
            hang.AddComponent(cloth);
            list.Add(cloth);
        }
        return list;
    }

    /// <summary>The karve: the exported ship; its sail mesh becomes the cloth (top row on the yard, the clews sheeted to the hull).</summary>
    public static (SimObject Ship, ClothComponent Sail) Karve(World w, string dir)
    {
        var ship = w.Load(Path.Combine(dir, "karve.glb")).At(0, 0, 0).Object;
        SimObject? Find(SimObject n, string name) { if (n.Name == name) return n; foreach (var ch in n.Children) { var r = Find(ch, name); if (r != null) return r; } return null; }
        var sailNode = Find(ship, "mesh4") ?? throw new InvalidOperationException("karve: no sail node (ships.json parts.sail = mesh4)");
        var mc = sailNode.GetComponent<MeshComponent>()!;
        var verts = mc.Mesh.VertexData; int stride = mc.Mesh.Stride; int nv = mc.Mesh.VertexCount;
        var pos = new Vector3[nv]; for (int v = 0; v < nv; v++) pos[v] = new Vector3(verts[v * stride], verts[v * stride + 1], verts[v * stride + 2]);
        const int nu = 13;   // SailCloth: (nu + 1) × (nv + 1) = 13 × 11, q = j·13 + i
        int last = nv / nu - 1;
        var asset = ClothAsset.FromMesh("karve_sail", pos, Tris(mc.Mesh), (v, p) => (byte)(v < nu ? 1 : v == last * nu || v == last * nu + nu - 1 ? 2 : 0));
        // the sail map (sailTexture('karve'): a canvas texture, three flipY) on a double-sided rough cloth
        var mat = Materials.New("karve.sail", Color.White).WithPbr(0, 0.96f).WithMaps(map: Png(Path.Combine(dir, "karve_sail.png"), nearest: false, flipY: true));
        mat.DoubleSided = true;
        var p = new ClothParams { AreaDensity = 0.45f, Drag = 0.6f, LinearDrag = 0.15f, Lift = 0.25f, Flutter = 0.25f, BendCompliance = 4e-4f, Damping = 0.6f };
        var cloth = new ClothComponent(asset, mat, p, mc.Mesh);
        cloth.Anchors[0] = sailNode;     // the yard carries the sail node
        cloth.Anchors[1] = ship;         // the sheets hold the clews to the hull
        cloth.BindRest(sailNode);
        sailNode.RemoveComponent(mc);    // the exported static sail: the cloth draws it now
        if (Find(ship, "mesh5") is { } furl) furl.Visible = false;   // the furled roll (ships.json parts.furl: the sailing code scales it; full sail = hidden)
        var node = new SimObject(w.NextId(), "karve:sail");
        node.AddComponent(cloth); ship.AddChild(node);
        cloth.NearDistance = 60; cloth.MidDistance = 140; cloth.FarDistance = 400;
        cloth.NeedsStats = true;   // (the sailing code reads its pull: CPU)
        return (ship, cloth);
    }

    public static Vector3 _shipPos = new(0, 0, 0); static float _heading;
    /// <summary>A kinematic karve riding the waves (heave, pitch and roll from the ocean's CPU query) at ~4.5 m/s on a broad reach.</summary>
    /// <summary>Camera of a named view of the "all" scene (null = not a name).</summary>
    public static (Vector3, Vector3)? NamedView(string name, SimObject? ship)
    {
        const float Y = 3f;
        switch (name)
        {
            case "capes_back": return (new Vector3(0, Y + 2.2f, -8.4f), new Vector3(0, Y + 1.0f, 0));
            case "capes_side": return (new Vector3(9f, Y + 1.6f, -2.5f), new Vector3(0, Y + 1.0f, 0));
            case "capes_close": return (new Vector3(0.4f, Y + 1.7f, -3.0f), new Vector3(0, Y + 1.1f, 0));
            case "run": return (new Vector3(6.5f, Y + 4.2f, -19.2f), new Vector3(0, Y + 0.8f, -12));
            case "run_close": return (new Vector3(3.0f, Y + 1.8f, -16.5f), new Vector3(0, Y + 0.9f, -12));
            case "clips": return (new Vector3(-13f, Y + 3.2f, -14f), new Vector3(-18f, Y + 0.9f, -1.5f));
            case "robes": return (new Vector3(-27.4f, Y + 1.5f, 9.6f), new Vector3(-28f, Y + 0.85f, 6f));
            case "banners": return (new Vector3(19.5f, Y + 3.0f, 10.5f), new Vector3(18f, Y + 2.2f, 0));
            case "banners_close": return (new Vector3(14f, Y + 3.4f, 4.5f), new Vector3(12f, Y + 2.6f, 0));
            case "sail" or "sail_side" when ship != null:
            {
                var sp = ship.Transform.Position; var q = ship.Transform.Orientation;
                var f = Vector3.Transform(Vector3.UnitZ, q); f.Y = 0; f = Vector3.Normalize(f); var sd = new Vector3(-f.Z, 0, f.X);
                return name == "sail" ? (sp - f * 13f + sd * 9f + new Vector3(0, 5.5f, 0), sp + new Vector3(0, 3.2f, 0))
                                      : (sp + sd * 15f + f * 3f + new Vector3(0, 3.5f, 0), sp + new Vector3(0, 3.5f, 0));
            }
        }
        return null;
    }

    public static void SailStep(World w, SimObject ship, OceanComponent ocean, float dt, float t, int frame, bool follow = true)
    {
        if (frame == 1) _heading = WindField.Default.Direction + MathF.PI * 0.35f;   // wind on the quarter
        var f = new Vector3(MathF.Cos(_heading), 0, MathF.Sin(_heading));
        _shipPos += f * 4.5f * dt;
        var sd = new Vector3(-f.Z, 0, f.X);
        float H(Vector3 p) => ocean.HeightAt(p.X, p.Z);
        float hb = H(_shipPos + f * 4), hs = H(_shipPos - f * 4), hp = H(_shipPos + sd * 1.3f), hst = H(_shipPos - sd * 1.3f);
        float y = (hb + hs + hp + hst) * 0.25f - 0.42f;
        float pitch = MathF.Atan2(hb - hs, 8), roll = MathF.Atan2(hp - hst, 2.6f) + 0.06f;
        // ship model faces +z: yaw so +z = f
        float yaw = MathF.Atan2(f.X, f.Z);
        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw) ;
        q = q * Quaternion.Identity;
        var qp = Quaternion.CreateFromAxisAngle(Vector3.Transform(Vector3.UnitX, q), -pitch) * Quaternion.CreateFromAxisAngle(Vector3.Transform(Vector3.UnitZ, q), roll);
        ship.Transform.UseOrientation = true;
        ship.Transform.Orientation = Quaternion.Normalize(qp * q);
        ship.Transform.Position = new Vector3(_shipPos.X, y, _shipPos.Z);
        ocean.Wake(_shipPos + f * 4.6f, f, 4.5f, 2.4f);
        if (!follow) return;
        var cam = w.Camera;
        cam.Target = _shipPos + new Vector3(0, 3.2f, 0);
        cam.Position = _shipPos - f * 13f + sd * 9f + new Vector3(0, 5.5f, 0);
    }
}
