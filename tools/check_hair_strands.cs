#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-faces] Gate for HairStrands: strand hair as camera-facing ribbons (MALLEUS's people at LOD 0).
//
//   dotnet run -c Release tools/check_hair_strands.cs
//
// In process (exact maths, no window):
//   - BuildArrays: two vertices per strand point, two triangles per segment, every index in range; uv.x = ±slot (≥ 1),
//     uv.y = 0 at the root … 1 at the tip (monotonic); the normal slot holds a unit tangent along the strand; colour =
//     (id, occlusion, radius in 0.1 mm, bend weight) exactly as given;
//   - Expand (the CPU mirror of the shader's bdvHairExpand): the offset is across the strand AND across the view; a strand
//     thinner than the pixel floor is widened to ½ · minPx pixels and its coverage = radius / half-width (alpha carries the
//     rest); a strand wider than a pixel keeps its width with coverage 1; seen end-on it stays finite;
//   - StrandRanges: a strand's every ribbon vertex points at its strand's morph run (brows, lashes, a moustache follow the face);
//   - the GLSL is the same function (its floor and cross product).
using System.Numerics;
using BdvEngine;
using GateKit;

var g = new HairGroom(3, 5);
var rnd = new Random(5);
for (int s = 0; s < 3; s++)
{
    for (int k = 0; k < 5; k++) g.P[g.Index(s, k)] = new Vector3(s * 0.01f, -k * 0.01f, 0.002f * k * k);
    g.Id[s] = 0.25f * s; g.Radius[s] = 0.00012f; g.BendSlot[s] = (byte)(s == 2 ? 3 : 1);
    for (int k = 0; k < 5; k++) { g.Occ[g.Index(s, k)] = 0.3f + 0.1f * k; g.Bend[g.Index(s, k)] = s == 1 ? 0.5f : 0; }
}
var (v, idx) = HairStrands.BuildArrays(g);
int st = HairStrands.Stride;
Gate.Check("ribbon counts", v.Length == 3 * 5 * 2 * st && idx.Length == 3 * 4 * 6, $"{v.Length / st} vertices, {idx.Length / 3} triangles");
Gate.Check("indices in range", idx.All(i => i < v.Length / st), $"max {idx.Max()}");
bool uvOk = true, tanOk = true, colOk = true; string why = "";
for (int s = 0; s < 3; s++)
    for (int k = 0; k < 5; k++)
        for (int e = 0; e < 2; e++)
        {
            int o = ((s * 5 + k) * 2 + e) * st;
            float slot = s == 2 ? 3 : 1;
            if (MathF.Abs(MathF.Abs(v[o + 6]) - slot) > 1e-6f || MathF.Sign(v[o + 6]) != (e == 0 ? -1 : 1) || MathF.Abs(v[o + 7] - k / 4f) > 1e-6f) { uvOk = false; why = $"uv s{s} k{k}"; }
            var t = new Vector3(v[o + 3], v[o + 4], v[o + 5]);
            var seg = k < 4 ? g.P[g.Index(s, k + 1)] - g.P[g.Index(s, k)] : g.P[g.Index(s, k)] - g.P[g.Index(s, k - 1)];
            if (MathF.Abs(t.Length() - 1) > 1e-4f || Vector3.Dot(t, Vector3.Normalize(seg)) < 0.9f) { tanOk = false; why = $"tangent s{s} k{k} {t}"; }
            if (MathF.Abs(v[o + 8] - g.Id[s]) > 1e-6f || MathF.Abs(v[o + 9] - g.Occ[g.Index(s, k)]) > 1e-6f || MathF.Abs(v[o + 10] - 1.2f) > 1e-4f || MathF.Abs(v[o + 11] - g.Bend[g.Index(s, k)]) > 1e-6f) { colOk = false; why = $"colour s{s} k{k}"; }
        }
