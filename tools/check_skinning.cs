#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-people] Crowd-skinning gate: the engine features MALLEUS's people (60-bone procedural bodies, 41 face morphs,
// index-only LODs, first-person bodies) are built on.
//
//   dotnet run tools/check_skinning.cs                               (GL)
//   BDV_GATE_BACKEND=webgpu dotnet run tools/check_skinning.cs        (WebGPU)
//
// 1. In process (exact maths):
//    - pose-buffer Skin(n): no joint nodes, the owner's mesh-space palette survives UpdatePalette, SkinVertexMesh /
//      WorldPalette agree with the palette, > MaxJoints throws;
//    - SparseMorphs: per-vertex runs evaluate exactly as the dense three.js morph sum (5000 vertices × 41 morphs, 200
//      random weight sets), memory = real deltas only, RangesFor keeps a compacted vertex order's runs;
//    - Mesh index views: share the source's vertices and custom attributes, own their indices, refuse vertex edits.
// 2. Rendered (this file re-runs itself as a sketch, one process per case, on the gate's backend):
//    a. a pose-buffer skin draws exactly what a node skin draws in the same pose;
//    b. the bend moves the upper half only;
//    c. GPU sparse morphs at weight 1 == the same mesh displaced on the CPU (half-float deltas: sub-pixel);
//       weights 0 == a mesh without the morph attribute;
//    d. a vec4[] uniform edited in place (no Set call) recolours the next frame;
//    e. an index view with every triangle == the source (custom attributes too: the morph); a half view draws less;
//       SkinnedMeshComponent.SetMesh swaps between them at runtime;
//    f. CastPointShadows = false drops the body from point-light shadow maps only (the floor brightens where its shadow
//       was; the sun-lane flag is untouched).
using System.Diagnostics;
using System.Numerics;
using BdvEngine;
using GateKit;

if (args.Length > 0 && args[0] == "--sketch") { SkinSketch.Run(args); return 0; }

// ── 1a. pose-buffer skins ──────────────────────────────────────────────────────────────────────────
{
    var s = new Skin(3);
    Gate.Check("pose-buffer skin shape", s.PoseBuffer && s.Joints.Length == 0 && s.JointCount == 3 && s.JointMatrices.Length == 3,
               $"PoseBuffer {s.PoseBuffer}, joints {s.Joints.Length}, palette {s.JointCount}");
    var m1 = Matrix4x4.CreateTranslation(0, -0.8f, 0) * Matrix4x4.CreateRotationZ(0.7f) * Matrix4x4.CreateTranslation(0, 0.8f, 0);
    s.JointMatrices[1] = m1;
    s.UpdatePalette(Matrix4x4.CreateTranslation(3, 0, 0), 1);
    bool kept = s.JointMatrices[1] == m1 && s.JointMatrices[0] == Matrix4x4.Identity;
    Gate.Check("UpdatePalette keeps the owner's palette", kept, kept ? "palette untouched by the renderer's update" : "palette overwritten");
    var p = new Vector3(0.1f, 1.2f, 0.05f);
    var got = s.SkinVertexMesh(p, [0, 1], [0.25f, 0.75f]);
    var want = Vector3.Transform(p, Matrix4x4.Identity) * 0.25f + Vector3.Transform(p, m1) * 0.75f;
    var world = Matrix4x4.CreateScale(1.3f) * Matrix4x4.CreateTranslation(2, 0, -1);
    var wp = s.WorldPalette(1, world);
    float err = Vector3.Distance(got, want) + Vector3.Distance(Vector3.Transform(p, wp), Vector3.Transform(Vector3.Transform(p, m1), world));
    Gate.Check("SkinVertexMesh / WorldPalette", err < 1e-5f && s.SkinVertex(p, [0, 1], [0.25f, 0.75f]) == got, $"error {err:E1}");
    bool threw = false;
    try { _ = new Skin(Skin.MaxJoints + 1); } catch (NotSupportedException) { threw = true; }
    Gate.Check("pose-buffer skin over MaxJoints throws", threw, $"Skin({Skin.MaxJoints + 1})");
}

