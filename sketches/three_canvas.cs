#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// THREE.CanvasTexture over the engine's Canvas2D: repeat + sRGB on a plane, mipmapped on a box, a sprite (pairs with
// threejs-ref/pages/three_canvas.js). The red disc is painted after the first frames, so the final picture also proves
// the partial (dirty-rows) re-upload. --full: paint everything up front.
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;

ThreeApp.Run(app =>
{
    var (scene, camera, renderer) = (app.scene, app.camera, app.renderer);
    scene.background = new Color(0x202428);
    camera.position.set(0, 2.2, 6); camera.lookAt(0, 0.4, 0);
    scene.add(new HemisphereLight(0xffffff, 0x404040, 1.5));
    var sun = new DirectionalLight(0xffffff, 2); sun.position.set(2, 4, 3); scene.add(sun);
    var c = new BdvEngine.Canvas2D(256, 256);
    var ctx = c.getContext("2d");
    PaintBase(ctx);
    bool full = app.@params.ContainsKey("full");
    if (full) PaintDisc(ctx);
    var tex = new CanvasTexture(c) { colorSpace = SRGBColorSpace };
    tex.wrapS = tex.wrapT = RepeatWrapping; tex.repeat.set(2, 1);
    var plane = new Mesh(new PlaneGeometry(4, 2), new MeshBasicMaterial { map = tex });
    plane.position.set(-1.3, 1.1, -1); scene.add(plane);
    var t2 = new CanvasTexture(c) { colorSpace = SRGBColorSpace };
    var box = new Mesh(new BoxGeometry(1.2, 1.2, 1.2), new MeshStandardMaterial { map = t2, roughness = 0.7 });
    box.position.set(1.8, 0.6, 0.5); box.rotation.set(0.3, 0.7, 0); scene.add(box);
    var sp = new Sprite(new SpriteMaterial { map = t2 }); sp.position.set(-0.5, 0.2, 1.2); sp.scale.set(0.8, 0.8, 1); scene.add(sp);
    int frame = 0;
    app.onFrame(_ =>
    {
        if (++frame == 5 && !full)
        {
            PaintDisc(ctx);
            tex.needsUpdate = true; t2.needsUpdate = true;   // rows 130..210 re-upload (Texture.UpdateFrom)
        }
        renderer.render(scene, camera);
    }, takesOverRendering: true);

    static void PaintBase(BdvEngine.Canvas2D ctx)
    {
        var g = ctx.createLinearGradient(0, 0, 256, 256);
        g.addColorStop(0, "#2050c0"); g.addColorStop(1, "#40e0a0");
        ctx.fillStyle = g; ctx.fillRect(0, 0, 256, 256);
        ctx.fillStyle = "#ffd040";
        for (int i = 0; i < 8; i++) ctx.fillRect(i * 32 + 4, 8, 20, 20);
        ctx.strokeStyle = "#ffffff"; ctx.lineWidth = 6;
        ctx.beginPath(); ctx.moveTo(10, 240); ctx.lineTo(128, 60); ctx.lineTo(246, 240); ctx.stroke();
    }
    static void PaintDisc(BdvEngine.Canvas2D ctx)
    {
        ctx.fillStyle = "#ff2020"; ctx.beginPath(); ctx.arc(128, 170, 40, 0, Math.PI * 2); ctx.fill();
    }
});
