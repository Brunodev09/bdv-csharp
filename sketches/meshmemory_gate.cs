#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-perf] The scene of tools/check_meshmemory.cs: Mesh.GpuFormat (compact vertex layouts) and Mesh.CpuCopy (the CPU
// copy released after the upload, read back from the GPU on demand) — lit, coloured, tiled-uv and skinned-layout meshes.
//
//   dotnet run sketches/meshmemory_gate.cs -- --shot out.png --size 640x360 --format float32|compact|compact8 --cpu keep|release [--gl]
//
// Prints at frame 6: "[meshgate] …" (MeshMemory counters, which meshes are released, compact strides) and at frame 8 the
// readback check "[meshgate] readback maxPos= maxNrm= maxUv= maxCol= idx=" (the released copies read back from the GPU vs
// the original arrays), then "[meshgate] update ok=" (UpdateVertexData on a released compact mesh) — the shot is taken
// after it (frame 12): it shows the updated mesh.
using BdvEngine;
using System.Numerics;

string fmt = Arg("--format", "float32"), cpu = Arg("--cpu", "keep");
Mesh.DefaultGpuFormat = fmt switch { "compact" => MeshGpuFormat.Compact, "compact8" => MeshGpuFormat.Compact8, _ => MeshGpuFormat.Float32 };
Mesh.DefaultCpuCopy = cpu == "release" ? MeshCpuCopy.Release : MeshCpuCopy.Keep;

var meshes = new List<(string name, Mesh mesh, float[] v, uint[] idx)>();
Mesh? waving = null; float[]? waveV = null;
int frame = 0;

Sketch.Run(setup: w =>
{
    var env = w.Environment;
    env.Ambient = new Vector3(0.3f); env.Sky = new Vector3(0.05f, 0.06f, 0.08f); env.Fog.Enabled = false;
    env.Sun = new DirectionalLight(-new Vector3(0.45f, 0.8f, 0.35f), new Vector3(1.1f));
    env.Shadows.Enabled = true; env.Shadows.Resolution = 1024; env.Shadows.MaxDistance = 40;
    w.Camera.Perspective(50, 0.1f, 200f);
    w.Camera.Position = new Vector3(0, 4.5f, 9); w.Camera.LookAt(new Vector3(0, 0.8f, 0));
    var ground = Materials.New("mm_ground", new Color(140, 140, 140)); ground.Roughness = 1;
    w.Add(Primitives.Plane(30)).Material(ground);

    void Add(string name, Mesh m, float[] v, uint[] idx, Vector3 at, Color c)
    {
        var mat = Materials.New("mm_" + name, c); mat.Roughness = 0.45f; mat.Metallic = 0.1f; mat.CastShadows = true;
        var n = new SimObject(w.NextId(), name); n.AddComponent(new MeshComponent(m, mat)); n.Transform.Position = at; w.Add(n);
        meshes.Add((name, m, v, idx));
    }
    // 1. a smooth sphere: normals (snorm16 / snorm8), uvs inside [0, 1] (unorm16)
    { var (v, i) = Sphere(48, 32, colors: false, uvScale: 1, colorRange: 0); Add("sphere", new Mesh(v, i), v, i, new Vector3(-3.2f, 1.1f, 0), new Color(200, 180, 160)); }
    // 2. tiled uvs (up to 6: half floats or float32) with colours in [0, 2] and an alpha above 1 (village-style packed data: float16 / float32)
    { var (v, i) = Sphere(40, 28, colors: true, uvScale: 6, colorRange: 2); Add("tinted", new Mesh(v, i, colors: true), v, i, new Vector3(0, 1.1f, 0), new Color(200, 200, 200)); }
    // 3. colours that are exact bytes (unorm8)
    { var (v, i) = Sphere(36, 24, colors: true, uvScale: 1, colorRange: -1); Add("bytes", new Mesh(v, i, colors: true), v, i, new Vector3(3.2f, 1.1f, 0), new Color(220, 220, 220)); }
    // 4. a mesh updated after its upload (goes back to float32 + a kept copy): a wavy plane
    {
        var (v, i) = Grid(40, 40, 2.4f);
        waveV = v;
        waving = new Mesh((float[])v.Clone(), i);
        Add("wave", waving, v, i, new Vector3(0, 0.05f, 2.6f), new Color(90, 150, 220));
    }
}, update: (w, dt) =>
{
    frame++;
    if (frame == 6)
    {
        foreach (var (name, m, _, _) in meshes)
            Console.WriteLine($"[meshgate] mesh {name} verts={m.VertexCount} gpuBytes={m.GpuVertexBytes} stride={(m.VertexCount > 0 ? m.GpuVertexBytes / m.VertexCount : 0)} released={m.CpuReleased}");
        Console.WriteLine($"[meshgate] memory cpu={MeshMemory.CpuBytes} gpu={MeshMemory.GpuBytes} saved={MeshMemory.GpuSavedBytes} released={MeshMemory.Released} compact={MeshMemory.Compact}");
    }
    if (frame == 8)
    {
        double mp = 0, mn = 0, mu = 0, mc = 0; bool idxOk = true;
        foreach (var (name, m, v, idx) in meshes)
        {
            if (name == "wave") continue;
            var r = m.VertexData; int st = m.Stride;
            for (int k = 0; k < m.VertexCount; k++)
            {
                int o = k * st;
                for (int c = 0; c < 3; c++) mp = Math.Max(mp, Math.Abs(r[o + c] - v[o + c]));
                for (int c = 3; c < 6; c++) mn = Math.Max(mn, Math.Abs(r[o + c] - v[o + c]));
                for (int c = 6; c < 8; c++) mu = Math.Max(mu, Math.Abs(r[o + c] - v[o + c]) / Math.Max(1, Math.Abs(v[o + c])));
                if (m.HasColors) for (int c = st - 4; c < st; c++) mc = Math.Max(mc, Math.Abs(r[o + c] - v[o + c]) / Math.Max(1, Math.Abs(v[o + c])));
            }
            var i16 = m.Indices16; var i32 = m.Indices32;
            for (int k = 0; k < idx.Length; k++) if ((i32.Length > 0 ? i32[k] : i16[k]) != idx[k]) { idxOk = false; break; }
        }
        Console.WriteLine($"[meshgate] readback maxPos={mp:G4} maxNrm={mn:G4} maxUv={mu:G4} maxCol={mc:G4} idx={(idxOk ? 1 : 0)} readbacks={MeshMemory.Readbacks}");
        // update the released / compact mesh: a wave (UpdateVertexData keeps a copy and float32 from now on)
        var nv = (float[])waveV!.Clone();
        for (int k = 0; k < nv.Length / 8; k++) nv[k * 8 + 1] = 0.35f * MathF.Sin(nv[k * 8] * 2.4f) * MathF.Cos(nv[k * 8 + 2] * 2.4f);
        waving!.UpdateVertexData(nv);
        var back = waving.VertexData;
        double e = 0; for (int k = 0; k < nv.Length; k++) e = Math.Max(e, Math.Abs(back[k] - nv[k]));
        Console.WriteLine($"[meshgate] update ok={(e < 1e-6 ? 1 : 0)} err={e:G3} released={waving.CpuReleased} gpuBytes={waving.GpuVertexBytes}");
    }
});

