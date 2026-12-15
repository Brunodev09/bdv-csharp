#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-glue2] GPU resources released from worker threads (tools/check_gcstress.cs "meshes disposed from worker threads
// while frames render"): every frame three meshes are made on the main thread, drawn, and disposed from the thread pool while
// the next frames render — what a streamed cache does when it rebuilds an entry in its Prepare (MALLEUS's village renderer:
// on GL that glDelete* off the context's thread segfaulted the process, REQUESTS #84; on WebGPU it corrupted the RHI's name
// tables while the main thread drew). On both backends the deletes wait for the context's thread
// (GfxContext.DrainDeferredDeletes).
//
//   dotnet run sketches/workerdispose_gate.cs -- --shot out.png --size 640x360 --frames 120 [--gl]
//
// Prints "[workerdispose] made=N disposed=N pending=P" at the last frame (pending: GPU objects still waiting to be deleted).
using BdvEngine;
using System.Numerics;

int frame = 0, made = 0, disposed = 0;
int frames = int.TryParse(Arg("--frames"), out var fr) ? fr : 30;
var live = new List<(SimObject Obj, Mesh Mesh)>();
var tasks = new List<Task>();
Material? mat = null;

Sketch.Run(setup: w =>
{
    var env = w.Environment;
    env.Ambient = new Vector3(0.4f); env.Sky = new Vector3(0.05f, 0.06f, 0.08f); env.Fog.Enabled = false;
    w.Camera.Perspective(50, 0.1f, 200f);
    w.Camera.Position = new Vector3(0, 3, 8); w.Camera.LookAt(Vector3.Zero);
    mat = Materials.New("wd_mat", new Color(200, 120, 80));
}, update: (w, dt) =>
{
    frame++;
    // three new meshes a frame, each drawn for two frames, then released on a worker (the last frames only drain)
    if (frame < frames - 4) for (int i = 0; i < 3; i++)
    {
        var m = Geometry.Box(0.5f + i * 0.1f, 0.5f, 0.5f).Translate(i - 1, 0, 0).ToMesh();
        var o = new SimObject(w.NextId(), "wd" + made); o.AddComponent(new MeshComponent(m, mat!)); w.Add(o);
        live.Add((o, m)); made++;
    }
    while (frame < frames - 4 && live.Count > 6)
    {
        var (o, m) = live[0]; live.RemoveAt(0);
        o.Parent?.RemoveChild(o);
        tasks.Add(Task.Run(() => { m.Dispose(); Interlocked.Increment(ref disposed); }));
    }
    if (frame == frames - 3) Task.WaitAll(tasks.ToArray());   // every release done; the next frame's start drains them (GL)
    if (frame == frames - 1)
    {
        Console.WriteLine($"[workerdispose] made={made} disposed={disposed} pending={Gfx.Ctx.DeferredDeletes} gl={!Gfx.IsRhi}");
    }
});

static string? Arg(string name) { var a = Environment.GetCommandLineArgs(); int i = Array.IndexOf(a, name); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }
