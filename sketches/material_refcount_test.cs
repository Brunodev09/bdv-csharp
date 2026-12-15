#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Shared-material lifetime test (tools/check_materials.cs runs it on WebGPU and OpenGL).
//
//   dotnet run sketches/material_refcount_test.cs -- --shot /tmp/mrc.png --size 640x360 --frames 24 --nostats [--gl]
//
// Every case builds a few unlit cubes sharing materials made in code, then (frame 3) removes SOME users — the way
// games do it: RemoveComponent, an Unload/Load cycle, a merge that replaces parts with one combined mesh, an instanced
// mesh switching material. The remaining users must keep drawing their own material: a coloured texture on a white
// material, so a material whose maps were wiped draws WHITE. Two distinct materials with one name must not alias.
// The sketch prints "RC probe <name> <x> <y> <expect>" (screen fractions) and "RC check ok|FAIL ..." lines; the gate
// samples the screenshot at the probes. Only APIs that predate the refcount fix are used, so the same sketch shows
// the bug on an old engine.
using BdvEngine;
using System;
using System.Collections.Generic;
using System.Numerics;

const int W = 640, H = 360;
int frame = 0;
var probes = new List<(string Name, Vector3 Pos, string Expect)>();
var mutate = new List<Action<World>>();
var after = new List<Action>();
Mesh cube = null!;

void Check(string name, bool ok, string detail = "") => Console.WriteLine($"RC check {(ok ? "ok" : "FAIL")} {name}{(detail.Length > 0 ? " -- " + detail : "")}");

Texture Tex(string name, byte r, byte g, byte b)
{
    var px = new byte[2 * 2 * 4];
    for (int i = 0; i < 4; i++) { px[i * 4] = r; px[i * 4 + 1] = g; px[i * 4 + 2] = b; px[i * 4 + 3] = 255; }
    return Texture.Create(name, 2, 2, px, TextureOptions.Pixel);
}

Material Mapped(string name, Texture map) => Materials.New(name).AsUnlit().WithMaps(map: map);

Material Plain(string name, Color c) => new Material(name, Materials3D.WhiteTexture, c) { Shading = MaterialShading.Unlit };

SimObject Node(World w, string name, float x, float y)
{
    var o = new SimObject(w.NextId(), name);
    o.Transform.Position = new Vector3(x, y, 0);
    w.Add(o);
    return o;
}

(SimObject Node, MeshComponent Mc) Cube(World w, string name, float x, float y, Material m)
{
    var o = Node(w, name, x, y);
    var mc = new MeshComponent(cube, m);
    o.AddComponent(mc);
    return (o, mc);
}

