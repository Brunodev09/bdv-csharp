#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Layered animation: a mixer, not a single clip.
//
//   dotnet run sketches/anim_layers_demo.cs
//   dotnet run sketches/anim_layers_demo.cs -- --shot shots/layers.png --frames 60 --size 1600x900
//   dotnet run sketches/anim_layers_demo.cs -- --selftest --shot /tmp/l.png --frames 40   (gate mode)
//
// Front: the hero walks a circle with everything on at once —
//   base layer      Walk (code-authored, cubic)
//   "upper" layer   Swing, masked to the spine subtree, phase-timed (windup 0.35 / active 0.12 /
//                   recovery 0.45 s) and auto-fading out — the legs never stop walking
//   "hits" layer    Flinch, ADDITIVE, on top of whatever the body is doing
//   a sword attached rigidly to hand_r, and a tabard SKINNED to the code-built hips/spine/chest
// Back row, one feature each: walk | walk + masked swing | walk + additive flinch | wave | wave mirrored.
// Right: a rigged .glb (bendy) with a second .glb bound to its skeleton as "armor" (selftest mode).
using BdvEngine;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

bool selftest = Environment.GetCommandLineArgs().Contains("--selftest");

Animator hero = null!;
AnimationLayer heroUpper = null!, heroHits = null!;
var rowUpper = new List<AnimationLayer>();
var rowHits = new List<AnimationLayer>();
double clock = 0, nextSwing = 0.15, nextFlinch = 0.9, nextRowSwing = 0.3, nextRowFlinch = 0.5;
int swings = 0, hitsLanded = 0;
Font? font = null;
var labels = new List<(Vector3 at, string text)>();

Sketch.Run(
    setup: w =>
    {
        w.Camera.Perspective(fovDegrees: 45);
        w.Camera.AddControls(new OrbitControls(target: new Vector3(0.5f, 0.95f, 0.3f), distance: 10.2f, yaw: 0.36f, pitch: 0.27f));
        w.Environment.Sky = new Vector3(0.50f, 0.58f, 0.70f);
        w.Environment.Ambient = new Vector3(0.36f, 0.36f, 0.42f);
        w.Environment.Shadows.Distance = 12f;
        w.Add(new DirectionalLight(new Vector3(-0.45f, -1f, -0.35f)));
        w.AddPointLight(new Vector3(-4, 5, 5), new Color(255, 236, 210), intensity: 2.2f, range: 14);
        w.Add(Primitives.Plane(40)).Material(Materials.Standard("floor", new Color(104, 112, 100)));
        w.Add(GridHelper.Create(20, 20));

        string skin = Materials.Standard("mannequin", new Color(222, 196, 168));
        string blue = Materials.Standard("cloth_blue", new Color(70, 96, 150));
        string red = Materials.Standard("cloth_red", new Color(160, 58, 52));
        string gold = Materials.Pbr(new Color(214, 180, 90), metallic: 1f, roughness: 0.3f);
        string steel = Materials.Pbr(new Color(200, 205, 215), metallic: 1f, roughness: 0.22f);
        string leather = Materials.Standard("leather", new Color(90, 60, 40));
        string tabardMat = Materials.Standard("tabard", new Color(170, 40, 46));

        // ── hero ──
        hero = Humanoid.Spawn(w, new Vector3(0, 0, 1.6f), skin, blue, "hero");
        hero.Play("Walk");
        heroUpper = hero.AddLayer("upper", Humanoid.UpperBody);
        heroHits = hero.AddLayer("hits", blend: LayerBlend.Additive);
        hero.Attach(Sword(w, steel, gold, leather), Humanoid.HandR, new Vector3(0, -0.07f, 0.01f), Rig.Euler(30, 0, 0));
        AddTabard(w, hero, tabardMat);

        // ── back row: one feature each ──
        string[] titles = { "base: Walk", "+ masked Swing", "+ additive Flinch", "Wave", "Wave.Mirror()" };
        for (int i = 0; i < 5; i++)
        {
            var a = Humanoid.Spawn(w, new Vector3(-4.6f + i * 2.3f, 0, -2.2f), skin, i == 4 ? red : blue, $"row{i}");
            switch (i)
            {
                case 0: a.Play("Walk"); break;
                case 1: a.Play("Walk"); rowUpper.Add(a.AddLayer("upper", Humanoid.UpperBody)); break;
                case 2: a.Play("Walk"); rowHits.Add(a.AddLayer("hits", blend: LayerBlend.Additive)); break;
                case 3: a.Play("Idle"); a.AddLayer("wave", Humanoid.UpperBody).Play("Wave"); break;
                case 4: a.Play("Idle"); a.AddLayer("wave", Humanoid.UpperBody).Play("WaveLeft"); break;
            }
            labels.Add((new Vector3(-4.6f + i * 2.3f, 2.05f, -2.2f), titles[i]));
        }
        labels.Add((new Vector3(0, 2.15f, 1.6f), "hero: all layers"));

        if (selftest) SelfTest(w);
        try { font = Font.LoadDefault("anim_demo", 48); } catch { font = null; }
    },
    update: (w, dt) =>
    {
        clock += dt;

        // hero walks a circle, facing along it; ~1.25 m/s matches the 1 s walk cycle's stride
        float ang = (float)clock * 0.48f;
        var root = hero.Owner;
        root.Transform.Position = new Vector3(MathF.Sin(ang) * 2.6f, 0, 1.9f + MathF.Cos(ang) * 2.6f);
        root.Transform.LookRotation(new Vector3(MathF.Cos(ang), 0, -MathF.Sin(ang)));

        if (clock >= nextSwing)
        {
            nextSwing = clock + 2.1;
            swings++;
            heroUpper.Play("Swing", fade: 0.08f, timing: (windup: 0.35f, active: 0.12f, recovery: 0.45f), fadeOut: 0.2f)
                     .Once("windupEnd", _ => hitsLanded++);
        }
        if (clock >= nextFlinch) { nextFlinch = clock + 1.6; heroHits.Play("Flinch", loop: LoopMode.Once); }
        if (clock >= nextRowSwing)
        {
            nextRowSwing = clock + 1.8;
            foreach (var l in rowUpper) l.Play("Swing", fade: 0.08f, timing: (0.3f, 0.12f, 0.45f), fadeOut: 0.2f);
        }
        if (clock >= nextRowFlinch)
        {
            nextRowFlinch = clock + 1.2;
            foreach (var l in rowHits) l.Play("Flinch", loop: LoopMode.Once);
        }
    },
    hud: w =>
    {
        if (font == null) return;
        int vw = Gfx.WindowWidth, vh = Gfx.WindowHeight;
        foreach (var (at, text) in labels)
        {
            var p = text.StartsWith("hero") ? hero.Owner.Transform.Position + new Vector3(0, 2.0f, 0) : at;
            var s = w.Camera.WorldToScreen(p, vw, vh, out bool front);
            if (!front) continue;
            float scale = 0.3f;
            TextRenderer.Draw(font, text, s.X - text.Length * 7f * scale * 2.2f, s.Y, scale, Color.White);
        }
    },
    title: "anim layers demo");

