#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Render targets (pairs with threejs-ref/pages/three_rt_targets.js): a lit, shadowed scene rendered into a HalfFloat target
// with a DepthTexture (values > 1 kept), a second camera into an 8-bit target, a ShaderMaterial full-screen quad
// compositing both (+ linearised depth) onto the screen with #include <tonemapping_fragment> / <colorspace_fragment>,
// autoClear off + manual clears, scene.background vs clear colour, readRenderTargetPixels (printed as RTREAD).
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;

ThreeApp.Run(app =>
{
    var renderer = app.renderer;
    double W = window.innerWidth, H = window.innerHeight;
    renderer.toneMapping = ACESFilmicToneMapping;
    renderer.shadowMap.enabled = true;
    var scene = new Scene();
    scene.background = new Color(0x203040);
    var cam = new PerspectiveCamera(45, (W / 2) / H, 0.5, 30);
    cam.position.set(4, 4, 6); cam.lookAt(0, 0.5, 0);
    scene.add(new HemisphereLight(0xc0d0ff, 0x403020, 1.2));
    var sun = new DirectionalLight(0xfff0e0, 2.5); sun.position.set(-3, 6, 2); sun.castShadow = true;
    sun.shadow.camera.left = -5; sun.shadow.camera.right = 5; sun.shadow.camera.top = 5; sun.shadow.camera.bottom = -5;
    sun.shadow.mapSize.set(1024, 1024); scene.add(sun);
    var ground = new Mesh(new PlaneGeometry(10, 10), new MeshStandardMaterial { color = 0x808070, roughness = 1 });
    ground.rotation.x = -Math.PI / 2; ground.receiveShadow = true; scene.add(ground);
    int[] cols = { 0xc04030, 0x40a050, 0x3060c0 };
    for (int i = 0; i < cols.Length; i++)
    {
        var m = new Mesh(new BoxGeometry(0.8, 0.8 + i * 0.5, 0.8), new MeshStandardMaterial { color = cols[i], roughness = 0.6 });
        m.position.set(-1.6 + i * 1.6, (0.8 + i * 0.5) / 2, -0.5 + i * 0.4); m.rotation.y = 0.3 * i; m.castShadow = true; m.receiveShadow = true; scene.add(m);
    }
    var hot = new Mesh(new SphereGeometry(0.5, 24, 16), new MeshStandardMaterial { color = 0x000000, emissive = 0xffa040, emissiveIntensity = 4 });
    hot.position.set(0.4, 0.5, 1.5); hot.castShadow = true; scene.add(hot);

    var rt = new WebGLRenderTarget(W / 2, H, new { type = HalfFloatType, minFilter = NearestFilter, magFilter = NearestFilter });
    rt.depthTexture = new DepthTexture(W / 2, H); rt.depthTexture.type = UnsignedIntType;
    var top = new OrthographicCamera(-4, 4, 4, -4, 1, 20);
    top.position.set(0, 10, 0); top.up.set(0, 0, -1); top.lookAt(0, 0, 0);
    var rt2 = new WebGLRenderTarget(256, 256, new { type = UnsignedByteType });
    var fog = new DataTexture(new Uint8Array(new byte[] { 0, 128, 255, 64, 255, 0, 128, 200, 32, 255, 0, 160, 128, 96, 255, 0 }), 4, 4, RedFormat, UnsignedByteType);
    fog.needsUpdate = true;   // fog-of-war style: one byte per texel, nearest
    var quadScene = new Scene();
    var quadCam = new OrthographicCamera(-1, 1, 1, -1, 0, 1);
    var mat = new ShaderMaterial(new
    {
        uniforms = new { tColor = new { value = (Texture)rt.texture }, tDepth = new { value = (Texture?)rt.depthTexture }, tTop = new { value = (Texture)rt2.texture }, tFog = new { value = (Texture)fog }, uNear = new { value = cam.near }, uFar = new { value = cam.far } },
        vertexShader = "varying vec2 vUv; void main() { vUv = uv; gl_Position = vec4(position.xy, 0.0, 1.0); }",
        fragmentShader = @"uniform sampler2D tColor; uniform sampler2D tDepth; uniform sampler2D tTop; uniform sampler2D tFog; uniform float uNear, uFar; varying vec2 vUv;
      void main() {
        vec3 c;
        if (vUv.x < 0.5) {
          vec4 s = texture2D(tColor, vec2(vUv.x * 2.0, vUv.y));
          c = s.rgb;
          if (vUv.y > 0.9) { vec4 h = texture2D(tColor, vec2(0.4, 0.385)); c = vec3(step(1.5, h.r), step(1.0, h.g), step(4.0, h.r)); }   // HDR kept: the sphere is > 1
        } else if (vUv.y > 0.5) {
          float d = texture2D(tDepth, vec2((vUv.x - 0.5) * 2.0, (vUv.y - 0.5) * 2.0)).x;
          float z = (uNear * uFar) / ((uFar - uNear) * d - uFar);   // perspective depth → view z
          c = vec3(fract(-z), -z / uFar, d > 0.9999 ? 1.0 : 0.0);
        } else {
          vec2 q = vec2((vUv.x - 0.5) * 2.0, vUv.y * 2.0);
          c = texture2D(tTop, q).rgb * (0.4 + 0.6 * texture2D(tFog, q).r) + vec3(0.0, 0.0, texture2D(tFog, q).g);
        }
        gl_FragColor = vec4(c, 1.0);
        #include <tonemapping_fragment>
        #include <colorspace_fragment>
      }",
        depthTest = false, depthWrite = false,
    });
    var quad = new Mesh(new PlaneGeometry(2, 2), mat); quad.frustumCulled = false; quadScene.add(quad);
    bool logged = false;
    app.onFrame(_ =>
    {
        renderer.setRenderTarget(rt);
        renderer.render(scene, cam);
        // second target: autoClear off, explicit clear with a clear colour (scene without background)
        scene.background = null;
        renderer.setRenderTarget(rt2);
        renderer.setClearColor(0x402020, 1);
        renderer.autoClear = false;
        renderer.clear();
        renderer.render(scene, top);
        renderer.autoClear = true;
        renderer.setClearColor(0x000000, 1);
        scene.background = new Color(0x203040);
        if (!logged || app.@params.ContainsKey("logall"))
        {
            logged = true;
            var f = new Uint16Array(4 * 4); var u = new Uint8Array(4 * 4);   // a HalfFloat target reads as half floats
            renderer.readRenderTargetPixels(rt, (int)Math.floor(W / 4), (int)Math.floor(H / 2), 2, 2, f);
            renderer.readRenderTargetPixels(rt2, 128, 128, 2, 2, u);
            console.warn("RTREAD f " + string.Join(" ", Enumerable.Range(0, 16).Select(i => DataUtils.fromHalfFloat(f[i]).toFixed(4))) + " u " + string.Join(" ", u.array));
        }
        renderer.setRenderTarget(null);
        renderer.render(quadScene, quadCam);
    }, takesOverRendering: true);
});
