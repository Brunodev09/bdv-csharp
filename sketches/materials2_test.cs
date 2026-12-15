#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Native materials parity scenes: each mirrors tools/baselines/three/pages/materials2.js?mode=<scene> (three.js r186) so
// tools/check_materials2.cs can diff them pixel for pixel, plus engine-only checks it reads from the printed report.
//
//   dotnet run sketches/materials2_test.cs -- --scene env|lights|fog|… --shot out.png [--size 800x450]
//
// Conventions: 800x450, camera fov 35 at (0, 0, 7.2), ACES filmic (three's) + sRGB in the shader (PostFx.InShader = a
// three.js WebGLRenderer drawing to its canvas). Light units are three's: HemisphereLight(sky, ground, I) →
// Ambient / AmbientGround = colour × I (irradiance, the physical models' convention).
using BdvEngine;
using System;
using System.Diagnostics;
using System.Numerics;

var cli = Environment.GetCommandLineArgs();
string Arg(string name, string def) { int i = Array.IndexOf(cli, name); return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : def; }
bool Has(string n) => Array.IndexOf(cli, n) >= 0;
string sceneName = Arg("--scene", "env");

static float S2L(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
static Vector3 Lin(uint hex) => new(S2L(((hex >> 16) & 255) / 255f), S2L(((hex >> 8) & 255) / 255f), S2L((hex & 255) / 255f));

// the analytic sky of materials2.js (envAt): linear radiance in direction (x, y, z)
static Vector3 EnvAt(float x, float y, float z)
{
    float r, g, b;
    if (y >= 0) { float t = MathF.Pow(y, 0.5f); r = 1.0f + (0.18f - 1.0f) * t; g = 0.85f + (0.38f - 0.85f) * t; b = 0.7f + (0.95f - 0.7f) * t; }
    else { float t = MathF.Min(1, -y * 4); r = 0.32f + (0.12f - 0.32f) * t; g = 0.27f + (0.1f - 0.27f) * t; b = 0.2f + (0.08f - 0.2f) * t; }
    float sl = MathF.Sqrt(0.48f * 0.48f + 0.62f * 0.62f + 0.62f * 0.62f), d = (x * 0.48f + y * 0.62f + z * 0.62f) / sl;
    if (d > 0.99756f) { r += 60; g += 56; b += 48; }
    float az = MathF.Atan2(z, x);
    if (MathF.Abs(az + 1.6f) < 0.25f && y > 0.05f && y < 0.45f) { r += 3; g += 3; b += 3.2f; }
    return new Vector3(r, g, b);
}

const string EnvAtGlsl = @"
vec3 envAt(vec3 d) {
    vec3 c;
    if (d.y >= 0.0) { float t = pow(d.y, 0.5); c = vec3(1.0 + (0.18 - 1.0) * t, 0.85 + (0.38 - 0.85) * t, 0.7 + (0.95 - 0.7) * t); }
    else { float t = min(1.0, -d.y * 4.0); c = vec3(0.32 + (0.12 - 0.32) * t, 0.27 + (0.1 - 0.27) * t, 0.2 + (0.08 - 0.2) * t); }
    if (dot(d, normalize(vec3(0.48, 0.62, 0.62))) > 0.99756) c += vec3(60.0, 56.0, 48.0);
    float az = atan(d.z, d.x);
    if (abs(az + 1.6) < 0.25 && d.y > 0.05 && d.y < 0.45) c += vec3(3.0, 3.0, 3.2);
    return c;
}
";

// the same sky as an engine equirect: row 0 = straight up (v = acos(y) / π), u = atan(z, x) / 2π + ½
static Texture SkyEquirect()
{
    const int W = 512, H = 256;
    var data = new float[W * H * 4];
    for (int j = 0; j < H; j++)
        for (int i = 0; i < W; i++)
        {
            float u = (i + 0.5f) / W, v = (j + 0.5f) / H;
            float phi = (u - 0.5f) * 2 * MathF.PI, theta = v * MathF.PI;
            float x = MathF.Sin(theta) * MathF.Cos(phi), y = MathF.Cos(theta), z = MathF.Sin(theta) * MathF.Sin(phi);
            var c = EnvAt(x, y, z);
            int o = (j * W + i) * 4;
            data[o] = c.X; data[o + 1] = c.Y; data[o + 2] = c.Z; data[o + 3] = 1;
        }
    return Texture.CreateData("m2_sky", W, H, data, TextureFormat.RGBA, halfFloat: false,
        new TextureOptions { Srgb = false, Smooth = true, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Repeat, WrapT = TextureWrap.Clamp });
}

void Rig(WorldEnvironment env, uint bg, TonemapMode tm = TonemapMode.AcesFilmic, bool srgb = true)
{
    env.Sky = Lin(bg);
    env.Ambient = Vector3.Zero;
    env.AmbientGround = null;
    env.Sun = new DirectionalLight(new Vector3(0, -1, 0), Vector3.Zero);
    env.Reflections.Intensity = 0f;
    env.Fog.Enabled = false;
    env.Shadows.Enabled = false;
    var fx = env.PostFx;
    fx.Enabled = true; fx.InShader = true; fx.Tonemap = tm; fx.SrgbOutput = srgb; fx.Gamma = 1f; fx.Exposure = 1f;
    fx.Bloom.Enabled = false;
}

Material Phys(uint hex, float metal, float rough) => Materials.New(null, Color.White).WithPhysical(metal, rough).WithColor(Lin(hex));

void Spheres(World w)
{
    var mesh = Geometry.Sphere(0.48f, 64, 32).ToMesh();
    float[] R = { 0, 0.25f, 0.5f, 0.75f, 1 };
    var mats = new Material[15];
    for (int k = 0; k < 5; k++) { mats[k] = Phys(0xd8b070, 1, R[k]); mats[5 + k] = Phys(0x2a5cc8, 0, R[k]); }
    mats[10] = Phys(0x8a1a1a, 0, 0.6f).WithClearcoat(1f, 0.05f);
    mats[11] = Phys(0x301018, 0, 0.9f).WithSheen(Lin(0xffb0c0), 0.4f);
    mats[12] = Phys(0x101010, 1, 0.25f).WithIridescence(1f, 1.3f, 100f, 400f);
    mats[13] = Phys(0xc0c0c0, 0, 0.3f).WithSpecular(0.5f, Lin(0xff8040), 1.8f);
    mats[14] = Materials.New(null, Color.White).WithColor(Lin(0xc8c8c8));
    mats[14].Shading = MaterialShading.Lambert;
    for (int k = 0; k < 15; k++) w.Add(mesh, mats[k]).At((k % 5 - 2) * 1.15f, 1.15f - (k / 5) * 1.15f, 0);
}

// texels of materials2.js dotAt / arrowAt (v = 0 at the bottom) as engine textures (row 0 = top)
static byte[] Dot(float u, float v) { float d = MathF.Sqrt((u - 0.5f) * (u - 0.5f) + (v - 0.5f) * (v - 0.5f)) * 2; float a = MathF.Max(0, MathF.Min(1, (1 - d) * 3)); return new byte[] { 255, 255, 255, (byte)MathF.Round(a * 255) }; }
static byte[] Arrow(float u, float v)
{
    bool inArrow = (v > 0.5f && MathF.Abs(u - 0.5f) < (1 - v) * 0.9f) || (v <= 0.5f && MathF.Abs(u - 0.5f) < 0.15f);
    return inArrow ? new byte[] { (byte)MathF.Round(255 * u), (byte)MathF.Round(255 * v), 200, 255 } : new byte[] { 0, 0, 0, 0 };
}
static Texture TexFrom(string name, Func<float, float, byte[]> fn, int n)
{
    var d = new byte[n * n * 4];
    for (int j = 0; j < n; j++) for (int i = 0; i < n; i++) { var c = fn((i + 0.5f) / n, 1f - (j + 0.5f) / n); Array.Copy(c, 0, d, (j * n + i) * 4, 4); }
    return Texture.Create(name, n, n, d, new TextureOptions { Srgb = true, Smooth = true, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp });
}

void Prims(World w)
{
    Material Unlit(uint hex) => Materials.New(null, Color.White).WithColor(Lin(hex)).AsUnlit();
    int N = 240;
    var pos = new float[N * 3]; var col = new float[N * 4];
    for (int k = 0; k < N; k++)
    {
        float t = k / (float)N, a = t * 18;
        pos[k * 3] = -2.2f + MathF.Cos(a) * 0.9f * t; pos[k * 3 + 1] = 0.9f + MathF.Sin(a) * 0.9f * t; pos[k * 3 + 2] = -t;
        col[k * 4] = t; col[k * 4 + 1] = 1 - t; col[k * 4 + 2] = 0.5f + 0.5f * MathF.Sin(a); col[k * 4 + 3] = 1;
    }
    var spiral = new SimObject(w.NextId(), "spiral");
    spiral.AddComponent(new PointsComponent(pos, Unlit(0xffffff), col) { Size = 0.06f });
    w.Add(spiral);
    var ring = new float[36 * 3];
    for (int k = 0; k < 36; k++) { float a = k / 36f * MathF.PI * 2; ring[k * 3] = -2.2f + MathF.Cos(a) * 1.05f; ring[k * 3 + 1] = -1.0f + MathF.Sin(a) * 0.55f; }
    var dotMat = Unlit(0xffc040).WithBlend(BlendMode.Alpha).WithMaps(map: TexFrom("m2_dot", Dot, 32));
    dotMat.DepthWrite = false;
    var ringObj = new SimObject(w.NextId(), "ring");
    ringObj.AddComponent(new PointsComponent(ring, dotMat) { Size = 14f, SizeAttenuation = false });
    w.Add(ringObj);
    var seg = new float[12 * 6]; var segc = new float[24 * 4];
    for (int k = 0; k < 12; k++)
    {
        float x = -0.6f + k * 0.1f;
        seg[k * 6] = x; seg[k * 6 + 1] = 0.3f; seg[k * 6 + 3] = x + 0.25f; seg[k * 6 + 4] = 1.5f;
        segc[k * 8] = 1; segc[k * 8 + 1] = 0.2f; segc[k * 8 + 2] = 0.2f; segc[k * 8 + 3] = 1; segc[k * 8 + 4] = 0.2f; segc[k * 8 + 5] = 0.4f; segc[k * 8 + 6] = 1; segc[k * 8 + 7] = 1;
    }
    var segObj = new SimObject(w.NextId(), "segs"); segObj.AddComponent(new LineComponent(seg, Unlit(0xffffff), LineMode.Segments, segc)); w.Add(segObj);
    var circ = new float[65 * 3];
    for (int k = 0; k <= 64; k++) { float a = k / 64f * MathF.PI * 2; circ[k * 3] = MathF.Cos(a) * 0.7f; circ[k * 3 + 1] = -1.0f + MathF.Sin(a) * 0.7f; }
    var circObj = new SimObject(w.NextId(), "dashed"); circObj.AddComponent(new LineComponent(circ, Unlit(0x80ff80), LineMode.Strip) { Dashed = true, DashSize = 0.18f, GapSize = 0.1f }); w.Add(circObj);
    var zz = new float[7 * 3];
    for (int k = 0; k < 7; k++) { zz[k * 3] = 1.2f + k * 0.3f; zz[k * 3 + 1] = 1.2f + (k % 2 == 1 ? -0.35f : 0.35f); }
    var fat = new SimObject(w.NextId(), "fat"); fat.AddComponent(new LineComponent(zz, Unlit(0x40c0ff), LineMode.Strip) { Width = 8f }); w.Add(fat);
    var arrow = TexFrom("m2_arrow", Arrow, 64);
    Material SpriteMat(uint hex) { var m = Unlit(hex).WithBlend(BlendMode.Alpha).WithMaps(map: arrow); m.DepthWrite = true; return m; }
    void Sprite(Material m, Vector3 p, Vector2 scale, float rot = 0, Vector2? center = null, bool atten = true)
    {
        var o = new SimObject(w.NextId(), "sprite"); o.Transform.Position = p; o.Transform.Scale = new Vector3(scale, 1);
        o.AddComponent(new Sprite3DComponent(m) { Rotation = rot, Center = center ?? new Vector2(0.5f, 0.5f), SizeAttenuation = atten });
        w.Add(o);
    }
    Sprite(SpriteMat(0xffffff), new Vector3(1.3f, -0.9f, 0), new Vector2(0.8f, 0.8f));
    Sprite(SpriteMat(0xff8080), new Vector3(2.2f, -1.3f, 0), new Vector2(0.7f, 1.0f), 0.6f, new Vector2(0.5f, 0f));
    Sprite(SpriteMat(0xffffff), new Vector3(3.0f, -0.6f, -2), new Vector2(0.12f, 0.12f), atten: false);
}

static Quaternion EulerXyz(float x, float y, float z) =>   // three.js Euler 'XYZ' (applied Z, then Y, then X)
    Quaternion.CreateFromAxisAngle(Vector3.UnitX, x) * Quaternion.CreateFromAxisAngle(Vector3.UnitY, y) * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, z);

