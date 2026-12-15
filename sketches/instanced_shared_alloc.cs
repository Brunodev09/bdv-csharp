#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-roads] One mesh drawn by many InstancedMeshComponents (a game's stream cells sharing one grass-tuft or fence
// model): the mesh's vertex array is re-pointed at each component's instance stream on every draw. Prints the main thread's
// allocations per frame over frames 60..110 (tools/check_instanced_alloc.cs compares --shared with --own, every component
// with its own copy of the mesh). WebGPU used to rebuild the vertex layout on every re-point: ~1 KB per draw and pass.
//   dotnet run sketches/instanced_shared_alloc.cs -- --shot /tmp/isa.png --frames 120 [--own]
using BdvEngine;
using System.Numerics;

bool own = Environment.GetCommandLineArgs().Contains("--own");
long a0 = 0; int frame = 0;
Sketch.Run(setup: w =>
{
    w.Camera.Perspective(fovDegrees: 50);
    w.Camera.Position = new Vector3(0, 7, 16);
    w.Camera.LookAt(Vector3.Zero);
    var shared = Mesh.Cube();
    var mat = Materials.New("isa_mat", new Color(180, 160, 120));   // opaque, casts shadows: colour + depth passes
    w.Add(Mesh.Cube(), Materials.New("isa_ground", new Color(90, 90, 90))).At(0, -0.7f, 0).Scale(24, 0.2f, 24);
    for (int c = 0; c < 12; c++)
    {
        var im = new InstancedMeshComponent(own ? Mesh.Cube() : shared, mat, 16);
        for (int i = 0; i < 16; i++) im.SetMatrixAt(i, Matrix4x4.CreateScale(0.35f) * Matrix4x4.CreateTranslation(-7.7f + c * 1.4f, 0, -4 + i * 0.55f));
        im.Count = 16;
        var node = new SimObject(w.NextId(), "isa_cell" + c);
        node.AddComponent(im);
        w.Add(node);
    }
}, update: (w, dt) =>
{
    frame++;
    if (frame == 60) a0 = GC.GetAllocatedBytesForCurrentThread();
    if (frame == 110) Console.WriteLine($"[alloc] {(own ? "own" : "shared")} bytesPerFrame={(GC.GetAllocatedBytesForCurrentThread() - a0) / 50.0:F1}");
});
