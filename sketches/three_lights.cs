#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Lights + directional shadow parity (pairs with threejs-ref/pages/three_lights.js). --mode point|spot|ambient|hemi|dir|all
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;

ThreeApp.Run(app =>
{
    var (scene, camera, renderer) = (app.scene, app.camera, app.renderer);
    var mode = app.@params.TryGetValue("mode", out var mm) ? mm : "all";
    renderer.shadowMap.enabled = true;
    renderer.toneMapping = ACESFilmicToneMapping;
    scene.background = new Color(0x101418);
    camera.position.set(6, 5, 8); camera.lookAt(0, 0.5, 0);
    var ground = new Mesh(new BoxGeometry(12, 0.2, 12), new MeshStandardMaterial { color = 0x9a9a90, roughness = 0.9 });
    ground.position.y = -0.1; ground.receiveShadow = true; scene.add(ground);
    int[] cols = { 0xd04040, 0x40a040, 0x4060d0, 0xd0a030, 0xa040c0 };
    for (int i = 0; i < 5; i++)
    {
        var m = new Mesh(new BoxGeometry(0.8, 0.8 + i * 0.4, 0.8), new MeshStandardMaterial { color = cols[i], roughness = 0.3 + i * 0.15, metalness = i == 4 ? 0.8 : 0 });
        var a = i / 5.0 * Math.PI * 2;
        m.position.set(Math.cos(a) * 2.5, (0.8 + i * 0.4) / 2, Math.sin(a) * 2.5);
        m.rotation.y = a;
        m.castShadow = true; m.receiveShadow = true; scene.add(m);
    }
    var center = new Mesh(new BoxGeometry(1.2, 1.2, 1.2), new MeshStandardMaterial { color = 0xeeeeee, roughness = 0.5 });
    center.position.y = 0.6; center.rotation.y = 0.5; center.castShadow = true; center.receiveShadow = true; scene.add(center);
    if (mode is "all" or "ambient") scene.add(new AmbientLight(0x404050, mode == "ambient" ? 2 : 0.6));
    if (mode is "all" or "hemi") scene.add(new HemisphereLight(0x8090ff, 0x302010, mode == "hemi" ? 2 : 0.5));
    if (mode is "all" or "dir")
    {
        var sun = new DirectionalLight(0xfff0e0, 2.5);
        sun.position.set(5, 8, 3); sun.castShadow = true;
        sun.shadow.mapSize.set(2048, 2048);
        var c = sun.shadow.camera; c.left = -8; c.right = 8; c.top = 8; c.bottom = -8; c.near = 0.5; c.far = 30;
        sun.shadow.bias = -0.0005;
        scene.add(sun);
    }
    if (mode is "all" or "point")
    {
        var p = new PointLight(0xff8040, mode == "point" ? 30 : 15, 0, 2);
        p.position.set(-2, 1.5, 1); scene.add(p);
    }
    if (mode is "all" or "spot")
    {
        var s = new SpotLight(0x40a0ff, mode == "spot" ? 80 : 40, 0, Math.PI / 7, 0.3, 2);
        s.position.set(2, 5, -2); s.target.position.set(1, 0, 1); scene.add(s); scene.add(s.target);
    }
    app.onFrame(_ => renderer.render(scene, camera), takesOverRendering: true);
});