static Vector3 HslLin(float h, float sat, float l)   // three Color.setHSL (HSL in the linear working colour space, three r152+)
{
    static float H2(float p, float q, float t) { if (t < 0) t += 1; if (t > 1) t -= 1; if (t < 1f / 6) return p + (q - p) * 6 * t; if (t < 0.5f) return q; if (t < 2f / 3) return p + (q - p) * 6 * (2f / 3 - t); return p; }
    h = ((h % 1) + 1) % 1;
    float p = l <= 0.5f ? l * (1 + sat) : l + sat - l * sat, q = 2 * l - p;
    return new Vector3(H2(q, p, h + 1f / 3), H2(q, p, h), H2(q, p, h - 1f / 3));
}

void Hooks(World w)
{
    ShaderGlobals.Declare("uWet", new Vector4(0.8f, 0, 0, 0));
    var hook = new SurfaceHook("m2_hooks")
    {
        Varyings = "vec3 vObjP;",
        Vertex = "pos.y += 0.12 * sin(a_pos.x * 8.0);\nvObjP = a_pos;",
        Fragment = "albedo *= 0.6 + 0.4 * step(0.5, fract(vObjP.x * 3.0 + 10.0));\n" +
                   "{ float wet = uWet.x * step(0.0, vObjP.y); rough = mix(rough, rough * 0.35, wet); albedo *= mix(1.0, 0.66, wet); }\n" +
                   "emissive += vec3(0.0, 0.25, 0.5) * smoothstep(0.25, 0.45, vObjP.y);",
        Light = "float wrap = clamp((NoL + 0.5) / 1.5, 0.0, 1.0) - clamp(NoL, 0.0, 1.0);\n" +
                "diffuseLight += radiance * wrap * vec3(0.7, 0.25, 0.15) * diffuseColor * (1.0 / PI);",
        Final = "color *= vec3(1.0, 0.95, 0.9);",
    };
    var m = Phys(0x8a7050, 0, 0.7f).WithSurfaceHook(hook);
    w.Add(Geometry.Sphere(0.9f, 64, 32).ToMesh(), m).At(-1.6f, 0.3f, 0);
    var box = w.Add(Geometry.Box(1.2f, 1.2f, 1.2f, 24, 24, 24).ToMesh(), m).At(0.3f, 0.3f, 0);
    box.Object.Transform.UseOrientation = true; box.Object.Transform.Orientation = EulerXyz(0.4f, 0.6f, 0);
    // instanced: colour per instance + an instanced attribute
    var im = Phys(0xffffff, 0, 0.5f).WithSurfaceHook(new SurfaceHook("m2_inst")
    {
        Attributes = "float aSeed;",
        Varyings = "float vSeed;",
        Vertex = "pos *= 0.6 + 0.4 * aSeed;\nvSeed = aSeed;",
        Fragment = "albedo *= vec3(1.0, vSeed, 1.0 - vSeed);",
    });
    var imc = new InstancedMeshComponent(Geometry.Box(0.45f, 0.45f, 0.45f).ToMesh(), im, 12);
    var seeds = imc.SetInstanceAttribute("aSeed", 1);
    for (int k = 0; k < 12; k++)
    {
        seeds.Data[k] = (k % 4) / 3f;
        imc.SetMatrixAt(k, Matrix4x4.CreateFromQuaternion(EulerXyz(k * 0.3f, k * 0.5f, 0)) * Matrix4x4.CreateTranslation(1.6f + (k % 3) * 0.55f, 1.2f - (k / 3) * 0.6f, 0));
        imc.SetColorAt(k, HslLin(k / 12f, 0.6f, 0.55f));
    }
    seeds.MarkDirty();
    imc.Count = 12;
    var io = new SimObject(w.NextId(), "instances");
    io.AddComponent(imc);
    w.Add(io);
}

