#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Scenes for tools/check_shaderhooks.cs (surface hooks + custom shaders on instanced / skinned meshes).
//
//   --mode variants  --lane static|instanced|skinned [--hook full|noop|none]
//        3 rows (Unlit / Lit / PBR) x 5 columns of one hooked material per row. Same pixels expected in
//        every lane; prints DRAWCALLS.
//   --mode shadow    [--shift 1] [--cut] [--custom] [--optout]
//        a pole whose vertex hook (or custom vertex stage) shifts it by u_shift; --cut discards its top
//        half in the fragment hook. --optout sets ShadowUsesShader = false.
//   --mode custom    --lane static|skinned|builtin [--bent]
//        a Materials.Shader material on a skinned column (rest or bent) vs the same mesh static, vs the
//        built-in skinned shader.
//   --mode instcustom [--noinst]   40 copies of a GLSL material: prints DRAWCALLS.
//   --mode cache                   equal hooks share programs; editing a hook's source recompiles it.
//   --mode skinshadow [--noshadow] [--hooked]  a skinned column's shadow; --noshadow sets CastShadows = false.
//   --mode flat                    [malleus-fauna] interpolation-qualified hook varyings: two vertex-coloured quads, the
//        left reads a `flat vec3` varying (one colour per triangle), the right the same value smooth (a gradient).
//   --mode compose                 [malleus-providence] SurfaceHook.Compose of two hooks whose varying / attribute lists end
//        without a ';' (as the people hook's do): one unlit quad that must come out pure green.
using BdvEngine;
using System.Numerics;

var argv = Environment.GetCommandLineArgs();
bool Flag(string f) => argv.Contains(f);
string Arg(string f, string d) { int i = Array.IndexOf(argv, f); return i >= 0 && i + 1 < argv.Length ? argv[i + 1] : d; }

string mode = Arg("--mode", "variants");
int frame = 0;
SurfaceHook? editable = null;
GlslMeshShader.TimeOverride = 1.25f;   // deterministic u_time

Sketch.Run(title: "shaderhook test", setup: w =>
{
    var env = w.Environment;
    env.Sky = new Vector3(0.45f, 0.55f, 0.7f);
    env.Ambient = new Vector3(0.22f, 0.24f, 0.28f);
    env.Sun.Direction = Vector3.Normalize(new Vector3(-0.55f, -1f, -0.3f));
    env.Sun.Color = new Vector3(1.5f, 1.45f, 1.35f);
    env.Shadows.Enabled = true;
    env.Shadows.Distance = 8f;
    env.Shadows.Strength = 1f;
    w.Camera.Perspective(fovDegrees: 50);

    switch (mode)
    {
        case "variants": Variants(w); break;
        case "shadow": ShadowScene(w); break;
        case "custom": CustomSkinned(w); break;
        case "instcustom": InstCustom(w); break;
        case "cache": Cache(w); break;
        case "skinshadow": SkinShadow(w); break;
        case "flat": FlatVaryings(w); break;   // [malleus-fauna]
        case "compose": ComposedLists(w); break;   // [malleus-providence]
    }
    Console.WriteLine($"SHADERHOOK mode={mode} ready");
}, update: (w, dt) =>
{
    frame++;
    if (frame == 3) Console.WriteLine($"DRAWCALLS={GLStats.DrawCalls}");
    if (mode == "cache")
    {
        if (frame == 3) Console.WriteLine($"HOOKCACHE first={SurfaceHook.CachedProgramSets}");
        if (frame == 4 && editable != null) editable.Fragment = "emissive = vec3(0.0, 1.2, 0.0);";
        if (frame == 8) Console.WriteLine($"HOOKCACHE edited={SurfaceHook.CachedProgramSets}");
    }
});

// ── scenes ──────────────────────────────────────────────────────────────────────────────────────