// ── 1b. sparse morphs vs the dense sum ─────────────────────────────────────────────────────────────
{
    const int NV = 5000, NM = 41;
    var rnd = new Random(20261107);
    var dense = new Vector3[NM, NV];
    var b = new SparseMorphs.Builder(NV, NM);
    int nonzero = 0;
    for (int m = 0; m < NM; m++)
        for (int v = 0; v < NV; v++)
        {
            if (rnd.NextDouble() > 0.08) continue;
            var d = new Vector3((float)rnd.NextDouble() - 0.5f, (float)rnd.NextDouble() - 0.5f, (float)rnd.NextDouble() - 0.5f) * 0.02f;
            dense[m, v] = d; b.Add(v, m, d, Vector3.Zero); nonzero++;
        }
    var sm = b.Build();
    double worst = 0;
    var w = new float[NM];
    for (int t = 0; t < 200; t++)
    {
        for (int m = 0; m < NM; m++) w[m] = rnd.NextDouble() < 0.5 ? 0 : (float)rnd.NextDouble();
        for (int v = t % 7; v < NV; v += 7)
        {
            var want = Vector3.Zero;
            for (int m = 0; m < NM; m++) want += dense[m, v] * w[m];
            worst = Math.Max(worst, Vector3.Distance(want, sm.Displacement(v, w)));
        }
    }
    Gate.Check("sparse morphs == dense morph sum", worst < 1e-6 && sm.EntryCount == nonzero,
               $"worst {worst:E1} over 200 weight sets; {sm.EntryCount} entries for {nonzero} real deltas");
    long denseBytes = (long)NV * NM * 2 * 4 * 4;   // three.js morph texture: vertices × morphs × (position, normal) RGBA32F
    Gate.Check("sparse morph memory", sm.GpuBytes * 4 < denseBytes,
               $"{sm.GpuBytes / 1024} KB (RGBA16F, real deltas) vs {denseBytes / 1024} KB dense (three.js) = {(double)denseBytes / sm.GpuBytes:F1}×");
    var perm = Enumerable.Range(0, NV).Reverse().Where(i => i % 3 != 0).ToArray();
    var r = sm.RangesFor(perm);
    bool same = true;
    for (int i = 0; i < perm.Length && same; i++) same = r[i * 2] == sm.Ranges[perm[i] * 2] && r[i * 2 + 1] == sm.Ranges[perm[i] * 2 + 1];
    Gate.Check("RangesFor keeps compacted runs", same && r.Length == perm.Length * 2, $"{perm.Length} of {NV} vertices, reordered");
}

// ── 1c. index views ────────────────────────────────────────────────────────────────────────────────
{
    var (v, i) = SkinSketch.Tube();
    var src = new Mesh(v, i, skinned: true, colors: true);
    src.SetAttribute("aGate", new float[src.VertexCount], 1);
    var half = new Mesh(src, i.Take(i.Length / 2).ToArray());
    var nested = new Mesh(half, i);
    bool shape = half.ViewOf == src && nested.ViewOf == src && half.VertexCount == src.VertexCount && half.IndexCount == i.Length / 2
                 && half.Stride == src.Stride && half.IsSkinned && half.HasColors && half.GetAttribute("aGate") != null;
    bool threw = false;
    try { half.UpdateVertexData(v); } catch (InvalidOperationException) { threw = true; }
    Gate.Check("index view shares vertices + attributes", shape, $"view of source {half.ViewOf == src}, nested resolves to the source {nested.ViewOf == src}, {half.IndexCount} of {src.IndexCount} indices");
    Gate.Check("index view refuses vertex edits", threw, "UpdateVertexData on a view throws (edit the source)");
}
Gate.Blank();

