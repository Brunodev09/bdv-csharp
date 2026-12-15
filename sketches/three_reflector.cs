#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Reflector (planar mirrors: MALLEUS's hand mirror + a ground pool) under a shadowing SunLight (pairs with
// tools/baselines/three/pages/reflector.js). The reflection renders inside the main render (the mirror's onBeforeRender).
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;

ThreeApp.Run(app =>
{
    var (scene, camera, renderer) = (app.scene, app.camera, app.renderer);
    renderer.shadowMap.enabled = true; renderer.toneMapping = AgXToneMapping;
    scene.background = new Color(0x405060);
    scene.add(new HemisphereLight(0xb0c0d0, 0x403020, 0.8));
    var sun = new SunLight(0xffeedd, 2.5); sun.position.set(0.3, 0.8, 0.5); sun.castShadow = true; sun.shadow.camera.far = 30; scene.add(sun);
    var floor = new Mesh(new PlaneGeometry(20, 20), new MeshStandardMaterial { color = 0x707060, roughness = 0.9 });
    floor.rotation.x = -Math.PI / 2; floor.receiveShadow = true; scene.add(floor);
    int[] cols = { 0xd04030, 0x30a050, 0x3050d0, 0xd0b030 };
    for (int i = 0; i < 4; i++)
    {
        var m = new Mesh(new BoxGeometry(0.6, 0.6 + i * 0.3, 0.6), new MeshStandardMaterial { color = cols[i], roughness = 0.5 });
        m.position.set(-1.5 + i, (0.6 + i * 0.3) / 2, 1.2 - i * 0.4); m.rotation.y = i * 0.5; m.castShadow = m.receiveShadow = true; scene.add(m);
    }
    var ball = new Mesh(new SphereGeometry(0.4, 24, 16), new MeshStandardMaterial { color = 0xe0e0e0, roughness = 0.2, metalness = 0.3 });
    ball.position.set(1.4, 0.4, 1.6); ball.castShadow = true; scene.add(ball);
    var mirror = new Reflector(new CircleGeometry(1.1, 48), new { textureWidth = 384, textureHeight = 384, color = 0xb8b2a6, clipBias = 0.003 });
    mirror.position.set(0, 1.3, -1.5); mirror.rotation.y = 0.25; scene.add(mirror);
    var frame = new Mesh(new TorusGeometry(1.15, 0.06, 8, 48), new MeshStandardMaterial { color = 0x806040, metalness = 0.6, roughness = 0.4 });
    frame.position.copy(mirror.position); frame.rotation.copy(mirror.rotation); frame.castShadow = true; scene.add(frame);
    var pool = new Reflector(new PlaneGeometry(2.2, 1.4), new { textureWidth = 256, textureHeight = 256, color = 0x8899aa });
    pool.rotation.x = -Math.PI / 2; pool.position.set(1.8, 0.01, 2.8); scene.add(pool);
    camera.position.set(1.2, 2.2, 5.2); camera.lookAt(0, 0.8, 0);
    app.onFrame(_ => renderer.render(scene, camera), takesOverRendering: true);
});