static (float[] v, uint[] i) Sphere(int seg, int rings, bool colors, float uvScale, float colorRange)
{
    int st = colors ? 12 : 8;
    var v = new List<float>(); var idx = new List<uint>();
    for (int r = 0; r <= rings; r++)
    {
        float phi = r / (float)rings * MathF.PI, sp = MathF.Sin(phi), cp = MathF.Cos(phi);
        for (int s = 0; s <= seg; s++)
        {
            float th = s / (float)seg * MathF.Tau, x = MathF.Cos(th) * sp, y = cp, z = MathF.Sin(th) * sp;
            v.Add(x); v.Add(y); v.Add(z); v.Add(x); v.Add(y); v.Add(z);
            v.Add(s / (float)seg * uvScale); v.Add(r / (float)rings * uvScale);
            if (colors)
            {
                if (colorRange < 0) { v.Add(((s * 37) % 256) / 255f); v.Add(((r * 53) % 256) / 255f); v.Add(((s + r) * 11 % 256) / 255f); v.Add(1); }
                else { v.Add(0.5f + 0.5f * colorRange * (0.5f + 0.5f * MathF.Sin(th * 3))); v.Add(0.6f + 0.4f * (y * 0.5f + 0.5f) * colorRange * 0.5f); v.Add(0.8f); v.Add(1 + r % 7 * 2 + 0.37f); }
            }
        }
    }
    for (int r = 0; r < rings; r++) for (int s = 0; s < seg; s++)
        {
            uint a = (uint)(r * (seg + 1) + s), b = a + (uint)seg + 1;
            idx.Add(a); idx.Add(a + 1); idx.Add(b); idx.Add(a + 1); idx.Add(b + 1); idx.Add(b);
        }
    _ = st;
    return (v.ToArray(), idx.ToArray());
}

static (float[] v, uint[] i) Grid(int nx, int nz, float size)
{
    var v = new List<float>(); var idx = new List<uint>();
    for (int j = 0; j <= nz; j++) for (int i = 0; i <= nx; i++)
        { float x = (i / (float)nx - 0.5f) * size * 2, z = (j / (float)nz - 0.5f) * size; v.Add(x); v.Add(0); v.Add(z); v.Add(0); v.Add(1); v.Add(0); v.Add(i / (float)nx); v.Add(j / (float)nz); }
    for (int j = 0; j < nz; j++) for (int i = 0; i < nx; i++)
        { uint a = (uint)(j * (nx + 1) + i), b = a + (uint)nx + 1; idx.Add(a); idx.Add(b); idx.Add(a + 1); idx.Add(a + 1); idx.Add(b); idx.Add(b + 1); }
    return (v.ToArray(), idx.ToArray());
}

string Arg(string name, string def) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : def; }