// ── 2. rendered cases ──────────────────────────────────────────────────────────────────────────────
Gate.Info($"rendered cases on {Gate.Backend}");
// re-run this compiled gate as the sketch (no rebuild): the apphost, or `dotnet <dll>` when hosted by the muxer
var exe = Environment.ProcessPath!;
string[] pre = Path.GetFileNameWithoutExtension(exe) == "dotnet" ? [Path.Combine(AppContext.BaseDirectory, typeof(SkinSketch).Assembly.GetName().Name + ".dll")] : [];
var shots = new Dictionary<string, GateImage>();
GateImage Shot(string kase)
{
    if (shots.TryGetValue(kase, out var img)) return img;
    var png = Gate.TempFile($"skg_{kase}.png");
    if (File.Exists(png)) File.Delete(png);
    var run = Gate.Exec(exe, [.. pre, "--sketch", "--case", kase, "--shot", png, "--frames", "14", "--size", "480x360", "--nostats"], Gate.Root);
    if (!File.Exists(png)) { Console.Error.WriteLine($"  case {kase}: no picture\n{run.Output}"); Environment.Exit(1); }
    if (run.Output.Contains("ERROR", StringComparison.Ordinal) || run.Output.Contains("Exception", StringComparison.Ordinal))
        Gate.Info($"case {kase} log: " + string.Join(" | ", run.Output.Split('\n').Where(l => l.Contains("ERROR") || l.Contains("Exception")).Take(3)));
    return shots[kase] = GateImage.Load(png);
}
double Pct(GateImage a, GateImage b, float x0 = 0, float y0 = 0, float x1 = 1, float y1 = 1)
    => 100.0 * GateImage.CountDifferingIn(a, b, x0, y0, x1, y1, 8) / ((x1 - x0) * (y1 - y0) * a.PixelCount);

var rest = Shot("rest");
var nodeBent = Shot("node_bent");
var poseBent = Shot("pose_bent");
Gate.Check("pose-buffer skin == node skin", Pct(nodeBent, poseBent) <= 0.05, $"{Pct(nodeBent, poseBent):F3}% px differ (same 50° bend)");
double upper = Pct(rest, poseBent, 0.15f, 0.12f, 0.6f, 0.5f), lower = Pct(rest, poseBent, 0.46f, 0.66f, 0.54f, 0.8f);
Gate.Check("the bend moves the upper half only", upper > 5 && lower <= 0.5, $"upper {upper:F1}% vs lower {lower:F2}% of their regions");

var morphGpu = Shot("morph_gpu");
var morphCpu = Shot("morph_cpu");
var noAttr = Shot("no_attr");
double bulge = Pct(rest, morphGpu);
Gate.Check("GPU sparse morph == CPU-displaced mesh", Pct(morphGpu, morphCpu) <= 0.1 && bulge > 0.15,
           $"{Pct(morphGpu, morphCpu):F3}% px differ; the bulge changes {bulge:F2}% of the frame");
Gate.Check("weights 0 == no morph attribute", Pct(rest, noAttr) <= 0.02, $"{Pct(rest, noAttr):F3}% px differ");

var tint = Shot("tint_inplace");
var (cr, cg, cb) = rest[rest.Width / 2, (int)(rest.Height * 0.62f)];
var (tr, tg, tb) = tint[tint.Width / 2, (int)(tint.Height * 0.62f)];
Gate.Check("vec4[] uniform edited in place", cr > cg + 30 && tg > tr + 30, $"body {cr},{cg},{cb} (red) → {tr},{tg},{tb} after editing the array, no Set");

var viewFull = Shot("view_full_morph");
var viewHalf = Shot("view_half");
Gate.Check("full index view == source (morph attribute shared)", Pct(viewFull, morphGpu) <= 0.02, $"{Pct(viewFull, morphGpu):F3}% px differ");
double halfTop = Pct(rest, viewHalf, 0.42f, 0.2f, 0.58f, 0.45f), halfBottom = Pct(rest, viewHalf, 0.42f, 0.66f, 0.58f, 0.8f);
Gate.Check("half view draws half (SetMesh at runtime)", halfTop > 20 && halfBottom <= 0.5, $"top {halfTop:F1}% gone, bottom {halfBottom:F2}% changed");

var noPoint = Shot("no_point_shadow");
double floorLeft = noPoint.Crop(0f, 0.62f, 0.44f, 1f).MeanBrightness() - rest.Crop(0f, 0.62f, 0.44f, 1f).MeanBrightness();
double body = Pct(rest, noPoint, 0.46f, 0.25f, 0.54f, 0.8f);
Gate.Check("CastPointShadows = false drops the point shadow", floorLeft > 1.0 && body <= 3, $"floor behind +{floorLeft:F2} brightness; body {body:F2}% of its column changed");

