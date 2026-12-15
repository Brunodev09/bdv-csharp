#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Clipping planes (local + global), LOD, texture background, OrthographicCamera, Group transforms, material arrays,
// vertex colours on a Basic material, polygon draw ranges (pairs with threejs-ref/pages/three_misc.js). --ortho 1
using BdvEngine.Three;
using static BdvEngine.Three.THREE;

ThreeApp.Run(app =>
{
    var (scene, camera, renderer) = (app.scene, app.camera, app.renderer);
    bool ortho = app.@params.TryGetValue("ortho", out var o) && o == "1";
    renderer.localClippingEnabled = true;
    renderer.toneMapping = NeutralToneMapping;
    const int N = 4; var bg = new Uint8Array(N * N * 4);
    for (int i = 0; i < N * N; i++) { bg[i * 4] = 20 + (i % N) * 12; bg[i * 4 + 1] = 24 + (i / N) * 10; bg[i * 4 + 2] = 40; bg[i * 4 + 3] = 255; }
    var bgTex = new DataTexture(bg, N, N) { magFilter = LinearFilter, colorSpace = SRGBColorSpace }; bgTex.needsUpdate = true;
    scene.background = bgTex;
    Camera cam = ortho ? new OrthographicCamera(-6 * 16 / 9.0 / 2, 6 * 16 / 9.0 / 2, 3, -3, 0.1, 100) : camera;
    cam.position.set(4, 4, 8); cam.lookAt(0, 0.5, 0); cam.updateMatrixWorld();
    scene.add(new HemisphereLight(0xffffff, 0x404040, 1.3));
    var sun = new DirectionalLight(0xffffff, 2); sun.position.set(3, 5, 4); scene.add(sun);
    var s = new Mesh(new SphereGeometry(0.8, 32, 24), new MeshStandardMaterial { color = 0xff8040, side = DoubleSide, clippingPlanes = [new Plane(new Vector3(0, -1, 0.3).normalize(), 0.75)] });
    s.position.set(-2.4, 0.8, 0); scene.add(s);
    var k = new Mesh(new TorusKnotGeometry(0.5, 0.18, 96, 12), new MeshStandardMaterial { color = 0x40c0ff, side = DoubleSide, clipIntersection = true,
        clippingPlanes = [new Plane(new Vector3(1, 0, 0), 0), new Plane(new Vector3(0, -1, 0), 0.9)] });
    k.position.set(0, 0.9, 0); scene.add(k);
    var lod = new LOD();
    (int c, double d)[] levels = { (0xff4040, 0), (0x40ff40, 5), (0x4040ff, 20) };
    for (int i = 0; i < levels.Length; i++) lod.addLevel(new Mesh(new IcosahedronGeometry(0.6, 2 - i), new MeshLambertMaterial { color = levels[i].c, flatShading = true }), levels[i].d);
    lod.position.set(2.4, 0.8, 0); scene.add(lod);
    var grp = new Group(); grp.position.set(0, 0.5, 2.2); grp.rotation.set(0.3, 0.8, 0); grp.scale.set(1.2, 0.8, 1); scene.add(grp);
    var mats = new[] { 0xff0000, 0x00ff00, 0x0000ff, 0xffff00, 0xff00ff, 0x00ffff }.map(c => (Material)new MeshLambertMaterial { color = c });
    grp.add(new Mesh(new BoxGeometry(0.9, 0.9, 0.9), mats));
    var pg = new PlaneGeometry(2, 1, 8, 4); var cols = new List<double>();
    for (int i = 0; i < pg.attributes.position.count; i++) cols.push(i / (double)pg.attributes.position.count, 1 - i / (double)pg.attributes.position.count, 0.5);
    pg.setAttribute("color", new Float32BufferAttribute(cols, 3)); pg.setDrawRange(0, 120);
    var pm = new Mesh(pg, new MeshBasicMaterial { vertexColors = true, side = DoubleSide }); pm.position.set(-2.2, 0.6, 2.2); pm.rotation.y = 0.4; scene.add(pm);
    var floor = new Mesh(new BoxGeometry(9, 0.2, 6), new MeshStandardMaterial { color = 0x777777 }); floor.position.y = -0.1; scene.add(floor);
    renderer.clippingPlanes = [new Plane(new Vector3(0, 0, -1), 2.9)];
    scene.updateMatrixWorld(true); lod.update(cam);
    app.onFrame(_ => { lod.update(cam); renderer.render(scene, cam); }, takesOverRendering: true);
});
