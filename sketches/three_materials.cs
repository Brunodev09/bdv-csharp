#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Materials grid parity: MeshStandard roughness × metalness + Basic/Lambert/Phong/Toon/Normal/Physical/Depth (pairs with threejs-ref/pages/three_materials.js)
using BdvEngine.Three;
using static BdvEngine.Three.THREE;

ThreeApp.Run((scene, camera, renderer) =>
{
    renderer.toneMapping = ACESFilmicToneMapping;
    scene.background = new Color(0x26282e);
    camera.position.set(0, 0.6, 7.2); camera.lookAt(0, 0.6, 0);
    scene.add(new HemisphereLight(0xddeeff, 0x202020, 1.0));
    var sun = new DirectionalLight(0xffffff, 2.5); sun.position.set(-3, 4, 5); scene.add(sun);
    var pt = new PointLight(0xff9050, 20); pt.position.set(4, -1, 3); scene.add(pt);
    var geo = new SphereGeometry(0.42, 32, 24);
    for (int m = 0; m < 3; m++) for (int r = 0; r < 7; r++)
    {
        var s = new Mesh(geo, new MeshStandardMaterial { color = 0xd08040, roughness = r / 6.0, metalness = m / 2.0 });
        s.position.set((r - 3) * 1.05, 2.6 - m * 1.05, 0); scene.add(s);
    }
    var grad = new DataTexture(new Uint8Array(new[] { 60, 60, 60, 255, 140, 140, 140, 255, 255, 255, 255, 255 }), 3, 1); grad.needsUpdate = true;
    var others = new List<Material> {
        new MeshBasicMaterial { color = 0x4080ff },
        new MeshLambertMaterial { color = 0x4080ff, emissive = 0x101000 },
        new MeshPhongMaterial { color = 0x4080ff, specular = 0xffffff, shininess = 80 },
        new MeshToonMaterial { color = 0x4080ff },
        new MeshToonMaterial { color = 0x4080ff, gradientMap = grad },
        new MeshNormalMaterial(),
        new MeshPhysicalMaterial { color = 0x4080ff, roughness = 0.6, clearcoat = 1, clearcoatRoughness = 0.1 },
        new MeshPhysicalMaterial { color = 0x4080ff, roughness = 0.5, sheen = 1, sheenColor = 0xffffff, sheenRoughness = 0.4 },
        new MeshPhongMaterial { color = 0x4080ff, flatShading = true },
        new MeshStandardMaterial { color = 0x4080ff, wireframe = true },
        new MeshLambertMaterial { color = 0x4080ff, flatShading = true },
    };
    others.forEach((mat, i) =>
    {
        var s = new Mesh(geo, mat);
        s.position.set((i % 6 - 2.5) * 1.15, -0.7 - (i / 6) * 1.05, 0); scene.add(s);
    });
});
