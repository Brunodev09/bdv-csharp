#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// MALLEUS's shared shader globals (pairs with tools/baselines/three/pages/globals.js): plain { x, y, z, w } JS objects and a
// Float32Array(16) assigned by reference into every THREE.ShaderLib entry + UniformsLib.fog, read by patched chunks of built-in
// materials and by a ShaderMaterial merged from UniformsLib.fog; changed after compiling. DataTexture.mipmaps,
// MeshSurfaceSampler (seeded), DecalGeometry.
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;
using JsObject = BdvEngine.Js.JsObject;

ThreeApp.Run(app =>
{
    var (scene, camera, renderer) = (app.scene, app.camera, app.renderer);
    var tint = JsObject.Of("x", 0.0, "y", 0.0, "z", 0.0, "w", 0.0);
    var m = new Float32Array(16); m[0] = 1; m[5] = 1; m[10] = 1; m[15] = 1;
    var UNI = new { uTint = new { value = (object)tint }, uSway = new { value = (object)m } };
    var C = ShaderChunk;
    C["common"] = C["common"] + "\nuniform vec4 uTint;\nuniform mat4 uSway;\n";
    C["emissivemap_fragment"] = C["emissivemap_fragment"] + "\ntotalEmissiveRadiance += uTint.rgb * uTint.w;\n";
    C["begin_vertex"] = C["begin_vertex"] + "\ntransformed = ( uSway * vec4( transformed, 1.0 ) ).xyz;\n";
    foreach (var k in ShaderLib.Keys) ShaderLib[k].uniforms.assign(UNI);
    UniformsLib.fog.assign(UNI);
    scene.background = new Color(0x202830);
    scene.add(new HemisphereLight(0xffffff, 0x404040, 1.2));
    var dl = new DirectionalLight(0xffffff, 1.5); dl.position.set(3, 5, 4); scene.add(dl);
    var std = new Mesh(new SphereGeometry(0.6, 24, 16), new MeshStandardMaterial { color = 0x8080a0, roughness = 0.6 });
    std.position.set(-1.6, 0.6, 0); scene.add(std);
    var lam = new Mesh(new BoxGeometry(0.9, 0.9, 0.9), new MeshLambertMaterial { color = 0xa08060 });
    lam.position.set(0, 0.5, 0); scene.add(lam);
    var smat = new ShaderMaterial(new
    {
        uniforms = UniformsUtils.merge(UniformsLib.fog, Uniforms.From(new { uBase = new { value = new Color(0x206040) } })),
        vertexShader = "#include <common>\nvoid main() {\n#include <begin_vertex>\ngl_Position = projectionMatrix * modelViewMatrix * vec4(transformed, 1.0); }",
        fragmentShader = "#include <common>\nuniform vec3 uBase;\nvoid main() { gl_FragColor = vec4(uBase + uTint.rgb * uTint.w, 1.0); }",
    });
    var sm = new Mesh(new TorusGeometry(0.45, 0.15, 12, 32), smat); sm.position.set(1.6, 0.6, 0); scene.add(sm);
    int[][] cols = { new[] { 255, 0, 0 }, new[] { 0, 255, 0 }, new[] { 0, 0, 255 }, new[] { 255, 255, 0 }, new[] { 0, 255, 255 }, new[] { 255, 0, 255 }, new[] { 255, 255, 255 } };
    Uint8Array Mk(int s, int[] c) { var d = new Uint8Array(s * s * 4); for (int i = 0; i < s * s; i++) { d[i * 4] = c[0]; d[i * 4 + 1] = c[1]; d[i * 4 + 2] = c[2]; d[i * 4 + 3] = 255; } return d; }
    var baseData = Mk(64, cols[0]);
    var mt = new DataTexture(baseData, 64, 64, RGBAFormat, UnsignedByteType);
    var mips = new BdvEngine.Js.JsArray<object?>();
    int[] sizes = { 64, 32, 16, 8, 4, 2, 1 };
    for (int i = 0; i < sizes.Length; i++) mips.push(JsObject.Of("data", i == 0 ? baseData : Mk(sizes[i], cols[i]), "width", (double)sizes[i], "height", (double)sizes[i]));
    mt.mipmaps = mips;
    mt.generateMipmaps = false; mt.minFilter = LinearMipmapLinearFilter; mt.magFilter = LinearFilter; mt.needsUpdate = true;
    var floor = new Mesh(new PlaneGeometry(40, 40), new MeshBasicMaterial { map = mt });
    floor.rotation.x = -Math.PI / 2; floor.position.y = -0.01; mt.repeat.set(40, 40); mt.wrapS = mt.wrapT = RepeatWrapping; scene.add(floor);
    uint seed = 12345;
    double Rnd() { seed = unchecked(seed * 1664525u + 1013904223u); return seed / 4294967296.0; }
    var torus = new TorusKnotGeometry(0.35, 0.1, 64, 8);
    var sampler = new MeshSurfaceSampler(new Mesh(torus)).setRandomGenerator(Rnd).build();
    var pts = new List<double>(); var p = new Vector3(); var n = new Vector3();
    for (int i = 0; i < 400; i++) { sampler.sample(p, n); pts.Add(p.x + n.x * 0.02); pts.Add(p.y + n.y * 0.02 + 1.7); pts.Add(p.z + n.z * 0.02); }
    var pg = new BufferGeometry(); pg.setAttribute("position", new Float32BufferAttribute(pts, 3));
    scene.add(new Points(pg, new PointsMaterial { color = 0xffd040, size = 4, sizeAttenuation = false }));
    std.updateMatrixWorld();
    var dg = new DecalGeometry(std, new Vector3(-1.6, 0.6, 0.6), new Euler(0, 0, 0.4), new Vector3(0.7, 0.4, 0.8));
    scene.add(new Mesh(dg, new MeshBasicMaterial { color = 0xff3020, polygonOffset = true, polygonOffsetFactor = -4 }));
    camera.position.set(0, 2.2, 4.2); camera.lookAt(0, 0.6, 0);
    int f = 0;
    app.onFrame(_ =>
    {
        if (++f == 3) { tint["x"] = 0.9; tint["y"] = 0.3; tint["z"] = 0.1; tint["w"] = 0.5; m[12] = 0.25; m[13] = 0.1; }
        renderer.render(scene, camera);
    }, takesOverRendering: true);
});
