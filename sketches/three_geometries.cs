#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Geometry gallery parity: every core geometry + addons, shaded (top) with a wireframe twin (pairs with threejs-ref/pages/three_geometries.js). --wire 0
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;
using Path = BdvEngine.Three.Path;

ThreeApp.Run(app =>
{
    var (scene, camera, renderer) = (app.scene, app.camera, app.renderer);
    bool wire = !(app.@params.TryGetValue("wire", out var wv) && wv == "0");
    renderer.toneMapping = NeutralToneMapping;
    scene.background = new Color(0x1d2026);
    camera.fov = 45; camera.updateProjectionMatrix();
    camera.position.set(0, 6.5, 10.5); camera.lookAt(0, -0.3, 0.6);
    scene.add(new HemisphereLight(0xffffff, 0x404050, 1.4));
    var sun = new DirectionalLight(0xffffff, 2); sun.position.set(4, 8, 6); scene.add(sun);
    var heart = new Shape();
    heart.moveTo(0.25, 0.25); heart.bezierCurveTo(0.25, 0.25, 0.2, 0, 0, 0); heart.bezierCurveTo(-0.3, 0, -0.3, 0.35, -0.3, 0.35);
    heart.bezierCurveTo(-0.3, 0.55, -0.1, 0.77, 0.25, 0.95); heart.bezierCurveTo(0.6, 0.77, 0.8, 0.55, 0.8, 0.35); heart.bezierCurveTo(0.8, 0.35, 0.8, 0, 0.5, 0); heart.bezierCurveTo(0.35, 0, 0.25, 0.25, 0.25, 0.25);
    var hole = new Path(); hole.absarc(0.25, 0.45, 0.12, 0, Math.PI * 2, true); heart.holes.push(hole);
    var curve = new CatmullRomCurve3(new List<Vector3> { new(-0.6, -0.4, 0), new(-0.2, 0.4, 0.3), new(0.3, -0.2, -0.3), new(0.6, 0.5, 0) });
    var lathePts = new List<Vector2>(); for (int i = 0; i < 10; i++) lathePts.push(new Vector2(Math.sin(i * 0.2) * 0.5 + 0.1, (i - 5) * 0.1));
    var hullPts = new List<Vector3>(); for (int i = 0; i < 40; i++) hullPts.push(new Vector3(Math.sin(i * 1.7) * 0.6, Math.cos(i * 2.3) * 0.6, Math.sin(i * 0.9 + 1) * 0.6));
    var geos = new List<BufferGeometry> {
        new BoxGeometry(1, 1, 1, 2, 2, 2), new SphereGeometry(0.6, 16, 12), new CylinderGeometry(0.4, 0.6, 1, 16, 2), new ConeGeometry(0.6, 1.1, 12),
        new TorusGeometry(0.45, 0.18, 10, 24), new TorusKnotGeometry(0.4, 0.12, 64, 8), new CapsuleGeometry(0.35, 0.5, 4, 10), new PlaneGeometry(1.1, 1.1, 3, 3),
        new CircleGeometry(0.6, 20, 0.3, 5), new RingGeometry(0.25, 0.6, 18, 3), new IcosahedronGeometry(0.6, 1), new DodecahedronGeometry(0.6),
        new OctahedronGeometry(0.6), new TetrahedronGeometry(0.7), new LatheGeometry(lathePts, 14), new TubeGeometry(curve, 32, 0.12, 8),
        new ShapeGeometry(heart, 8), new ExtrudeGeometry(heart, new { depth = 0.2, bevelEnabled = true, bevelThickness = 0.05, bevelSize = 0.04, bevelSegments = 2, curveSegments = 8 }),
        new RoundedBoxGeometry(1, 0.8, 0.8, 3, 0.15), new ConvexGeometry(hullPts), new ParametricGeometry((u, v, t) => t.set((u - 0.5) * 1.2, Math.sin(u * 6) * Math.cos(v * 6) * 0.2, (v - 0.5) * 1.2), 16, 16),
    };
    const int cols = 7;
    geos.forEach((g, i) =>
    {
        double x = (i % cols - (cols - 1) / 2.0) * 2.3; int row = i / cols;
        double z = (row - 1) * 3.2;
        var mesh = new Mesh(g, new MeshStandardMaterial { color = new Color().setHSL(i / (double)geos.Count, 0.6, 0.55), roughness = 0.45, side = DoubleSide, flatShading = i % 5 == 3 });
        mesh.position.set(x, 0.9, z); mesh.rotation.set(0.5, i * 0.3, 0.1); scene.add(mesh);
        if (wire) { var w = new Mesh(g, new MeshBasicMaterial { color = 0xffffff, wireframe = true }); w.position.set(x, -0.6, z + 0.9); w.rotation.copy(mesh.rotation); w.scale.setScalar(0.8); scene.add(w); }
    });
    app.onFrame(_ => renderer.render(scene, camera), takesOverRendering: true);
});