static (byte, byte, byte) CheckerAt(float u, float v)
{
    if (MathF.Abs(u - 0.5f) < 0.02f) return (220, 40, 40);
    return (((int)MathF.Floor(u * 8) + (int)MathF.Floor(v * 8)) % 2) == 1 ? ((byte)230, (byte)220, (byte)200) : ((byte)40, (byte)60, (byte)90);
}

void Glass(World w)
{
    const int n = 64;
    var d = new byte[n * n * 4];
    for (int j = 0; j < n; j++) for (int i = 0; i < n; i++)
    {
        var (r, g, b) = CheckerAt((i + 0.5f) / n, 1f - (j + 0.5f) / n);   // engine row 0 = top (three: v from the bottom)
        int o = (j * n + i) * 4; d[o] = r; d[o + 1] = g; d[o + 2] = b; d[o + 3] = 255;
    }
    var tex = Texture.Create("m2_checker", n, n, d, new TextureOptions { Srgb = true, Smooth = false, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp });   // three DataTexture: nearest
    w.Add(Geometry.Plane(9, 5).ToMesh(), Materials.New(null, Color.White).AsUnlit().WithMaps(map: tex)).At(0, 0, -2);
    var geo = Geometry.Sphere(0.85f, 64, 32).ToMesh();
    var mats = new[]
    {
        Phys(0xffffff, 0, 0).WithTransmission(1f, 0f).WithSpecular(1f, null, 1.5f),
        Phys(0xffffff, 0, 0.2f).WithTransmission(1f, 1.2f, Lin(0x40a0ff), 1.0f),
        Phys(0xffd0a0, 0, 0.55f).WithTransmission(0.9f, 0.8f).WithSpecular(1f, null, 1.4f),
    };
    for (int k = 0; k < 3; k++) w.Add(geo, mats[k]).At((k - 1) * 2.0f, 0, 0);
}

