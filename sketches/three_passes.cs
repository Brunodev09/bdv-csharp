#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// EffectComposer + ShaderPass before / after OutputPass, AgX / Cineon in the composer (pairs with threejs-ref/pages/three_passes.js)
// --tm agx|cineon|aces
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;

ThreeApp.Run(app =>
{
    var (scene, camera, renderer) = (app.scene, app.camera, app.renderer);
    var tm = app.@params.TryGetValue("tm", out var t) ? t : "agx";
    renderer.toneMapping = tm switch { "cineon" => CineonToneMapping, "aces" => ACESFilmicToneMapping, _ => AgXToneMapping };
    renderer.toneMappingExposure = 1.3;
    scene.background = new Color(0x182030);
    camera.position.set(0, 2, 7); camera.lookAt(0, 0.6, 0);
    scene.add(new HemisphereLight(0xffffff, 0x404040, 1.2));
    var sun = new DirectionalLight(0xffffff, 2.5); sun.position.set(3, 5, 4); scene.add(sun);
    int[] cols = { 0xff3020, 0x30ff60, 0x3060ff, 0xffe040, 0xffffff };
    for (int i = 0; i < cols.Length; i++)
    {
        var m = new Mesh(new BoxGeometry(0.9, 0.9 + i * 0.3, 0.9), new MeshStandardMaterial { color = cols[i], roughness = 0.4, emissive = cols[i], emissiveIntensity = i == 4 ? 2 : 0.2 });
        m.position.set(-3 + i * 1.5, (0.9 + i * 0.3) / 2, 0); m.rotation.y = 0.5 + i * 0.2; scene.add(m);
    }
    var floor = new Mesh(new PlaneGeometry(12, 6), new MeshStandardMaterial { color = 0x606060 }); floor.rotation.x = -Math.PI / 2; scene.add(floor);
    const string vs = "varying vec2 vUv; void main() { vUv = uv; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }";
    var hdr = new ShaderPass(new
    {
        uniforms = new { tDiffuse = new { value = (Texture?)null }, uGain = new { value = 1.4 }, uShift = new { value = 0.006 } },
        vertexShader = vs,
        fragmentShader = """
            uniform sampler2D tDiffuse; uniform float uGain; uniform float uShift; varying vec2 vUv;
            void main() { vec4 c = texture2D(tDiffuse, vUv); c.r = texture2D(tDiffuse, vUv + vec2(uShift, 0.0)).r; c.b = texture2D(tDiffuse, vUv - vec2(uShift, 0.0)).b; gl_FragColor = vec4(c.rgb * uGain, c.a); }
            """,
    });
    var disp = new ShaderPass(new
    {
        uniforms = new { tDiffuse = new { value = (Texture?)null }, uAmount = new { value = 0.6 }, uTint = new { value = new Color(1.0, 0.95, 0.85) } },
        vertexShader = vs,
        fragmentShader = """
            uniform sampler2D tDiffuse; uniform float uAmount; uniform vec3 uTint; varying vec2 vUv;
            void main() { vec4 c = texture2D(tDiffuse, vUv); vec2 d = vUv - 0.5; float v = 1.0 - uAmount * dot(d, d) * 2.0;
              float s = 0.92 + 0.08 * step(0.5, fract(vUv.y * 120.0)); gl_FragColor = vec4(c.rgb * v * s * uTint, c.a); }
            """,
    });
    var composer = new EffectComposer(renderer);
    composer.addPass(new RenderPass(scene, camera));
    composer.addPass(hdr);
    composer.addPass(new OutputPass());
    composer.addPass(disp);
    app.onFrame(_ => composer.render(), takesOverRendering: true);
});
