#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// BatchedMesh parity (pairs with tools/baselines/three/pages/batched.js): Netherreign's nature-layer pattern — several
// geometries in one BatchedMesh, instances added / deleted / re-pointed / hidden, per-instance colours, a per-instance
// float data texture read through getIndirectIndex( gl_DrawID ) in onBeforeCompile, batchingMatrix, shadows,
// setInstanceCount / setGeometrySize growth, a partial data-texture upload (addUpdateRange) on a later frame.
using BdvEngine.Three;
using static BdvEngine.Three.THREE;

Action? tick = null;
ThreeApp.Run((scene, camera, renderer) =>
{
    renderer.shadowMap.enabled = true;
    renderer.toneMapping = ACESFilmicToneMapping;
    scene.background = new Color(0x9fb4c8);
    camera.position.set(0, 7, 10); camera.lookAt(0, 0, 0);
    scene.add(new HemisphereLight(0xdde8ff, 0x403830, 1.2));
    var sun = new DirectionalLight(0xfff2e0, 2.2);
    sun.position.set(-5, 9, 4); sun.castShadow = true;
    sun.shadow.mapSize.set(2048, 2048);
    var sc = sun.shadow.camera; sc.left = -9; sc.right = 9; sc.top = 9; sc.bottom = -9; sc.near = 0.5; sc.far = 30;
    sun.shadow.bias = -0.0005;
    scene.add(sun);
    var ground = new Mesh(new PlaneGeometry(30, 30), new MeshStandardMaterial { color = 0x6a7a50, roughness = 1 });
    ground.rotation.x = -Math.PI / 2; ground.receiveShadow = true; scene.add(ground);

    const int W = 64;
    var data = new Float32Array(W * 4 * 4);
    var tex = new DataTexture(data, W, 4, RGBAFormat, FloatType);
    tex.magFilter = tex.minFilter = NearestFilter; tex.generateMipmaps = false; tex.needsUpdate = true;
    var mat = new MeshStandardMaterial { color = 0xffffff, roughness = 0.7, metalness = 0 };
    var dataU = new Uniform(tex);
    mat.onBeforeCompile = (shader, _) =>
    {
        shader.uniforms["tData"] = dataU;
        shader.vertexShader = shader.vertexShader
            .Replace("#include <common>", "#include <common>\nuniform highp sampler2D tData;\nvarying vec3 vTint;")
            .Replace("#include <begin_vertex>", @"#include <begin_vertex>
vTint = vec3( 1.0 );
#ifdef USE_BATCHING
{
  int id = int( getIndirectIndex( gl_DrawID ) );
  int w = textureSize( tData, 0 ).x;
  vec4 d = texelFetch( tData, ivec2( id % w, id / w ), 0 );
  vTint = mix( vec3( 1.0 ), d.rgb, d.a );
  vec3 org = ( modelMatrix * batchingMatrix )[ 3 ].xyz;
  transformed.x += 0.12 * sin( org.z * 1.7 ) * max( transformed.y, 0.0 );
}
#endif");
        shader.fragmentShader = shader.fragmentShader
            .Replace("#include <common>", "#include <common>\nvarying vec3 vTint;")
            .Replace("#include <color_fragment>", "#include <color_fragment>\ndiffuseColor.rgb *= vTint;");
    };
    mat.customProgramCacheKey = () => "batched-test-1";

    var box = new BoxGeometry(0.6, 0.6, 0.6); box.translate(0, 0.3, 0);
    var cone = new ConeGeometry(0.35, 1.2, 12); cone.translate(0, 0.6, 0);
    var ball = new SphereGeometry(0.33, 16, 12); ball.translate(0, 0.33, 0);
    var tall = new CylinderGeometry(0.12, 0.2, 1.8, 10); tall.translate(0, 0.9, 0);

    var bm = new BatchedMesh(20, 2000, 6000, mat) { castShadow = true, receiveShadow = true, frustumCulled = false, sortObjects = false };
    scene.add(bm);
    int gBox = bm.addGeometry(box), gCone = bm.addGeometry(cone), gBall = bm.addGeometry(ball);
    var m = new Matrix4(); var q = new Quaternion(); var p = new Vector3(); var s = new Vector3();
    var ids = new List<int>();
    for (int i = 0; i < 40; i++)
    {
        if (bm.instanceCount >= bm.maxInstanceCount) bm.setInstanceCount(bm.maxInstanceCount * 2);
        int g = new[] { gBox, gCone, gBall }[i % 3];
        int id = bm.addInstance(g);
        ids.Add(id);
        double x = (i % 8 - 3.5) * 1.6, z = (Math.Floor(i / 8.0) - 2) * 1.6;
        q.setFromAxisAngle(new Vector3(0, 1, 0), i * 0.7);
        double k = 0.8 + (i % 5) * 0.12;
        m.compose(p.set(x, 0, z), q, s.set(k, k, k));
        bm.setMatrixAt(id, m);
        if (i % 4 == 1) bm.setColorAt(id, new Color().setHSL((i * 0.13) % 1, 0.6, 0.55));
        if (i % 3 == 0) data.set(new double[] { 0.9, 0.3 + (i % 7) * 0.08, 0.2, 0.85 }, id * 4);
    }
    if (bm.unusedVertexCount < 400) bm.setGeometrySize(4000, 12000);
    int gTall = bm.addGeometry(tall);
    bm.deleteInstance(ids[5]); bm.deleteInstance(ids[17]);
    bm.setGeometryIdAt(ids[9], gTall); bm.setGeometryIdAt(ids[22], gTall); bm.setGeometryIdAt(ids[30], gBall);
    bm.setVisibleAt(ids[12], false);
    int re = bm.addInstance(gTall);
    m.compose(p.set(0.8, 0, 4.2), q.identity(), s.set(1.3, 1.3, 1.3)); bm.setMatrixAt(re, m);
    int frame = 0;
    tick = () =>
    {
        if (++frame != 3) return;
        data.set(new double[] { 0.2, 0.4, 1.0, 1.0 }, re * 4);
        tex.addUpdateRange(re * 4, 4);
        tex.needsUpdate = true;
        m.compose(p.set(-5.2, 0, 4.0), q.setFromAxisAngle(new Vector3(0, 1, 0), 0.4), s.set(1.5, 1.5, 1.5));
        bm.setMatrixAt(ids[0], m);
    };
}, _ => tick?.Invoke());