void Textures(World w)
{
    const int A = 32, L = 4, V = 16;
    var lin = new TextureOptions { Srgb = false, Smooth = true, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp };
    var arr = Texture.CreateArray("m2_arr", A, A, L, TextureFormat.RGBA, TexelType.UnsignedByte, lin);
    var layer = new byte[A * A * 4];
    for (int l = 0; l < L; l++)
    {
        for (int j = 0; j < A; j++) for (int i = 0; i < A; i++) { int o = (j * A + i) * 4; layer[o] = (byte)((i * 8 + l * 60) % 256); layer[o + 1] = (byte)((j * 8) % 256); layer[o + 2] = (byte)(l * 80); layer[o + 3] = 255; }
        arr.UpdateLayerBytes(l, 0, 0, A, A, layer, regenerateMipmaps: false);
    }
    var vol = new byte[V * V * V * 4];
    for (int k = 0; k < V; k++) for (int j = 0; j < V; j++) for (int i = 0; i < V; i++) { int o = ((k * V + j) * V + i) * 4; vol[o] = (byte)(i * 16); vol[o + 1] = (byte)(j * 16); vol[o + 2] = (byte)(k * 16); vol[o + 3] = 255; }
    var vt = Texture.Create3D("m2_vol", V, V, V, TextureFormat.RGBA, vol, lin);
    const string vs = "out vec2 vQ; void main() { standardVertex(); vQ = a_pos.xy + 0.5; }";
    var plane = Geometry.Plane(1, 1).ToMesh();
    for (int l = 0; l < 4; l++)
    {
        var m = Materials.Shader("m2_arr" + l, vertex: vs, fragment: "uniform sampler2DArray uArr; uniform float uLayer; in vec2 vQ; void main() { fragColor = vec4(texture(uArr, vec3(vQ, uLayer)).rgb, 1.0); }")
            .Set("uArr", arr).Set("uLayer", (float)l);
        w.Add(plane, m).At(-1.8f + l * 1.2f, 1.1f, 0);
    }
    for (int k = 0; k < 4; k++)
    {
        var m = Materials.Shader("m2_vol" + k, vertex: vs, fragment: "uniform sampler3D uVol; uniform float uZ; in vec2 vQ; void main() { fragColor = vec4(texture(uVol, vec3(vQ, uZ)).rgb, 1.0); }")
            .Set("uVol", vt).Set("uZ", (k + 0.5f) / 4f);
        w.Add(plane, m).At(-1.8f + k * 1.2f, -0.1f, 0);
    }
    var dm = Materials.Shader("m2_vold", vertex: vs, fragment: "uniform sampler3D uVol; in vec2 vQ; void main() { fragColor = vec4(texture(uVol, vec3(vQ.x, vQ.y, vQ.x * 0.7 + 0.15)).rgb, 1.0); }").Set("uVol", vt);
    var d = w.Add(plane, dm).At(0, -1.3f, 0);
    d.Object.Transform.Scale = new Vector3(4.6f, 0.9f, 1);
}

