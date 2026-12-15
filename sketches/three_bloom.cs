#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// EffectComposer + RenderPass + UnrealBloomPass + OutputPass parity (pairs with threejs-ref/pages/three_bloom.js).
// --tm aces|neutral|agx --strength 1.2 --radius 0.4 --threshold 0.6 --nobloom
using BdvEngine.Three;
using static BdvEngine.Three.THREE;

ThreeApp.Run(app =>
{
    var (scene, camera, renderer) = (app.scene, app.camera, app.renderer);
    string P(string k, string d) => app.@params.TryGetValue(k, out var v) ? v : d;
    double N(string k, double d) => double.Parse(P(k, d.ToString(System.Globalization.CultureInfo.InvariantCulture)), System.Globalization.CultureInfo.InvariantCulture);
    renderer.toneMapping = P("tm", "aces") switch { "neutral" => NeutralToneMapping, "agx" => AgXToneMapping, "reinhard" => ReinhardToneMapping, _ => ACESFilmicToneMapping };
    scene.background = new Color(0x05060a);
    camera.position.set(0, 2.5, 7); camera.lookAt(0, 0.8, 0);
    scene.add(new AmbientLight(0x404060, 1));
    var sun = new DirectionalLight(0xffffff, 1.5); sun.position.set(3, 5, 2); scene.add(sun);
    var ground = new Mesh(new BoxGeometry(12, 0.1, 8), new MeshStandardMaterial { color = 0x303038, roughness = 0.7 });
    ground.position.y = -0.05; scene.add(ground);
    int[] cols = { 0xff2010, 0x10ff40, 0x2060ff, 0xffd020, 0xff40ff };
    for (int i = 0; i < cols.Length; i++)
    {
        var m = new Mesh(new BoxGeometry(0.6, 1.2 + i * 0.3, 0.6), new MeshStandardMaterial { color = 0x111111, emissive = cols[i], emissiveIntensity = 1 + i * 1.5 });
        m.position.set(-3 + i * 1.5, (1.2 + i * 0.3) / 2, 0); m.rotation.y = 0.4 * i; scene.add(m);
    }
    var plain = new Mesh(new BoxGeometry(1, 1, 1), new MeshStandardMaterial { color = 0xc0c0c0 });
    plain.position.set(0, 0.5, 2); scene.add(plain);
    var (w, h) = (window.innerWidth, window.innerHeight);
    var composer = new EffectComposer(renderer);
    composer.addPass(new RenderPass(scene, camera));
    if (!app.@params.ContainsKey("nobloom")) composer.addPass(new UnrealBloomPass(new Vector2(w, h), N("strength", 1.2), N("radius", 0.4), N("threshold", 0.6)));
    composer.addPass(new OutputPass());
    app.onFrame(_ => composer.render(), takesOverRendering: true);
});
