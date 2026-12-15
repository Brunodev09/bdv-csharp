#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Hookless reference scene for tools/check_shaderhooks.cs. Uses ONLY the pre-hook material API, so the
// same file renders on the engine before and after the surface-hook / custom-shader-variant work; the
// gate diffs today's frame against tools/baselines/shaderhook_hookless*.png captured on the old engine.
//
// Covers every built-in path a hook touches: Unlit / Lit / PBR, static + instanced + skinned, cutout,
// alpha, flat shading, sun shadows, a GLSL custom shader drawn 5x (instances now) and one with an
// identity vertex stage (casts through its own vertex stage now).
//
//   dotnet run sketches/shaderhook_baseline.cs -- --shot /tmp/b.png --size 960x540 --frames 5 --nostats [--post]
using BdvEngine;
using System.Numerics;

bool Flag(string f) => Environment.GetCommandLineArgs().Contains(f);

Sketch.Run(title: "shaderhook baseline", setup: w =>
{
    bool post = Flag("--post");
    w.Camera.Perspective(fovDegrees: 55);
    w.Camera.Position = new Vector3(0f, 4.2f, 8.5f);
    w.Camera.LookAt(new Vector3(0, 0.8f, 0));
    var env = w.Environment;
    env.Sky = new Vector3(0.45f, 0.55f, 0.7f);
    env.Ambient = new Vector3(0.25f, 0.27f, 0.32f);
    env.AmbientGround = new Vector3(0.08f, 0.07f, 0.05f);
    env.Sun.Direction = Vector3.Normalize(new Vector3(-0.5f, -1f, -0.35f));
    env.Sun.Color = new Vector3(1.6f, 1.5f, 1.35f);
    env.Shadows.Enabled = true;
    env.Shadows.Distance = 9f;
    env.Shadows.Strength = 0.8f;
    if (post)
    {
        env.PostFx.Enabled = true;
        env.PostFx.Tonemap = TonemapMode.Neutral;
        env.PostFx.Bloom.Threshold = 1.1f;
        env.ToonBands = 3;
        env.AmbientCube = new AmbientCube(posX: new(0.05f), negX: new(0.03f), posY: new(0.08f), negY: new(0.02f), posZ: new(0.07f), negZ: new(0.03f));
        env.Reflections.Intensity = 0.6f;
        env.Reflections.Dielectric = 0.3f;
    }

    w.Add(Primitives.Plane(30).Mesh, Materials.New("hb_ground", new Color(150, 128, 92)).WithPbr(0, 0.9f));
    w.AddPointLight(new Vector3(2.5f, 1.6f, 1.5f), new Color(255, 170, 90), 6f, 6f, LightFalloff.Physical);

    // Row 1: the three shading families + flat shading.
    w.Add(Primitives.Cube().Mesh, Materials.New("hb_lit", new Color(70, 140, 210)).WithPbr(0, 0.5f).Also(m => m.Shading = MaterialShading.Lit))
        .At(-3.2f, 0.5f, -1.5f);
    w.Add(Primitives.Sphere(32, 20).Mesh, Materials.New("hb_metal", new Color(220, 190, 120)).WithPbr(0.85f, 0.3f)).At(-1.6f, 0.6f, -1.5f).Scale(1.2f);
    w.Add(Primitives.Cube().Mesh, Materials.New("hb_unlit", new Color(240, 80, 120)).AsUnlit().WithEmissive(new Vector3(0.3f, 0.1f, 0.05f))).At(0f, 0.45f, -1.5f).Scale(0.9f);
    w.Add(Primitives.Icosphere(0.5f, 1).Mesh, Materials.New("hb_flat", new Color(120, 200, 110)).WithPbr(0, 0.7f).Flat()).At(1.6f, 0.55f, -1.5f);

    // Six instanced crates (shared mesh + material).
    var crate = Materials.New("hb_crate", new Color(160, 110, 70)).WithPbr(0, 0.8f);
    for (int i = 0; i < 6; i++) w.Add(Primitives.Cube().Mesh, crate).At(-3f + i * 0.75f, 0.25f, 1.6f).Scale(0.5f).RotateEuler(0, i * 0.3f, 0);

    // Cutout card with holes (leaf-like) and an alpha pane. Primitives.Plane already has both faces, so the
    // card stays single-sided (a double-sided plane would fill each face's holes with the other face).
    const int N = 64;
    var px = new byte[N * N * 4];
    for (int y = 0; y < N; y++) for (int x = 0; x < N; x++)
    {
        int o = (y * N + x) * 4;
        bool hole = ((x / 8) + (y / 8)) % 2 == 0 && x > 6 && x < 58 && y > 6 && y < 58;
        px[o] = 120; px[o + 1] = 190; px[o + 2] = 90; px[o + 3] = (byte)(hole ? 0 : 255);
    }
    var cut = new Material("hb_cutout", "", Color.White) { Blend = BlendMode.Cutout, AlphaCutoff = 0.5f, Shading = MaterialShading.Pbr, Roughness = 0.8f };
    cut.SetDiffuseTexture(Texture.Create("hb_cut_tex", N, N, px, TextureOptions.Pixel));
    MaterialManager.Register(cut);
    w.Add(Primitives.Plane(1).Mesh, cut).At(3.2f, 1.0f, -1.2f).RotateEuler(1.5708f, 0.4f, 0).Scale(1.6f);
    w.Add(Primitives.Cube().Mesh, Materials.New("hb_glass", new Color(150, 200, 255, 110)).WithPbr(0, 0.1f)).At(3.0f, 0.6f, 1.4f).Scale(1.2f, 1.2f, 0.08f);

    // Skinned column bent by its second joint.
    var node = new SimObject(w.NextId(), "hb_column");
    node.Transform.Position = new Vector3(-0.6f, 0, 0.2f);
    var j0 = new SimObject(w.NextId(), "j0"); var j1 = new SimObject(w.NextId(), "j1");
    j1.Transform.Position = new Vector3(0, 1f, 0);
    node.AddChild(j0); j0.AddChild(j1);
    w.Add(node);
    var skin = Skin.Bind(node, j0, j1);
    var colMat = Materials.New("hb_skinmat", new Color(200, 200, 205)).WithPbr(0.1f, 0.45f);
    node.AddComponent(new SkinnedMeshComponent(SkinnedColumn(), colMat.Name, skin));
    j1.Transform.Orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.6f);
    j1.Transform.UseOrientation = true;

    // GLSL custom shader drawn 5x on one shared mesh: instances after the variant work.
    var glsl = Materials.Shader("hb_glsl", fragment: @"
        void main() {
            vec3 N = normalize(v_normal);
            vec3 c = vec3(0.2, 0.25, 0.3);
            for (int i = 0; i < u_lightCount; i++) { vec3 L; vec3 r = lightAt(i, v_worldPos, L); c += r * max(dot(N, L), 0.0) * vec3(0.5, 0.45, 0.9); }
            fragColor = finalColor(c, 1.0);
        }");
    for (int i = 0; i < 5; i++) w.Add(Primitives.Sphere(16, 12).Mesh, glsl).At(-2.4f + i * 0.6f, 0.2f, 3.0f).Scale(0.4f);

    // GLSL custom shader WITH a vertex stage (identity): casts through its own vertex stage after the work.
    var glslV = Materials.Shader("hb_glsl_v", vertex: "void main() { standardVertex(); }", fragment: @"
        void main() { fragColor = finalColor(vec3(0.9, 0.7, 0.2) * (0.4 + 0.6 * max(normalize(v_normal).y, 0.0)), 1.0); }");
    w.Add(Primitives.Cube().Mesh, glslV).At(1.4f, 0.7f, 0.6f).Scale(0.3f, 1.4f, 0.3f);

    Console.WriteLine("SHADERHOOK_BASELINE ready");
});

static Mesh SkinnedColumn()
{
    var g = Geometry.Box(0.35f, 2f, 0.35f, 1, 10, 1).Translate(0, 1f, 0);
    var src = g.ToMesh();
    var v = src.VertexData;
    int n = src.VertexCount;
    var outV = new float[n * Mesh.SkinnedFloatsPerVertex];
    for (int i = 0; i < n; i++)
    {
        for (int k = 0; k < 8; k++) outV[i * 16 + k] = v[i * src.Stride + k];
        float y = v[i * src.Stride + 1];
        float w1 = Math.Clamp((y - 0.7f) / 0.6f, 0f, 1f);
        outV[i * 16 + 8] = 0; outV[i * 16 + 9] = 1; outV[i * 16 + 10] = 0; outV[i * 16 + 11] = 0;
        outV[i * 16 + 12] = 1 - w1; outV[i * 16 + 13] = w1; outV[i * 16 + 14] = 0; outV[i * 16 + 15] = 0;
    }
    return src.Indices32.Length > 0 ? new Mesh(outV, src.Indices32.ToArray(), skinned: true) : new Mesh(outV, src.Indices16.ToArray(), skinned: true);
}

static class Ext
{
    public static Material Also(this Material m, Action<Material> a) { a(m); return m; }
}