// A sword: grip in the fist, blade along the hand's +Z (forward when the arm hangs).
static SimObject Sword(World w, string steel, string gold, string leather)
{
    var sword = new SimObject(w.NextId(), "sword");
    Part(w, sword, Primitives.Cube().Mesh, leather, new Vector3(0, 0, 0.0f), new Vector3(0.035f, 0.035f, 0.16f));
    Part(w, sword, Primitives.Cube().Mesh, gold, new Vector3(0, 0, 0.09f), new Vector3(0.2f, 0.03f, 0.035f));
    Part(w, sword, Primitives.Cube().Mesh, steel, new Vector3(0, 0, 0.52f), new Vector3(0.06f, 0.012f, 0.82f));
    Part(w, sword, Primitives.Sphere(10, 8).Mesh, gold, new Vector3(0, 0, -0.09f), new Vector3(0.05f));
    return sword;
}

static void Part(World w, SimObject parent, Mesh mesh, string mat, Vector3 pos, Vector3 scale)
{
    var p = new SimObject(w.NextId(), "swordpart");
    p.Transform.Position = pos;
    p.Transform.Scale = scale;
    p.AddComponent(new MeshComponent(mesh, mat));
    parent.AddChild(p);
}

// A tabard: an open tube around the torso, SKINNED to the code-built hips/spine/chest joints with
// SkinBuilder — so it twists and bends with the torso instead of riding one bone rigidly.
static void AddTabard(World w, Animator a, string material)
{
    var root = a.Owner;
    var rig = a.Rig;
    var node = new SimObject(w.NextId(), "tabard");
    root.AddChild(node);
    // narrower than the chest across X so the arms stay outside it: the torso shows at the sides,
    // like a real tabard's open flanks
    var tube = Tube(rings: 14, segments: 28, y0: 0.66f, y1: 1.46f,
                    radius: y => 0.135f + MathF.Max(0f, 0.98f - y) * 0.16f);
    var (mesh, skinObj) = SkinBuilder.Build(tube, node, new[] { rig["hips"]!, rig["spine"]!, rig["chest"]!, rig["thigh_l"]!, rig["thigh_r"]! });
    node.AddComponent(new SkinnedMeshComponent(mesh, material, skinObj));
}

