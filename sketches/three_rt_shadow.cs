#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Delvehold's sun shadow setup (pairs with threejs-ref/pages/three_rt_shadow.js): ortho ±24, near 1, far 176, bias −0.0005,
// normalBias 0.025, map 2048, sun from (−0.38, 0.86, 0.34), seen through an oblique orthographic camera. Contact cases:
// boxes hovering 0 / 3 / 6 / 11 / 20 cm over the floor, a thin wall on the floor (the 1-px contact strip along its side),
// an inside-out (reversed winding) tube, a DoubleSide card and a BackSide box.
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;

ThreeApp.Run(app =>
{
    var renderer = app.renderer;
    double W = window.innerWidth, H = window.innerHeight;
    renderer.shadowMap.enabled = true; renderer.shadowMap.type = PCFShadowMap;
    renderer.toneMapping = NeutralToneMapping;
    var scene = new Scene();
    scene.background = new Color(0x1c1b21);
    scene.add(new HemisphereLight(0xe2e4f0, 0x5e5446, 1.3));
    var sun = new DirectionalLight(0xfff0dc, 1.9);
    sun.castShadow = true; sun.shadow.mapSize.set(2048, 2048); sun.shadow.bias = -0.0005; sun.shadow.normalBias = 0.025;
    double e = 24; var dir = new Vector3(-0.38, 0.86, 0.34).normalize();
    var sc = sun.shadow.camera; sc.left = -e; sc.right = e; sc.top = e; sc.bottom = -e; sc.near = 1; sc.far = e * 4 + 80; sc.updateProjectionMatrix();
    sun.position.copy(dir).multiplyScalar(e * 2 + 30); scene.add(sun); scene.add(sun.target);
    var floor = new Mesh(new PlaneGeometry(40, 40), new MeshStandardMaterial { color = 0x8b8475, roughness = 1 });
    floor.rotation.x = -Math.PI / 2; floor.receiveShadow = true; scene.add(floor);
    var mat = new MeshStandardMaterial { color = 0xc08040, roughness = 0.95 };
    double[] hs = { 0, 0.03, 0.06, 0.11, 0.2 };
    for (int i = 0; i < hs.Length; i++)
    {
        var b = new Mesh(new BoxGeometry(0.3, 0.2, 0.3), mat); b.position.set(-3 + i * 1.2, 0.1 + hs[i], -1); b.castShadow = b.receiveShadow = true; scene.add(b);
    }
    var wall = new Mesh(new BoxGeometry(0.25, 1.25, 2.5), new MeshStandardMaterial { color = 0x6a4a30, roughness = 1 });
    wall.position.set(-2.5, 0.625, 1.2); wall.castShadow = wall.receiveShadow = true; scene.add(wall);
    var skirt = new Mesh(new BoxGeometry(1, 0.052, 1), new MeshStandardMaterial { color = 0x3a3028, roughness = 1 });
    skirt.position.set(-1, 0.026, 1.2); skirt.receiveShadow = true; skirt.castShadow = true; scene.add(skirt);
    var tubeGeo = new CylinderGeometry(0.12, 0.12, 1.4, 10, 1, true); tubeGeo.rotateZ(Math.PI / 2);
    var idx = tubeGeo.index!.array; for (int i = 0; i < idx.length; i += 3) { var t = idx[i]; idx[i] = idx[i + 2]; idx[i + 2] = t; }   // inside out
    var tube = new Mesh(tubeGeo, new MeshStandardMaterial { color = 0x707078, roughness = 0.8 }); tube.position.set(0.8, 0.5, 1.2); tube.castShadow = tube.receiveShadow = true; scene.add(tube);
    var card = new Mesh(new PlaneGeometry(0.8, 1), new MeshStandardMaterial { color = 0x40a060, side = DoubleSide }); card.position.set(2.4, 0.5, 1.2); card.rotation.y = 0.6; card.castShadow = card.receiveShadow = true; scene.add(card);
    var back = new Mesh(new BoxGeometry(0.6, 0.6, 0.6), new MeshStandardMaterial { color = 0x6080c0, side = BackSide }); back.position.set(3.6, 0.3, -1); back.castShadow = back.receiveShadow = true; scene.add(back);
    // oblique ortho camera like the PixelRenderer (45°, ~3 screen px per 1/16 m)
    double mpp = 1.0 / 16 / 3;
    var cam = new OrthographicCamera(-W * mpp / 2, W * mpp / 2, H * mpp * Math.SQRT1_2 / 2, -H * mpp * Math.SQRT1_2 / 2, 1, 380);
    cam.position.set(0, 120 * Math.SQRT1_2, 120 * Math.SQRT1_2); cam.lookAt(0, 0, 0);
    app.onFrame(_ => renderer.render(scene, cam), takesOverRendering: true);
});