Sketch.Run(setup: w =>
{
    w.Camera.Perspective(fovDegrees: 40, near: 0.5f, far: 100f);
    w.Camera.Position = new Vector3(0, 0, 18);
    w.Camera.Target = Vector3.Zero;
    w.Environment.Sky = new Vector3(0.06f, 0.06f, 0.07f);
    w.Environment.Ambient = new Vector3(0.6f, 0.6f, 0.6f);
    w.Add(new DirectionalLight(new Vector3(-0.3f, -0.4f, -1f)));
    Materials3D.EnsureWhiteTexture();
    cube = Mesh.Cube();

    var green = Tex("rc_green", 40, 200, 40);
    var yellow = Tex("rc_yellow", 230, 200, 30);
    var cyan = Tex("rc_cyan", 30, 190, 220);
    var magenta = Tex("rc_magenta", 220, 30, 220);

    // 1. a mesh and an instanced mesh share a material; the mesh goes -> the instances keep their map
    {
        var m = Mapped("rc_inst", green);
        var a = Cube(w, "inst_mesh", -6f, 3f, m);
        var n = Node(w, "inst_imc", -3.75f, 3f);
        var imc = new InstancedMeshComponent(Mesh.Cube(), m, 2);
        imc.SetMatrixAt(0, Matrix4x4.CreateTranslation(-0.75f, 0, 0));
        imc.SetMatrixAt(1, Matrix4x4.CreateTranslation(0.75f, 0, 0));
        n.AddComponent(imc);
        mutate.Add(_ => a.Node.RemoveComponent(a.Mc));
        probes.Add(("instanced_after_mesh_removed_a", new Vector3(-4.5f, 3f, 0.5f), "green"));
        probes.Add(("instanced_after_mesh_removed_b", new Vector3(-3f, 3f, 0.5f), "green"));
        probes.Add(("instanced_removed_mesh_gone", new Vector3(-6f, 3f, 0.5f), "bg"));
    }

    // 2. static merge, parts removed first (the desk's mergeStatic with RemoveComponent): the merged mesh reuses the
    //    material object the parts drew with
    {
        var m = Mapped("rc_merge", yellow);
        var parts = new[] { Cube(w, "part0", -1.5f, 3f, m), Cube(w, "part1", 0f, 3f, m), Cube(w, "part2", 1.5f, 3f, m) };
        mutate.Add(w2 =>
        {
            var all = new Geometry();
            foreach (var p in parts)
            {
                all.Append(Geometry.FromMesh(p.Mc.Mesh), Matrix4x4.CreateTranslation(p.Node.Transform.Position));
                p.Node.RemoveComponent(p.Mc);
            }
            var merged = Node(w2, "merged", 0, 0);
            var mc = new MeshComponent(all.BuildMesh(), m);
            merged.AddComponent(mc);
            after.Add(() => Check("merged mesh draws the parts' material object", ReferenceEquals(mc.Material, m)));
        });
        probes.Add(("merged_after_parts_removed_0", new Vector3(-1.5f, 3f, 0.5f), "yellow"));
        probes.Add(("merged_after_parts_removed_2", new Vector3(1.5f, 3f, 0.5f), "yellow"));
    }

    // 3. one user goes through Unload/Load before being removed, another is removed after its node unloaded (double
    //    Unload): the third user keeps the material
    {
        var m = Mapped("rc_cycle", cyan);
        var a = Cube(w, "cycle_a", 3f, 3f, m);
        var b = Cube(w, "cycle_b", 4.5f, 3f, m);
        var c = Cube(w, "cycle_c", 6f, 3f, m);
        mutate.Add(_ =>
        {
            a.Node.Unload(); a.Node.Load(); a.Node.RemoveComponent(a.Mc);
            c.Node.Unload(); c.Node.RemoveComponent(c.Mc);
        });
        probes.Add(("survivor_after_unload_cycles", new Vector3(4.5f, 3f, 0.5f), "cyan"));
        after.Add(() => Check("survivor keeps its material registered", MaterialManager.TryPeek("rc_cycle", out var reg) && ReferenceEquals(reg, m)));
    }

    // 4. two DISTINCT materials with the same name: each mesh draws its own; removing a user of one leaves the other
    {
        var red = Plain("rc_same", new Color(220, 30, 30));
        var blue = Plain("rc_same", new Color(30, 30, 220));
        var a = Cube(w, "same_red", -6f, 0f, red);
        var b = Cube(w, "same_blue", -4.5f, 0f, blue);
        var c = Cube(w, "same_red2", -3f, 0f, red);
        mutate.Add(_ => c.Node.RemoveComponent(c.Mc));
        probes.Add(("same_name_first", new Vector3(-6f, 0f, 0.5f), "red"));
        probes.Add(("same_name_second", new Vector3(-4.5f, 0f, 0.5f), "blue"));
        Check("same-named materials: each component holds its own", ReferenceEquals(a.Mc.Material, red) && ReferenceEquals(b.Mc.Material, blue),
              $"second draws {(ReferenceEquals(b.Mc.Material, red) ? "the FIRST material" : "its own")}");
    }

    // 5. two distinct materials with an empty name
    {
        var a = Cube(w, "anon_green", -1.5f, 0f, Plain("", new Color(40, 200, 40)));
        var b = Cube(w, "anon_magenta", 0f, 0f, Plain("", new Color(220, 30, 220)));
        probes.Add(("empty_name_first", new Vector3(-1.5f, 0f, 0.5f), "green"));
        probes.Add(("empty_name_second", new Vector3(0f, 0f, 0.5f), "magenta"));
    }

    // 6. a name handle from a factory: every user removed, then the same factory call hands the name out again
    {
        string name = Materials.Standard("rc_std", new Color(230, 200, 30));
        var o1 = Node(w, "std_1", 1.5f, 0f); var mc1 = new MeshComponent(cube, name); o1.AddComponent(mc1);
        var o2 = Node(w, "std_2", 3f, 0f); var mc2 = new MeshComponent(cube, name); o2.AddComponent(mc2);
        mutate.Add(w2 =>
        {
            o1.RemoveComponent(mc1); o2.RemoveComponent(mc2);
            try
            {
                var again = Materials.Standard("rc_std", new Color(230, 200, 30));
                var o3 = Node(w2, "std_3", 4.5f, 0f);
                o3.AddComponent(new MeshComponent(cube, again));
                Check("factory name usable again after its users left", true);
            }
            catch (Exception e) { Check("factory name usable again after its users left", false, e.Message); }
        });
        probes.Add(("factory_name_reused", new Vector3(4.5f, 0f, 0.5f), "lit"));
    }

    // 7. an instanced mesh switches material; the material's other user goes -> the instanced mesh keeps it
    {
        var m1 = Mapped("rc_set1", green);
        var m2 = Mapped("rc_set2", magenta);
        var n = Node(w, "setter_imc", 6f, 0f);
        var imc = new InstancedMeshComponent(Mesh.Cube(), m1, 1);
        n.AddComponent(imc);
        var other = Cube(w, "setter_other", 6f, -3f, m2);
        mutate.Add(_ => { imc.Material = m2; other.Node.RemoveComponent(other.Mc); });
        probes.Add(("instanced_switched_material", new Vector3(6f, 0f, 0.5f), "magenta"));
        after.Add(() => Check("material dropped by the switch is released", !MaterialManager.TryPeek("rc_set1", out _)));
    }

    // 8. scene-file style (registered by name, texture by name, users by name): released with its last user, as before
    {
        Tex("rc_named_tex", 30, 190, 220);
        MaterialManager.Register(new Material("rc_scene", "rc_named_tex", Color.White) { Shading = MaterialShading.Unlit });
        var o1 = Node(w, "scene_1", -4.5f, -3f); var mc1 = new MeshComponent(cube, "rc_scene"); o1.AddComponent(mc1);
        var o2 = Node(w, "scene_2", -3f, -3f); var mc2 = new MeshComponent(cube, "rc_scene"); o2.AddComponent(mc2);
        // a second scene material whose only user goes
        MaterialManager.Register(new Material("rc_scene_lone", "rc_named_tex", Color.White) { Shading = MaterialShading.Unlit });
        var o3 = Node(w, "scene_lone", -6f, -3f); var mc3 = new MeshComponent(cube, "rc_scene_lone"); o3.AddComponent(mc3);
        mutate.Add(_ => { o1.RemoveComponent(mc1); o3.RemoveComponent(mc3); });
        probes.Add(("scene_material_other_user", new Vector3(-3f, -3f, 0.5f), "cyan"));
        after.Add(() =>
        {
            Check("scene material alive while a user remains", MaterialManager.TryPeek("rc_scene", out _));
            Check("scene material released with its last user", !MaterialManager.TryPeek("rc_scene_lone", out _));
        });
    }

    // 9. a material OBJECT held by code (texture by name, pinned): every user removed, then used again -> its map is back
    {
        Tex("rc_pinned_tex", 230, 200, 30);
        TextureManager.Pin("rc_pinned_tex");
        var m = new Material("rc_held", "rc_pinned_tex", Color.White) { Shading = MaterialShading.Unlit };
        var a = Cube(w, "held_1", -1.5f, -3f, m);
        mutate.Add(w2 =>
        {
            a.Node.RemoveComponent(a.Mc);
            string between = m.DiffuseTexture?.Name ?? "null";   // no users now: the pinned map is still alive
            after.Add(() => Check("released material keeps a map that is still alive", between == "rc_pinned_tex", between));
            Cube(w2, "held_2", 0f, -3f, m);
        });
        probes.Add(("held_material_reused", new Vector3(0f, -3f, 0.5f), "yellow"));
        after.Add(() => Check("reused material has its map", m.DiffuseTexture != null && m.DiffuseTexture.Name == "rc_pinned_tex", m.DiffuseTexture?.Name ?? "null"));
    }

    // 10. Persistent: survives its last user
    {
        var m = Mapped("rc_persist", green);
        m.Persistent = true;
        var a = Cube(w, "persist_1", 1.5f, -3f, m);
        mutate.Add(w2 => { a.Node.RemoveComponent(a.Mc); Cube(w2, "persist_2", 3f, -3f, m); });
        probes.Add(("persistent_reused", new Vector3(3f, -3f, 0.5f), "green"));
        after.Add(() => Check("persistent material stays registered", MaterialManager.TryPeek("rc_persist", out var r) && ReferenceEquals(r, m)));
    }
},
update: (w, dt) =>
{
    frame++;
    if (frame == 3)
        foreach (var a in mutate) a(w);
    if (frame == 12)
    {
        foreach (var a in after) a();
        foreach (var (name, pos, expect) in probes)
        {
            var s = w.Camera.WorldToScreen(pos, W, H, out _);
            Console.WriteLine($"RC probe {name} {s.X / W:F4} {s.Y / H:F4} {expect}");
        }
        Console.WriteLine("RC report");
    }
});
