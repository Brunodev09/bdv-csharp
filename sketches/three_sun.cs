#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// SunLight + SunLightShadow parity (pairs with tools/baselines/three/pages/sun.js): 2 cascades fitted to the view camera up
// to shadow.camera.far, customDepthMaterial (alpha-tested, swayed by onBeforeCompile), InstancedMesh casters, DoubleSide,
// receiveShadow = false, an invisible caster. --mode point adds a shadow-casting PointLight (three's cube shadow).
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;

ThreeApp.Run(app =>
{
    var (scene, camera, renderer) = (app.scene, app.camera, app.renderer);
    var mode = app.@params.TryGetValue("mode", out var mm) ? mm : "";
    renderer.shadowMap.enabled = true; renderer.shadowMap.type = PCFShadowMap;
    renderer.toneMapping = AgXToneMapping;
    scene.background = new Color(0x8aa0b8);
    camera.fov = 55; camera.near = 0.1; camera.far = 400; camera.updateProjectionMatrix();
    camera.position.set(0, 3.2, 9); camera.lookAt(0, 0.6, -8);
    scene.add(new HemisphereLight(0x8899aa, 0x332211, 0.6));
    var sun = new SunLight(0xfff0d8, 3);
    sun.castShadow = true; sun.shadow.mapSize.set(1024, 1024); sun.shadow.bias = -0.0003; sun.shadow.normalBias = 0.04; sun.shadow.radius = 3;
    sun.shadow.camera.far = 100;
    sun.position.set(0.45, 0.8, 0.35);
    scene.add(sun);
    var ground = new Mesh(new PlaneGeometry(200, 200), new MeshStandardMaterial { color = 0x7a8a60, roughness = 1 });
    ground.rotation.x = -Math.PI / 2; ground.receiveShadow = true; scene.add(ground);
    Mesh Box(double x, double y, double z, double w, double h, double d, int color)
    {
        var m = new Mesh(new BoxGeometry(w, h, d), new MeshStandardMaterial { color = color, roughness = 0.8 });
        m.position.set(x, y + h / 2, z); m.castShadow = m.receiveShadow = true; scene.add(m); return m;
    }
    Box(-2, 0, 4, 1, 1, 1, 0xc05030); Box(2.2, 0, 2, 0.6, 2.5, 0.6, 0x3060c0); Box(0, 0, -6, 3, 1.5, 0.5, 0xd0a040);
    Box(-6, 0, -20, 2, 4, 2, 0x808080); Box(5, 0, -35, 3, 6, 3, 0x909070); Box(-10, 0, -60, 4, 10, 4, 0xa07050);
    var nos = Box(3.5, 0, 5, 0.8, 0.8, 0.8, 0x40c040); nos.receiveShadow = false;
    var hidden = Box(-3.5, 0, 1, 1, 3, 1, 0xffffff); hidden.material.visible = false;
    var inst = new InstancedMesh(new CylinderGeometry(0.15, 0.2, 2, 8), new MeshStandardMaterial { color = 0x6a4a30, roughness = 1 }, 12);
    var m4 = new Matrix4();
    for (int i = 0; i < 12; i++) { m4.makeTranslation(-7 + i * 1.3, 1, -3 - i * 1.6); inst.setMatrixAt(i, m4); }
    inst.castShadow = inst.receiveShadow = true; scene.add(inst);
    var card = new Mesh(new PlaneGeometry(1.6, 1.2), new MeshStandardMaterial { color = 0xe0e0e0, side = DoubleSide });
    card.position.set(-1, 1.2, -1); card.rotation.y = 0.7; card.castShadow = card.receiveShadow = true; scene.add(card);
    int N = 16; var data = new Uint8Array(N * N * 4);
    for (int y = 0; y < N; y++) for (int x = 0; x < N; x++)
    {
        int o = (y * N + x) * 4; bool on = ((x >> 2) + (y >> 2)) % 2 == 0 || (x - 8) * (x - 8) + (y - 8) * (y - 8) < 9;
        data[o] = 60; data[o + 1] = 150; data[o + 2] = 50; data[o + 3] = on ? 255 : 0;
    }
    var leafTex = new DataTexture(data, N, N); leafTex.needsUpdate = true; leafTex.magFilter = NearestFilter;
    Action<ShaderObject, WebGLRenderer?> sway = (shader, _) => { shader.vertexShader = shader.vertexShader.Replace("#include <begin_vertex>", "#include <begin_vertex>\n transformed.x += position.y * 0.6;"); };
    var leafMat = new MeshStandardMaterial { map = leafTex, alphaTest = 0.5, side = DoubleSide }; leafMat.onBeforeCompile = sway;
    var leafDepth = new MeshDepthMaterial { depthPacking = RGBADepthPacking, map = leafTex, alphaTest = 0.5 }; leafDepth.onBeforeCompile = sway;
    var leaf = new Mesh(new PlaneGeometry(2, 2, 2, 2), leafMat); leaf.position.set(1.2, 1.6, 0.5); leaf.castShadow = leaf.receiveShadow = true;
    leaf.customDepthMaterial = leafDepth; scene.add(leaf);
    var sg = new CylinderGeometry(0.25, 0.25, 3, 8, 6); sg.translate(0, 1.5, 0);
    var si = new List<double>(); var sw = new List<double>(); var pa = sg.attributes.position;
    for (int i = 0; i < pa.count; i++) { double y = pa.getY(i), w = Math.min(1, Math.max(0, (y - 1) / 1)); si.AddRange(new double[] { 0, 1, 0, 0 }); sw.AddRange(new[] { 1 - w, w, 0, 0 }); }
    sg.setAttribute("skinIndex", new Uint16BufferAttribute(si.ToArray(), 4)); sg.setAttribute("skinWeight", new Float32BufferAttribute(sw, 4));
    var b0 = new Bone(); var b1 = new Bone(); b1.position.y = 1.5; b0.add(b1);
    var sk = new SkinnedMesh(sg, new MeshStandardMaterial { color = 0xb06090, roughness = 0.7 });
    sk.add(b0); sk.bind(new Skeleton(new[] { b0, b1 })); b1.rotation.z = 1.0; sk.position.set(-4, 0, 1); sk.castShadow = sk.receiveShadow = true; scene.add(sk);
    if (mode == "point")
    {
        var p = new PointLight(0xffa040, 8, 12, 2); p.position.set(0.5, 1.4, 3); p.castShadow = true;
        p.shadow.mapSize.set(256, 256); p.shadow.bias = -0.002; p.shadow.normalBias = 0.03; p.shadow.camera.near = 0.15; scene.add(p);
        var leafDist = new MeshDistanceMaterial { map = leafTex, alphaTest = 0.5 }; leafDist.onBeforeCompile = sway;
        leaf.customDistanceMaterial = leafDist;
    }
    app.onFrame(_ => renderer.render(scene, camera), takesOverRendering: true);
});