return Gate.Report("SKINNING PASS — pose buffers, sparse morphs, index views, array uniforms, point-shadow opt-out", "SKINNING FAIL");

/// <summary>The rendered cases: a 1.6 m skinned tube (2 joints, blend 0.6–1.0 m) in front of a floor, a shadowing point light.</summary>
static class SkinSketch
{
    const int Rings = 48, Segs = 32;
    const float Height = 1.6f, Radius = 0.18f;

    public static (float[] V, uint[] I) Tube()
    {
        const int stride = 20;
        var v = new float[(Rings + 1) * (Segs + 1) * stride];
        var idx = new List<uint>();
        for (int r = 0; r <= Rings; r++)
        {
            float y = Height * r / Rings, w1 = Smooth(0.6f, 1.0f, y);
            for (int s = 0; s <= Segs; s++)
            {
                float a = MathF.Tau * s / Segs;
                int o = (r * (Segs + 1) + s) * stride;
                float nx = MathF.Sin(a), nz = MathF.Cos(a);
                v[o] = nx * Radius; v[o + 1] = y; v[o + 2] = nz * Radius;
                v[o + 3] = nx; v[o + 4] = 0; v[o + 5] = nz;
                v[o + 6] = (float)s / Segs; v[o + 7] = (float)r / Rings;
                v[o + 8] = 0; v[o + 9] = 1; v[o + 10] = 0; v[o + 11] = 0;
                v[o + 12] = 1 - w1; v[o + 13] = w1; v[o + 14] = 0; v[o + 15] = 0;
                v[o + 16] = 1; v[o + 17] = 1; v[o + 18] = 1; v[o + 19] = 1;
            }
        }
        for (int r = 0; r < Rings; r++)
            for (int s = 0; s < Segs; s++)
            {
                uint a = (uint)(r * (Segs + 1) + s), b = a + 1, c = a + Segs + 1, d = c + 1;
                idx.AddRange([a, b, d, a, d, c]);
            }
        return (v, idx.ToArray());
    }

    static float Smooth(float e0, float e1, float x) { float t = Math.Clamp((x - e0) / (e1 - e0), 0, 1); return t * t * (3 - 2 * t); }

    /// <summary>Morph 0: a 10 cm bulge around y 1.05–1.55 on the +x side (widens the silhouette); morph 1 unused (weights[0].y).</summary>
    static SparseMorphs Morphs(float[] v)
    {
        int n = v.Length / 20;
        var b = new SparseMorphs.Builder(n, 2);
        for (int i = 0; i < n; i++)
        {
            float y = v[i * 20 + 1], nx = v[i * 20 + 3];
            float k = MathF.Max(0, 1 - MathF.Abs(y - 1.3f) / 0.25f) * MathF.Max(0, nx);
            if (k <= 0) continue;
            b.Add(i, 0, new Vector3(v[i * 20 + 3], 0, v[i * 20 + 5]) * 0.1f * k, Vector3.Zero);
        }
        return b.Build();
    }

    static readonly Matrix4x4 Bend = Matrix4x4.CreateRotationZ(50f * MathF.PI / 180f);