void Variants(World w)
{
    w.Camera.Position = new Vector3(0, 3.2f, 6.2f);
    w.Camera.LookAt(new Vector3(0, 0.7f, 0));
    string lane = Arg("--lane", "static"), hookKind = Arg("--hook", "full");
    w.Environment.Instancing = lane == "instanced";
    w.Environment.ToonBands = Flag("--toon") ? 3 : 0;
    w.Add(Primitives.Plane(30).Mesh, Materials.New("sh_ground", new Color(170, 160, 140)).WithPbr(0, 0.9f));
    w.AddPointLight(new Vector3(1.5f, 1.2f, 1.5f), new Color(255, 160, 80), 4f, 5f, LightFalloff.Physical);

    var (stat, skinned) = Column(0.3f, 1.2f, 12);
    var shadings = new[] { MaterialShading.Unlit, MaterialShading.Lit, MaterialShading.Pbr };
    for (int r = 0; r < 3; r++)
    {
        var m = Materials.New($"sh_var_{r}", new Color(90, 150, 220)).WithPbr(0.2f, 0.45f);
        m.Shading = shadings[r];
        if (hookKind == "full") m.WithSurfaceHook(FullHook()).Set("u_phase", 0.7f).Set("u_glow", 1.5f);
        else if (hookKind == "noop") m.WithSurfaceHook(new SurfaceHook("gate_noop"));
        for (int c = 0; c < 5; c++)
        {
            var pos = new Vector3(-2f + c * 1f, 0, -1.2f + r * 1.1f);
            if (lane == "skinned")
            {
                var node = new SimObject(w.NextId(), $"col_{r}_{c}");
                node.Transform.Position = pos;
                node.Transform.Rotation = new Vector3(0, c * 0.4f, 0);
                var j0 = new SimObject(w.NextId(), "j0");
                node.AddChild(j0);
                w.Add(node);
                MaterialManager.Register(m);
                node.AddComponent(new SkinnedMeshComponent(skinned, m.Name, Skin.Bind(node, j0)));
            }
            else w.Add(stat, m).At(pos).RotateEuler(0, c * 0.4f, 0);
        }
    }
}

SurfaceHook FullHook() => new("gate_variants")
{
    Uniforms = "uniform float u_phase; uniform float u_glow;",
    Varyings = "float v_band;",
    Vertex = "pos.x += sin(pos.y * 4.0 + u_phase) * 0.12; v_band = pos.y;",
    Fragment = "emissive += vec3(0.6, 0.25, 0.05) * smoothstep(0.2, 1.0, v_band) * u_glow;\n" +
               "if (fract(v_band * 3.0) < 0.15) discard;",
    Final = "color *= vec3(1.0, 0.96, 1.04);",
};

void ShadowScene(World w)
{
    w.Camera.Position = new Vector3(0.5f, 9f, 5f);
    w.Camera.LookAt(new Vector3(0.5f, 0, 0));
    w.Environment.Ambient = new Vector3(0.12f);
    w.Environment.Sun.Direction = Vector3.Normalize(new Vector3(-0.9f, -0.75f, -0.1f));
    w.Add(Primitives.Plane(30).Mesh, Materials.New("sd_ground", new Color(225, 200, 150)).WithPbr(0, 0.95f));
    float shift = Flag("--shift") ? 1.2f : 0f;
    var (pole, _) = Column(0.3f, 2f, 8);
    Material m;
    if (Flag("--custom"))
    {
        m = Materials.Shader("sd_pole_glsl", vertex: @"
            uniform float u_shift;
            void main() { standardVertex(); emitWorld(v_worldPos + vec3(u_shift, 0.0, 0.0)); }",
            fragment: "void main() { fragColor = finalColor(vec3(0.15, 0.3, 1.0), 1.0); }");
    }
    else
    {
        m = Materials.New("sd_pole", new Color(40, 80, 255)).AsUnlit().WithSurfaceHook(new SurfaceHook("gate_pole")
        {
            Uniforms = "uniform float u_shift; uniform float u_cut;",
            Vertex = "pos.x += u_shift;",
            Fragment = "if (u_cut > 0.5 && v_objPos.y > 1.0) discard;",
        });
        m.Set("u_cut", Flag("--cut") ? 1f : 0f);
    }
    m.Set("u_shift", shift);
    m.ShadowUsesShader = !Flag("--optout");
    w.Add(pole, m).At(-1.2f, 0, 0);
}

void CustomSkinned(World w)
{
    w.Camera.Position = new Vector3(0, 1.2f, 4.2f);
    w.Camera.LookAt(new Vector3(0, 1.1f, 0));
    w.Environment.Shadows.Enabled = false;
    string lane = Arg("--lane", "skinned");
    var (stat, skinned) = Column(0.35f, 2f, 10, twoJoints: true);
    var custom = Materials.Shader("cs_red", fragment: @"
        void main() {
            vec3 n = normalize(v_normal);
            fragColor = finalColor(vec3(0.95, 0.15, 0.1) * (0.35 + 0.65 * max(dot(n, normalize(vec3(0.4, 0.6, 0.7))), 0.0)), 1.0);
        }");
    var builtin = Materials.New("cs_builtin", new Color(230, 60, 40)).WithPbr(0, 0.6f);
    if (lane == "static") { w.Add(stat, custom); return; }
    var node = new SimObject(w.NextId(), "cs_col");
    var j0 = new SimObject(w.NextId(), "j0"); var j1 = new SimObject(w.NextId(), "j1");
    j1.Transform.Position = new Vector3(0, 1f, 0);
    node.AddChild(j0); j0.AddChild(j1);
    w.Add(node);
    var skin = Skin.Bind(node, j0, j1);
    var mat = lane == "builtin" ? builtin : custom;
    MaterialManager.Register(mat);
    node.AddComponent(new SkinnedMeshComponent(skinned, mat.Name, skin));
    if (Flag("--bent"))
    {
        j1.Transform.Orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.7f);
        j1.Transform.UseOrientation = true;
    }
}

