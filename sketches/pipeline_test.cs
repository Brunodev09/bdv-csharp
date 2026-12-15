#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property AllowUnsafeBlocks=true
// [pipeline] The frame pipeline's gate scenes (tools/check_pipeline.cs). Each mode has a three.js twin in
// tools/baselines/three/pages/pipeline_<mode>.js rendering the same geometry, colours and passes in Chrome.
//
//   dotnet run sketches/pipeline_test.cs -- --mode composer --shot /tmp/p.png --size 800x450 --nostats
//   modes: composer | viewmodel | soft | ripple | mirror | volume      flags: --msaa N  --stats  --legacy (pipeline off)
//          --bench N (print a [pipe] stats line every frame after N)   --fixedres (mirror: three's fixed 384² target)
using BdvEngine;
using System;
using System.Globalization;
using System.Numerics;

var cli = Environment.GetCommandLineArgs();
string mode = Arg("--mode") ?? "composer";
int msaa = (int)Num("--msaa", mode is "soft" or "ripple" or "viewmodel" ? 4 : 0);
bool stats = Has("--stats");
int frame = 0;
PlanarReflection? mirror = null;
VolumeBake? vol = null;
RenderTarget? rt2d = null, rtArr = null, rt3d = null;
GpuReadbackRequest? req = null;
float[]? sync2d = null;
TimeSpan cpu0 = default; long wall0 = 0, alloc0 = 0;

Sketch.Run(setup: w =>
{
    GlslMeshShader.TimeOverride = 1.25f;
    var cam = w.Camera;
    cam.Perspective(fovDegrees: 50, near: 0.1f, far: 500f);
    cam.Position = new Vector3(4, 3, 6); cam.Target = new Vector3(0, 0.5f, 0);
    var env = w.Environment;
    env.Fog.Enabled = false; env.SkyGradient.Enabled = false; env.Shadows.Enabled = false;
    env.Sky = Vector3.Zero;   // (MALLEUS clears to black)
    var rp = env.Pipeline;
    rp.Enabled = !Has("--legacy");
    rp.Msaa = msaa;
    rp.Stats.GpuTiming = stats && !Has("--frametimer");
    rp.Stats.FrameGpuTiming = Has("--frametimer") && !Has("--quiet");   // (--quiet: no timers, for the allocation count)

    switch (mode)
    {
        case "composer": Composer(w); break;
        case "viewmodel": ViewModel(w); break;
        case "soft": Soft(w); break;
        case "ripple": Ripple(w); break;
        case "mirror": Mirror(w); break;
        case "volume": Volume(w); break;
        case "targets": Targets(w); break;
        case "dread": Dread(w); break;
        case "vmlit": VmLit(w); break;
        case "vmshadow": VmShadow(w); break;
    }
}, update: (w, dt) =>
{
    frame++;
    if (vol != null && !vol.Done) vol.Step(4);
    if ((stats || Has("--frametimer")) && !Has("--quiet") && frame > (int)Num("--bench", 20)) Console.WriteLine("[pipe] " + w.Environment.Pipeline.Stats);
    // process CPU (every thread) per frame over the measured frames
    int b0 = (int)Num("--bench", 20), b1 = (int)Num("--frames", 30) - 2;
    if (Has("--frametimer") && frame == b0) { cpu0 = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime; wall0 = System.Diagnostics.Stopwatch.GetTimestamp(); alloc0 = GC.GetAllocatedBytesForCurrentThread(); }
    if (Has("--frametimer") && frame == b1)
    {
        var dc = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime - cpu0;
        double wall = System.Diagnostics.Stopwatch.GetElapsedTime(wall0).TotalMilliseconds;
        long alloc = GC.GetAllocatedBytesForCurrentThread() - alloc0;
        Console.WriteLine($"[cpu] procMsPerFrame={dc.TotalMilliseconds / (b1 - b0):F3} wallMsPerFrame={wall / (b1 - b0):F3} allocBytesPerFrame={alloc / (double)(b1 - b0):F1}");
    }
    if (mode == "targets") TargetsTick(w);
    if (mirror != null && frame == 25) Console.WriteLine($"[mirror] {mirror.Width}x{mirror.Height} rendered={mirror.RenderedThisFrame} bytes={mirror.TargetBytes}");
});

