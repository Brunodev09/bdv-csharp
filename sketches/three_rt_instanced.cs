#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// InstancedBufferGeometry + interleaved attributes (pairs with threejs-ref/pages/three_rt_instanced.js), Delvehold's VFX
// particle layout: per-vertex position+uv in one InterleavedBuffer, 9 vec4 instance lanes (a0..a8) in one
// InstancedInterleavedBuffer (stride 36, DynamicDrawUsage), instanceCount < capacity, a later partial update through
// addUpdateRange, premultiplied CustomBlending, DoubleSide, renderOrder; plus a second geometry with a plain
// InstancedBufferAttribute (meshPerAttribute 2).
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;

ThreeApp.Run(app =>
{
    var (scene, camera, renderer) = (app.scene, app.camera, app.renderer);
    scene.background = new Color(0x182028);
    camera.position.set(0, 3, 9); camera.lookAt(0, 1, 0);
    scene.add(new HemisphereLight(0xffffff, 0x404040, 1.0));
    var floor = new Mesh(new PlaneGeometry(14, 8), new MeshStandardMaterial { color = 0x505860 });
    floor.rotation.x = -Math.PI / 2; scene.add(floor);
    const int CAP = 512, STRIDE = 36, N = 300;
    double seed = 7;   // JS numbers: the product rounds like a double
    double rnd() { seed = (seed * 1103515245 + 12345) % 2147483648; return seed / 2147483648; }
    var quad = new InterleavedBuffer(new Float32Array(new double[] { -0.5, -0.5, 0, 0, 0, 0.5, -0.5, 0, 1, 0, 0.5, 0.5, 0, 1, 1, -0.5, 0.5, 0, 0, 1 }), 5);
    var data = new Float32Array(CAP * STRIDE);
    for (int i = 0; i < CAP; i++)
    {
        int o = i * STRIDE;
        data[o] = (rnd() - 0.5) * 10; data[o + 1] = 0.3 + rnd() * 3; data[o + 2] = (rnd() - 0.5) * 4; data[o + 3] = 0.15 + rnd() * 0.35;   // a0 pos, size
        data[o + 4] = rnd(); data[o + 5] = rnd(); data[o + 6] = rnd(); data[o + 7] = 0.4 + rnd() * 0.6;                                     // a1 colour, opacity
        for (int k = 2; k < 9; k++) for (int c = 0; c < 4; c++) data[o + k * 4 + c] = rnd();                                                 // a2..a8
    }
    var buf = new InstancedInterleavedBuffer(data, STRIDE, 1);
    buf.setUsage(DynamicDrawUsage);
    var geo = new InstancedBufferGeometry();
    geo.setAttribute("position", new InterleavedBufferAttribute(quad, 3, 0));
    geo.setAttribute("uv", new InterleavedBufferAttribute(quad, 2, 3));
    geo.setIndex(new[] { 0, 1, 2, 0, 2, 3 });
    for (int k = 0; k < 9; k++) geo.setAttribute("a" + k, new InterleavedBufferAttribute(buf, 4, k * 4));
    geo.instanceCount = N;
    geo.boundingSphere = new Sphere(new Vector3(), 1e5);
    var mat = new ShaderMaterial(new
    {
        vertexShader = @"attribute vec4 a0; attribute vec4 a1; attribute vec4 a2; attribute vec4 a3; attribute vec4 a4; attribute vec4 a5; attribute vec4 a6; attribute vec4 a7; attribute vec4 a8;
      varying vec2 vUv; varying vec4 vCol;
      void main() {
        float k = a2.x + a3.y + a4.z + a5.w + a6.x + a7.y + a8.z;   // every lane counts
        vec3 p = a0.xyz + vec3(0.0, (a8.w - 0.5) * 0.4, 0.0);
        vec4 mv = modelViewMatrix * vec4(p, 1.0);
        mv.xy += position.xy * a0.w * (0.6 + 0.12 * k);
        gl_Position = projectionMatrix * mv;
        vUv = uv;
        vCol = vec4(a1.rgb * (0.3 + 0.12 * k), a1.a);
      }",
        fragmentShader = @"varying vec2 vUv; varying vec4 vCol;
      void main() { float d = length(vUv - 0.5) * 2.0; if (d > 1.0) discard; float a = vCol.a * (1.0 - d * d); gl_FragColor = vec4(vCol.rgb * a, a); }",
        side = DoubleSide,
    });
    mat.blending = CustomBlending; mat.blendEquation = AddEquation;
    mat.blendSrc = OneFactor; mat.blendDst = OneMinusSrcAlphaFactor;
    mat.blendSrcAlpha = OneFactor; mat.blendDstAlpha = OneMinusSrcAlphaFactor;
    mat.transparent = true; mat.depthWrite = false;
    var mesh = new Mesh(geo, mat);
    mesh.frustumCulled = false; mesh.renderOrder = 8; scene.add(mesh);
    // plain InstancedBufferAttribute, meshPerAttribute 2: pairs of instances share an offset
    var g2 = new InstancedBufferGeometry();
    g2.setAttribute("position", new Float32BufferAttribute(new double[] { -0.2, 0, 0, 0.2, 0, 0, 0, 0.5, 0 }, 3));
    g2.setAttribute("iOff", new InstancedBufferAttribute(new Float32Array(new double[] { -4, 0, 3, -2, 0, 3, 0, 0, 3, 2, 0, 3 }), 3, false, 2));
    g2.setAttribute("iCol", new InstancedBufferAttribute(new Float32Array(new double[] { 1, 0.3, 0.2, 0.2, 1, 0.3, 0.3, 0.4, 1, 1, 1, 0.3, 1, 0.3, 1, 0.3, 1, 1, 1, 1, 1, 0.5, 0.5, 0.5 }), 3));
    g2.instanceCount = 8;
    var m2 = new Mesh(g2, new ShaderMaterial(new
    {
        vertexShader = "attribute vec3 iOff; attribute vec3 iCol; varying vec3 vC; void main() { vC = iCol; vec3 p = position + iOff + vec3(float(gl_InstanceID - (gl_InstanceID / 2) * 2) * 0.5, 0.0, 0.0); gl_Position = projectionMatrix * modelViewMatrix * vec4(p, 1.0); }",
        fragmentShader = "varying vec3 vC; void main() { gl_FragColor = vec4(vC, 1.0); }",
        side = DoubleSide,
    }));
    m2.frustumCulled = false; scene.add(m2);
    int frame = 0;
    app.onFrame(_ =>
    {
        frame++;
        if (frame == 3)
        {
            // recolour instances 100..149 and grow instanceCount: a partial upload
            for (int i = 100; i < 150; i++) { int o = i * STRIDE; data[o + 4] = 1; data[o + 5] = 1; data[o + 6] = 0.2; data[o + 3] = 0.45; }
            buf.clearUpdateRanges();
            buf.addUpdateRange(100 * STRIDE, 50 * STRIDE);
            buf.needsUpdate = true;
            geo.instanceCount = 360;
        }
        renderer.render(scene, camera);
    }, takesOverRendering: true);
});