void SkinShadow(World w)
{
    w.Camera.Position = new Vector3(0.5f, 9f, 5f);
    w.Camera.LookAt(new Vector3(0.5f, 0, 0));
    w.Environment.Ambient = new Vector3(0.12f);
    w.Environment.Sun.Direction = Vector3.Normalize(new Vector3(-0.9f, -0.75f, -0.1f));
    w.Add(Primitives.Plane(30).Mesh, Materials.New("ss_ground", new Color(225, 200, 150)).WithPbr(0, 0.95f));
    var (_, skinned) = Column(0.3f, 2f, 8);
    var m = Materials.New("ss_col", new Color(40, 80, 255)).AsUnlit();
    if (Flag("--hooked")) m.WithSurfaceHook(new SurfaceHook("gate_skinshadow") { Vertex = "pos.x += 0.0;" });
    m.CastShadows = !Flag("--noshadow");
    var node = new SimObject(w.NextId(), "ss_node");
    node.Transform.Position = new Vector3(-1.2f, 0, 0);
    var j0 = new SimObject(w.NextId(), "j0");
    node.AddChild(j0);
    w.Add(node);
    MaterialManager.Register(m);
    node.AddComponent(new SkinnedMeshComponent(skinned, m.Name, Skin.Bind(node, j0)));
}

