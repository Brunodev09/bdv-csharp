#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-perf3] The scene walk's memoised local matrices (Transform.GetMatrixMemo, used by SimObject.UpdateWalk / Rebake):
// over many frames of random edits — moves, Euler and quaternion rotations, scales, ±0, NaN, toggling UseOrientation,
// edits that put back the previous value, nodes untouched for frames, reparenting — every node's world matrix after
// Scene.Update and after RebakeMatrices must be bit-identical to the product of the unmemoised Transform.GetMatrix() chain.
//
//   dotnet run -c Release tools/check_transform_memo.cs
using System.Numerics;
using BdvEngine;
using GateKit;

var rng = new Random(1234);
var scene = new Scene();
var nodes = new List<SimObject>();
for (int i = 0; i < 400; i++)
{
    var o = new SimObject(i + 1, "n" + i);
    if (nodes.Count == 0 || rng.NextDouble() < 0.15) scene.AddObject(o); else nodes[rng.Next(nodes.Count)].AddChild(o);
    nodes.Add(o);
}
float F() => (float)(rng.NextDouble() * 20 - 10);
float Pick() { int k = rng.Next(40); return k == 0 ? -0f : k == 1 ? 0f : k == 2 ? float.NaN : F(); }
Vector3 V() => new(Pick(), Pick(), Pick());

static bool Same(in Matrix4x4 a, in Matrix4x4 b)
{
    for (int r = 0; r < 4; r++) for (int c = 0; c < 4; c++)
        if (BitConverter.SingleToInt32Bits(a[r, c]) != BitConverter.SingleToInt32Bits(b[r, c])) return false;
    return true;
}
// the unmemoised chain, in the walk's order: local × parent's world, up to the scene root
static Matrix4x4 Ref(SimObject o) => o.Parent != null ? o.Transform.GetMatrix() * Ref(o.Parent) : o.Transform.GetMatrix();

int bad = 0, checks = 0, frames = 300;
var saved = new Dictionary<SimObject, (Vector3, Vector3, Vector3, Quaternion, bool)>();
for (int f = 0; f < frames; f++)
{
    foreach (var o in nodes)
    {
        double r = rng.NextDouble();
        var t = o.Transform;
        if (r < 0.04) t.Position = V();
        else if (r < 0.07) t.Rotation = V();
        else if (r < 0.09) t.Scale = V();
        else if (r < 0.11) { t.Orientation = Quaternion.Normalize(new Quaternion(F(), F(), F(), F())); t.UseOrientation = true; }
        else if (r < 0.12) t.UseOrientation = !t.UseOrientation;
        else if (r < 0.13) saved[o] = (t.Position, t.Rotation, t.Scale, t.Orientation, t.UseOrientation);
        else if (r < 0.14 && saved.TryGetValue(o, out var s)) (t.Position, t.Rotation, t.Scale, t.Orientation, t.UseOrientation) = s;   // back to an earlier state
        else if (r < 0.145) t.Position = new Vector3(t.Position.X == 0 ? -0f : t.Position.X, t.Position.Y, t.Position.Z);              // ±0 flips
    }
    if (f % 50 == 25)   // reparent a few
        for (int k = 0; k < 5; k++) { var a = nodes[rng.Next(nodes.Count)]; var b = nodes[rng.Next(nodes.Count)]; bool cyc = false; for (var q = b; q != null; q = q.Parent) if (q == a) cyc = true; if (!cyc && a != b) { a.Parent?.RemoveChild(a); b.AddChild(a); } }
    bool rebake = f % 2 == 1;
    if (rebake) scene.RebakeMatrices(); else scene.Update(1 / 60.0);
    foreach (var o in nodes)
    {
        checks++;
        if (!Same(o.WorldMatrix, Ref(o))) bad++;
    }
}
// time: a scene of 3 000 nodes where 5 % move per frame (the game's mix: most of the valley stands still) — the walk with
// the memo vs composing every node's local matrix as the walk did before (GetMatrix per node, same tree order)
{
    var sc = new Scene(); var all = new List<SimObject>(); var r2 = new Random(5);
    for (int i = 0; i < 3000; i++) { var o = new SimObject(10000 + i, "t" + i); o.Transform.Position = new Vector3(i, 0, 0); o.Transform.Rotation = new Vector3(0.1f, i * 0.01f, 0); if (all.Count == 0 || r2.NextDouble() < 0.1) sc.AddObject(o); else all[r2.Next(all.Count)].AddChild(o); all.Add(o); }
    for (int k = 0; k < 20; k++) sc.Update(1 / 60.0);
    var sw = System.Diagnostics.Stopwatch.StartNew(); int n = 300;
    for (int k = 0; k < n; k++) { for (int i = 0; i < all.Count; i += 20) all[i].Transform.Position += new Vector3(0.001f, 0, 0); sc.Update(1 / 60.0); }
    double tMemo = sw.Elapsed.TotalMilliseconds / n;
    float sink = 0;
    sw.Restart();
    for (int k = 0; k < n; k++) foreach (var o in all) sink += o.Transform.GetMatrix().M11;   // what the walk no longer recomputes
    double tCompose = sw.Elapsed.TotalMilliseconds / n;
    Gate.Info($"3 000 nodes, 5 % moving: the walk with the memo {tMemo:F3} ms/frame; composing all 3 000 local matrices (the old walk's work the memo skips) {tCompose:F3} ms/frame  (sink {sink:F0})");
}
Gate.Check("world matrices", bad == 0, $"{checks} node-frames ({frames} frames, Update and RebakeMatrices alternating): {bad} differ from the unmemoised chain");
return Gate.Report("PASS: memoised scene matrices are bit-identical", "FAIL: memoised scene matrices differ");
