#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// InstancedMesh + setColorAt + per-instance attribute parity, 10k instances (pairs with threejs-ref/pages/three_instancing.js). --n 100 --perf
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;

ThreeApp.Run(app =>
{
    var (scene, camera, renderer) = (app.scene, app.camera, app.renderer);
    int n = app.@params.TryGetValue("n", out var ns) ? int.Parse(ns) : 100, count = n * n;
    renderer.toneMapping = NeutralToneMapping;
    scene.background = new Color(0x1a1c22);
    camera.position.set(0, 38, 48); camera.lookAt(0, 0, 0);
    scene.add(new HemisphereLight(0xffffff, 0x303040, 1.5));
    var sun = new DirectionalLight(0xffffff, 2); sun.position.set(5, 10, 4); scene.add(sun);
    // --meshes: the same grid as `count` separate Mesh objects (one shared geometry + material, auto-instanced by the
    // engine) — the "before" of the --perf comparison; no per-instance colours there.
    bool asMeshes = app.@params.ContainsKey("meshes");
    var sharedGeo = new BoxGeometry(0.4, 1, 0.4); var sharedMat = new MeshStandardMaterial { roughness = 0.5 };
    var meshes = asMeshes ? new Mesh[count] : null;
    var mesh = new InstancedMesh(sharedGeo, sharedMat, asMeshes ? 0 : count);
    Matrix4 m = new(); Quaternion q = new(); Vector3 p = new(), s = new(); Euler e = new(); Color c = new();
    for (int i = 0; i < count; i++)
    {
        int x = i % n, z = (int)Math.floor(i / (double)n);
        var hgt = 0.3 + 1.7 * (0.5 + 0.5 * Math.sin(x * 0.21) * Math.cos(z * 0.17));
        p.set((x - n / 2.0) * 0.5, hgt / 2, (z - n / 2.0) * 0.5);
        q.setFromEuler(e.set(0, (x * 7 + z * 13) % 10 * 0.15, 0));
        s.set(1, hgt, 1);
        if (asMeshes) { var mi = meshes![i] = new Mesh(sharedGeo, sharedMat); mi.position.copy(p); mi.quaternion.copy(q); mi.scale.copy(s); scene.add(mi); continue; }
        mesh.setMatrixAt(i, m.compose(p, q, s));
        mesh.setColorAt(i, c.setHSL((x + z) / (2.0 * n), 0.7, 0.5));
    }
    if (!asMeshes) scene.add(mesh);
    var geo = new BoxGeometry(0.8, 0.8, 0.8);
    var k = new Float32Array(20);
    for (int i = 0; i < 20; i++) k[i] = i / 19.0;
    geo.setAttribute("aFade", new InstancedBufferAttribute(k, 1));
    var mat = new MeshLambertMaterial { color = 0xffffff };
    mat.onBeforeCompile = (sh, _) =>
    {
        sh.vertexShader = "attribute float aFade;\nvarying float vFade;\n" + sh.vertexShader.replace("#include <begin_vertex>", "#include <begin_vertex>\nvFade = aFade;");
        sh.fragmentShader = "varying float vFade;\n" + sh.fragmentShader.replace("#include <color_fragment>", "#include <color_fragment>\ndiffuseColor.rgb *= vec3(1.0, vFade, 1.0 - vFade);");
    };
    var row = new InstancedMesh(geo, mat, 20);
    for (int i = 0; i < 20; i++) row.setMatrixAt(i, m.makeTranslation(-19 + i * 2, 4, 22));
    scene.add(row);

    // --perf: animate every instance matrix each frame and report the CPU frame time
    bool perf = app.@params.ContainsKey("perf");
    var sw = new System.Diagnostics.Stopwatch(); var wall = System.Diagnostics.Stopwatch.StartNew(); double acc = 0; int frames = 0;
    app.onFrame(dt =>
    {
        sw.Restart();
        if (perf)
        {
            double t = app.time;
            for (int i = 0; i < count; i++)
            {
                int x = i % n, z = i / n;
                var hgt = 0.3 + 1.7 * (0.5 + 0.5 * Math.sin(x * 0.21 + t) * Math.cos(z * 0.17));
                p.set((x - n / 2.0) * 0.5, hgt / 2, (z - n / 2.0) * 0.5);
                q.setFromEuler(e.set(0, (x * 7 + z * 13) % 10 * 0.15 + t, 0));
                s.set(1, hgt, 1);
                if (asMeshes) { var mi = meshes![i]; mi.position.copy(p); mi.quaternion.copy(q); mi.scale.copy(s); }
                else mesh.setMatrixAt(i, m.compose(p, q, s));
            }
            if (!asMeshes) mesh.instanceMatrix.needsUpdate = true;
        }
        renderer.render(scene, camera);
        if (perf && ++frames > 10)
        {
            if (frames == 11) wall.Restart();
            acc += sw.Elapsed.TotalMilliseconds;
            if (frames % 50 == 0) System.Console.WriteLine($"[perf] {count} instances: update+sync {acc / (frames - 10):F2} ms/frame (CPU), whole frame {wall.Elapsed.TotalMilliseconds / (frames - 11):F2} ms (vsync), draw calls {renderer.info.render.calls}");
        }
    }, takesOverRendering: true);
});