// Open tube along Y with a radius profile, both sides visible (inner wall reversed).
static Mesh Tube(int rings, int segments, float y0, float y1, Func<float, float> radius, float zScale = 1f)
{
    var v = new List<float>();
    var idx = new List<ushort>();
    for (int side = 0; side < 2; side++)
    {
        int baseV = v.Count / 8;
        for (int r = 0; r <= rings; r++)
        {
            float y = y0 + (y1 - y0) * r / rings;
            float rad = radius(y) * (side == 0 ? 1f : 0.985f);
            for (int s = 0; s <= segments; s++)
            {
                float a = s / (float)segments * MathF.Tau;
                float cx = MathF.Sin(a), cz = MathF.Cos(a);
                float n = side == 0 ? 1f : -1f;
                v.AddRange(new[] { cx * rad, y, cz * rad * zScale, cx * n, 0f, cz * n, s / (float)segments, r / (float)rings });
            }
        }
        for (int r = 0; r < rings; r++)
            for (int s = 0; s < segments; s++)
            {
                int a0 = baseV + r * (segments + 1) + s, b0 = a0 + segments + 1;
                if (side == 0) idx.AddRange(new[] { (ushort)a0, (ushort)(a0 + 1), (ushort)b0, (ushort)(a0 + 1), (ushort)(b0 + 1), (ushort)b0 });
                else idx.AddRange(new[] { (ushort)a0, (ushort)b0, (ushort)(a0 + 1), (ushort)(a0 + 1), (ushort)b0, (ushort)(b0 + 1) });
            }
    }
    return new Mesh(v.ToArray(), idx.ToArray());
}

