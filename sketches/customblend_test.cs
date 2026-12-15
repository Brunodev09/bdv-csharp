#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-fp-look] Material.CustomBlend on every backend (tools/check_customblend.cs): three.js Subtractive / Multiply /
// Custom blending (Subtract, ReverseSubtract, Min, Max, premultiplied) — unlit quads over a flat mid-grey card, as plain
// meshes and as one transparent InstancedMeshComponent. Each tile is one blend; the gate reads its centre pixel.
//   dotnet run sketches/customblend_test.cs -- --shot /tmp/b.png --size 800x400 --frames 6 [--gl | --webgpu]
using BdvEngine;
using System.Numerics;

// src colour / alpha and the blend of each tile (row 0: meshes, row 1: the same blends on one instanced component)
var src = new Vector3(0.8f, 0.4f, 0.2f); const float A = 0.5f;
var modes = new (string name, BlendMode mode, BlendState? cb)[]
{
    ("alpha", BlendMode.Alpha, null),
    ("additive", BlendMode.Additive, null),
    ("subtractive", BlendMode.Alpha, new BlendState(BlendFactor.Zero, BlendFactor.OneMinusSrcColor, BlendFactor.Zero, BlendFactor.One)),
    ("multiply", BlendMode.Alpha, new BlendState(BlendFactor.Zero, BlendFactor.SrcColor, BlendFactor.Zero, BlendFactor.SrcAlpha)),
    ("revsub", BlendMode.Alpha, new BlendState(BlendFactor.One, BlendFactor.One, BlendEquation.ReverseSubtract)),
    ("sub", BlendMode.Alpha, new BlendState(BlendFactor.One, BlendFactor.One, BlendEquation.Subtract)),
    // three's MinEquation / MaxEquation keep the material's blendSrc / blendDst (GL ignores them for min / max)
    ("min", BlendMode.Alpha, new BlendState(BlendFactor.SrcAlpha, BlendFactor.OneMinusSrcAlpha, BlendEquation.Min)),
    ("max", BlendMode.Alpha, new BlendState(BlendFactor.SrcAlpha, BlendFactor.OneMinusSrcAlpha, BlendEquation.Max)),
    ("premul", BlendMode.Alpha, new BlendState(BlendFactor.One, BlendFactor.OneMinusSrcAlpha)),
};

Sketch.Run(setup: w =>
{
    var cam = w.Camera;
    cam.Perspective(fovDegrees: 40, near: 0.1f, far: 100f);
    cam.Position = new Vector3(0, 0, 12); cam.Target = Vector3.Zero;
    w.Environment.Ambient = Vector3.One;
    var card = Materials.New("cb.card").WithColor(new Vector3(0.5f, 0.5f, 0.5f)).AsUnlit();
    w.Add(Geometry.Box(40, 20, 0.05f).ToMesh(), card).At(0, 0, -1);
    int n = modes.Length;
    float x0 = -(n - 1) * 0.75f;
    var quad = Geometry.Box(1.2f, 1.2f, 0.01f).ToMesh();
    for (int i = 0; i < n; i++)
    {
        var (name, mode, cb) = modes[i];
        var m = Materials.New("cb." + name).WithColor(src, A).WithBlend(mode).AsUnlit();
        m.CustomBlend = cb; m.DepthWrite = false;
        w.Add(quad, m).At(x0 + i * 1.5f, 1, 0);
        // the same blend on a transparent instanced component (its own draw path)
        var mi = Materials.New("cbi." + name).WithColor(src, A).WithBlend(mode).AsUnlit();
        mi.CustomBlend = cb; mi.DepthWrite = false;
        var node = new SimObject(w.NextId(), "cbi." + name);
        var imc = new InstancedMeshComponent(quad, mi, 1) { Count = 1 };
        imc.SetMatrixAt(0, Matrix4x4.CreateTranslation(x0 + i * 1.5f, -1, 0));
        node.AddComponent(imc);
        w.Scene.AddObject(node);
    }
    Console.WriteLine($"[customblend] tiles {string.Join(',', modes.Select(m => m.name))}");
});
