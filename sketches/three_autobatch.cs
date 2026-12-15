#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Automatic batching self-check (tools/check_autobatch.cs): a three.js scene built to stress WebGLRenderer.autoBatch — many
// meshes sharing materials but not geometries (indexed, non-indexed, draw ranges, vertex colours, non-uniform and mirrored
// scales), shared geometries, coplanar same-material planes (depth ties: three's order decides the winner), textured and
// flat-shaded materials (screen-space derivatives), an onBeforeCompile material with its own vertex attribute, InstancedMeshes
// (with / without instance colours), a BatchedMesh, castShadow / receiveShadow mixes, an alphaTest cutout caster,
// transparent objects interleaved, renderOrder −1 / +1, per-object onBeforeRender hooks, a render target pass — and, with
// `--dynamic 1`, a scene that changes every frame (objects added / removed / hidden, instance counts, a geometry attribute
// updated with update ranges, moving objects).
//
//   dotnet run sketches/three_autobatch.cs -- --autobatch 1|0 [--dynamic 1] --frames 40 --shot out.png --size 960x540
//
// Prints `AUTOBATCH draws=<window render draw calls, last frame> sub=<multi-draw sub-draws, last frame> builds=<batch builds>
// hooks=<onBeforeRender calls>`.
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;

ThreeApp.Run(app =>
{
    var (scene, camera, renderer) = (app.scene, app.camera, app.renderer);
    bool on = !app.@params.TryGetValue("autobatch", out var ab) || ab != "0";
    bool dynamic = app.@params.TryGetValue("dynamic", out var dy) && dy == "1";
    bool withRt = !app.@params.TryGetValue("rt", out var rtArg) || rtArg != "0";
    renderer.autoBatch = on;
    renderer.shadowMap.enabled = true;
    renderer.toneMapping = ACESFilmicToneMapping;
    scene.background = new Color(0x1c2430);
    camera.position.set(0, 13, 15); camera.lookAt(0, 0, 0);
    scene.add(new HemisphereLight(0xf0f0ff, 0x404030, 1.2));
    var sun = new DirectionalLight(0xffffff, 2.2); sun.position.set(-6, 12, 5); sun.castShadow = true;
    sun.shadow.camera.left = -14; sun.shadow.camera.right = 14; sun.shadow.camera.top = 14; sun.shadow.camera.bottom = -14; sun.shadow.mapSize.set(1024, 1024);
    scene.add(sun);
    var floor = new Mesh(new PlaneGeometry(30, 22), new MeshStandardMaterial { color = 0x707068, roughness = 0.9 });
    floor.rotation.x = -Math.PI / 2; floor.receiveShadow = true; scene.add(floor);

    // deterministic pseudo-random numbers (the scene must be identical in both runs)
    uint seed = 12345;
    double R() { seed = seed * 1664525 + 1013904223; return (seed >> 8) / 16777216.0; }

    // ── geometries (indexed, non-indexed, draw range, vertex colours) ──
    BufferGeometry Colored(BufferGeometry g)
    {
        var pos = g.getAttribute("position");
        var col = new double[pos.count * 3];
        for (int i = 0; i < pos.count; i++) { col[i * 3] = 0.5 + 0.5 * Math.sin(i * 0.7); col[i * 3 + 1] = 0.5 + 0.5 * Math.cos(i * 0.3); col[i * 3 + 2] = 0.6; }
        g.setAttribute("color", new Float32BufferAttribute(col, 3));
        return g;
    }
    var geos = new BufferGeometry[]
    {
        Colored(new BoxGeometry(0.8, 0.8, 0.8)),
        Colored(new SphereGeometry(0.5, 12, 8)),
        Colored(new CylinderGeometry(0.3, 0.5, 1.0, 9)),
        Colored(new TorusKnotGeometry(0.35, 0.12, 40, 6)),
        Colored(new ConeGeometry(0.45, 1.0, 7).toNonIndexed()),
        Colored(new DodecahedronGeometry(0.5)),
    };
    var ranged = Colored(new SphereGeometry(0.5, 14, 10)); ranged.setDrawRange(0, 300);
    var matA = new MeshStandardMaterial { roughness = 0.6, vertexColors = true };                     // merge-safe (no maps)
    var tex = new DataTexture(new Uint8Array(Enumerable.Range(0, 32 * 32 * 4).Select(i => (double)((i / 4 % 32 / 4 + i / 4 / 32 / 4) % 2 == 0 ? 230 : 60)).ToArray()), 32, 32);
    tex.magFilter = NearestFilter; tex.generateMipmaps = true; tex.minFilter = LinearMipmapLinearFilter; tex.needsUpdate = true;
    var matT = new MeshStandardMaterial { map = tex, roughness = 0.8 };                                  // derivatives: one sub-draw per object
    var matF = new MeshLambertMaterial { color = 0x80c0a0, flatShading = true };                        // flat shading (dFdx)
    var matU = new MeshStandardMaterial { color = 0xffffff, roughness = 0.7 };                         // onBeforeCompile + own vertex attribute
    matU.onBeforeCompile = (shader, _) =>
    {
        shader.vertexShader = shader.vertexShader.Replace("#include <common>", "#include <common>\nattribute vec3 aTint;\nvarying vec3 vTint;")
                                                 .Replace("#include <begin_vertex>", "#include <begin_vertex>\nvTint = aTint;");
        shader.fragmentShader = shader.fragmentShader.Replace("#include <common>", "#include <common>\nvarying vec3 vTint;")
                                                     .Replace("vec4 diffuseColor = vec4( diffuse, opacity );", "vec4 diffuseColor = vec4( diffuse * vTint, opacity );");
    };
    var matGlass = new MeshStandardMaterial { color = 0x88aaff, transparent = true, opacity = 0.45 };
    var matCut = new MeshStandardMaterial { map = tex, alphaTest = 0.5, side = DoubleSide };
    var matRO = new MeshBasicMaterial { color = 0xffaa33 };

    var objs = new List<Mesh>();
    Mesh Add(BufferGeometry g, Material m, double x, double z, bool cast = true, bool recv = true)
    {
        var o = new Mesh(g, m);
        o.position.set(x, 0.5 + R() * 0.4, z);
        o.rotation.set(R() * 3, R() * 3, R() * 3);
        double s = 0.7 + R() * 0.6; o.scale.set(s, s * (0.6 + R() * 0.8), s);   // non-uniform scales
        o.castShadow = cast; o.receiveShadow = recv;
        scene.add(o); objs.Add(o);
        return o;
    }
    for (int i = 0; i < 60; i++) Add(geos[i % geos.Length], matA, -12 + (i % 12) * 2.1, -9 + (i / 12) * 2.0, cast: i % 3 != 0, recv: i % 7 != 0);
    for (int i = 0; i < 4; i++) Add(ranged, matA, -12 + i * 2.1, 2.5);
    for (int i = 0; i < 18; i++) Add(geos[(i + 2) % geos.Length], matT, -12 + (i % 9) * 2.6, 4.5 + (i / 9) * 2.0);
    for (int i = 0; i < 8; i++) Add(geos[i % 3], matF, 7 + (i % 4) * 1.6, 2.5 + (i / 4) * 1.6);
    for (int i = 0; i < 6; i++)
    {
        var g = geos[i % geos.Length].clone();
        var pos = g.getAttribute("position");
        var tint = new double[pos.count * 3];
        for (int v = 0; v < pos.count; v++) { tint[v * 3] = 0.4 + 0.6 * ((v + i) % 3 == 0 ? 1 : 0); tint[v * 3 + 1] = 0.5; tint[v * 3 + 2] = 0.4 + 0.1 * i; }
        g.setAttribute("aTint", new Float32BufferAttribute(tint, 3));
        Add(g, matU, 8 + (i % 3) * 1.8, -8 + (i / 3) * 1.8);
    }
    var mirrored = Add(geos[3], matA, 10, -3); mirrored.scale.x = -1.2;
    // coplanar planes of one material: the later one in three's order wins every tied pixel
    var planeGeo = Colored(new PlaneGeometry(2.4, 1.6));
    var pA = new Mesh(planeGeo, matA); var pB = new Mesh(Colored(new PlaneGeometry(2.4, 1.6, 2, 1)), matA);
    pA.rotation.x = pB.rotation.x = -Math.PI / 2; pA.position.set(5, 0.02, 7.5); pB.position.set(5.6, 0.02, 7.9);
    scene.add(pA); scene.add(pB);
    // transparent objects interleaved, a cutout caster, renderOrder ±1
    for (int i = 0; i < 6; i++) Add(geos[1], matGlass, -11 + i * 2.1, -10.5, cast: false);
    var cut = new Mesh(new PlaneGeometry(2, 2), matCut); cut.position.set(-3, 1.6, 8); cut.castShadow = true; scene.add(cut);
    var cut2 = new Mesh(new PlaneGeometry(1.4, 1.4), matCut); cut2.position.set(-1, 1.4, 8.4); cut2.castShadow = true; scene.add(cut2);
    var ro1 = Add(geos[0], matRO, 2, 8.5); ro1.renderOrder = 1;
    var ro2 = Add(geos[1], matRO, 3.2, 8.5); ro2.renderOrder = -1;
    var ro3 = Add(geos[2], matRO, 4.4, 8.5);
    // per-object hooks (run at sync time, batched or not)
    int hooks = 0;
    for (int i = 0; i < objs.Count; i += 9) objs[i].onBeforeRender = (_, _, _, _, _, _) => hooks++;

    // InstancedMeshes: one material, different geometries, with and without instance colours
    var matI = new MeshStandardMaterial { roughness = 0.5 };
    var ims = new List<InstancedMesh>();
    var mtx = new Matrix4(); var q = new Quaternion(); var p = new Vector3(); var sc = new Vector3();
    for (int k = 0; k < 6; k++)
    {
        var im = new InstancedMesh(geos[k], matI, 12);
        im.count = 3 + k;
        for (int i = 0; i < 12; i++)
        {
            q.setFromEuler(new Euler(R() * 3, R() * 3, R() * 3));
            mtx.compose(p.set(-12 + k * 2.2 + R() * 0.8, 0.5, 9 + i * 0.25), q, sc.set(0.6, 0.6, 0.6));
            im.setMatrixAt(i, mtx);
            if (k % 2 == 0) im.setColorAt(i, new Color(R(), R(), R()));
        }
        im.castShadow = true; im.receiveShadow = true;
        scene.add(im); ims.Add(im);
    }
    // a BatchedMesh with three geometries
    var bm = new BatchedMesh(24, 4000, 8000, new MeshStandardMaterial { roughness = 0.4 });
    var bgeo = new[] { bm.addGeometry(new BoxGeometry(0.5, 0.5, 0.5)), bm.addGeometry(new SphereGeometry(0.3, 8, 6)), bm.addGeometry(new ConeGeometry(0.3, 0.7, 6)) };
    for (int i = 0; i < 18; i++)
    {
        int id = bm.addInstance(bgeo[i % 3]);
        mtx.makeTranslation(9 + (i % 6) * 0.8, 0.4, 5.5 + (i / 6) * 0.8);
        bm.setMatrixAt(id, mtx);
        bm.setColorAt(id, new Color(0.3 + R() * 0.7, 0.3 + R() * 0.7, 0.3));
    }
    bm.castShadow = true; scene.add(bm);

    // a render target pass (same scene, top camera) shown on a panel — batches are per render root, used by both renders
    var rt = new WebGLRenderTarget(256, 256);
    var top = new OrthographicCamera(-15, 15, 11, -11, 0.1, 40); top.position.set(0, 20, 0); top.lookAt(0, 0, 0);
    var panel = new Mesh(new PlaneGeometry(4, 3), new MeshBasicMaterial { map = rt.texture }); panel.position.set(12, 3, -9); panel.layers.set(1); camera.layers.enable(1);
    scene.add(panel);

    int frame = 0;
    var extra = new List<Mesh>();
    var dynGeo = Colored(new SphereGeometry(0.6, 16, 12));
    var dynMesh = Add(dynGeo, matA, -6, 2.5);
    app.onFrame(_ =>
    {
        frame++;
        if (dynamic)
        {
            // objects added / removed / hidden, instance counts, an attribute updated with update ranges, moving objects
            if (frame % 5 == 0 && extra.Count < 12) extra.Add(Add(geos[frame % geos.Length], frame % 2 == 0 ? matA : matT, -2 + extra.Count * 0.9, 1.0));
            if (frame % 11 == 0 && extra.Count > 0) { scene.remove(extra[0]); extra.RemoveAt(0); }
            objs[(frame * 7) % 60].visible = frame % 13 != 0;
            ims[frame % 6].count = 2 + (frame % 9);
            ims[(frame + 3) % 6].instanceMatrix.needsUpdate = true;
            var pa = dynGeo.getAttribute("position");
            pa.clearUpdateRanges();
            int start = (frame * 30) % (pa.count - 40);
            for (int v = start; v < start + 40; v++) pa.setY(v, pa.getY(v) * (1 + 0.002 * Math.sin(frame + v)));
            pa.addUpdateRange(start * 3, 40 * 3); pa.needsUpdate = true;
            objs[(frame * 3) % 60].position.x += 0.01 * Math.sin(frame);
            bm.setVisibleAt(frame % 18, frame % 4 != 0);
        }
        if (withRt) { renderer.setRenderTarget(rt); renderer.render(scene, top); renderer.setRenderTarget(null); }
        int d0 = BdvEngine.GLStats.DrawCalls; long s0 = BdvEngine.RenderStats.SubDraws;
        renderer.render(scene, camera);
        Console.WriteLine($"AUTOBATCH frame={frame} draws={BdvEngine.GLStats.DrawCalls - d0} sub={BdvEngine.RenderStats.SubDraws - s0} builds={BdvEngine.RenderStats.AutoBatchBuilds} hooks={hooks}");
    }, takesOverRendering: true);
});