    public static void Run(string[] args)
    {
        string kase = args.SkipWhile(a => a != "--case").Skip(1).FirstOrDefault() ?? "rest";
        var tint = new[] { new Vector4(0.8f, 0.08f, 0.06f, 1), new Vector4(1, 0, 0, 0) };
        var weights = new Vector4[1];
        SkinnedMeshComponent smc = null!;
        Mesh? swapTo = null;
        int frame = 0;
        Sketch.Run(
            setup: w =>
            {
                w.Camera.Perspective(40);
                w.Camera.Position = new Vector3(0, 0.85f, 3.4f);
                w.Camera.LookAt(new Vector3(0, 0.8f, 0));
                w.Environment.Sky = new Vector3(0.05f, 0.06f, 0.09f);
                w.Environment.Ambient = new Vector3(0.18f, 0.18f, 0.2f);
                w.Environment.Sun.Color = Vector3.Zero;
                var floor = Materials.New("skg.floor", new Color(200, 200, 200)).WithPhysical(0, 0.9f);
                w.Add(Primitives.Plane(12).Mesh, floor);
                var lamp = w.AddPointLight(new Vector3(0.9f, 1.4f, 1.0f), Color.White, 9f, 12f, LightFalloff.Physical);
                var lc = lamp.Object.GetComponent<LightComponent>()!;
                lc.CastShadows = true; lc.ShadowResolution = 1024;

                var (v, i) = Tube();
                var sm = Morphs(v);
                if (kase == "morph_cpu")
                {
                    var wv = new float[] { 1, 0 };
                    for (int k = 0; k < v.Length / 20; k++)
                    {
                        var d = sm.Displacement(k, wv);
                        v[k * 20] += d.X; v[k * 20 + 1] += d.Y; v[k * 20 + 2] += d.Z;
                    }
                }
                var mesh = new Mesh(v, i, skinned: true, colors: true);
                if (kase != "no_attr" && kase != "morph_cpu") mesh.SetAttribute(SparseMorphs.Attribute, sm.Ranges, 2);
                mesh.SetBounds(new Vector3(-1.2f, -0.2f, -1.2f), new Vector3(1.2f, 1.9f, 1.2f));
                if (kase is "morph_gpu" or "view_full_morph") weights[0].X = 1;

                var hook = new SurfaceHook("skinning_gate")
                {
                    Attributes = SparseMorphs.AttributeDecl,
                    Uniforms = "uniform vec4 uTint[2];\n" + SparseMorphs.Uniforms(2),
                    VertexHelpers = SparseMorphs.VertexHelpers,
                    Vertex = SparseMorphs.VertexCall,
                    Fragment = "albedo = uTint[0].rgb * uTint[1].x;",
                };
                var mat = Materials.New("skg.body").WithPhysical(0, 0.6f).WithSurfaceHook(hook);
                mat.Set("uTint", tint, 2).Set(SparseMorphs.WeightsUniform, weights, 1).Set(SparseMorphs.TextureUniform, sm.CreateTexture("skg.morphs"));

                var node = new SimObject(w.NextId(), "tube");
                w.Add(node);
                Skin skin;
                if (kase == "node_bent")
                {
                    var j0 = new SimObject(w.NextId(), "j0"); var j1 = new SimObject(w.NextId(), "j1");
                    node.AddChild(j0); j0.AddChild(j1);
                    j1.Transform.Position = new Vector3(0, 0.8f, 0);
                    j0.Transform.UseOrientation = j1.Transform.UseOrientation = true;
                    skin = Skin.Bind(node, j0, j1);
                    j1.Transform.Orientation = Quaternion.CreateFromRotationMatrix(Bend);
                }
                else
                {
                    skin = new Skin(2);
                    if (kase == "pose_bent")   // mesh-space palette: inverseBind × jointInMesh = T(-pivot) · R · T(pivot)
                        skin.JointMatrices[1] = Matrix4x4.CreateTranslation(0, -0.8f, 0) * Bend * Matrix4x4.CreateTranslation(0, 0.8f, 0);
                }
                smc = new SkinnedMeshComponent(mesh, mat.Name, skin) { CastShadows = true, ReceiveShadows = true, CastPointShadows = kase != "no_point_shadow" };
                node.AddComponent(smc);
                if (kase == "view_full_morph") swapTo = new Mesh(mesh, i);
                if (kase == "view_half") swapTo = new Mesh(mesh, i.Take(i.Length / 2).ToArray());
            },
            update: (w, dt) =>
            {
                frame++;
                if (frame == 4 && swapTo != null) smc.SetMesh(swapTo);
                if (frame == 6 && kase == "tint_inplace") tint[0] = new Vector4(0.06f, 0.7f, 0.1f, 1);   // in place: no Set
            },
            title: "check_skinning", width: 480, height: 360);
    }
}
