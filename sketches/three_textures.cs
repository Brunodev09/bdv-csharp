#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Texture sampling parity: DataTexture wrap/repeat/offset/rotation/filters (pairs with threejs-ref/pages/three_textures.js)
using BdvEngine.Three;
using static BdvEngine.Three.THREE;

ThreeApp.Run((scene, camera, renderer) =>
{
    scene.background = new Color(0x222222);
    camera.position.set(0, 0, 7.5); camera.lookAt(0, 0, 0);
    scene.add(new AmbientLight(0xffffff, 3));
    const int N = 8; var data = new Uint8Array(N * N * 4);
    for (int y = 0; y < N; y++) for (int x = 0; x < N; x++)
    {
        int i = (y * N + x) * 4; bool on = (x + y) % 2 == 0;
        data[i] = on ? 230 : 30 + x * 25; data[i + 1] = on ? 220 : 40 + y * 25; data[i + 2] = on ? 60 : 160; data[i + 3] = 255;
    }
    Texture tex(Action<Texture> setup) { var t = new DataTexture(data, N, N); t.needsUpdate = true; setup(t); return t; }
    var texs = new[] {
        tex(t => {}),
        tex(t => { t.wrapS = t.wrapT = RepeatWrapping; t.repeat.set(2, 2); }),
        tex(t => { t.wrapS = t.wrapT = RepeatWrapping; t.offset.set(0.25, 0.1); }),
        tex(t => { t.wrapS = t.wrapT = RepeatWrapping; t.center.set(0.5, 0.5); t.rotation = 0.4; }),
        tex(t => { t.wrapS = t.wrapT = MirroredRepeatWrapping; t.repeat.set(3, 3); }),
        tex(t => { t.magFilter = LinearFilter; t.colorSpace = SRGBColorSpace; }),
        tex(t => { t.colorSpace = SRGBColorSpace; t.wrapS = t.wrapT = RepeatWrapping; t.repeat.set(1.5, 0.5); t.offset.set(-0.2, 0.3); }),
        tex(t => { t.magFilter = LinearFilter; t.wrapS = t.wrapT = RepeatWrapping; t.repeat.set(0.5, 0.5); t.center.set(0.5, 0.5); t.rotation = -0.7; }),
    };
    for (int i = 0; i < texs.Length; i++)
    {
        var m = new Mesh(new BoxGeometry(1.6, 1.6, 0.1), new MeshBasicMaterial { map = texs[i] });
        m.position.set((i % 4) * 2 - 3, i < 4 ? 1.05 : -1.05, 0);
        scene.add(m);
    }
});
