#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Blending modes, polygonOffset, colorWrite, depthFunc, float/half DataTextures, wrapS ≠ wrapT, drawRange
// (pairs with threejs-ref/pages/three_state.js)
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;

ThreeApp.Run((scene, camera, renderer) =>
{
    scene.background = new Color(0x303848);
    camera.position.set(0, 0, 9); camera.lookAt(0, 0, 0);
    scene.add(new AmbientLight(0xffffff, 2.5));
    int[] bars = { 0xff4020, 0x20c040, 0x2060ff, 0xf0f0f0 };
    for (int i = 0; i < bars.Length; i++)
    {
        var b = new Mesh(new PlaneGeometry(10, 0.9), new MeshBasicMaterial { color = bars[i] });
        b.position.set(0, 1.9 - i * 0.6, -1); scene.add(b);
    }
    Mesh q(Material mat, double x, double y) { var m = new Mesh(new PlaneGeometry(1.4, 1.4), mat); m.position.set(x, y, 0); scene.add(m); return m; }
    q(new MeshBasicMaterial { color = 0xffff00, transparent = true, opacity = 0.6 }, -4, 1);
    q(new MeshBasicMaterial { color = 0x808080, blending = AdditiveBlending, transparent = true }, -2.4, 1);
    q(new MeshBasicMaterial { color = 0x806040, blending = SubtractiveBlending, premultipliedAlpha = true, transparent = true }, -0.8, 1);
    q(new MeshBasicMaterial { color = 0x80c0ff, blending = MultiplyBlending, premultipliedAlpha = true, transparent = true }, 0.8, 1);
    q(new MeshBasicMaterial { color = 0x4080ff, blending = CustomBlending, blendEquation = ReverseSubtractEquation,
        blendSrc = OneFactor, blendDst = OneFactor, transparent = true }, 2.4, 1);
    q(new MeshBasicMaterial { color = 0xff8000, blending = AdditiveBlending, premultipliedAlpha = true, transparent = true, opacity = 0.5 }, 4, 1);
    var bas = q(new MeshBasicMaterial { color = 0x404040 }, -3.2, -1.2); bas.scale.set(1.6, 1, 1);
    var decal = q(new MeshBasicMaterial { color = 0xff00ff, polygonOffset = true, polygonOffsetFactor = -1, polygonOffsetUnits = -4 }, -3.2, -1.2); decal.scale.set(0.8, 0.5, 1);
    var occ = q(new MeshBasicMaterial { colorWrite = false }, -1.2, -1.2); occ.position.z = 0.5; occ.scale.set(0.6, 0.6, 1); occ.renderOrder = -1;
    var behind = q(new MeshBasicMaterial { color = 0x00ffff }, -1.2, -1.2); behind.scale.set(1.2, 1.2, 1);
    var always = q(new MeshBasicMaterial { color = 0xffff80, depthFunc = AlwaysDepth }, 0.2, -1.2); always.position.z = -2; always.scale.set(0.6, 0.6, 1);
    const int N = 4; var f = new Float32Array(N * N * 4);
    for (int i = 0; i < N * N; i++) { f[i * 4] = (i % N) / 3.0; f[i * 4 + 1] = (i / N) / 3.0; f[i * 4 + 2] = 0.5; f[i * 4 + 3] = 1; }
    var ft = new DataTexture(f, N, N, RGBAFormat, FloatType); ft.needsUpdate = true;
    q(new MeshBasicMaterial { map = ft }, 1.6, -1.2);
    var h = new Uint16Array(N * N);
    for (int i = 0; i < N * N; i++) h[i] = DataUtils.toHalfFloat(i / 15.0);
    var ht = new DataTexture(h, N, N, RedFormat, HalfFloatType) { magFilter = LinearFilter }; ht.needsUpdate = true;
    q(new MeshBasicMaterial { map = ht }, 3.0, -1.2);
    var cd = new Uint8Array(N * N * 4);
    for (int i = 0; i < N * N; i++) { bool on = ((i % N) + (i / N)) % 2 != 0; cd[i * 4] = on ? 255 : 40; cd[i * 4 + 1] = on ? 200 : 40; cd[i * 4 + 2] = 60; cd[i * 4 + 3] = 255; }
    var wt = new DataTexture(cd, N, N) { wrapS = RepeatWrapping, wrapT = ClampToEdgeWrapping }; wt.repeat.set(3, 2); wt.offset.set(0, -0.5); wt.needsUpdate = true;
    q(new MeshBasicMaterial { map = wt }, 4.4, -1.2);
    var sg = new SphereGeometry(0.7, 16, 12); sg.setDrawRange(0, (int)Math.floor(sg.index!.count / 2.0 / 3) * 3);
    var sph = new Mesh(sg, new MeshNormalMaterial { side = DoubleSide }); sph.position.set(-3.4, -3, 0); sph.rotation.x = 0.4; scene.add(sph);
    var pts = new List<Vector3>(); for (int i = 0; i < 60; i++) pts.push(new Vector3(-1.6 + i * 0.07, -3 + Math.sin(i * 0.3) * 0.5, 0));
    var lg = new BufferGeometry().setFromPoints(pts); lg.setDrawRange(5, 30);
    scene.add(new Line(lg, new LineBasicMaterial { color = 0xffffff }));
    var wg = new TorusGeometry(0.5, 0.2, 8, 16); wg.setDrawRange(0, 120);
    var wire = new Mesh(wg, new MeshBasicMaterial { color = 0xffa040, wireframe = true }); wire.position.set(3.2, -3, 0); scene.add(wire);
});
