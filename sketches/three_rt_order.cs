#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Render order self-check (tools/check_three_rt.cs): the same lit scene drawn to the screen AND, with another camera, into a
// render target shown in a corner. `--order after` renders the target after the screen render (three draws immediately, so
// the screen picture must not change); `--order before` renders it first. Both shots must be identical. (Limitation: state
// changed BETWEEN a screen render and a later target render of the same objects is what the screen shows — the window
// picture is drawn by the engine at the end of the frame.)
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;

ThreeApp.Run(app =>
{
    var (scene, camera, renderer) = (app.scene, app.camera, app.renderer);
    bool after = app.@params.TryGetValue("order", out var o) && o == "after";
    renderer.toneMapping = ACESFilmicToneMapping;
    scene.background = new Color(0x304050);
    scene.add(new HemisphereLight(0xffffff, 0x404040, 1.5));
    var sun = new DirectionalLight(0xffffff, 2); sun.position.set(3, 5, 2); scene.add(sun);
    var box = new Mesh(new BoxGeometry(1, 1, 1), new MeshStandardMaterial { color = 0xc95a30, roughness = 0.6 }); box.position.y = 0.5; scene.add(box);
    var floor = new Mesh(new PlaneGeometry(6, 6), new MeshStandardMaterial { color = 0x808080 }); floor.rotation.x = -Math.PI / 2; scene.add(floor);
    var top = new OrthographicCamera(-3, 3, 3, -3, 0.1, 20); top.position.set(0, 10, 0); top.lookAt(0, 0, 0);
    var rt = new WebGLRenderTarget(128, 128);
    // the target is shown on a sprite-like quad in the main scene
    var panel = new Mesh(new PlaneGeometry(1, 1), new MeshBasicMaterial { map = rt.texture }); panel.position.set(-1.6, 1.4, 0.5); scene.add(panel);
    panel.layers.set(1); camera.layers.enable(1);   // the target's camera (layer 0 only) never sees the panel showing it
    app.onFrame(_ =>
    {
        void Target() { renderer.setRenderTarget(rt); renderer.render(scene, top); renderer.setRenderTarget(null); }
        if (!after) Target();
        renderer.render(scene, camera);
        if (after) Target();
    }, takesOverRendering: true);
});
