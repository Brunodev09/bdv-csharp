#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// PMREM environment lighting parity (pairs with tools/baselines/three/pages/pmrem.js): PMREMGenerator.fromScene(new
// RoomEnvironment(), 0.04) as scene.environment, a blurred emissive-panel scene as a material envMap, an equirectangular
// DataTexture envMap converted on the fly, environmentIntensity / envMapIntensity / envMapRotation, Standard / Physical /
// Lambert / Phong.
using BdvEngine.Three;
using static BdvEngine.Three.THREE;

ThreeApp.Run((scene, camera, renderer) =>
{
    renderer.toneMapping = ACESFilmicToneMapping;
    scene.background = new Color(0x202024);
    camera.position.set(0.4, 0.25, 4.6); camera.lookAt(0.4, 0.15, 0);
    var pmrem = new PMREMGenerator(renderer);
    scene.environment = pmrem.fromScene(new RoomEnvironment(), 0.04).texture;
    scene.environmentIntensity = 0.8;
    // Netherreign's overlord stage environment: emissive panels in a dark sphere, blurred
    var s = new Scene();
    s.add(new Mesh(new SphereGeometry(50, 32, 16), new MeshBasicMaterial { color = new Color(0.035, 0.02, 0.05), side = BackSide }));
    void Panel(double w, double h, (double r, double g, double b) c, (double x, double y, double z) pos)
    {
        var m = new Mesh(new PlaneGeometry(w, h), new MeshBasicMaterial { color = new Color(c.r, c.g, c.b), side = DoubleSide });
        m.position.set(pos.x, pos.y, pos.z); m.lookAt(0, 0, 0); s.add(m);
    }
    Panel(14, 12, (3.2, 2.7, 2.2), (-14, 16, 18));
    Panel(12, 26, (3.0, 0.5, 2.4), (20, 6, -16));
    Panel(12, 26, (1.2, 0.5, 2.8), (-22, 4, -12));
    Panel(30, 10, (1.0, 0.15, 0.8), (0, -22, 8));
    var stageEnv = pmrem.fromScene(s, 0.03).texture;
    pmrem.dispose();
    // Darker Below's liquid: a tiny equirectangular sRGB DataTexture as envMap
    var eq = new DataTexture(new Uint8Array(new[] {
        10, 12, 14, 255, 14, 16, 18, 255, 10, 12, 14, 255, 14, 16, 18, 255,
        4, 5, 6, 255, 5, 6, 7, 255, 4, 5, 6, 255, 5, 6, 7, 255,
    }), 4, 2);
    eq.mapping = EquirectangularReflectionMapping; eq.colorSpace = SRGBColorSpace; eq.needsUpdate = true;
    var sun = new DirectionalLight(0xfff0d8, 1.2); sun.position.set(-3, 5, 4); scene.add(sun);
    var geo = new SphereGeometry(0.45, 48, 32);
    var mats = new List<Material>();
    foreach (var r in new[] { 0, 0.2, 0.4, 0.7, 1 }) mats.Add(new MeshStandardMaterial { color = 0xd8c0a0, metalness = 1, roughness = r });
    mats.AddRange(new Material[] {
        new MeshStandardMaterial { color = 0x3060c0, metalness = 0, roughness = 0.15 },
        new MeshStandardMaterial { color = 0x3060c0, metalness = 0, roughness = 0.6, envMapIntensity = 2.2 },
        new MeshPhysicalMaterial { color = 0xa02020, metalness = 0, roughness = 0.4, clearcoat = 1, clearcoatRoughness = 0.05 },
        new MeshLambertMaterial { color = 0xc0c0c0 },
        new MeshPhongMaterial { color = 0xc0c0c0, shininess = 60 },
        new MeshStandardMaterial { color = 0xffffff, metalness = 1, roughness = 0.1, envMap = stageEnv },
        new MeshStandardMaterial { color = 0xffffff, metalness = 1, roughness = 0.45, envMap = stageEnv, envMapIntensity = 1.5 },
        new MeshStandardMaterial { color = 0x081014, roughness = 0.08, metalness = 0.15, envMap = eq, envMapIntensity = 1 },
        new MeshStandardMaterial { color = 0xd8c0a0, metalness = 1, roughness = 0.25, envMapRotation = new Euler(0, Math.PI / 2, 0) },
        new MeshBasicMaterial { color = 0x40ff80 },
    });
    for (int i = 0; i < mats.Count; i++)
    {
        var mesh = new Mesh(geo, mats[i]);
        mesh.position.set((i % 5 - 2) * 1.1, 1.25 - Math.Floor(i / 5.0) * 1.1, 0);
        scene.add(mesh);
    }
    // a box with flat faces shows the environment's layout
    var box = new Mesh(new BoxGeometry(0.7, 0.7, 0.7), new MeshStandardMaterial { color = 0xffffff, metalness = 1, roughness = 0.05 });
    box.position.set(3.2, 0.2, 0); box.rotation.set(0.5, 0.7, 0); scene.add(box);
});