// A box column (y 0..h) as a static mesh and as the same vertices in the skinned layout (one joint).
static (Mesh Static, Mesh Skinned) Column(float width, float h, int segs)
{
    var src = Geometry.Box(width, h, width, 1, segs, 1).Translate(0, h / 2, 0).ToMesh();
    var v = src.VertexData;
    int n = src.VertexCount;
    var sv = new float[n * 8];
    var kv = new float[n * Mesh.SkinnedFloatsPerVertex];
    for (int i = 0; i < n; i++)
    {
        for (int k = 0; k < 8; k++) { sv[i * 8 + k] = v[i * src.Stride + k]; kv[i * 16 + k] = v[i * src.Stride + k]; }
        kv[i * 16 + 8] = 0; kv[i * 16 + 12] = 1;
    }
    var idx = src.Indices32.Length > 0 ? src.Indices32.ToArray() : System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Select(src.Indices16.ToArray(), x => (uint)x));
    return (new Mesh(sv, idx), new Mesh(kv, idx, skinned: true));
}

// the same physical materials (clearcoat; sheen + a per-light hook) on static, auto-instanced, InstancedMeshComponent and
// skinned meshes: the four pictures must match (tools/check_materials2.cs)
void Lanes(World w, string lane)
{
    var cam = w.Camera; cam.Position = new Vector3(0, 2.6f, 6.4f); cam.Target = new Vector3(0, 0.7f, 0);
    w.Environment.Instancing = lane == "instanced";
    w.Add(Geometry.Plane(30, 30).ToMesh(), Phys(0x807868, 0, 0.9f)).RotateEuler(-MathF.PI / 2, 0, 0);
    var (stat, skinned) = Column(0.35f, 1.4f, 12);
    var mats = new[]
    {
        Phys(0x2a5cc8, 0, 0.5f).WithClearcoat(1f, 0.1f),
        Phys(0x401820, 0, 0.8f).WithSheen(Lin(0xffb0a0), 0.5f).WithSurfaceHook(new SurfaceHook("m2_lane")
        {
            Varyings = "float vH;",
            Vertex = "pos.x += sin(pos.y * 3.0) * 0.08; vH = pos.y;",
            Light = "float wrap = clamp((NoL + 0.4) / 1.4, 0.0, 1.0) - clamp(NoL, 0.0, 1.0); diffuseLight += radiance * wrap * vec3(0.6, 0.2, 0.1) * diffuseColor / PI;",
            Fragment = "emissive += vec3(0.4, 0.1, 0.0) * smoothstep(1.0, 1.4, vH);",
        }),
    };
    for (int r = 0; r < 2; r++)
    {
        var positions = new Vector3[5];
        for (int c = 0; c < 5; c++) positions[c] = new Vector3(-2f + c * 1f, 0, -0.8f + r * 1.4f);
        if (lane == "imesh")
        {
            var imc = new InstancedMeshComponent(stat, mats[r], 5);
            for (int c = 0; c < 5; c++) imc.SetMatrixAt(c, Matrix4x4.CreateRotationY(c * 0.4f) * Matrix4x4.CreateTranslation(positions[c]));
            imc.Count = 5;
            var o = new SimObject(w.NextId(), "imesh" + r); o.AddComponent(imc); w.Add(o);
            continue;
        }
        for (int c = 0; c < 5; c++)
        {
            if (lane == "skinned")
            {
                var node = new SimObject(w.NextId(), $"col_{r}_{c}");
                node.Transform.Position = positions[c];
                node.Transform.Rotation = new Vector3(0, c * 0.4f, 0);
                var j0 = new SimObject(w.NextId(), "j0");
                node.AddChild(j0);
                w.Add(node);
                MaterialManager.Register(mats[r]);
                node.AddComponent(new SkinnedMeshComponent(skinned, mats[r].Name, Skin.Bind(node, j0)));
            }
            else w.Add(stat, mats[r]).At(positions[c]).RotateEuler(0, c * 0.4f, 0);
        }
    }
}

