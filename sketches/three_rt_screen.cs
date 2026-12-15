#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Several screen renders per frame (pairs with threejs-ref/pages/three_rt_screen.js): autoClear = false + clear(), the
// scene, then clearDepth() and a HUD scene over it, then a minimap through setViewport + setScissor + setScissorTest (its
// own clear colour inside the scissor), and UnrealBloomPass.renderToScreen used by hand on a target.
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;

ThreeApp.Run(app =>
{
    var (scene, camera, renderer) = (app.scene, app.camera, app.renderer);
    double W = window.innerWidth, H = window.innerHeight;
    renderer.toneMapping = ACESFilmicToneMapping;
    renderer.shadowMap.enabled = true;
    scene.background = new Color(0x283040);
    camera.position.set(3, 3, 6); camera.lookAt(0, 0.5, 0);
    scene.add(new HemisphereLight(0xffffff, 0x404040, 1.2));
    var sun = new DirectionalLight(0xffffff, 2); sun.position.set(2, 5, 3); sun.castShadow = true; scene.add(sun);
    var floor = new Mesh(new PlaneGeometry(8, 8), new MeshStandardMaterial { color = 0x808878 });
    floor.rotation.x = -Math.PI / 2; floor.receiveShadow = true; scene.add(floor);
    var knot = new Mesh(new TorusKnotGeometry(0.6, 0.2, 96, 12), new MeshStandardMaterial { color = 0xd06030, roughness = 0.4 });
    knot.position.y = 1.1; knot.castShadow = true; scene.add(knot);
    var glow = new Mesh(new SphereGeometry(0.3, 16, 12), new MeshStandardMaterial { color = 0x000000, emissive = 0x40c0ff, emissiveIntensity = 5 });
    glow.position.set(-1.6, 0.4, 1); scene.add(glow);
    // HUD
    var hud = new Scene();
    var hudCam = new OrthographicCamera(0, W, H, 0, -1, 1);
    var panel = new Mesh(new PlaneGeometry(260, 90), new MeshBasicMaterial { color = 0x101018, transparent = true, opacity = 0.7 });
    panel.position.set(150, H - 70, 0); hud.add(panel);
    var bar = new Mesh(new PlaneGeometry(200, 16), new MeshBasicMaterial { color = 0xc03020 });
    bar.position.set(140, H - 60, 0.1); hud.add(bar);
    // minimap
    var top = new OrthographicCamera(-4, 4, 4, -4, 0.1, 20); top.position.set(0, 10, 0); top.up.set(0, 0, -1); top.lookAt(0, 0, 0);
    // bloom to screen from a target (bottom-left inset)
    var rt = new WebGLRenderTarget(256, 160, new { type = HalfFloatType });
    var bloom = new UnrealBloomPass(new Vector2(256, 160), 1.0, 0.3, 0.8);
    bloom.renderToScreen = true;
    app.onFrame(_ =>
    {
        renderer.autoClear = false;
        renderer.setViewport(0, 0, W, H); renderer.setScissorTest(false);
        renderer.clear();
        renderer.render(scene, camera);
        renderer.clearDepth();
        renderer.render(hud, hudCam);
        // minimap, bottom-right
        renderer.setViewport(W - 210, 10, 200, 200); renderer.setScissor(W - 210, 10, 200, 200); renderer.setScissorTest(true);
        renderer.setClearColor(0x102010, 1);
        scene.background = null;
        renderer.clear();
        renderer.render(scene, top);
        scene.background = new Color(0x283040);
        renderer.setClearColor(0x000000, 1);
        // bloom inset, bottom-left: scene → HDR target, then the pass blits + blooms onto the screen viewport
        renderer.setViewport(10, 10, 256, 160); renderer.setScissor(10, 10, 256, 160);
        renderer.setRenderTarget(rt); renderer.autoClear = true; renderer.render(scene, camera); renderer.autoClear = false;
        renderer.setRenderTarget(null);
        bloom.render(renderer, null, rt, 0.016, false);
        renderer.setViewport(0, 0, W, H); renderer.setScissorTest(false);
        renderer.autoClear = true;
    }, takesOverRendering: true);
});