// ─────────────────────────────────────────────────────────────── gate checks (GL needed)
void SelfTest(World w)
{
    // 1. Same-skeleton armor: a second copy of the rigged capsule, bound to the first one's joints.
    var body = w.Load("sketches/assets/bendy.glb").At(5.6f, 0, -0.4f);
    var armor = w.Load("sketches/assets/bendy.glb").At(9f, 0, 3f);          // anywhere: binding re-homes it
    var anim = body.Object.GetComponent<Animator>()!;
    var report = anim.AttachSkinned(armor.Object);
    var bodySmc = Find(body.Object, exclude: armor.Object)!;
    var armorSmc = Find(armor.Object)!;

    anim.Play("Bend");
    anim.Seek(0f);
    w.Scene.RebakeMatrices();
    var rest = SkinAll(armorSmc);
    anim.Seek(0.5f);
    w.Scene.RebakeMatrices();
    var bent = SkinAll(armorSmc);
    var bodyBent = SkinAll(bodySmc);
    float err = 0f, moved = 0f;
    for (int i = 0; i < bent.Length; i++)
    {
        err = MathF.Max(err, Vector3.Distance(bent[i], bodyBent[i]));
        moved = MathF.Max(moved, Vector3.Distance(bent[i], rest[i]));
    }
    Console.WriteLine($"[selftest] {report}");
    Console.WriteLine($"ARMOR_SHARED_ERR={err:G4}");
    Console.WriteLine($"ARMOR_MOVED={moved:F4}");
    Console.WriteLine($"ARMOR_SHARES_PALETTE={ReferenceEquals(armorSmc.Skin, bodySmc.Skin)}");

    // 2. Remapped armor: joints declared in a DIFFERENT order, matched by name.
    var fake = new SimObject(w.NextId(), "shell");
    var j0 = new SimObject(w.NextId(), "joint0");
    var j1 = new SimObject(w.NextId(), "joint1");
    j1.Transform.Position = new Vector3(0, 1, 0);
    fake.AddChild(j0); j0.AddChild(j1);
    fake.Transform.Position = body.Object.Transform.Position;
    w.Add(fake);
    anim.Seek(0f);
    w.Scene.RebakeMatrices();
    var shell = Tube(rings: 8, segments: 16, y0: 0.05f, y1: 1.95f, radius: _ => 0.36f);
    var (shellMesh, shellSkin) = SkinBuilder.Build(shell, fake, new[] { j1, j0 });   // reversed palette order
    var shellSmc = new SkinnedMeshComponent(shellMesh, Materials.Standard("shell", new Color(120, 170, 220, 150)), shellSkin);
    fake.AddComponent(shellSmc);
    anim.AttachSkinned(fake);
    anim.Seek(0.5f);
    w.Scene.RebakeMatrices();
    var bodySkin = bodySmc.Skin;
    float remapErr = 0f;
    var data = shellSmc.Mesh.VertexData;
    for (int v = 0; v < shellSmc.Mesh.VertexCount; v++)
    {
        int o = v * shellSmc.Mesh.Stride;
        var p = new Vector3(data[o], data[o + 1], data[o + 2]);
        int s0 = (int)data[o + 8], s1 = (int)data[o + 9];
        float w0 = data[o + 12], w1 = data[o + 13];
        var got = shellSmc.Skin.SkinVertex(p, new[] { s0, s1 }, new[] { w0, w1 });
        // expected: the SAME weights applied through the body's own skin, looked up by joint name
        int b0 = Array.FindIndex(bodySkin.Joints, j => j.Name == shellSkin.Joints[s0].Name);
        int b1 = Array.FindIndex(bodySkin.Joints, j => j.Name == shellSkin.Joints[s1].Name);
        var want = bodySkin.SkinVertex(p, new[] { b0, b1 }, new[] { w0, w1 });
        remapErr = MathF.Max(remapErr, Vector3.Distance(got, want));
    }
    Console.WriteLine($"ARMOR_REMAP_ERR={remapErr:G4}");
    Console.WriteLine($"[selftest] remapped skin is a new palette: {!ReferenceEquals(shellSmc.Skin, bodySmc.Skin)}");

    // 3. The hero's tabard: rest palette is the bind pose, and the skinned torso moves it.
    var tabard = Find(hero.Owner)!;
    hero.Owner.Transform.Position = new Vector3(0, 0, 1.6f);
    hero.Rig.ResetToRest();
    w.Scene.RebakeMatrices();
    var tRest = SkinAll(tabard);
    float bindErr = 0f;
    var td = tabard.Mesh.VertexData;
    var nodeW = tabard.Owner.WorldMatrix;
    for (int v = 0; v < tabard.Mesh.VertexCount; v++)
    {
        int o = v * tabard.Mesh.Stride;
        bindErr = MathF.Max(bindErr, Vector3.Distance(tRest[v], Vector3.Transform(new Vector3(td[o], td[o + 1], td[o + 2]), nodeW)));
    }
    heroUpper.Play("Swing");
    heroUpper.Current!.Seek(0.55f);
    hero.Evaluate();
    w.Scene.RebakeMatrices();
    var tPosed = SkinAll(tabard);
    float tMoved = tRest.Zip(tPosed, Vector3.Distance).Max();
    heroUpper.Stop();
    Console.WriteLine($"[selftest] tabard bind err {bindErr:G3} m, moves {tMoved:F3} m under the swing");
    Console.WriteLine($"TABARD_OK={bindErr < 1e-4f && tMoved > 0.03f}");

    // leave the body hidden so the shot shows the bound armor deforming in its place
    foreach (var c in body.Object.Children) if (c.Name == "capsule") c.Visible = false;
    anim.Play("Bend");
}

static SkinnedMeshComponent? Find(SimObject o, SimObject? exclude = null)
{
    if (exclude != null && ReferenceEquals(o, exclude)) return null;
    foreach (var c in o.Components) if (c is SkinnedMeshComponent s) return s;
    foreach (var ch in o.Children) { var r = Find(ch, exclude); if (r != null) return r; }
    return null;
}

// CPU-skin every vertex of a skinned mesh to world space (what the vertex shader computes).
static Vector3[] SkinAll(SkinnedMeshComponent smc)
{
    var d = smc.Mesh.VertexData;
    int stride = smc.Mesh.Stride;
    var outp = new Vector3[smc.Mesh.VertexCount];
    Span<int> js = stackalloc int[4];
    Span<float> ws = stackalloc float[4];
    for (int v = 0; v < outp.Length; v++)
    {
        int o = v * stride;
        for (int k = 0; k < 4; k++) { js[k] = (int)d[o + 8 + k]; ws[k] = d[o + 12 + k]; }
        outp[v] = smc.Skin.SkinVertex(new Vector3(d[o], d[o + 1], d[o + 2]), js, ws);
    }
    return outp;
}