void Hooks2(World w)
{
    var env = w.Environment;
    env.Fog.Enabled = true; env.Fog.Mode = FogMode.Exp2; env.Fog.Density = 0.09f; env.Fog.UseSkyColor = false; env.Fog.Color = Lin(0x8090a0);
    env.Ambient = Lin(0xc0d0e0) * 1.2f; env.AmbientGround = Lin(0x504030) * 1.2f;
    env.Sun = new DirectionalLight(-Vector3.Normalize(new Vector3(-3, 6, 2)), Lin(0xfff0d8) * 2.0f);
    // scene-wide: a height fog replacing the engine's, and a tint on every surface that a define opts out of
    ShaderGlobals.Fog = "vec3 toFrag = fragPos - viewPos; float d = u_fogDensity * dot(toFrag, u_fogFwd);\n" +
                        "float h = clamp((fragPos.y + 0.5) / 2.0, 0.0, 1.0); float f = (1.0 - exp(-d * d)) * (1.0 - h);\n" +
                        "return mix(color, u_fogColor, f);";
    ShaderGlobals.Hook = new SurfaceHook("m2_tint") { Fragment = "#ifndef NO_TINT\n albedo *= vec3(1.0, 0.55, 0.45);\n#endif" };
    w.Add(Geometry.Plane(60, 60).ToMesh(), Phys(0x909090, 0, 1)).At(0, -1, 0).RotateEuler(-MathF.PI / 2, 0, 0);
    var box = Geometry.Box(0.8f, 2.4f, 0.8f).ToMesh();
    for (int k = 0; k < 8; k++)
    {
        var m = Phys(0xc0c0c0, 0, 0.7f);
        if (k % 2 == 1) m.Define("NO_TINT");
        w.Add(box, m).At(-2.6f + (k % 4) * 1.1f, 0.2f, -1 - (k / 4) * 6);
    }
    var nm = Materials.New(null, Color.White); nm.Shading = MaterialShading.Normal;
    w.Add(Geometry.Sphere(0.6f, 64, 32).ToMesh(), nm).At(1.9f, 0.4f, 0.5f);
    int N = 200;
    var pos = new float[N * 3]; var sz = new float[N];
    for (int k = 0; k < N; k++) { float a = k * 0.37f, r = 0.3f + (k / (float)N) * 1.2f; pos[k * 3] = 1.9f + MathF.Cos(a) * r; pos[k * 3 + 1] = 1.6f + MathF.Sin(a) * r * 0.35f; pos[k * 3 + 2] = -1; sz[k] = 4 + (k % 5) * 3; }
    var pm = Materials.New(null, Color.White).AsUnlit().WithBlend(BlendMode.Alpha);
    pm.DepthWrite = false;
    var pts = new PointsComponent(pos, pm) { SizeAttenuation = false, Fog = false,
        Hook = new SurfaceHook("m2_points")
        {
            Attributes = "float aSize;", Varyings = "float vK;",
            Vertex = "vec4 mv = u_view * u_model * vec4(center, 1.0); size = aSize * 6.0 / -mv.z; vK = aSize / 16.0;",
            Fragment = "float d = length(pointCoord - 0.5); if (d > 0.5) discard; color = vec4(vec3(1.0, 0.8 * vK + 0.2, 0.3) * (1.0 - d), 1.0 - d);",
        } };
    pts.SetAttribute("aSize", sz, 1);
    var po = new SimObject(w.NextId(), "points"); po.AddComponent(pts); w.Add(po);
}

EnvironmentProbe? probe = null;
SimObject? rebakeDome = null;
string rebake = Arg("--rebake", "none");   // probebench under --bench: re-bake every frame (sync) or one stage a frame (sliced)
int frame = 0;

