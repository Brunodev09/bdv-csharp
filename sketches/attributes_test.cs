#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Engine custom vertex attributes + per-instance attributes (tools/check_three.cs, "engine attributes").
//   dotnet run sketches/attributes_test.cs -- --shot /tmp/attr.png --size 1600x900
// Prints PROBE <name> <px> <py> lines (pixel positions in a 1600x900 capture) for the gate to sample.
//   A  static quad, per-vertex float aHeat (0 left → 1 right) read by a SurfaceHook   → blue … red
//   E  same hooked material on a quad WITHOUT aHeat (attribute disabled → 0)          → blue
//   B  Materials.Shader with its own `in float aGreen;` (0 bottom → 1 top)            → black … green
//   C  InstancedMeshComponent 3×3: SetColorAt (r/g/b per column) × per-instance aK (row 1, 0.5, 0.25) via a hook
//   D  5 copies of a quad with aHeat + the hook of A → the auto-instanced lane (one draw)
//   F  a transparent InstancedMeshComponent sorted WITH the other transparent objects (blue quad in front wins)
using BdvEngine;
using System.Numerics;

Sketch.Run(setup: w =>
{
    w.Camera.Perspective(fovDegrees: 40);
    w.Camera.Position = new Vector3(0, 0, 12);
    w.Camera.LookAt(Vector3.Zero);
    w.Environment.Sky = Vector3.Zero;
    w.Environment.Ambient = Vector3.Zero;

    // a 2×2 quad facing +Z (pos, normal, uv)
    Mesh Quad() => new Mesh(new float[] {
        -1, -1, 0, 0, 0, 1, 0, 0,
         1, -1, 0, 0, 0, 1, 1, 0,
         1,  1, 0, 0, 0, 1, 1, 1,
        -1,  1, 0, 0, 0, 1, 0, 1 }, new ushort[] { 0, 1, 2, 0, 2, 3 });

    var heatHook = new SurfaceHook("attr_heat")
    {
        Attributes = "float aHeat;",
        Varyings = "float v_heat;",
        Vertex = "v_heat = aHeat;",
        Fragment = "albedo = vec3(v_heat, 0.0, 1.0 - v_heat);",
    };
    var heat = Materials.New("attr_heat_mat");
    heat.Shading = MaterialShading.Unlit;
    heat.WithSurfaceHook(heatHook);

    var quadA = Quad(); quadA.SetAttribute("aHeat", new float[] { 0, 1, 1, 0 }, 1);
    w.Add(quadA, heat).At(-4.5f, 1.5f, 0);
    var quadE = Quad();                                     // no aHeat
    w.Add(quadE, heat).At(-4.5f, -1.5f, 0);

    var green = Materials.Shader("attr_green", vertex: @"
        in float aGreen;
        out float v_g;
        void main() { standardVertex(); v_g = aGreen; }", fragment: @"
        in float v_g;
        void main() { fragColor = finalColor(vec3(0.0, v_g, 0.0), 1.0); }");
    var quadB = Quad(); quadB.SetAttribute("aGreen", new float[] { 0, 0, 1, 1 }, 1);
    w.Add(quadB, green).At(-1.5f, 1.5f, 0);

    var kHook = new SurfaceHook("attr_k")
    {
        Attributes = "float aK;",
        Varyings = "float v_k;",
        Vertex = "v_k = aK;",
        Fragment = "albedo *= v_k;",
    };
    var white = Materials.New("attr_inst_mat");
    white.Shading = MaterialShading.Unlit;
    white.WithSurfaceHook(kHook);
    var inst = new InstancedMeshComponent(Quad(), white, 9);
    var k = inst.SetInstanceAttribute("aK", 1);
    for (int j = 0; j < 3; j++)
        for (int i = 0; i < 3; i++)
        {
            int n = i + 3 * j;
            inst.SetMatrixAt(n, Matrix4x4.CreateScale(0.4f) * Matrix4x4.CreateTranslation(1.8f + i, 0.6f + j, 0));
            inst.SetColorAt(n, i == 0 ? new Vector3(1, 0, 0) : i == 1 ? new Vector3(0, 1, 0) : new Vector3(0, 0, 1));
            k.Data[n] = j == 0 ? 1f : j == 1 ? 0.5f : 0.25f;
        }
    k.MarkDirty();
    var node = new SimObject(w.NextId(), "attr_instances");
    node.AddComponent(inst);
    w.Add(node);

    var quadD = Quad(); quadD.SetAttribute("aHeat", new float[] { 0, 1, 1, 0 }, 1);
    for (int i = 0; i < 5; i++) w.Add(quadD, heat).At(-2.4f + i * 1.2f, -1.5f, 0).Scale(0.5f);

    // F: a TRANSPARENT InstancedMeshComponent (red, farther) behind a transparent static quad (blue, nearer): one sorted
    //    transparent pass → blue composites over red (blue channel wins at the overlap)
    var red = Materials.New("attr_inst_red", new Color(255, 0, 0, 128)).WithBlend(BlendMode.Alpha);
    red.Shading = MaterialShading.Unlit;
    var tinst = new InstancedMeshComponent(Quad(), red, 2);
    tinst.SetMatrixAt(0, Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateTranslation(4.5f, -1.5f, -0.5f));
    tinst.SetMatrixAt(1, Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateTranslation(5.2f, -1.5f, -0.5f));
    var tnode = new SimObject(w.NextId(), "attr_tinst"); tnode.AddComponent(tinst); w.Add(tnode);
    var blue = Materials.New("attr_blue", new Color(0, 0, 255, 128)).WithBlend(BlendMode.Alpha);
    blue.Shading = MaterialShading.Unlit;
    w.Add(Quad(), blue).At(4.8f, -1.5f, 0.5f).Scale(0.5f);

    void Probe(string name, float x, float y)
    {
        var s = w.Camera.WorldToScreen(new Vector3(x, y, 0), 1600, 900, out _);
        Console.WriteLine($"PROBE {name} {s.X:F0} {s.Y:F0}");
    }
    Probe("A_left", -5.3f, 1.5f); Probe("A_right", -3.7f, 1.5f);
    Probe("E_mid", -4.5f, -1.5f);
    Probe("B_bottom", -1.5f, 0.7f); Probe("B_top", -1.5f, 2.3f);
    for (int j = 0; j < 3; j++) for (int i = 0; i < 3; i++) Probe($"C_{i}_{j}", 1.8f + i, 0.6f + j);
    Probe("D0_left", -2.8f, -1.5f); Probe("D0_right", -2.0f, -1.5f);
    Probe("D4_left", 2.0f, -1.5f); Probe("D4_right", 2.8f, -1.5f);
    Probe("F_overlap", 4.8f, -1.5f);
});