// ── scenes ─────────────────────────────────────────────────────────────────────────────────────────────────────────────

void Floor(World w, int hex = 0x707060) => w.Add(Quad(20, 20), Flat("floor" + hex, Lin(hex))).RotateEuler(-MathF.PI / 2, 0, 0);

void Boxes(World w)
{
    int[] cols = { 0xd04030, 0x30a050, 0x3050d0, 0xd0b030 };
    for (int i = 0; i < 4; i++)
    {
        float h = 0.6f + i * 0.3f;
        w.Add(Mesh.Cube(), Flat("box" + i, Lin(cols[i]))).At(-1.5f + i, h / 2, 1.2f - i * 0.4f).Scale(0.6f, h, 0.6f);
    }
}

void Composer(World w)
{
    Floor(w); Boxes(w);
    w.Add(Mesh.Cube(), Flat("hot", new Vector3(4.0f, 2.6f, 1.2f))).At(0.6f, 1.6f, -0.6f).Scale(1.2f, 0.25f, 0.25f);
    w.Add(Mesh.Cube(), Flat("hot2", new Vector3(0.6f, 1.8f, 5.0f))).At(-1.8f, 0.9f, -1.2f).Scale(0.2f, 1.8f, 0.2f);
    var post = w.Environment.Pipeline.Post;
    post.Add(new BloomEffect { Strength = 0.8f, Radius = 0.4f, Threshold = 0.85f });
    post.Add(new ShaderEffect("warp", EffectStage.Distort, PostSnippets.Warp)).Set("amount", 0.6f).Set("phase", 1.3f);
    post.Add(new ShaderEffect("split", EffectStage.Gather, PostSnippets.Split)).Set("amount", 0.004f);
    post.Add(new ShaderEffect("dread", EffectStage.Color, PostSnippets.Dread)).Set("vignette", 0.55f).Set("tunnel", 0.25f).Set("redEdge", 0.3f);
    post.Add(new ToneMapEffect { Curve = TonemapMode.AgX });
    if (msaa <= 1) post.Add(new FxaaEffect());
}