Sketch.Run(setup: w =>
{
    var env = w.Environment;
    var cam = w.Camera;
    cam.Perspective(35, 0.1f, 500f); cam.Position = new Vector3(0, 0, 7.2f); cam.Target = Vector3.Zero;
    switch (sceneName)
    {
        case "env":
        {
            Rig(env, 0x101014);
            probe = new EnvironmentProbe(int.Parse(Arg("--probe", "256")));
            var sw = Stopwatch.StartNew();
            if (Arg("--source", "equirect") == "capture")
            {
                // the same sky as a dome mesh (custom shader evaluating envAt), rendered into the probe by the scene renderer
                var dome = new SimObject(w.NextId(), "sky_dome");
                var domeMat = Materials.Shader("m2_dome", fragment: EnvAtGlsl + @"
void main() { fragColor = vec4(envAt(normalize(v_worldPos)), 1.0); }").WithSide(MaterialSide.Back);
                domeMat.CastShadows = false;
                dome.AddComponent(new MeshComponent(Geometry.Sphere(500f, 128, 64).ToMesh(), domeMat));
                if (Has("--sliced")) { probe.BeginCapture(dome, env, Vector3.Zero); rebakeDome = dome; rebake = "slice-once"; }   // one stage per frame
                else probe.Capture(dome, env, Vector3.Zero);
            }
            else probe.FromEquirect(SkyEquirect());
            Console.WriteLine($"PROBE bake_cpu_ms={probe.LastBakeCpuMs:F2} total_ms={sw.Elapsed.TotalMilliseconds:F2} size={probe.Size} levels={probe.GgxLevels} compute={(probe.UsesCompute ? 1 : 0)}");
            env.Ibl.Probe = probe;
            Spheres(w);
            break;
        }
        case "lights":
        {
            Rig(env, 0x101014);
            env.Ambient = Lin(0x8090b0) * 0.9f; env.AmbientGround = Lin(0x403020) * 0.9f;
            env.Sun = new DirectionalLight(-Vector3.Normalize(new Vector3(-3, 4, 5)), Lin(0xfff0d8) * 2.4f);
            var p = w.AddPointLight(new Vector3(1.6f, 0.4f, 1.4f), Color.White, 6f, 0f, LightFalloff.Physical);
            p.Object.GetComponent<LightComponent>()!.Color = Lin(0xff8040);
            var s = w.AddSpotLight(new Vector3(-2.5f, 2.5f, 3f), new Vector3(-1.2f, -1.1f, 0), Color.White, 30f, 0f,
                                   angleDeg: 2f * 180f / 7f, penumbra: 0.4f, LightFalloff.Physical);
            s.Object.GetComponent<LightComponent>()!.Color = Lin(0x60a0ff);
            Spheres(w);
            break;
        }
        case "fog":
        {
            Rig(env, 0x8090a0, TonemapMode.None, srgb: false);
            env.Fog.Enabled = true; env.Fog.Mode = FogMode.Exp2; env.Fog.Density = 0.045f; env.Fog.UseSkyColor = false; env.Fog.Color = Lin(0x8090a0);
            cam.Position = new Vector3(0, 1.6f, 6); cam.Target = new Vector3(0, 1, -10);
            env.Ambient = Lin(0xc0d0e0) * 1.2f; env.AmbientGround = Lin(0x504030) * 1.2f;
            env.Sun = new DirectionalLight(-Vector3.Normalize(new Vector3(-3, 6, 2)), Lin(0xfff0d8) * 2.0f);
            w.Add(Geometry.Plane(200, 200).ToMesh(), Phys(0x4a5a38, 0, 1)).RotateEuler(-MathF.PI / 2, 0, 0);
            var box = Geometry.Box(1, 2, 1).ToMesh();
            for (int k = 0; k < 12; k++)
                w.Add(box, Phys(0xa08060, 0, 0.8f)).At((k % 2 == 1 ? 1 : -1) * (1.5f + (k % 3) * 0.7f), 1, -2 - k * 3.2f).RotateEuler(0, k * 0.7f, 0);
            break;
        }
        case "hooks":
        {
            Rig(env, 0x101014);
            env.Ambient = Lin(0x8090b0) * 0.8f; env.AmbientGround = Lin(0x403020) * 0.8f;
            env.Sun = new DirectionalLight(-Vector3.Normalize(new Vector3(3, 4, 2)), Lin(0xfff0d8) * 2.6f);
            Hooks(w);
            break;
        }
        case "furnace":
        {
            // white furnace: a uniform environment of radiance 0.5, linear output — energy conservation of the BRDF + IBL
            Rig(env, 0x000000, TonemapMode.None, srgb: false);
            probe = new EnvironmentProbe(64);
            var flat = new float[64 * 32 * 4];
            for (int i = 0; i < flat.Length; i++) flat[i] = (i & 3) == 3 ? 1f : 0.5f;
            probe.FromEquirect(Texture.CreateData("m2_flat", 64, 32, flat, TextureFormat.RGBA, false,
                new TextureOptions { Srgb = false, Smooth = true, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp }));
            env.Ibl.Probe = probe;
            var mesh = Geometry.Sphere(0.48f, 64, 32).ToMesh();
            float[] R = { 0, 0.25f, 0.5f, 0.75f, 1 };
            for (int k = 0; k < 5; k++)
            {
                w.Add(mesh, Phys(0xffffff, 1, R[k])).At((k - 2) * 1.15f, 0.6f, 0);
                w.Add(mesh, Phys(0xffffff, 0, R[k])).At((k - 2) * 1.15f, -0.6f, 0);
            }
            break;
        }
        case "bench":
        {
            // many physical objects lit by a probe + 3 lights (pairs with materials2.js?mode=bench)
            Rig(env, 0x101014);
            probe = new EnvironmentProbe(128);
            probe.FromEquirect(SkyEquirect());
            env.Ibl.Probe = probe;
            env.Sun = new DirectionalLight(-Vector3.Normalize(new Vector3(-3, 4, 5)), Lin(0xfff0d8) * 2.0f);
            var p1 = w.AddPointLight(new Vector3(-3, 1, 3), Color.White, 8f, 0f, LightFalloff.Physical); p1.Object.GetComponent<LightComponent>()!.Color = Lin(0xff8040);
            var p2 = w.AddPointLight(new Vector3(3, -1, 3), Color.White, 8f, 0f, LightFalloff.Physical); p2.Object.GetComponent<LightComponent>()!.Color = Lin(0x4080ff);
            cam.Position = new Vector3(0, 0, 16);
            var mesh = Geometry.Sphere(0.3f, 32, 16).ToMesh();
            int n = int.Parse(Arg("--count", "20"));
            bool shared = Has("--shared");
            var cache = new System.Collections.Generic.Dictionary<string, Material>();
            for (int j = 0; j < n; j++)
                for (int i = 0; i < n; i++)
                {
                    int k = j * n + i;
                    string key = shared ? $"{k % 4}_{i % 5}_{j % 5}" : k.ToString();
                    if (cache.TryGetValue(key, out var cm)) { w.Add(mesh, cm).At((i - (n - 1) / 2f) * 0.75f, (j - (n - 1) / 2f) * 0.42f, 0); continue; }
                    var m = (k % 4) switch
                    {
                        0 => Phys(0xd8b070, 1, (i % 5) / 4f),
                        1 => Phys(0x2a5cc8, 0, (j % 5) / 4f),
                        2 => Phys(0x8a1a1a, 0, 0.6f).WithClearcoat(1f, 0.05f),
                        _ => Phys(0x301018, 0, 0.9f).WithSheen(Lin(0xffb0c0), 0.4f),
                    };
                    cache[key] = m;
                    w.Add(mesh, m).At((i - (n - 1) / 2f) * 0.75f, (j - (n - 1) / 2f) * 0.42f, 0);
                }
            break;
        }
        case "probebench":
        {
            // one EnvironmentProbe.Capture of a sky dome per call (128², MALLEUS's sky/envmap.ts): wall time per bake with
            // the GPU drained (Finish), and the CPU time of issuing it (pairs with materials2.js?mode=probebench)
            Rig(env, 0x101014);
            int size = int.Parse(Arg("--probe", "128"));
            probe = new EnvironmentProbe(size) { Samples = int.Parse(Arg("--samples", "96")), IrradianceSamples = int.Parse(Arg("--isamples", "512")) };
            var dome = new SimObject(w.NextId(), "sky_dome");
            var domeMat = Materials.Shader("m2_dome", fragment: EnvAtGlsl + @"
void main() { fragColor = vec4(envAt(normalize(v_worldPos)), 1.0); }").WithSide(MaterialSide.Back);
            domeMat.CastShadows = false;
            dome.AddComponent(new MeshComponent(Geometry.Sphere(500f, 128, 64).ToMesh(), domeMat));
            for (int i = 0; i < 5; i++) probe.Capture(dome, env, Vector3.Zero);
            Gfx.Ctx.Finish();
            int N = int.Parse(Arg("--n", "30"));
            double cpu = 0;
            var wall = Stopwatch.StartNew();
            for (int i = 0; i < N; i++) { probe.Capture(dome, env, Vector3.Zero); cpu += probe.LastBakeCpuMs; }
            Gfx.Ctx.Finish();
            double ms = wall.Elapsed.TotalMilliseconds / N;
            // time-sliced: one stage per frame — the largest stage is what a frame pays
            double worstStep = 0, sumStep = 0; int steps = 0;
            for (int i = 0; i < N; i++)
            {
                probe.BeginCapture(dome, env, Vector3.Zero);
                while (true) { bool more = probe.Step(); worstStep = Math.Max(worstStep, probe.LastStepCpuMs); sumStep += probe.LastStepCpuMs; steps++; if (!more) break; }
            }
            Gfx.Ctx.Finish();
            long bytes = 0; for (int l = 0; l <= probe.GgxLevels; l++) bytes += 6L * (size >> l) * (size >> l) * 8;
            long src = 0; for (int s2 = size; s2 >= 1; s2 >>= 1) src += 6L * s2 * s2 * 8;
            Console.WriteLine($"PROBEBENCH size={size} bake_ms={ms:F3} cpu_ms={cpu / N:F3} sliced_steps={steps / N} sliced_step_mean_ms={sumStep / steps:F3} sliced_step_max_ms={worstStep:F3} gpu_bytes={bytes + src} (probe {bytes}, capture {src})");
            env.Ibl.Probe = probe;
            w.Add(Geometry.Sphere(1, 32, 16).ToMesh(), Phys(0xffffff, 1, 0.3f));
            rebakeDome = dome;
            break;
        }
        case "lanes":
        {
            Rig(env, 0x101014);
            env.Ambient = Lin(0x8090b0) * 0.8f; env.AmbientGround = Lin(0x403020) * 0.8f;
            env.Sun = new DirectionalLight(-Vector3.Normalize(new Vector3(3, 4, 2)), Lin(0xfff0d8) * 2.6f);
            env.Shadows.Enabled = true;
            Lanes(w, Arg("--lane", "static"));
            break;
        }
        case "textures":
        {
            Rig(env, 0x101014, TonemapMode.None);
            Textures(w);
            break;
        }
        case "hooks2":
        {
            Rig(env, 0x8090a0, TonemapMode.None, srgb: false);
            cam.Position = new Vector3(0, 1.2f, 6); cam.Target = new Vector3(0, 0.4f, -2);
            Hooks2(w);
            break;
        }
        case "glass":
        {
            Rig(env, 0x101014, TonemapMode.None);
            env.Ambient = Lin(0x8090b0) * 1.0f; env.AmbientGround = Lin(0x403020) * 1.0f;
            env.Sun = new DirectionalLight(-Vector3.Normalize(new Vector3(2, 4, 5)), Lin(0xfff0d8) * 2.4f);
            Glass(w);
            break;
        }
        case "prims":
        {
            Rig(env, 0x101014, TonemapMode.None);
            Prims(w);
            break;
        }
        default: throw new ArgumentException("unknown --scene " + sceneName);
    }
    Console.WriteLine($"SCENE {sceneName} backend={(Gfx.IsRhi ? "webgpu" : "gl")}");
},
update: (w, dt) =>
{
    frame++;

    if (probe != null && rebakeDome != null)
    {
        if (rebake == "sync") probe.Capture(rebakeDome, w.Environment, Vector3.Zero);
        else if (rebake == "sliced") { if (!probe.IsBaking) probe.BeginCapture(rebakeDome, w.Environment, Vector3.Zero); probe.Step(); }
        else if (rebake == "slice-once" && probe.IsBaking) { probe.Step(); if (!probe.IsBaking) Console.WriteLine($"SLICED done at frame {frame}"); }
    }
});
