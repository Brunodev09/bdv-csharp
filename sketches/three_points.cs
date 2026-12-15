#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Points / Line / LineSegments / LineLoop / LineDashedMaterial / Sprite parity (pairs with threejs-ref/pages/three_points.js)
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;

ThreeApp.Run((scene, camera, renderer) =>
{
    scene.background = new Color(0x15171c);
    camera.position.set(0, 2, 8); camera.lookAt(0, 0.5, 0);
    const int N = 400; var pos = new Float32Array(N * 3); var col = new Float32Array(N * 3); var c = new Color();
    for (int i = 0; i < N; i++)
    {
        double a = i * 0.31, r = 0.4 + i / (double)N * 1.4;
        pos[i * 3] = Math.cos(a) * r; pos[i * 3 + 1] = 0.5 + Math.sin(i * 0.05) * 0.6; pos[i * 3 + 2] = Math.sin(a) * r;
        c.setHSL(i / (double)N, 0.8, 0.6); col[i * 3] = c.r; col[i * 3 + 1] = c.g; col[i * 3 + 2] = c.b;
    }
    var pg = new BufferGeometry(); pg.setAttribute("position", new BufferAttribute(pos, 3)); pg.setAttribute("color", new BufferAttribute(col, 3));
    var p1 = new Points(pg, new PointsMaterial { size = 0.12, vertexColors = true }); p1.position.x = -2.5; scene.add(p1);
    var p2 = new Points(pg, new PointsMaterial { size = 4, sizeAttenuation = false, color = 0xffee88 }); p2.position.x = 2.5; scene.add(p2);
    var pts = new List<Vector3>(); for (int i = 0; i <= 40; i++) pts.push(new Vector3(-3 + i * 0.15, -0.8 + Math.sin(i * 0.4) * 0.3, 1));
    scene.add(new Line(new BufferGeometry().setFromPoints(pts), new LineBasicMaterial { color = 0x40ff80 }));
    var dashed = new Line(new BufferGeometry().setFromPoints(pts.map(p => p.clone().add(new Vector3(0, -0.5, 0)))), new LineDashedMaterial { color = 0xff8040, dashSize = 0.2, gapSize = 0.1 });
    dashed.computeLineDistances(); scene.add(dashed);
    var seg = new List<Vector3>(); for (int i = 0; i < 12; i++) { double a = i / 12.0 * Math.PI * 2; seg.push(new Vector3(0, 0.5, 0), new Vector3(Math.cos(a) * 0.8, 0.5 + Math.sin(a) * 0.8, 0)); }
    scene.add(new LineSegments(new BufferGeometry().setFromPoints(seg), new LineBasicMaterial { color = 0x80c0ff }));
    var loop = new List<Vector3>(); for (int i = 0; i < 6; i++) { double a = i / 6.0 * Math.PI * 2; loop.push(new Vector3(Math.cos(a) * 1.1, 0.5 + Math.sin(a) * 1.1, 0)); }
    scene.add(new LineLoop(new BufferGeometry().setFromPoints(loop), new LineBasicMaterial { color = 0xff40c0 }));
    scene.add(new LineSegments(new EdgesGeometry(new BoxGeometry(0.8, 0.8, 0.8)), new LineBasicMaterial { color = 0xffffff }).translateX(-1.2).translateY(2.2));
    int[] cols = { 0xff5050, 0x50ff50, 0x5080ff };
    for (int i = 0; i < cols.Length; i++) { var s = new Sprite(new SpriteMaterial { color = cols[i], rotation = i * 0.4, opacity = 0.9, transparent = true }); s.position.set(0.4 + i * 0.9, 2.2, 0); s.scale.set(0.6, 0.4 + i * 0.2, 1); scene.add(s); }
    var fixedS = new Sprite(new SpriteMaterial { color = 0xffffff, sizeAttenuation = false }); fixedS.scale.set(0.05, 0.05, 1); fixedS.position.set(3, 2.2, 0); fixedS.center.set(0, 0); scene.add(fixedS);
});
