#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Transparency / side / alphaTest / depthWrite parity (pairs with threejs-ref/pages/three_transparency.js)
using BdvEngine.Three;
using static BdvEngine.Three.THREE;

ThreeApp.Run((scene, camera, renderer) =>
{
    scene.background = new Color(0x30343c);
    camera.position.set(0, 2.5, 8); camera.lookAt(0, 0.6, 0);
    scene.add(new HemisphereLight(0xffffff, 0x404040, 1.5));
    var sun = new DirectionalLight(0xffffff, 1.5); sun.position.set(2, 4, 3); scene.add(sun);
    var floor = new Mesh(new BoxGeometry(10, 0.1, 4), new MeshStandardMaterial { color = 0x707070 });
    floor.position.y = -0.05; scene.add(floor);
    const int N = 16; var data = new Uint8Array(N * N * 4);
    for (int y = 0; y < N; y++) for (int x = 0; x < N; x++)
    {
        int i = (y * N + x) * 4; data[i] = 255; data[i + 1] = 255; data[i + 2] = 255; data[i + 3] = ((x >> 2) + (y >> 2)) % 2 != 0 ? 255 : (x * 16);
    }
    var alphaTex = new DataTexture(data, N, N); alphaTex.needsUpdate = true;
    Mesh add(Material mat, double x, double y = 0.75, double z = 0, double ry = 0.6) { var m = new Mesh(new BoxGeometry(1.2, 1.2, 1.2), mat); m.position.set(x, y, z); m.rotation.y = ry; scene.add(m); return m; }
    add(new MeshStandardMaterial { color = 0xff4040, transparent = true, opacity = 0.5 }, -3.6);
    add(new MeshStandardMaterial { color = 0x40ff40, transparent = true, opacity = 0.5, side = DoubleSide }, -1.8);
    add(new MeshStandardMaterial { color = 0x4080ff, side = BackSide }, 0);
    add(new MeshStandardMaterial { color = 0xffd040, map = alphaTex, alphaTest = 0.5, side = DoubleSide }, 1.8);
    add(new MeshBasicMaterial { color = 0xff40ff, transparent = true, opacity = 0.35, depthWrite = false }, 3.6);
    int[] cs = { 0xff0000, 0x00ff00, 0x0000ff };
    for (int k = 0; k < 3; k++) add(new MeshBasicMaterial { color = cs[k], transparent = true, opacity = 0.4 }, -0.6 + k * 0.6, 2.4, -1 + k * 0.5, 0).scale.set(1, 0.6, 0.05);
    var inner = add(new MeshStandardMaterial { color = 0xffffff }, 0, 0.75, 1.6, 0.2); inner.scale.setScalar(0.4);
    add(new MeshStandardMaterial { color = 0x80c0ff, transparent = true, opacity = 0.3, roughness = 0.1 }, 0, 0.75, 1.6, 0.2).scale.setScalar(0.8);
});
