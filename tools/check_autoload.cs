#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-integ-kernel] SceneTree.AutoLoad gate (docs/native/scene_autoload.md): a code-first game's opt-in to the standard
// model's live adds — a node added under a LOADED node of a tree with AutoLoad is loaded at once (components + whole subtree);
// without it (the default) nothing changes for code-first games; never twice; nodes outside a loaded tree stay unloaded.
//
//   dotnet run -c Release tools/check_autoload.cs        (CPU only, < 1 s after the build)
using BdvEngine;
using GateKit;

int id = 1;
// 1. default (code-first, AutoLoad off): a node added after the scene loaded is NOT loaded (the old behaviour, unchanged)
{
    var sc = new Scene(); sc.Load();
    var (a, pa) = P.Node(id++, "late");
    sc.AddObject(a);
    Gate.Check("off by default: a late add stays unloaded (code-first behaviour unchanged)", !a.IsLoaded && pa.Loads == 0, $"loaded {a.IsLoaded}, loads {pa.Loads}");
    a.Load();
    Gate.Check("off: an explicit Load() still loads it once", a.IsLoaded && pa.Loads == 1, $"loads {pa.Loads}");
}
// 2. AutoLoad on: a late add (and its whole subtree) is loaded at once; a nested late add too; no double loads
{
    var sc = new Scene(); sc.Tree.AutoLoad = true;
    var (early, pe) = P.Node(id++, "early"); sc.AddObject(early);
    Gate.Check("on: before the scene loads, an add waits for Scene.Load", !early.IsLoaded && pe.Loads == 0, $"loads {pe.Loads}");
    sc.Load();
    Gate.Check("on: Scene.Load loads it once", early.IsLoaded && pe.Loads == 1, $"loads {pe.Loads}");
    var (sub, ps) = P.Node(id++, "subtree"); var (leaf, pl) = P.Node(id++, "leaf"); sub.AddChild(leaf);
    sc.AddObject(sub);
    Gate.Check("on: a late subtree is loaded at once (root + leaf)", sub.IsLoaded && leaf.IsLoaded && ps.Loads == 1 && pl.Loads == 1, $"root {ps.Loads}, leaf {pl.Loads}");
    var (deep, pd) = P.Node(id++, "deep"); leaf.AddChild(deep);
    Gate.Check("on: a node added under a loaded leaf later is loaded", deep.IsLoaded && pd.Loads == 1, $"loads {pd.Loads}");
    sub.Load(); deep.Load();
    Gate.Check("on: explicit Load() calls after the auto load are no-ops", ps.Loads == 1 && pd.Loads == 1, $"root {ps.Loads}, deep {pd.Loads}");
    // a component added to a loaded node: loaded (SimObject.AddComponent's own rule, unchanged)
    var extra = new Probe(); deep.AddComponent(extra);
    Gate.Check("on: a component added to a loaded node loads (unchanged rule)", extra.Loads == 1, $"loads {extra.Loads}");
    // reparent a loaded node: not loaded twice
    var (other, po) = P.Node(id++, "other"); sc.AddObject(other);
    other.AddChild(deep);
    Gate.Check("on: reparenting a loaded node does not load it again", pd.Loads == 1 && deep.IsLoaded, $"loads {pd.Loads}");
    // a detached subtree (no scene) built and filled: not loaded until it joins the tree
    var (loose, plo) = P.Node(id++, "loose"); var (kid, pk) = P.Node(id++, "kid"); loose.AddChild(kid);
    Gate.Check("on: a detached subtree is not loaded", !loose.IsLoaded && !kid.IsLoaded && plo.Loads == 0 && pk.Loads == 0, $"loose {plo.Loads}, kid {pk.Loads}");
    sc.AddObject(loose);
    Gate.Check("on: … and is loaded when it joins the loaded tree", loose.IsLoaded && kid.IsLoaded && plo.Loads == 1 && pk.Loads == 1, $"loose {plo.Loads}, kid {pk.Loads}");
    // remove + Unload, then re-add: loaded again (a new life)
    sc.RemoveObject(loose); loose.Unload();
    Gate.Check("on: removed + unloaded → unloaded", !loose.IsLoaded && plo.Unloads == 1 && pk.Unloads == 1, $"unloads {plo.Unloads}/{pk.Unloads}");
    sc.AddObject(loose);
    Gate.Check("on: re-added → loaded again", loose.IsLoaded && plo.Loads == 2 && pk.Loads == 2, $"loads {plo.Loads}/{pk.Loads}");
}
// 3. per tree: one tree's AutoLoad never changes another tree
{
    var a = new Scene(); a.Tree.AutoLoad = true; a.Load();
    var b = new Scene(); b.Load();
    var (na, pa) = P.Node(id++, "in-a"); a.AddObject(na);
    var (nb, pb) = P.Node(id++, "in-b"); b.AddObject(nb);
    Gate.Check("per tree: AutoLoad on one scene leaves another code-first scene as it was", na.IsLoaded && !nb.IsLoaded && pa.Loads == 1 && pb.Loads == 0, $"a {pa.Loads}, b {pb.Loads}");
}
return Gate.Report("PASS: SceneTree.AutoLoad loads live adds once, only where opted in", "FAIL: SceneTree.AutoLoad");

sealed class Probe : IComponent
{
    public string Name => "probe";
    public SimObject Owner { get; private set; } = null!;
    public int Loads, Unloads;
    public void SetOwner(SimObject o) => Owner = o;
    public void Load() => Loads++;
    public void Unload() => Unloads++;
    public void Update(double dt) { }
}

static class P
{
    public static (SimObject Node, Probe Probe) Node(int id, string name) { var o = new SimObject(id, name); var p = new Probe(); o.AddComponent(p); return (o, p); }
}
