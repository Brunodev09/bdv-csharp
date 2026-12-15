#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-lead 2026-11-28] Quit with streamed uploads still queued (tools/check_quit.cs). Frame 3 queues 200 CPU-built meshes
// on GpuUploads under a one-item budget, frame 5 asks Engine.Quit(): _window.Close() raises Closing synchronously (the GPU
// device is disposed inside it), and before the fix OnUpdate's finally still ran GpuUploads.Pump() → wgpuDeviceCreateBuffer on
// the released device → wgpu-native's "invalid device" panic aborted the process (WYRDMARK crash reports after --bench / quit).
//   dotnet run sketches/quit_pending_test.cs -- --size 320x200 --nostats [--gl|--webgpu]
using System.Numerics;
using BdvEngine;

const int N = 200, Seg = 16;
int frame = 0;
bool quitting = false, madeLate = false; int endsAfterQuit = 0;
var mats = new Material[2];

static (float[] V, ushort[] I) Tile(int t)
{
    int n = Seg + 1;
    var v = new float[n * n * 8];
    for (int j = 0; j < n; j++)
        for (int i = 0; i < n; i++)
        {
            int o = (j * n + i) * 8;
            v[o] = (t % 20) * 4 + i * 4f / Seg; v[o + 1] = MathF.Sin(i + t) * 0.2f; v[o + 2] = (t / 20) * 4 + j * 4f / Seg;
            v[o + 4] = 1; v[o + 6] = i / (float)Seg; v[o + 7] = j / (float)Seg;
        }
    var idx = new ushort[Seg * Seg * 6]; int k = 0;
    for (int j = 0; j < Seg; j++)
        for (int i = 0; i < Seg; i++)
        {
            ushort a = (ushort)(j * n + i), b = (ushort)(a + 1), c = (ushort)(a + n), d = (ushort)(c + 1);
            idx[k++] = a; idx[k++] = c; idx[k++] = b; idx[k++] = b; idx[k++] = c; idx[k++] = d;
        }
    return (v, idx);
}

Sketch.Run(setup: w =>
{
    w.Camera.Perspective(fovDegrees: 50f, near: 0.5f, far: 400f);
    w.Camera.Position = new Vector3(40, 60, 80);
    w.Camera.LookAt(new Vector3(40, 0, 20));
    w.Add(new DirectionalLight(new Vector3(-0.4f, -1f, -0.3f)));
    mats[0] = Materials.New(color: new Color(150, 175, 125)); mats[1] = Materials.New(color: new Color(128, 128, 150));
    GpuUploads.BudgetMs = 0.0001; GpuUploads.BudgetBytes = 1;   // one item per frame: the rest stays queued
    // what WYRDMARK's view modules do in EngineFrame.End (vfx, flora, places, fauna …): GPU work after the game's tick. On the quit
    // frame Close() has already disposed the device, so before the fix this buffer reached wgpu with a released device.
    Engine.FrameEnd += () =>
    {
        if (!quitting || madeLate) return;
        if (++endsAfterQuit < 2) return;   // Quit() only asks: the window closes at the START of the next frame's update
        madeLate = true;
        Console.WriteLine("[quit-pending] frame-end GPU buffer on the quit frame");
        Gfx.Rhi?.Device.CreateBuffer(new BdvEngine.Rhi.BufferDesc(4096, BdvEngine.Rhi.BufferUsage.Vertex | BdvEngine.Rhi.BufferUsage.CopyDst, "quit-test"));
    };
},
update: (w, dt) =>
{
    frame++;
    if (frame == 3)
    {
        // built on a worker like the streamers do (the CPU-only Mesh constructor), then queued on the main thread
        var meshes = new Mesh[N];
        Parallel.For(0, N, t => { var (v, i) = Tile(t); meshes[t] = new Mesh(v, i); });
        for (int t = 0; t < N; t++)
        {
            var node = new SimObject(w.NextId(), $"tile{t}");
            node.AddComponent(new MeshComponent(meshes[t], mats[t % 2]));
            w.Add(node);
            GpuUploads.Mesh(meshes[t]);
        }
        Console.WriteLine($"[quit-pending] queued {GpuUploads.Queued} uploads");
    }
    if (frame == 5)
    {
        Console.WriteLine($"[quit-pending] quitting with {GpuUploads.Queued} uploads still queued");
        Engine.Quit(); quitting = true;
    }
});
Console.WriteLine("[quit-pending] clean exit");
