#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Phase B wave 1 resource coverage (tools/check_webgpu.cs, "resources"): one deterministic picture exercising the engine's
// textures, meshes and render targets, rendered on GL and on WebGPU and compared pixel for pixel.
//   dotnet run sketches/webgpu_resources.cs -- [--webgpu] --shot x.png --size 1280x720 --offscreen --nostats --frames 12 --fixed-dt 0.016667
// Panels (left → right, top → bottom):
//   row 1: float RGBA data texture · half-float RG · R8 · RGB float
//          (stored as RGBA) · texture array (3 layers, mips) sampled by layer
//   row 2: sub-rectangle updates after the first frames (Update + UpdateFrom with a row length) · a Snapshot rendered to a
//          texture (render target + readback) · InstancedMeshComponent with per-instance colours and a per-instance attribute ·
//          a mesh with a per-vertex custom attribute · 6 copies of one cube (automatic instancing)
//   row 3: a CPU-animated mesh (UpdateVertexData every frame) · draw range (half a torus knot) · a line grid · alpha-blended
//          textured card over a pattern · an RG8 data texture with a vec2 → colour mapping · sRGB checker with a generated
//          mip chain (minified, tilted)
using System.Numerics;
using BdvEngine;

const float Sx = 2.25f, Sy = 2.2f;
Texture? updated = null;
Mesh? wave = null;
float[]? waveBase = null;
int frame = 0;
byte[] full = new byte[64 * 64 * 4];