Gate.Check("uv = (±slot, any slot ≥ 1, root → tip)", uvOk, why);
Gate.Check("normal slot = unit tangent along the strand", tanOk, why);
Gate.Check("colour = (id, occlusion, radius 0.1 mm, bend)", colOk, why);
{
    var p = new Vector3(0, 1.6f, 0); var t = Vector3.UnitY; var cam = new Vector3(0, 1.6f, 1.5f);
    float px = 2 * MathF.Tan(36 * MathF.PI / 180) / 720;   // 72° on a 720-pixel frame
    var (off, cov) = HairStrands.Expand(p, t, 1, 0.00012f, cam, px);
    float half = px * 1.5f * 1.2f * 0.5f;
    Gate.Check("thin strand: across strand and view, widened to the pixel floor", MathF.Abs(Vector3.Dot(off, t)) < 1e-7f && MathF.Abs(Vector3.Dot(off, Vector3.Normalize(cam - p))) < 1e-7f && MathF.Abs(off.Length() - half) < 1e-7f,
               $"offset {off} (|{off.Length() * 1000:F3}| mm, want {half * 1000:F3} mm)");
    Gate.Check("thin strand: coverage = radius / half-width", MathF.Abs(cov - 0.00012f / half) < 1e-5f && cov < 1, $"coverage {cov:F4}");
    var (off2, cov2) = HairStrands.Expand(p, t, -1, 0.004f, cam, px);
    Gate.Check("thick strand keeps its width, coverage 1", MathF.Abs(off2.Length() - 0.004f) < 1e-7f && cov2 == 1 && off2.X < 0, $"offset {off2}, coverage {cov2}");
    var (off3, cov3) = HairStrands.Expand(p, Vector3.UnitZ, 1, 0.00012f, cam, px);
    Gate.Check("end-on strand stays finite", float.IsFinite(off3.X) && float.IsFinite(cov3) && off3.Length() > 0, $"offset {off3}, coverage {cov3}");
}
{
    // strands following sparse morphs: one run per strand, every ribbon vertex of the strand on its run
    var mb = new SparseMorphs.Builder(3, 4);
    mb.Add(0, 1, new Vector3(0, 0.002f, 0), Vector3.Zero); mb.Add(2, 0, new Vector3(0.001f, 0, 0), Vector3.Zero); mb.Add(2, 3, new Vector3(0, 0, -0.001f), Vector3.Zero);
    var sm = mb.Build();
    var rg = HairStrands.StrandRanges(sm, 5);
    bool rOk = rg.Length == v.Length / st * 2; string rw = $"{rg.Length / 2} ranges for {v.Length / st} vertices";
    var wts = new float[] { 1, 1, 1, 1 };
    for (int s = 0; s < 3 && rOk; s++)
        for (int q = 0; q < 10; q++)
        {
            int vi = s * 10 + q;
            if (rg[vi * 2] != sm.Ranges[s * 2] || rg[vi * 2 + 1] != sm.Ranges[s * 2 + 1]) { rOk = false; rw = $"vertex {vi} of strand {s}: ({rg[vi * 2]}, {rg[vi * 2 + 1]}) vs ({sm.Ranges[s * 2]}, {sm.Ranges[s * 2 + 1]})"; }
        }
    var d1 = sm.Displacement(1, wts); var d2 = sm.Displacement(2, wts);
    Gate.Check("strands follow morphs: each ribbon vertex on its strand's run", rOk && rg[1] == 1 && rg[2 * 10 * 2 + 1] == 2 && d1 == Vector3.Zero && MathF.Abs(d2.X - 0.001f) < 1e-6f && MathF.Abs(d2.Z + 0.001f) < 1e-6f, rw);
}
Gate.Check("GLSL mirrors Expand", HairStrands.VertexGlsl.Contains("max(radius, pxAt1m * dist * minPx * 0.5)") && HairStrands.VertexGlsl.Contains("cross(normalize(tangent), vd)") && HairStrands.VertexGlsl.Contains("clamp(radius / halfW, 0.0, 1.0)"), "");
return Gate.Report("HAIR STRANDS PASS — ribbons, attributes, expansion, coverage, GLSL", "HAIR STRANDS FAIL");
