#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Does a fragment alpha < 1 change what the window shows? (pairs with threejs-ref/pages/three_rt_alpha.js) --a 0.5
using BdvEngine.Three;
using static BdvEngine.Three.THREE;

ThreeApp.Run(app =>
{
    var (scene, camera, renderer) = (app.scene, app.camera, app.renderer);
    renderer.toneMapping = NeutralToneMapping;
    scene.background = new Color(0x404040);
    camera.position.set(0, 0, 4); camera.lookAt(0, 0, 0);
    double a = app.@params.TryGetValue("a", out var s) ? double.Parse(s, System.Globalization.CultureInfo.InvariantCulture) : 0.5;
    var alphas = new[] { 1.0, a };
    for (int i = 0; i < 2; i++)
    {
        double alpha = alphas[i];
        var m = new MeshStandardMaterial { color = 0x000000, emissive = 0xff3020, emissiveIntensity = 1.2 };
        m.onBeforeCompile = (sh, r) => { sh.fragmentShader = sh.fragmentShader.replace("#include <opaque_fragment>", $"#include <opaque_fragment>\ngl_FragColor.a = {alpha.toFixed(2)};"); };
        m.customProgramCacheKey = () => "a" + alpha;
        var b = new Mesh(new PlaneGeometry(1.5, 1.5), m);
        b.position.x = -1 + i * 2; scene.add(b);
    }
    app.onFrame(_ => renderer.render(scene, camera), takesOverRendering: true);
}, "alpha");