Sketch.Run(title: "webgpu resources", setup: w =>
{
    GlslMeshShader.TimeOverride = 0f;
    w.Camera.Perspective(fovDegrees: 40);
    w.Camera.Position = new Vector3(0, 0, 17);
    w.Camera.LookAt(Vector3.Zero);
    w.Environment.Sky = new Vector3(0.05f, 0.06f, 0.08f);
    w.Environment.Ambient = new Vector3(0.6f, 0.6f, 0.6f);
    w.Environment.Shadows.Enabled = false;
    Vector3 At(int col, int row) => new((col - 2.5f) * Sx, (1 - row) * Sy, 0);

    Mesh Quad() => new Mesh(new float[] {
        -0.9f, -0.9f, 0, 0, 0, 1, 0, 1,
         0.9f, -0.9f, 0, 0, 0, 1, 1, 1,
         0.9f,  0.9f, 0, 0, 0, 1, 1, 0,
        -0.9f,  0.9f, 0, 0, 0, 1, 0, 0 }, new ushort[] { 0, 1, 2, 0, 2, 3 });
    var quad = Quad();

    Material Show(string name, Texture t, string expr = "texture(u_tex, v_uv)")
        => Materials.Shader(name, fragment: "uniform sampler2D u_tex;\nvoid main() { vec4 c = " + expr + "; fragColor = vec4(c.rgb, 1.0); }").Set("u_tex", t);

    // ── row 1 ──
    var checker = new byte[256 * 256 * 4];
    for (int y = 0; y < 256; y++) for (int x = 0; x < 256; x++)
    {
        bool a = ((x >> 3) + (y >> 3) & 1) == 0; int o = (y * 256 + x) * 4;
        checker[o] = (byte)(a ? 230 : 40); checker[o + 1] = (byte)(a ? 180 : 60); checker[o + 2] = (byte)(a ? 60 : 200); checker[o + 3] = 255;
    }
    var mipTex = Texture.Create("res_checker", 256, 256, checker, new TextureOptions { Srgb = true, Mipmaps = true, Anisotropy = 1 });
    var mipMat = Materials.New("res_mip", Color.White).WithMaps(map: mipTex); mipMat.Shading = MaterialShading.Unlit;
    w.Add(Primitives.Plane(1).Mesh, mipMat).At(At(5, 2).X, At(5, 2).Y, 0).RotateEuler(1.35f, 0, 0).Scale(1.8f, 1, 3f);

    var f4 = new float[16 * 16 * 4];
    for (int y = 0; y < 16; y++) for (int x = 0; x < 16; x++) { int o = (y * 16 + x) * 4; f4[o] = x / 15f; f4[o + 1] = y / 15f; f4[o + 2] = 0.5f; f4[o + 3] = 1; }
    w.Add(quad, Show("res_f4", Texture.CreateData("res_f4", 16, 16, f4, TextureFormat.RGBA))).At(At(1, 0).X, At(1, 0).Y, 0);

    var h2 = new float[8 * 8 * 2];
    for (int i = 0; i < 64; i++) { h2[i * 2] = (i % 8) / 7f; h2[i * 2 + 1] = 1f - (i / 8) / 7f; }
    w.Add(quad, Show("res_h2", Texture.CreateData("res_h2", 8, 8, h2, TextureFormat.RG, halfFloat: true), "vec4(texture(u_tex, v_uv).rg, 0.2, 1.0)")).At(At(2, 0).X, At(2, 0).Y, 0);

    var r8 = new byte[32 * 32];
    for (int y = 0; y < 32; y++) for (int x = 0; x < 32; x++) r8[y * 32 + x] = (byte)(((x - 16) * (x - 16) + (y - 16) * (y - 16)) < 150 ? 255 : 30);
    w.Add(quad, Show("res_r8", Texture.CreateData("res_r8", 32, 32, r8, TextureFormat.R, new TextureOptions { Smooth = true, Mipmaps = false, Wrap = TextureWrap.Clamp, Anisotropy = 1 }),
        "vec4(texture(u_tex, v_uv).r, 0.3, 0.6, 1.0)")).At(At(3, 0).X, At(3, 0).Y, 0);

    var rgb = new float[4 * 4 * 3];
    for (int i = 0; i < 16; i++) { rgb[i * 3] = (i & 1); rgb[i * 3 + 1] = (i >> 1 & 1); rgb[i * 3 + 2] = (i >> 2 & 1) * 0.8f + 0.1f; }
    w.Add(quad, Show("res_rgb", Texture.CreateData("res_rgb", 4, 4, rgb, TextureFormat.RGB))).At(At(4, 0).X, At(4, 0).Y, 0);

    var arr = Texture.CreateArray("res_array", 32, 32, 3, new TextureOptions { Srgb = false, Mipmaps = true, Wrap = TextureWrap.Repeat, Anisotropy = 1 });
    for (int l = 0; l < 3; l++)
    {
        var px = new byte[32 * 32 * 4];
        for (int i = 0; i < 32 * 32; i++) { bool s = ((i % 32) / 4 + (i / 32) / 4 + l) % 2 == 0; px[i * 4 + l] = (byte)(s ? 255 : 60); px[i * 4 + 3] = 255; }
        arr.SetLayer(l, px, regenerateMipmaps: false);
    }
    arr.GenerateMipmaps();
    var arrMat = Materials.Shader("res_arr", fragment: @"
        uniform sampler2DArray u_layers;
        void main() { float layer = floor(v_uv.x * 3.0); fragColor = vec4(texture(u_layers, vec3(v_uv * 3.0, layer)).rgb, 1.0); }").Set("u_layers", arr);
    w.Add(quad, arrMat).At(At(5, 0).X, At(5, 0).Y, 0);

    // ── row 2 ──
    var blank = new byte[64 * 64 * 4];
    for (int i = 0; i < blank.Length; i += 4) { blank[i] = 20; blank[i + 1] = 20; blank[i + 2] = 90; blank[i + 3] = 255; }
    updated = Texture.Create("res_updated", 64, 64, blank, new TextureOptions { Srgb = true, Mipmaps = false, Smooth = false, Wrap = TextureWrap.Clamp, Anisotropy = 1 });
    var updMat = Materials.New("res_upd", Color.White).WithMaps(map: updated); updMat.Shading = MaterialShading.Unlit;
    w.Add(quad, updMat).At(At(0, 1).X, At(0, 1).Y, 0);

    var sub = new SimObject(w.NextId(), "snap_subject");
    sub.AddComponent(new MeshComponent(Primitives.Torus().Mesh, Materials.New("res_snap", new Color(220, 120, 60)).WithPbr(0.3f, 0.4f)));
    var snapTex = Snapshot.RenderTexture("res_snap_tex", WrapScene(sub), SnapCamera(), SnapEnv(), 96, 96);
    var snapMat = Materials.New("res_snapmat", Color.White).WithMaps(map: snapTex); snapMat.Shading = MaterialShading.Unlit;
    w.Add(quad, snapMat).At(At(1, 1).X, At(1, 1).Y, 0);

    var hook = new SurfaceHook("res_k") { Attributes = "float aK;", Varyings = "float v_k;", Vertex = "v_k = aK;", Fragment = "albedo *= v_k;" };
    var instMat = Materials.New("res_inst", Color.White).WithSurfaceHook(hook);
    var ic = new InstancedMeshComponent(Primitives.Cube().Mesh, instMat, 9);
    var k = ic.SetInstanceAttribute("aK", 1);
    for (int i = 0; i < 9; i++)
    {
        ic.SetMatrixAt(i, Matrix4x4.CreateScale(0.45f) * Matrix4x4.CreateRotationY(0.4f + i * 0.2f) * Matrix4x4.CreateTranslation((i % 3 - 1) * 0.6f, (i / 3 - 1) * 0.6f, 0));
        ic.SetColorAt(i, new Vector3(i % 3 == 0 ? 1 : 0.2f, i % 3 == 1 ? 1 : 0.2f, i % 3 == 2 ? 1 : 0.2f));
        k.Data[i] = 1f - (i / 3) * 0.3f;
    }
    k.MarkDirty();
    var icNode = new SimObject(w.NextId(), "res_ic"); icNode.AddComponent(ic); icNode.Transform.Position = At(2, 1); w.Add(icNode);

    var heatHook = new SurfaceHook("res_heat") { Attributes = "float aHeat;", Varyings = "float v_heat;", Vertex = "v_heat = aHeat;", Fragment = "albedo = vec3(v_heat, 0.2, 1.0 - v_heat);" };
    var heatMat = Materials.New("res_heatmat").WithSurfaceHook(heatHook); heatMat.Shading = MaterialShading.Unlit;
    var hq = Quad(); hq.SetAttribute("aHeat", new float[] { 0, 1, 1, 0 }, 1);
    w.Add(hq, heatMat).At(At(3, 1).X, At(3, 1).Y, 0);

    var lit = Materials.New("res_cubes", new Color(200, 200, 210)).WithPbr(0f, 0.5f);
    for (int i = 0; i < 6; i++) w.Add(Primitives.Cube().Mesh, lit).At(At(4, 1).X - 0.6f + (i % 3) * 0.6f + (i / 3) * 2.25f, At(4, 1).Y - 0.4f + (i / 3) * 0.8f, 0).Scale(0.4f).RotateEuler(0.5f, 0.7f, 0);
    w.AddPointLight(new Vector3(5, 1, 3), new Color(255, 240, 220), 4f, 10f);

    // ── row 3 ──
    wave = Mesh.Plane(1.8f);
    waveBase = wave.VertexData.ToArray();
    var waveMat = Materials.New("res_wave", new Color(120, 200, 140)).WithPbr(0, 0.6f); waveMat.DoubleSided = true;
    w.Add(wave, waveMat).At(At(0, 2).X, At(0, 2).Y, 0).RotateEuler(1.2f, 0, 0);

    var knot = Geometry.TorusKnot(0.55f, 0.16f, 96, 12).BuildMesh();
    knot.SetDrawRange(0, knot.IndexCount / 2);
    w.Add(knot, Materials.New("res_knot", new Color(230, 200, 80)).WithPbr(0.5f, 0.3f)).At(At(1, 2).X, At(1, 2).Y, 0);

    var lines = new List<float>();
    for (int i = 0; i <= 8; i++)
    {
        float t = -0.9f + i * 0.225f;
        lines.AddRange(new[] { t, -0.9f, 0, 0, 0, 1, 0, 0, t, 0.9f, 0, 0, 0, 1, 0, 0 });
        lines.AddRange(new[] { -0.9f, t, 0, 0, 0, 1, 0, 0, 0.9f, t, 0, 0, 0, 1, 0, 0 });
    }
    var grid = new Mesh(lines.ToArray()) { Primitive = Silk.NET.OpenGL.PrimitiveType.Lines };
    var gridMat = Materials.New("res_grid", new Color(250, 250, 250)); gridMat.Shading = MaterialShading.Unlit;
    w.Add(grid, gridMat).At(At(2, 2).X, At(2, 2).Y, 0);

    w.Add(quad, Show("res_under", mipTex, "texture(u_tex, v_uv * 2.0)")).At(At(3, 2).X, At(3, 2).Y, -0.1f);
    var cardPx = new byte[32 * 32 * 4];
    for (int y = 0; y < 32; y++) for (int x = 0; x < 32; x++) { int o = (y * 32 + x) * 4; cardPx[o] = 250; cardPx[o + 1] = 250; cardPx[o + 2] = 250; cardPx[o + 3] = (byte)(x * 8); }
    var card = Materials.New("res_card", Color.White).WithMaps(map: Texture.Create("res_card", 32, 32, cardPx, TextureOptions.Color)).WithBlend(BlendMode.Alpha);
    card.Shading = MaterialShading.Unlit;
    w.Add(quad, card).At(At(3, 2).X, At(3, 2).Y, 0.2f);

    var rg8 = new byte[16 * 16 * 2];
    for (int i = 0; i < 256; i++) { rg8[i * 2] = (byte)((i % 16) * 16); rg8[i * 2 + 1] = (byte)((i / 16) * 16); }
    w.Add(quad, Show("res_rg8", Texture.CreateData("res_rg8", 16, 16, rg8, TextureFormat.RG), "vec4(texture(u_tex, v_uv).rg, 0.5, 1.0)")).At(At(4, 2).X, At(4, 2).Y, 0);
    Console.WriteLine("RESOURCES ready");
}, update: (w, dt) =>
{
    frame++;
    // sub-rectangle updates after the first frames (the texture was already drawn: GL ordering must hold)
    if (frame == 3 && updated != null)
    {
        var region = new byte[24 * 16 * 4];
        for (int i = 0; i < region.Length; i += 4) { region[i] = 240; region[i + 1] = 200; region[i + 2] = 40; region[i + 3] = 255; }
        updated.Update(8, 8, 24, 16, region);
        for (int y = 0; y < 64; y++) for (int x = 0; x < 64; x++) { int o = (y * 64 + x) * 4; full[o] = (byte)(x * 4); full[o + 1] = (byte)(y * 4); full[o + 2] = 128; full[o + 3] = 255; }
        updated.UpdateFrom(36, 30, 20, 26, full, 64);
    }
    if (wave != null && waveBase != null)
    {
        var v = waveBase.ToArray();
        float t = frame * 0.1f;
        for (int i = 0; i < v.Length / Mesh.FloatsPerVertex; i++) v[i * 8 + 1] = 0.25f * MathF.Sin(v[i * 8] * 3f + t);
        wave.UpdateVertexData(v);
    }
});

static Scene WrapScene(SimObject o) { var s = new Scene(); s.AddObject(o); return s; }
static Camera SnapCamera() { var c = new Camera(); c.Perspective(35); c.Position = new Vector3(0, 1.2f, 3.2f); c.Target = Vector3.Zero; return c; }
static WorldEnvironment SnapEnv()
{
    var e = new WorldEnvironment { Sky = new Vector3(0.2f, 0.25f, 0.35f), Ambient = new Vector3(0.3f, 0.3f, 0.35f) };
    e.Shadows.Enabled = false;
    return e;
}
