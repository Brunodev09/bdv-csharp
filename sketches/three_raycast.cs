#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Raycaster pick parity: setFromCamera at fixed NDC points; hit meshes turn red, hit instances yellow, markers at hit points (pairs with threejs-ref/pages/three_raycast.js)
using BdvEngine.Three;
using static BdvEngine.Three.THREE;

ThreeApp.Run((scene, camera, renderer) =>
{
    scene.background = new Color(0x1c1e24);
    camera.position.set(0, 4, 8); camera.lookAt(0, 0.5, 0); camera.updateMatrixWorld();
    scene.add(new HemisphereLight(0xffffff, 0x404040, 1.3));
    var sun = new DirectionalLight(0xffffff, 1.5); sun.position.set(2, 5, 3); scene.add(sun);
    BufferGeometry[] geos = { new BoxGeometry(0.8, 0.8, 0.8), new SphereGeometry(0.45, 24, 16), new TorusKnotGeometry(0.3, 0.1, 64, 8), new ConeGeometry(0.4, 0.9, 16) };
    for (int i = 0; i < 8; i++)
    {
        var m = new Mesh(geos[i % 4], new MeshStandardMaterial { color = 0x8090a0 });
        m.position.set((i % 4 - 1.5) * 1.6, 0.5, i < 4 ? -1 : 1); m.rotation.set(i * 0.3, i * 0.5, 0); scene.add(m);
    }
    var inst = new InstancedMesh(new BoxGeometry(0.3, 0.3, 0.3), new MeshStandardMaterial { color = 0xffffff }, 15);
    var mm = new Matrix4(); var white = new Color(0x607080);
    for (int i = 0; i < 15; i++) { inst.setMatrixAt(i, mm.makeTranslation((i - 7) * 0.45, 0.15, 2.4)); inst.setColorAt(i, white); }
    scene.add(inst); scene.updateMatrixWorld(true);
    var rc = new Raycaster(); var marker = new SphereGeometry(0.06, 8, 6); var mmat = new MeshBasicMaterial { color = 0x00ff80 };
    double[][] ndc = { [-0.306, 0.089], [-0.375, -0.111], [-0.1, 0.089], [-0.125, -0.111], [0.1, -0.111], [0.2875, 0.067], [0.3625, -0.067], [-0.3, -0.42], [-0.0875, -0.411], [0.325, -0.411], [0.9, 0.9] };
    foreach (var p in ndc)
    {
        rc.setFromCamera(new Vector2(p[0], p[1]), camera);
        var hits = rc.intersectObjects(scene.children, false);
        if (hits.Count == 0) continue;
        var h = hits[0];
        if (h.instanceId is int id) { var im = (InstancedMesh)h.@object; im.setColorAt(id, new Color(0xffd000)); im.instanceColor!.needsUpdate = true; }
        else ((Mesh)h.@object).material = new MeshStandardMaterial { color = 0xff3030, emissive = 0x300000 };
        var mk = new Mesh(marker, mmat); mk.position.copy(h.point); scene.add(mk);
    }
});
