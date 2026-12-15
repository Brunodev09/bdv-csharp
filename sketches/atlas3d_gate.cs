#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-perf2] The scene of tools/check_atlas3d.cs: MaterialAtlas (the engine's 3D texture atlas / texture arrays).
// 64 boxes, each with its own procedural 128² texture (+ a normal map), seen from the front-top:
//   --mode own      one material per box (its own texture + normal map)          — the reference
//   --mode packed   ONE MaterialAtlas material, packed page, per-vertex region
//   --mode array    ONE MaterialAtlas material, texture arrays, per-vertex layer
//   --mode inst     ONE material + ONE InstancedMeshComponent of 64 boxes, per-instance region (packed)
//   [--merge]       static merging on (one material → the 64 boxes merge into a few draws)
//
//   dotnet run sketches/atlas3d_gate.cs -- --shot out.png --size 960x540 --frames 60 --fixed-dt 0.016667 --mode packed
using BdvEngine;
using System.Numerics;

string mode = Arg("--mode", "own");
bool merge = args.Contains("--merge");

Sketch.Run(setup: w =>
{
    var env = w.Environment;
    env.Ambient = new Vector3(0.35f); env.Sky = new Vector3(0.4f, 0.5f, 0.6f); env.Fog.Enabled = false;
    env.Sun = new DirectionalLight(-new Vector3(0.3f, 0.8f, 0.5f), new Vector3(1.2f));
    env.Shadows.Enabled = false;
    env.StaticMerge.Enabled = merge;
    w.Camera.Perspective(50, 0.1f, 200f);
    w.Camera.Position = new Vector3(0, 11, 15); w.Camera.LookAt(new Vector3(0, 0, 0));
    var ground = Materials.New("at_ground", new Color(90, 90, 90));
    w.Add(Primitives.Plane(60)).Material(ground);
    var box = Geometry.Box(1.4f, 1.4f, 1.4f).Translate(0, 0.7f, 0).ToMesh();
    const int N = 64, S = 128;
    var imgs = new AtlasImage[N]; var nrms = new AtlasImage[N];
    for (int k = 0; k < N; k++)
    {
        var px = new byte[S * S * 4]; var nx = new byte[S * S * 4];
        int r0 = 60 + (k * 37) % 190, g0 = 60 + (k * 71) % 190, b0 = 60 + (k * 113) % 190;
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                bool c = ((x / (8 + k % 5)) + (y / (8 + k % 7))) % 2 == 0;
                int i = (y * S + x) * 4;
                px[i] = (byte)(c ? r0 : 255 - r0); px[i + 1] = (byte)(c ? g0 : 255 - g0); px[i + 2] = (byte)(c ? b0 : 255 - b0); px[i + 3] = 255;
                float a = MathF.Sin((x + k) * 0.3f) * 0.35f;   // ridges along x
                nx[i] = (byte)(128 + 127 * a); nx[i + 1] = 128; nx[i + 2] = (byte)(128 + 127 * MathF.Sqrt(1 - a * a)); nx[i + 3] = 255;
            }
        imgs[k] = new AtlasImage(px, S, S); nrms[k] = new AtlasImage(nx, S, S);
    }
    Vector3 At(int k) => new(-7f + (k % 8) * 2f, 0, -7f + (k / 8) * 2f);
    if (mode == "own")
    {
        for (int k = 0; k < N; k++)
        {
            var tex = Texture.CreateData($"at_own{k}", S, S, imgs[k].Rgba, TextureFormat.RGBA, new TextureOptions { Srgb = true, Mipmaps = true, Anisotropy = 1 }, register: false);
            var nt = Texture.CreateData($"at_ownn{k}", S, S, nrms[k].Rgba, TextureFormat.RGBA, new TextureOptions { Srgb = false, Mipmaps = true, Anisotropy = 1 }, register: false);
            var m = Materials.New($"at_own{k}", new Color(255, 255, 255)).WithPbr(0, 0.7f).WithMaps(tex, nt);
            w.Add(box, m).At(At(k));
        }
        return;
    }
    var atlas = new MaterialAtlas("at", mode == "array" ? MaterialAtlasKind.Array : MaterialAtlasKind.Packed, maps: 2, size: mode == "array" ? S : 2048) { Anisotropy = 1 };   // (as the own textures)
    var h = new int[N];
    for (int k = 0; k < N; k++) h[k] = atlas.Add(imgs[k], nrms[k]);
    var mat = atlas.CreateMaterial("at_one");
    mat.Roughness = 0.7f; mat.Metallic = 0;
    if (mode == "inst")
    {
        var c = new InstancedMeshComponent(box, mat, N) { Count = N };
        for (int k = 0; k < N; k++) { c.SetMatrixAt(k, Matrix4x4.CreateTranslation(At(k))); atlas.SetInstance(c, k, h[k]); }
        var n = new SimObject(w.NextId(), "at_inst"); n.AddComponent(c); w.Add(n);
        return;
    }
    for (int k = 0; k < N; k++) w.Add(atlas.Bind(box, h[k]), mat).At(At(k));
});

string Arg(string name, string def) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : def; }