// MALLEUS's grade (gfx/renderer.ts GradeShader + dread/post.ts layers + angels/melt.ts) as separate native effects: the warp,
// one gather (chromatic split + edge blur + sharpen), bloom, five dread layers, the grade, AgX — fused into ONE pass; the
// reality-tear melt (a distortion over the graded image) and FXAA into a second.
void Dread(World w)
{
    Floor(w); Boxes(w);
    w.Add(Mesh.Cube(), Flat("hot", new Vector3(4.0f, 2.6f, 1.2f))).At(0.6f, 1.6f, -0.6f).Scale(1.2f, 0.25f, 0.25f);
    var post = w.Environment.Pipeline.Post;
    post.Add(new ShaderEffect("warp", EffectStage.Distort, PostSnippets.Warp)).Set("amount", 0.6f).Set("phase", 1.3f);
    post.Add(new ShaderEffect("split_blur_sharpen", EffectStage.Gather, @"
uniform float $split, $blur, $sharpen;
vec3 $gather(vec2 uv) {
    vec2 c = uv - 0.5; float r = length(c * vec2(u_aspect, 1.0)) * 0.85;
    vec2 ca = c * $split;
    vec3 col = vec3(bdvInput(uv + ca).r, bdvInput(uv).g, bdvInput(uv - ca).b);
    float m = $blur * smoothstep(0.22, 0.8, r);
    if (m > 0.002) {
        vec3 acc = vec3(0.0);
        for (int i = 0; i < 16; i++) { float fi = float(i); float a = fi * 2.39996; float rr = sqrt((fi + 0.5) / 16.0);
            vec2 q = uv + vec2(cos(a), sin(a)) * rr * vec2(1.0 / u_aspect, 1.0) * m * 0.016; acc += bdvInput(q).rgb; }
        col = mix(col, acc / 16.0, min(1.0, m * 1.6));
    }
    vec3 b = bdvInput(uv).rgb;
    vec3 n = bdvInput(uv + vec2(u_texel.x, 0.0)).rgb + bdvInput(uv - vec2(u_texel.x, 0.0)).rgb + bdvInput(uv + vec2(0.0, u_texel.y)).rgb + bdvInput(uv - vec2(0.0, u_texel.y)).rgb;
    return col + clamp(bdvLuma(b * 4.0 - n) * $sharpen, -0.045, 0.045);
}")).Set("split", 0.004f).Set("blur", 0.4f).Set("sharpen", 0.2f);
    post.Add(new BloomEffect { Strength = 0.32f, Radius = 0.6f, Threshold = 0.92f, MaxLuminance = 6f, AntiFlicker = true });
    post.Add(new VignetteEffect { Amount = 0.55f });
    post.Add(new ShaderEffect("tunnel", EffectStage.Color, "uniform float $a; vec3 $apply(vec3 c, vec2 uv) { float r = length((uv - 0.5) * vec2(u_aspect, 1.0)) * 0.85; return c * (1.0 - $a * smoothstep(0.25, 0.75, r)); }")).Set("a", 0.2f);
    post.Add(new ShaderEffect("redEdge", EffectStage.Color, "uniform float $a; vec3 $apply(vec3 c, vec2 uv) { float r = length((uv - 0.5) * vec2(u_aspect, 1.0)) * 0.85; return mix(c, vec3(0.3, 0.0, 0.0) * (0.5 + bdvLuma(c)), $a * smoothstep(0.3, 0.95, r)); }")).Set("a", 0.3f);
    post.Add(new GrainEffect { Amount = 0.035f });
    post.Add(new FadeEffect { Amount = 0.1f });
    post.Add(new GradeEffect { Saturation = 0.9f, Contrast = 1.06f, ShadowTint = new Vector3(0.93f, 0.98f, 1.06f), HighlightTint = new Vector3(1.05f, 1f, 0.94f) });
    post.Add(new ToneMapEffect { Curve = TonemapMode.AgX });
    post.Add(new ShaderEffect("melt", EffectStage.Distort, "uniform float $m; vec2 $distort(vec2 uv) { return uv + vec2(sin(uv.y * 23.0 + u_time * 2.1) * 0.006, 0.0) * $m; }")).Set("m", 0.5f);
    post.Add(new FxaaEffect());
}

// a view-model pass lit ONLY by a point light of the world pass (the sun and the ambient are black): the light reaches the
// held box through the shared frame state (no light walk in the view pass). --nolight: the same frame without the lamp.
void VmLit(World w)
{
    var env = w.Environment;
    env.Sun.Color = Vector3.Zero; env.Ambient = Vector3.Zero; env.AmbientGround = null; env.Reflections.Intensity = 0;
    var cam = w.Camera;
    cam.Position = new Vector3(0, 1.5f, 4); cam.Target = new Vector3(0, 1.5f, 0);
    // [malleus-glue2] --maskleak: the world pass also draws a depth-only body (ColorWrite = false: a shadow proxy, MALLEUS's
    // exorcist body) as the world pass's only draw (no floor: nothing drawn after it resets the state) — its colour mask
    // must not leak into the view-model pass (REQUESTS #70)
    if (Has("--maskleak"))
    {
        // skinned, as MALLEUS's body is: the skinned lane is the last opaque lane and ends without restoring raw state
        var pm = Materials.New("vml_proxy", new Color(200, 200, 200)).WithPbr(0, 0.9f); pm.ColorWrite = false; MaterialManager.Register(pm);
        var src = Geometry.Box(0.4f, 1.8f, 0.3f, 1, 4, 1).Translate(0, 0.9f, 0).ToMesh();
        var v = src.VertexData; int n = src.VertexCount; var kv = new float[n * Mesh.SkinnedFloatsPerVertex];
        for (int i = 0; i < n; i++) { for (int k = 0; k < 8; k++) kv[i * 16 + k] = v[i * src.Stride + k]; kv[i * 16 + 12] = 1; }
        var idx = src.Indices32.Length > 0 ? src.Indices32.ToArray() : System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Select(src.Indices16.ToArray(), x => (uint)x));
        var node = new SimObject(w.NextId(), "vml_proxy"); node.Transform.Position = new Vector3(-1.2f, 0.3f, 0);
        var j0 = new SimObject(w.NextId(), "j0"); node.AddChild(j0); w.Add(node);
        node.AddComponent(new SkinnedMeshComponent(new Mesh(kv, idx, skinned: true), pm.Name, Skin.Bind(node, j0)));
    }
    else w.Add(Primitives.Plane(20)).Material(Materials.Standard("vml_floor", new Color(150, 150, 150)));
    if (!Has("--nolight")) w.AddPointLight(new Vector3(0.5f, 1.45f, 3.85f), new Color(255, 230, 200), intensity: 6f, range: 6f);
    var heldMat = Materials.Standard("vml_held", new Color(220, 80, 60));
    Matrix4x4.Invert(cam.ViewMatrix, out var camWorld);
    var t = (Matrix4x4.CreateTranslation(0.35f, -0.3f, -0.9f) * camWorld).Translation;
    var held = w.Add(Mesh.Cube()).Material(heldMat).At(t).Scale(0.25f, 0.25f, 0.6f);
    held.Object.Layers = 1u << 1;
    w.Environment.Pipeline.AddPass(new CameraPass("viewmodel", 1u << 1) { FieldOfView = 58, Near = 0.01f, Far = 8, ClearDepth = true });
    w.Environment.Pipeline.Post.Add(new ToneMapEffect { Curve = TonemapMode.AgX });
}

// [merge] a view-model pass shadowed through the world pass's cascades (--light sun) or point cubes (--light point);
// --nooccluder removes the caster, so the gate compares the held box's brightness with and without it.
void VmShadow(World w)
{
    var env = w.Environment;
    env.Ambient = Vector3.Zero; env.AmbientGround = null; env.Reflections.Intensity = 0;
    bool sun = (Arg("--light") ?? "sun") == "sun";
    var cam = w.Camera;
    cam.Position = new Vector3(0, 1.5f, 4); cam.Target = new Vector3(0, 1.5f, 0);
    w.Add(Primitives.Plane(20)).Material(Materials.Standard("vms_floor", new Color(150, 150, 150)));
    var heldMat = Materials.Standard("vms_held", new Color(220, 80, 60));
    Matrix4x4.Invert(cam.ViewMatrix, out var camWorld);
    var t = (Matrix4x4.CreateTranslation(0.35f, -0.3f, -0.9f) * camWorld).Translation;   // ≈ (0.35, 1.2, 3.1)
    var held = w.Add(Mesh.Cube()).Material(heldMat).At(t).Scale(0.25f, 0.25f, 0.6f);
    if (!Has("--worldheld")) held.Object.Layers = 1u << 1;   // --worldheld: draw it in the world pass (control)
    var occMat = Materials.Standard("vms_occ", new Color(40, 40, 40));
    env.Shadows.Enabled = true; env.Shadows.Strength = 1f;   // full shadow: a shadowed held box goes black
    if (sun)
    {
        env.Shadows.Cascades = 2;
        env.Sun.Color = Vector3.One; env.Sun.Direction = Vector3.Normalize(new Vector3(0, -1, -1));   // travels down, away from the camera
        // a roof above and behind the player, upstream of the held box along the sun ray (out of the world camera's view)
        if (!Has("--nooccluder")) w.Add(Mesh.Cube()).Material(occMat).At(t + new Vector3(0, 1.4f, 1.4f)).Scale(2f, 0.1f, 2f);
    }
    else
    {
        env.Sun.Color = Vector3.Zero;
        var lampPos = t + new Vector3(0, 0.8f, 0.8f);
        var lamp = w.AddPointLight(lampPos, new Color(255, 230, 200), 6f, 6f);
        var lc = lamp.Object.GetComponent<LightComponent>()!;
        lc.CastShadows = true; lc.ShadowNear = 0.05f;
        if (!Has("--nooccluder")) w.Add(Mesh.Cube()).Material(occMat).At(t + new Vector3(0, 0.4f, 0.4f)).Scale(0.5f, 0.05f, 0.5f);
    }
    w.Environment.Pipeline.AddPass(new CameraPass("viewmodel", 1u << 1) { FieldOfView = 58, Near = 0.01f, Far = 8, ClearDepth = true });
    w.Environment.Pipeline.Post.Add(new ToneMapEffect { Curve = TonemapMode.AgX });
}

void ViewModel(World w)
{
    var cam = w.Camera;
    cam.Position = new Vector3(0, 1.5f, 4); cam.Target = new Vector3(0, 1.5f, 0);
    Floor(w);
    w.Add(Mesh.Cube(), Flat("wall", Lin(0x8a8070))).At(0, 1.5f, 2.6f).Scale(6, 3, 0.2f);
    w.Add(Mesh.Cube(), Flat("box_far", Lin(0x3050d0))).At(-1.2f, 0.5f, 1.5f).Scale(0.6f, 1f, 0.6f);
    // the held thing: camera space (0.35, -0.3, -0.5 .. -2.3): reaches through the wall 1.4 m ahead — drawn over it
    var vmLocal = Matrix4x4.CreateScale(0.25f, 0.25f, 1.8f) * Matrix4x4.CreateTranslation(0.35f, -0.3f, -1.4f);
    Matrix4x4.Invert(cam.ViewMatrix, out var camWorld);
    var held = w.Add(Mesh.Cube(), Flat("held", Lin(0xd04030)));
    Matrix4x4.Decompose(vmLocal * camWorld, out var sc, out var rot, out var tr);
    held.At(tr).Scale(sc.X, sc.Y, sc.Z);
    held.Object.Layers = 1u << 1;
    w.Environment.Pipeline.AddPass(new CameraPass("viewmodel", 1u << 1) { FieldOfView = 58, Near = 0.01f, Far = 8, ClearDepth = true });
    w.Environment.Pipeline.Post.Add(new ToneMapEffect { Curve = TonemapMode.AgX });
}

void Soft(World w)
{
    Floor(w); Boxes(w);
    var soft = Materials.Shader("pl_soft", SceneTextures.Glsl + @"
uniform vec3 u_c;
void main() {
    vec2 d = v_uv - 0.5;
    float a = 0.65 * smoothstep(0.5, 0.2, length(d)) * bdvSoftFade(v_viewDepth, 0.6);
    fragColor = vec4(u_c, a);
}", blend: BlendMode.Alpha, doubleSided: true).Set("u_c", new Vector3(1.0f, 0.55f, 0.18f))
        .Set("u_sceneDepth", SceneTextures.Depth).Set("u_sceneColor", SceneTextures.Color);
    soft.CastShadows = false;
    float[] xs = { -1.5f, 0.0f, 1.3f };
    for (int i = 0; i < 3; i++)
    {
        var q = w.Add(Quad(1.8f, 1.8f), soft).At(xs[i], 0.55f, 1.0f - i * 0.4f);
        q.Object.Layers = 1u << 2;
    }
    w.Environment.Pipeline.AddPass(new CameraPass("fx", 1u << 2) { ReadsScene = true });
    w.Environment.Pipeline.Post.Add(new ToneMapEffect { Curve = TonemapMode.AgX });
}

void Ripple(World w)
{
    Floor(w); Boxes(w);
    // stripes behind, so the refraction has something to bend
    for (int i = 0; i < 9; i++)
        w.Add(Mesh.Cube(), Flat("stripe" + (i & 1), Lin((i & 1) == 0 ? 0xe8e0d0 : 0x202830))).At(-2f + i * 0.5f, 1.5f, -2.5f).Scale(0.5f, 3f, 0.1f);
    var ripple = Materials.Shader("pl_ripple", SceneTextures.Glsl + @"
uniform float u_str, u_r, u_w;
void main() {
    vec2 d = v_uv - 0.5; float r = length(d) * 2.0;
    float band = exp(-pow((r - u_r) / u_w, 2.0)) * smoothstep(1.0, 0.82, r);
    band *= bdvSoftFade(v_viewDepth, 0.4);
    if (band < 0.01) discard;
    vec2 dir = d / max(length(d), 1e-3);
    float px = u_str * band * clamp(42.0 / max(v_viewDepth, 0.6), 3.0, 30.0);
    vec2 suv = (gl_FragCoord.xy + dir * px) * u_sceneInfo.xy;
    fragColor = vec4(bdvSceneColor(suv) * band, band);
}", blend: BlendMode.Alpha, doubleSided: true).Set("u_str", 1.0f).Set("u_r", 0.55f).Set("u_w", 0.16f)
        .Set("u_sceneDepth", SceneTextures.Depth).Set("u_sceneColor", SceneTextures.Color);
    ripple.CustomBlend = new BlendState(BlendFactor.One, BlendFactor.OneMinusSrcAlpha);
    var q = w.Add(Quad(2.4f, 2.4f), ripple).At(0.2f, 1.1f, 1.6f).LookAt(w.Camera.Position);
    q.Object.Layers = 1u << 2;
    w.Environment.Pipeline.AddPass(new CameraPass("fx", 1u << 2) { ReadsScene = true });
    w.Environment.Pipeline.Post.Add(new ToneMapEffect { Curve = TonemapMode.AgX });
}

void Mirror(World w)
{
    var cam = w.Camera;
    cam.Position = new Vector3(1.2f, 2.2f, 5.2f); cam.Target = new Vector3(0, 0.8f, 0);
    Floor(w); Boxes(w);
    w.Add(Mesh.Cube(), Flat("frame", Lin(0x806040))).At(0, 1.3f, -1.56f).Scale(2.3f, 1.9f, 0.08f);
    var m = w.Add(Quad(2.0f, 1.6f), PlanarReflection.SurfaceMaterial("pl_mirror")).At(0, 1.3f, -1.5f);
    mirror = new PlanarReflection { Tint = Lin(0xb8b2a6), ClipBias = 0.003f, Msaa = (int)Num("--reflmsaa", 4), FixedResolution = Has("--fixedres") ? 384 : 0 };
    m.Object.AddComponent(mirror);
    w.Environment.Pipeline.Post.Add(new ToneMapEffect { Curve = TonemapMode.AgX });
}

void Volume(World w)
{
    var cam = w.Camera;
    cam.Position = new Vector3(0, 0, 5); cam.Target = Vector3.Zero;
    w.Environment.Sky = Vector3.Zero;
    // an 8³ RGBA8 volume from bytes (three Data3DTexture)
    const int N = 8;
    var data = new byte[N * N * N * 4];
    for (int z = 0; z < N; z++) for (int y = 0; y < N; y++) for (int x = 0; x < N; x++)
    {
        int o = ((z * N + y) * N + x) * 4;
        data[o] = (byte)(x * 32); data[o + 1] = (byte)(y * 32); data[o + 2] = (byte)(z * 32); data[o + 3] = 255;
    }
    Texture tv;
    unsafe { fixed (byte* p = data) tv = Texture.Create3D("pl_vol8", N, N, N, TextureFormat.RGBA, TexelType.UnsignedByte, p,
        new TextureOptions { Srgb = false, Smooth = true, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Repeat, WrapT = TextureWrap.Repeat, WrapR = TextureWrap.Repeat }, register: false); }
    // a 16³ volume baked on the GPU (compute on WebGPU, slice passes on GL)
    vol = new VolumeBake("pl_bake", 16, 16, 16, "vec4 bake(vec3 p) { float r = length(p - 0.5); return vec4(step(r, 0.42), fract(p.x * 3.0), p.z, 1.0); }")
    { Wrap = TextureWrap.Repeat };
    if (!Has("--progressive")) vol.Run();
    // a 32² 2D bake (full-screen pass into a render texture)
    var flat = new RenderTexture("pl_flat", 32, 32, RenderTextureFormat.Rgba8);
    using (var fill = new FullscreenPass("pl_flatfill", "in vec2 v_uv; out vec4 fragColor; void main() { fragColor = vec4(v_uv, 0.5, 1.0); }")) fill.Draw(flat);
    var mat = Materials.Shader("pl_volume", @"
uniform sampler3D uVol, uRT; uniform sampler2D uFlat; uniform float uW;
void main() {
    vec2 vUv = v_uv; vec2 p = vUv * 2.0; vec4 c;
    if (vUv.x < 0.5 && vUv.y < 0.5) c = texture(uVol, vec3(p * 1.5, uW));
    else if (vUv.y < 0.5) c = textureLod(uVol, vec3(p.x - 1.0, p.y, fract(vUv.x * 4.0)), 0.0);
    else if (vUv.x < 0.5) c = texture(uRT, vec3(p.x, p.y - 1.0, uW + 0.17));
    else if (vUv.x < 0.75) c = textureLod(uRT, vec3(p.x * 2.0, p.y - 1.0, fract(vUv.y * 3.0)), 0.0);
    else c = texture(uFlat, p - vec2(1.5, 1.0));
    fragColor = vec4(c.rgb, 1.0);
}").Set("uVol", tv).Set("uRT", vol.Texture).Set("uFlat", flat.Texture).Set("uW", 0.3f);
    w.Add(Quad(4, 4), mat);
    w.Environment.Pipeline.Post.Add(new ToneMapEffect { Curve = TonemapMode.None, Srgb = false, Gamma = 0 });
}

// render-to-texture: 2D (MSAA + depth), 2D array layers, 3D slices, sync + async readback, the compute bake read back
void Targets(World w)
{
    Floor(w); Boxes(w);
    w.Environment.Pipeline.Post.Add(new ToneMapEffect { Curve = TonemapMode.AgX });
    vol = new VolumeBake("pl_bake_t", 16, 16, 16, "vec4 bake(vec3 p) { float r = length(p - 0.5); return vec4(step(r, 0.42), fract(p.x * 3.0), p.z, 1.0); }");
    vol.Run();
}
void TargetsTick(World w)
{
    if (frame == 3)
    {
        var top = new Camera(); top.Perspective(40, 0.1f, 100); top.Position = new Vector3(0, 12, 0.01f); top.Target = Vector3.Zero;
        rt2d = new RenderTarget("pl_rt2d", 128, 128, msaa: 4);
        rt2d.Render(w.Scene, top, w.Environment);
        sync2d = rt2d.ReadPixels();
        req = rt2d.ReadPixelsAsync();
        rtArr = new RenderTarget("pl_rtarr", 32, 32, layers: 3, kind: RenderTargetKind.Array2D, depth: false);
        var cams = new[] { new Vector4(1, 0, 0, 1), new Vector4(0, 1, 0, 1), new Vector4(0, 0, 1, 1) };
        for (int i = 0; i < 3; i++) { rtArr.ClearColor = cams[i]; rtArr.Render(w.Scene, top, w.Environment, layer: i, layerMask: 0); }
        rt3d = new RenderTarget("pl_rt3d", 16, 16, layers: 4, kind: RenderTargetKind.Volume3D, depth: false);
        using var pass = new FullscreenPass("pl_slice", "uniform float u_z; in vec2 v_uv; out vec4 fragColor; void main() { fragColor = vec4(v_uv, u_z, 1.0); }");
        for (int z = 0; z < 4; z++) rt3d.Draw(pass.Set("u_z", z * 0.25f), z);
        // the 2D target saw the floor in the middle: its linear colour
        var floor = Lin(0x707060);
        int c = (64 * 128 + 64) * 4;
        bool floorOk = MathF.Abs(sync2d[c] - floor.X) < 0.01f && MathF.Abs(sync2d[c + 1] - floor.Y) < 0.01f && MathF.Abs(sync2d[c + 2] - floor.Z) < 0.01f;
        Console.WriteLine($"[targets] 2d msaa={rt2d.Samples} centre=({sync2d[c]:F3},{sync2d[c + 1]:F3},{sync2d[c + 2]:F3}) floor={floorOk}");
        bool layersOk = true;
        for (int i = 0; i < 3; i++) { var px = rtArr.ReadPixels(i); layersOk &= MathF.Abs(px[i] - 1f) < 1e-3f && MathF.Abs(px[(i + 1) % 3]) < 1e-3f; }
        Console.WriteLine($"[targets] array layers={layersOk}");
        var s2 = rt3d.ReadPixels(2);
        int q = (5 * 16 + 9) * 4;
        bool sliceOk = MathF.Abs(s2[q] - 9.5f / 16) < 2e-3f && MathF.Abs(s2[q + 1] - 5.5f / 16) < 2e-3f && MathF.Abs(s2[q + 2] - 0.5f) < 2e-3f;
        Console.WriteLine($"[targets] volume slices={sliceOk} ({s2[q]:F4},{s2[q + 1]:F4},{s2[q + 2]:F4})");
        // the compute (WebGPU) / slice (GL) bake against the same function on the CPU
        var b = vol!.ReadSlice(11);
        int bad = 0;
        for (int y = 0; y < 16; y++) for (int x = 0; x < 16; x++)
        {
            var p = new Vector3((x + 0.5f) / 16, (y + 0.5f) / 16, 11.5f / 16);
            float r = (p - new Vector3(0.5f)).Length();
            var e = new Vector4(r <= 0.42f ? 1 : 0, p.X * 3 - MathF.Floor(p.X * 3), p.Z, 1);
            int o = (y * 16 + x) * 4;
            if (Math.Abs(b[o] - e.X * 255) > 1.01f || Math.Abs(b[o + 1] - e.Y * 255) > 1.01f || Math.Abs(b[o + 2] - e.Z * 255) > 1.01f) bad++;
        }
        Console.WriteLine($"[targets] bake compute={vol.UsedCompute} mismatches={bad}");
    }
    if (req != null && req.Pending && req.Poll())
    {
        int diff = 0;
        var d = req.Data;   // half floats
        for (int i = 0; i < 128 * 128 * 4; i++) if (Math.Abs((float)BitConverter.ToHalf(d.Slice(i * 2, 2)) - sync2d![i]) > 1e-3f) diff++;
        Console.WriteLine($"[targets] async frames={req.Frames} equal={diff == 0}");
    }
}

// ── helpers ────────────────────────────────────────────────────────────────────────────────────────────────────────────

static Material Flat(string name, Vector3 lin) =>
    Materials.Shader("pl_" + name, "uniform vec3 u_c; void main() { fragColor = vec4(u_c, 1.0); }").Set("u_c", lin);

static Vector3 Lin(int hex)
{
    static float L(int c) { float s = c / 255f; return s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f); }
    return new Vector3(L((hex >> 16) & 255), L((hex >> 8) & 255), L(hex & 255));
}

// An XY quad (w × h) facing +Z, uv (0,0) at the bottom left (three.js PlaneGeometry).
static Mesh Quad(float w, float h)
{
    float x = w / 2, y = h / 2;
    var v = new float[]
    {
        -x, -y, 0, 0, 0, 1, 0, 0,
         x, -y, 0, 0, 0, 1, 1, 0,
         x,  y, 0, 0, 0, 1, 1, 1,
        -x,  y, 0, 0, 0, 1, 0, 1,
    };
    return new Mesh(v, new ushort[] { 0, 1, 2, 0, 2, 3 });
}

string? Arg(string name) { int i = Array.IndexOf(cli, name); return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : null; }
bool Has(string name) => Array.IndexOf(cli, name) >= 0;
float Num(string name, float d) => Arg(name) is { } s && float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : d;

static class PostSnippets
{
    public const string Warp = @"
uniform float $amount, $phase;
vec2 $distort(vec2 uv) {
    vec2 c = uv - 0.5; float r = length(c * vec2(u_aspect, 1.0)) * 0.85;
    return uv + c * $amount * 0.03 * sin($phase * 1.3 + r * 6.0) * smoothstep(0.2, 0.8, r);
}";
    public const string Split = @"
uniform float $amount;
vec3 $gather(vec2 uv) { vec2 d = (uv - 0.5) * $amount * 2.0; return vec3(bdvInput(uv + d).r, bdvInput(uv).g, bdvInput(uv - d).b); }";
    public const string Dread = @"
uniform float $vignette, $tunnel, $redEdge;
vec3 $apply(vec3 col, vec2 uv) {
    vec2 c = uv - 0.5; float r = length(c * vec2(u_aspect, 1.0)) * 0.85;
    float l = dot(col, vec3(0.2126, 0.7152, 0.0722));
    float vig = smoothstep(1.05, 0.2, r * (1.0 + $tunnel * 0.9));
    col *= mix(1.0 - $vignette, 1.0, vig);
    col *= 1.0 - $tunnel * smoothstep(0.25, 0.75, r);
    col = mix(col, vec3(0.30, 0.0, 0.0) * (0.5 + l), $redEdge * smoothstep(0.3, 0.95, r));
    return col;
}";
}
