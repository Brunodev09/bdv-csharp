#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// UnrealBloomPass used by hand (pairs with threejs-ref/pages/three_rt_bloom.js), Delvehold's pixel.ts pattern in miniature:
// scene → low-res HalfFloat target (+ depth texture), a composite full-screen quad copying it into outRT, bloom.setSize +
// bloom.render(renderer, sceneRT, outRT, dt, false), then a nearest-upscale output quad (tone mapping + sRGB) to the screen.
// --zoom 3 --bloom 0 --perf (prints the CPU cost of the frame's passes)
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;

ThreeApp.Run(app =>
{
    var renderer = app.renderer;
    string P(string k, string d) => app.@params.TryGetValue(k, out var v) ? v : d;
    double W = window.innerWidth, H = window.innerHeight, Z = double.Parse(P("zoom", "3"));
    renderer.toneMapping = NeutralToneMapping;
    double lowW = Math.ceil(W / Z), lowH = Math.ceil(H / Z);
    var scene = new Scene();
    scene.background = new Color(0x1c1b21);
    var cam = new PerspectiveCamera(40, W / H, 0.5, 40);
    cam.position.set(0, 5, 9); cam.lookAt(0, 0.6, 0);
    scene.add(new HemisphereLight(0xe2e4f0, 0x5e5446, 1.3));
    var sun = new DirectionalLight(0xfff0dc, 1.9); sun.position.set(-3, 7, 3); scene.add(sun);
    var ground = new Mesh(new PlaneGeometry(14, 10), new MeshStandardMaterial { color = 0x8b8475, roughness = 1 });
    ground.rotation.x = -Math.PI / 2; scene.add(ground);
    int[] glowCols = { 0xff8020, 0x40a0ff, 0xff40c0, 0x80ff60 };
    for (int i = 0; i < glowCols.Length; i++)
    {
        var post = new Mesh(new CylinderGeometry(0.12, 0.15, 1.4, 8), new MeshStandardMaterial { color = 0x5a4030, roughness = 1 });
        post.position.set(-3 + i * 2, 0.7, 0); scene.add(post);
        var g = new Mesh(new SphereGeometry(0.3, 16, 12), new MeshStandardMaterial { color = 0x000000, emissive = glowCols[i], emissiveIntensity = 1 + i * 1.5 });
        g.position.set(-3 + i * 2, 1.6, 0); scene.add(g);
    }
    var box = new Mesh(new BoxGeometry(1.5, 1, 1), new MeshStandardMaterial { color = 0xc0a080, roughness = 0.8 });
    box.position.set(0.5, 0.5, 2); box.rotation.y = 0.4; scene.add(box);

    WebGLRenderTarget mk(bool depth)
    {
        var rt = new WebGLRenderTarget(lowW, lowH, new { type = HalfFloatType, minFilter = NearestFilter, magFilter = NearestFilter, depthBuffer = depth });
        if (depth) { rt.depthTexture = new DepthTexture(lowW, lowH); rt.depthTexture.type = UnsignedIntType; }
        return rt;
    }
    var sceneRT = mk(true); var outRT = mk(false);
    const string vs = "varying vec2 vUv; void main() { vUv = uv; gl_Position = vec4(position.xy, 0.0, 1.0); }";
    var comp = new ShaderMaterial(new
    {
        uniforms = new { tColor = new { value = (Texture)sceneRT.texture }, tDepth = new { value = (Texture?)sceneRT.depthTexture }, uTexel = new { value = new Vector2(1 / lowW, 1 / lowH) } },
        vertexShader = vs,
        fragmentShader = @"uniform sampler2D tColor; uniform sampler2D tDepth; uniform vec2 uTexel; varying vec2 vUv;
      void main() {
        vec3 c = texture2D(tColor, vUv).rgb;
        float d = texture2D(tDepth, vUv).x, e = 0.0;
        e = max(e, step(0.002, texture2D(tDepth, vUv + vec2(uTexel.x, 0.0)).x - d));
        e = max(e, step(0.002, texture2D(tDepth, vUv - vec2(uTexel.x, 0.0)).x - d));
        e = max(e, step(0.002, texture2D(tDepth, vUv + vec2(0.0, uTexel.y)).x - d));
        e = max(e, step(0.002, texture2D(tDepth, vUv - vec2(0.0, uTexel.y)).x - d));
        gl_FragColor = vec4(mix(c, c * 0.3, e), 1.0);
      }",
        depthTest = false, depthWrite = false, toneMapped = false,
    });
    var @out = new ShaderMaterial(new
    {
        uniforms = new { tColor = new { value = (Texture)outRT.texture }, uLow = new { value = new Vector2(lowW, lowH) }, uArt = new { value = new Vector2(W / Z, H / Z) } },
        vertexShader = vs,
        fragmentShader = @"uniform sampler2D tColor; uniform vec2 uLow; uniform vec2 uArt; varying vec2 vUv;
      void main() { vec2 uv = (floor(vUv * uArt) + 0.5) / uLow; gl_FragColor = vec4(texture2D(tColor, uv).rgb, 1.0);
        #include <tonemapping_fragment>
        #include <colorspace_fragment>
      }",
        depthTest = false, depthWrite = false,
    });
    var quadScene = new Scene(); var quadCam = new OrthographicCamera(-1, 1, 1, -1, 0, 1);
    var quad = new Mesh(new PlaneGeometry(2, 2), comp); quad.frustumCulled = false; quadScene.add(quad);
    var bloom = new UnrealBloomPass(new Vector2(2, 2), 0.45, 0.35, 1.1);
    bloom.setSize(lowW, lowH);
    bool bloomOn = P("bloom", "1") != "0";
    bool perf = app.@params.ContainsKey("perf");
    var sw = new System.Diagnostics.Stopwatch(); int frames = 0; long alloc0 = 0;
    app.onFrame(dt =>
    {
        if (perf && ++frames == 220) console.log($"RTPERF {sw.Elapsed.TotalMilliseconds / 200:F3} ms/frame, {(GC.GetAllocatedBytesForCurrentThread() - alloc0) / 200} B allocated/frame (CPU, 16 renders: scene + composite + 13 bloom passes + output)");
        if (perf && frames == 21) alloc0 = GC.GetAllocatedBytesForCurrentThread();
        if (perf && frames > 20 && frames <= 220) sw.Start();
        renderer.setRenderTarget(sceneRT);
        renderer.render(scene, cam);
        quad.material = comp;
        renderer.setRenderTarget(outRT);
        renderer.render(quadScene, quadCam);
        if (bloomOn) bloom.render(renderer, sceneRT, outRT, dt, false);
        quad.material = @out;
        renderer.setRenderTarget(null);
        renderer.render(quadScene, quadCam);
        sw.Stop();
    }, takesOverRendering: true);
});
