#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Rendering features showcase: physical point & spot lights (more than the old 8), PBR maps,
// vertex colours, emissive + bloom, hemisphere ambient + reflections, a GLSL shader material
// (billboard flame, additive), flat shading and the camera-space overlay layer.
//   dotnet run sketches/render_features_demo.cs -- --shot shots/render_features.png --size 1600x900 --frames 40
using BdvEngine;
using System.Numerics;

ObjectHandle torchLight = null!;
var ring = new List<ObjectHandle>();
float simTime = 0f;   // the sketch's clock: under --fixed-dt the torch flicker and the flame's u_time are deterministic

Sketch.Run(
    title: "Render features",
    setup: w =>
    {
        w.Camera.Perspective(fovDegrees: 60);
        w.Camera.Position = new Vector3(0f, 1.7f, 5.5f);
        w.Camera.LookAt(new Vector3(0, 1.0f, 0));
        var env = w.Environment;
        env.Sky = new Vector3(0.01f, 0.01f, 0.015f);
        env.Ambient = new Vector3(0.05f, 0.055f, 0.075f);
        env.AmbientGround = new Vector3(0.012f, 0.01f, 0.008f);
        env.Reflections.Intensity = 0.6f;
        env.Reflections.Sky = new Vector3(0.5f, 0.45f, 0.4f);
        env.Reflections.Ground = new Vector3(0.06f, 0.05f, 0.04f);
        env.Sun.Color = Vector3.Zero;
        env.Shadows.Enabled = false;
        env.PostFx.Enabled = true;
        env.PostFx.Tonemap = TonemapMode.Aces;
        env.PostFx.Bloom.Threshold = 0.9f;
        env.PostFx.Bloom.Intensity = 0.8f;
        env.PostFx.Vignette = 0.3f;

        // Procedural stone normal map, glTF convention (green up the image); a data texture: linear, repeat, mipmaps.
        const int N = 256;
        var px = new byte[N * N * 4];
        float H(int x, int y) { x = (x + N) % N; y = (y + N) % N; float bx = (x % 64) < 3 || (y % 32) < 3 ? 0f : 1f; return bx * (0.8f + 0.2f * MathF.Sin(x * 0.3f) * MathF.Cos(y * 0.23f)); }
        for (int y = 0; y < N; y++)
            for (int x = 0; x < N; x++)
            {
                var n = Vector3.Normalize(new Vector3((H(x - 1, y) - H(x + 1, y)) * 2f, (H(x, y + 1) - H(x, y - 1)) * 2f, 1f));
                int o = (y * N + x) * 4;
                px[o] = (byte)((n.X * 0.5f + 0.5f) * 255); px[o + 1] = (byte)((n.Y * 0.5f + 0.5f) * 255); px[o + 2] = (byte)((n.Z * 0.5f + 0.5f) * 255); px[o + 3] = 255;
            }
        var stoneNormal = Texture.Create("demo_stone_n", N, N, px, TextureOptions.Data);

        var stone = Materials.New("demo_stone", new Color(120, 112, 104)).WithPbr(0f, 0.85f).WithMaps(normal: stoneNormal).WithUv(new Vector2(4, 4));
        w.Add(Primitives.Plane(12).Mesh, stone);
        w.Add(Primitives.Cube().Mesh, stone).At(0, 2.5f, -3f).Scale(12f, 5f, 0.4f);

        // Metal and flat-shaded spheres, an emissive crystal.
        w.Add(Primitives.Sphere(48, 32).Mesh, Materials.New("demo_gold", new Color(255, 200, 120)).WithPbr(1f, 0.25f)).At(-1.6f, 0.6f, 0.4f).Scale(1.1f);
        w.Add(Primitives.Sphere(10, 7).Mesh, Materials.New("demo_flat", new Color(150, 170, 190)).WithPbr(0f, 0.5f).Flat()).At(1.7f, 0.55f, 0.6f);
        w.Add(Primitives.Cube().Mesh, Materials.New("demo_glow", new Color(30, 40, 60)).WithEmissive(new Vector3(0.3f, 0.7f, 1.6f), 2.5f))
            .At(0f, 0.35f, 1.4f).Scale(0.3f, 0.7f, 0.3f).RotateEuler(0, 0.7f, 0);

        // A vertex-coloured mesh: a quad whose corners carry baked colour/AO.
        var vc = new float[]
        {
            -0.5f, 0, -0.5f, 0, 1, 0, 0, 0,   1.0f, 0.2f, 0.2f, 1,
             0.5f, 0, -0.5f, 0, 1, 0, 1, 0,   0.2f, 1.0f, 0.2f, 1,
             0.5f, 0,  0.5f, 0, 1, 0, 1, 1,   0.2f, 0.3f, 1.0f, 1,
            -0.5f, 0,  0.5f, 0, 1, 0, 0, 1,   0.1f, 0.1f, 0.1f, 1,
        };
        var vcMesh = new Mesh(vc, new ushort[] { 0, 2, 1, 0, 3, 2 }, skinned: false, colors: true);
        w.Add(vcMesh, Materials.New("demo_vc").WithPbr(0f, 0.7f).TwoSided()).At(0.9f, 0.02f, 2.3f).Scale(0.9f);

        // Torch: a stick + a GLSL billboard flame (additive) + a flickering physical point light.
        w.Add(Primitives.Cube().Mesh, Materials.New("demo_wood", new Color(90, 60, 35)).WithPbr(0f, 0.8f)).At(-0.2f, 0.6f, -0.9f).Scale(0.06f, 1.2f, 0.06f);
        var flame = Materials.Shader("demo_flame", vertex: @"
            void main() {
                standardVertex();
                vec3 center = (u_model * vec4(0.0, 0.0, 0.0, 1.0)).xyz;
                vec2 corner = (a_uv - vec2(0.5, 0.0)) * vec2(0.28, 0.5);
                emitWorld(billboard(center, corner));
            }", fragment: @"
            uniform vec3 u_tint;
            void main() {
                vec2 p = v_uv * 2.0 - vec2(1.0, 0.0);
                float n = fbm(vec2(p.x * 2.0, v_uv.y * 3.0 - u_time * 3.0));
                float w = (1.0 - v_uv.y) * 0.55;
                float body = smoothstep(w, w - 0.25, abs(p.x + (n - 0.5) * 0.4 * v_uv.y));
                body *= smoothstep(1.0, 0.4, v_uv.y + (n - 0.5) * 0.3) * smoothstep(0.0, 0.08, v_uv.y);
                vec3 col = mix(u_tint, vec3(1.0, 0.95, 0.8), body * body) * 4.0;
                fragColor = finalColor(col * body, body);
            }", blend: BlendMode.Additive, doubleSided: true).Set("u_tint", new Vector3(1.0f, 0.42f, 0.1f));
        w.Add(Primitives.Plane(1).Mesh, flame).At(-0.2f, 1.22f, -0.9f);
        torchLight = w.AddPointLight(new Vector3(-0.2f, 1.45f, -0.75f), new Color(255, 150, 70), 14f, 9f, LightFalloff.Physical);

        // A cold spot light from above-right and a ring of 24 small coloured lights (more than the old cap of 8).
        w.AddSpotLight(new Vector3(3f, 4f, 2f), new Vector3(1.5f, 0f, 0.5f), new Color(160, 190, 255), 40f, 12f, angleDeg: 35f, penumbra: 0.4f);
        for (int i = 0; i < 24; i++)
        {
            float a = i / 24f * MathF.Tau;
            var c = Color.FromFloats(0.5f + 0.5f * MathF.Cos(a), 0.5f + 0.5f * MathF.Cos(a + 2.1f), 0.5f + 0.5f * MathF.Cos(a + 4.2f));
            ring.Add(w.AddPointLight(new Vector3(MathF.Cos(a) * 4.5f, 0.15f, MathF.Sin(a) * 2.2f - 0.5f), c, 0.6f, 2.2f, LightFalloff.Physical));
        }

        // First-person overlay: a blade held at the lower right, in camera space (camera looks down -Z).
        var steel = Materials.New("demo_steel", new Color(200, 205, 215)).WithPbr(1f, 0.3f);
        w.AddOverlay(Primitives.Cube().Mesh, steel).At(0.32f, -0.22f, -0.7f).Scale(0.03f, 0.55f, 0.008f).RotateEuler(0.35f, 0f, -0.45f);
        w.AddOverlay(Primitives.Cube().Mesh, Materials.New("demo_leather", new Color(70, 40, 25)).WithPbr(0f, 0.7f))
            .At(0.42f, -0.43f, -0.62f).Scale(0.035f, 0.14f, 0.035f).RotateEuler(0.35f, 0f, -0.45f);
    },
    update: (w, dt) =>
    {
        // simulation time, not GlslMeshShader's wall clock: a capture must not depend on how long the frames took
        // (the slower debug wgpu-native reached the --shot frame later and lit the torch differently)
        simTime += (float)dt;
        GlslMeshShader.TimeOverride = simTime;
        float t = simTime;
        var lc = torchLight.Object.GetComponent<LightComponent>()!;
        lc.Intensity = 14f * (0.85f + 0.15f * MathF.Sin(t * 11f) * MathF.Sin(t * 7.3f));
    });
