#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Mirrored world matrices (pairs with threejs-ref/pages/three_rt_mirror.js): scale.x = -1 meshes (single, 6 copies of one
// geometry+material — the engine would auto-instance them —, a mirrored parent group, an InstancedMesh with a mirrored
// object matrix), a DoubleSide mirrored plane, all casting and receiving shadows; plus coplanar opaque planes whose winner
// follows three's render-list order (material id).
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;

ThreeApp.Run((scene, camera, renderer) =>
{
    renderer.shadowMap.enabled = true;
    scene.background = new Color(0x203040);
    camera.position.set(0, 5, 9); camera.lookAt(0, 0.5, 0);
    scene.add(new HemisphereLight(0xffffff, 0x404040, 1.0));
    var sun = new DirectionalLight(0xffffff, 2.2); sun.position.set(-4, 7, 3); sun.castShadow = true;
    sun.shadow.camera.left = -7; sun.shadow.camera.right = 7; sun.shadow.camera.top = 7; sun.shadow.camera.bottom = -7; sun.shadow.mapSize.set(1024, 1024);
    scene.add(sun);
    var floor = new Mesh(new PlaneGeometry(14, 10), new MeshStandardMaterial { color = 0x8a8a80 });
    floor.rotation.x = -Math.PI / 2; floor.receiveShadow = true; scene.add(floor);
    // an asymmetric shape: a wedge (cone with 3 sides) leaning, so mirroring is visible
    var wedge = new CylinderGeometry(0.0, 0.6, 1.4, 3, 1);
    wedge.translate(0.3, 0.7, 0);
    var mat = new MeshStandardMaterial { color = 0xd07030, roughness = 0.5 };
    for (int i = 0; i < 6; i++)
    {
        var m = new Mesh(wedge, mat);
        m.position.set(-5 + i * 2, 0, -2);
        if (i % 2 == 1) m.scale.x = -1;
        m.rotation.y = i * 0.4;
        m.castShadow = m.receiveShadow = true; scene.add(m);
    }
    var g = new Group(); g.scale.set(1, 1, -1); g.position.set(-2, 0, 1.5); scene.add(g);
    var box = new Mesh(new BoxGeometry(1, 1, 0.6), new[] { 0xff4040, 0x40ff40, 0x4040ff, 0xffff40, 0xff40ff, 0x40ffff }.Select(c => (Material)new MeshStandardMaterial { color = c }).ToArray());
    box.position.set(0, 0.5, 0.4); box.rotation.y = 0.5; box.castShadow = box.receiveShadow = true; g.add(box);
    var im = new InstancedMesh(wedge, new MeshStandardMaterial { color = 0x50a0d0 }, 3);
    var mm = new Matrix4();
    for (int i = 0; i < 3; i++) { mm.makeTranslation(i * 1.2, 0, 0); im.setMatrixAt(i, mm); }
    im.position.set(1.5, 0, 1.5); im.scale.set(-1, 1, 1); im.castShadow = true; scene.add(im);
    var ds = new Mesh(new CircleGeometry(0.7, 5), new MeshStandardMaterial { color = 0xe0e060, side = DoubleSide });
    ds.position.set(4.5, 0.9, 1.5); ds.rotation.y = 0.8; ds.scale.x = -1; ds.castShadow = true; scene.add(ds);
    // coplanar opaque planes: same depth, different materials → three draws by material id (the later one wins with LEQUAL)
    var pA = new Mesh(new PlaneGeometry(2, 1.2), new MeshBasicMaterial { color = 0x804020 });
    var pB = new Mesh(new PlaneGeometry(2, 1.2), new MeshBasicMaterial { color = 0x206080 });
    pA.rotation.x = pB.rotation.x = -Math.PI / 2; pA.position.set(-4, 0.01, 3); pB.position.set(-3.4, 0.01, 3.4);
    scene.add(pB); scene.add(pA);
});
