#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Fog / FogExp2 + tone mapping parity (pairs with threejs-ref/pages/three_fog.js). --fog linear|exp2|none --tm none|linear|reinhard|cineon|aces|agx|neutral --exp 1
using BdvEngine.Three;
using static BdvEngine.Three.THREE;

ThreeApp.Run(app =>
{
    var (scene, camera, renderer) = (app.scene, app.camera, app.renderer);
    string P(string k, string d) => app.@params.TryGetValue(k, out var v) ? v : d;
    var fog = P("fog", "linear"); var tm = P("tm", "aces");
    renderer.toneMapping = tm switch { "none" => NoToneMapping, "linear" => LinearToneMapping, "reinhard" => ReinhardToneMapping, "cineon" => CineonToneMapping, "aces" => ACESFilmicToneMapping, "agx" => AgXToneMapping, _ => NeutralToneMapping };
    renderer.toneMappingExposure = double.Parse(P("exp", "1"), System.Globalization.CultureInfo.InvariantCulture);
    scene.background = new Color(0x8098b0);
    if (fog == "linear") scene.fog = new Fog(0x8098b0, 4, 22);
    if (fog == "exp2") scene.fog = new FogExp2(0x8098b0, 0.09);
    camera.position.set(0, 2, 6); camera.lookAt(0, 1, -4);
    scene.add(new HemisphereLight(0xffffff, 0x404030, 1.0));
    var sun = new DirectionalLight(0xffffff, 3); sun.position.set(-3, 6, 4); scene.add(sun);
    var ground = new Mesh(new BoxGeometry(20, 0.2, 60), new MeshLambertMaterial { color = 0x5a7040 });
    ground.position.set(0, -0.1, -20); scene.add(ground);
    Material[] mats = {
        new MeshStandardMaterial { color = 0xff3020, roughness = 0.4 },
        new MeshPhongMaterial { color = 0x20a0ff, shininess = 60 },
        new MeshLambertMaterial { color = 0xffe040 },
        new MeshBasicMaterial { color = 0xffffff },
        new MeshToonMaterial { color = 0x40ff80 },
        new MeshStandardMaterial { color = 0x202020, emissive = 0xff8000, emissiveIntensity = 4 },
    };
    for (int i = 0; i < 16; i++)
    {
        var m = new Mesh(new BoxGeometry(1, 2, 1), mats[i % mats.Length]);
        m.position.set(i % 2 != 0 ? 1.6 : -1.6, 1, 1 - i * 2.4); m.rotation.y = i * 0.4; scene.add(m);
    }
    app.onFrame(_ => renderer.render(scene, camera), takesOverRendering: true);
});