void InstCustom(World w)
{
    w.Camera.Position = new Vector3(0, 6f, 9f);
    w.Camera.LookAt(Vector3.Zero);
    w.Environment.Instancing = !Flag("--noinst");
    var m = Materials.Shader("ic_glsl", vertex: "void main() { standardVertex(); }", fragment: @"
        void main() { fragColor = finalColor(vec3(0.3, 0.7, 0.4) * (0.4 + 0.6 * max(normalize(v_normal).y, 0.0)), 1.0); }");
    var mesh = Primitives.Sphere(16, 12).Mesh;
    for (int i = 0; i < 40; i++) w.Add(mesh, m).At(-4.5f + (i % 10), 0.3f, -2f + (i / 10)).Scale(0.5f);
}

void Cache(World w)
{
    w.Camera.Position = new Vector3(0, 2.5f, 5f);
    w.Camera.LookAt(new Vector3(0, 0.5f, 0));
    SurfaceHook Red() => new("gate_cache") { Fragment = "emissive = vec3(1.2, 0.0, 0.0);" };
    editable = Red();
    var a = Materials.New("cache_a", new Color(120, 120, 120)).WithPbr(0, 0.6f).WithSurfaceHook(editable);
    var b = Materials.New("cache_b", new Color(120, 120, 120)).WithPbr(0, 0.6f).WithSurfaceHook(Red());
    var c = Materials.New("cache_c", new Color(120, 120, 120)).WithPbr(0, 0.6f).WithSurfaceHook(Red());
    w.Add(Primitives.Cube().Mesh, a).At(-1.5f, 0.5f, 0);
    w.Add(Primitives.Cube().Mesh, b).At(0, 0.5f, 0);
    w.Add(Primitives.Cube().Mesh, c).At(1.5f, 0.5f, 0);
}

// A box column (y 0..h) as a static mesh and as the same vertices in the skinned layout.
static (Mesh Static, Mesh Skinned) Column(float width, float h, int segs, bool twoJoints = false)
{
    var src = Geometry.Box(width, h, width, 1, segs, 1).Translate(0, h / 2, 0).ToMesh();
    var v = src.VertexData;
    int n = src.VertexCount;
    var sv = new float[n * 8];
    var kv = new float[n * Mesh.SkinnedFloatsPerVertex];
    for (int i = 0; i < n; i++)
    {
        for (int k = 0; k < 8; k++) { sv[i * 8 + k] = v[i * src.Stride + k]; kv[i * 16 + k] = v[i * src.Stride + k]; }
        float y = v[i * src.Stride + 1];
        float w1 = twoJoints ? Math.Clamp((y - h * 0.35f) / (h * 0.3f), 0f, 1f) : 0f;
        kv[i * 16 + 8] = 0; kv[i * 16 + 9] = twoJoints ? 1 : 0;
        kv[i * 16 + 12] = 1 - w1; kv[i * 16 + 13] = w1;
    }
    var idx = src.Indices32.Length > 0 ? src.Indices32.ToArray() : src.Indices16.ToArray().Select(x => (uint)x).ToArray();
    return (new Mesh(sv, idx), new Mesh(kv, idx, skinned: true));
}

// [malleus-fauna] `flat` (and noperspective / smooth) hook varyings: SurfaceGlsl emits the interpolation qualifier before
// in / out on both stages (GLSL 4.10 and the WGSL translator reject `out flat float`).
void FlatVaryings(World w)
{
    w.Camera.Position = new Vector3(0, 0, 4f);
    w.Camera.LookAt(Vector3.Zero);
    w.Environment.Shadows.Enabled = false;
    var hook = new SurfaceHook("gate_flat")
    {
        Uniforms = "uniform float u_flat;",
        Varyings = "flat vec3 vFlatC; noperspective vec3 vNoPersp; smooth vec3 vSmoothC",
        Vertex = "vFlatC = vcolor.rgb; vNoPersp = vcolor.rgb; vSmoothC = vcolor.rgb;",
        Fragment = "vec3 c = u_flat > 0.5 ? vFlatC : (vSmoothC + vNoPersp) * 0.5; albedo = c; emissive = vec3(0.0); alpha = 1.0;",
    };
    // a quad: pos(3) normal(3) uv(2) rgba(4); corners red, green, blue, white
    float[] Quad() => new float[]
    {
        -1, -1, 0, 0, 0, 1, 0, 0, 1, 0, 0, 1,
         1, -1, 0, 0, 0, 1, 1, 0, 0, 1, 0, 1,
         1,  1, 0, 0, 0, 1, 1, 1, 0, 0, 1, 1,
        -1,  1, 0, 0, 0, 1, 0, 1, 1, 1, 1, 1,
    };
    var mesh = new Mesh(Quad(), new ushort[] { 0, 1, 2, 0, 2, 3 }, colors: true);
    var flat = Materials.New("flat_on", new Color(255, 255, 255)).AsUnlit().WithSurfaceHook(hook).Set("u_flat", 1f);
    var smooth = Materials.New("flat_off", new Color(255, 255, 255)).AsUnlit().WithSurfaceHook(hook).Set("u_flat", 0f);
    w.Add(mesh, flat).At(-1.1f, 0, 0);
    w.Add(mesh, smooth).At(1.1f, 0, 0);
}

// [malleus-providence] SurfaceHook.Compose joins the parts' declaration lists. A list may end without ';' ("vec3 a; vec2 b",
// which a single hook gets away with: the emitter terminates it); joined as they were, the next part's first declaration ran
// into it ("vec2 b\nfloat c;"): a compile error on both backends. Compose now terminates every part.
void ComposedLists(World w)
{
    w.Camera.Position = new Vector3(0, 0, 3f);
    w.Camera.LookAt(Vector3.Zero);
    w.Environment.Shadows.Enabled = false;
    var a = new SurfaceHook("gate_compose_a") { Attributes = "float aK", Varyings = "vec3 vA; vec2 vB", Vertex = "vA = vec3(0.0, 1.0, 0.0) * aK; vB = vec2(0.0);" };
    var b = new SurfaceHook("gate_compose_b") { Attributes = "float aJ", Varyings = "float vC", Vertex = "vC = aJ;",
        Fragment = "albedo = vA + vec3(vB, vC); emissive = vec3(0.0); alpha = 1.0;" };
    var hook = SurfaceHook.Compose("gate_compose", a, b);
    var mesh = new Mesh(new float[]
    {
        -1, -1, 0, 0, 0, 1, 0, 0,
         1, -1, 0, 0, 0, 1, 1, 0,
         1,  1, 0, 0, 0, 1, 1, 1,
        -1,  1, 0, 0, 0, 1, 0, 1,
    }, new ushort[] { 0, 1, 2, 0, 2, 3 });
    mesh.SetAttribute("aK", new float[] { 1, 1, 1, 1 }, 1);
    mesh.SetAttribute("aJ", new float[] { 0, 0, 0, 0 }, 1);
    w.Add(mesh, Materials.New("compose_q", new Color(255, 255, 255)).AsUnlit().WithSurfaceHook(hook));
}
