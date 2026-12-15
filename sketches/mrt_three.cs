#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// three.js r186 multiple render targets (MRT) and the render-path features Dive or Die uses, read back and checked
// (tools/check_three_rt.cs runs it on GL and WebGPU; the same page in Chrome printed the expected values):
//  1. WebGLRenderTarget(64, 64, { type: HalfFloatType, count: 3, depthBuffer: false }): a GLSL1-style ShaderMaterial
//     (gl_FragColor + `layout(location = 1/2) out highp vec4`) writing all three; premultiplied CustomBlending
//     (One / OneMinusSrcAlpha) into every attachment; a ShaderMaterial without the extra outputs over the top half
//     is not drawn at all (WebGL 2 / ANGLE: "Active draw buffers with missing fragment shader outputs"), nor are a
//     MeshBasicMaterial or a ShaderMaterial declaring but never writing the outputs; one writing them in a branch is; a
//     GLSL3 ShaderMaterial (`layout(location = 0..2) out vec4`) into a multisampled target; values > 1 kept.
//  2. The same MRT material into a 1-attachment target (the extra outputs are dropped).
//  3. A count: 2 target written by an InstancedBufferGeometry (instanceCount 2 of 8, DynamicDrawUsage) with
//     AdditiveBlending (the light pass).
//  4. DataTextures sampled into a FloatType target: RedFormat HalfFloat (Uint16Array, toHalfFloat) linear-filtered,
//     RGFormat UnsignedByte nearest, RGBAFormat FloatType nearest (float32 values).
//  5. A multisampled count: 3 target; rt.clone() keeps the attachments.
//  6. The window: a composite sampling rt.textures[0..2] and the light target's two textures.
// Prints `MRTCHECK <name> ok|FAIL …` per check and `MRTSUMMARY pass=N fail=M`.
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;

ThreeApp.Run(app =>
{
    var renderer = app.renderer;
    renderer.autoClear = false;
    var quadScene = new Scene();
    var quadCam = new OrthographicCamera(-1, 1, 1, -1, 0, 1);
    var quad = new Mesh(new PlaneGeometry(1, 1)); quad.frustumCulled = false; quadScene.add(quad);
    void Draw(Material m, WebGLRenderTarget? rt, double x0, double y0, double x1, double y1)
    {
        quad.material = m;
        quad.scale.set(x1 - x0, y1 - y0, 1); quad.position.set((x0 + x1) / 2, (y0 + y1) / 2, 0);
        renderer.setRenderTarget(rt); renderer.render(quadScene, quadCam);
    }
    const string VS = "varying vec2 vUv; void main() { vUv = uv; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }";
    const string MRT_FS = @"layout(location = 1) out highp vec4 gEmissive;
layout(location = 2) out highp vec4 gOcc;
uniform vec4 uA; uniform vec4 uB; uniform vec4 uC;
void main() { gl_FragColor = uA; gEmissive = uB; gOcc = uC; }";
    ShaderMaterial Mrt(Vector4 a, Vector4 b, Vector4 c)
    {
        var m = new ShaderMaterial(new
        {
            uniforms = new { uA = new { value = a }, uB = new { value = b }, uC = new { value = c } },
            vertexShader = VS, fragmentShader = MRT_FS, depthTest = false, depthWrite = false, transparent = true,
        });
        m.blending = CustomBlending; m.blendSrc = OneFactor; m.blendDst = OneMinusSrcAlphaFactor;
        m.blendSrcAlpha = OneFactor; m.blendDstAlpha = OneMinusSrcAlphaFactor; m.premultipliedAlpha = true;
        return m;
    }
    var mFull = Mrt(new Vector4(0.5, 0.25, 2.0, 1.0), new Vector4(4.0, 0.0, 1.0, 1.0), new Vector4(1.0, 0.0, 0.0, 1.0));
    var mHalf = Mrt(new Vector4(0.1, 0.2, 0.3, 0.5), new Vector4(0.5, 0.5, 0.0, 0.5), new Vector4(0.25, 0.0, 0.0, 0.5));
    var mPlain = new ShaderMaterial(new
    {
        vertexShader = VS, fragmentShader = "void main() { gl_FragColor = vec4(0.0, 1.0, 0.0, 1.0); }", depthTest = false, depthWrite = false,
    });
    var mGlsl3 = new ShaderMaterial(new
    {
        glslVersion = GLSL3, vertexShader = "out vec2 vUv; void main() { vUv = uv; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }",
        fragmentShader = @"layout(location = 0) out vec4 gColor;
layout(location = 1) out vec4 gNormal;
layout(location = 2) out vec4 gThird;
in vec2 vUv;
void main() { gColor = vec4(0.125, 0.5, 0.75, 1.0); gNormal = vec4(3.0, 2.0, 1.0, 1.0); gThird = vec4(0.0, 0.0, 8.0, 1.0); }",
        depthTest = false, depthWrite = false,
    });

    var mBasic = new MeshBasicMaterial { color = 0xffffff };
    var mUnwritten = new ShaderMaterial(new
    {
        vertexShader = VS, depthTest = false, depthWrite = false,
        fragmentShader = "layout(location = 1) out highp vec4 g1; layout(location = 2) out highp vec4 g2; void main() { gl_FragColor = vec4(1.0); }",
    });
    var mBranch = new ShaderMaterial(new
    {
        uniforms = new { k = new { value = 0.0 } }, vertexShader = VS, depthTest = false, depthWrite = false,
        fragmentShader = "layout(location = 1) out highp vec4 g1; layout(location = 2) out highp vec4 g2; uniform float k; void main() { gl_FragColor = vec4(1.0); if (k > 5.0) { g1 = vec4(2.0); g2 = vec4(3.0); } }",
    });
    var rtPa = new WebGLRenderTarget(8, 8, new { type = HalfFloatType, count = 3, depthBuffer = false });
    var rtPb = new WebGLRenderTarget(8, 8, new { type = HalfFloatType, count = 3, depthBuffer = false });
    var rtPc = new WebGLRenderTarget(8, 8, new { type = HalfFloatType, count = 3, depthBuffer = false });
    var rt3 = new WebGLRenderTarget(64, 64, new { type = HalfFloatType, count = 3, depthBuffer = false });
    var rt1 = new WebGLRenderTarget(16, 16, new { type = HalfFloatType, depthBuffer = false });
    var rtL = new WebGLRenderTarget(32, 32, new { type = HalfFloatType, count = 2, depthBuffer = false });
    var rtD = new WebGLRenderTarget(8, 1, new { type = FloatType, depthBuffer = false, minFilter = NearestFilter, magFilter = NearestFilter });
    var rtM = new WebGLRenderTarget(32, 32, new { type = HalfFloatType, count = 3, samples = 4, depthBuffer = false });

    // light pass: instanced quads, additive, two outputs
    const int MAX = 8;
    var lg = new InstancedBufferGeometry();
    var lq = new PlaneGeometry(1, 1);
    lg.index = lq.index; lg.setAttribute("position", lq.attributes["position"]);
    var aA = new InstancedBufferAttribute(new Float32Array(MAX * 4), 4); aA.setUsage(DynamicDrawUsage);
    lg.setAttribute("aA", aA);
    lg.instanceCount = 0;
    var lm = new ShaderMaterial(new
    {
        vertexShader = @"attribute vec4 aA; varying vec4 vA;
void main() { vA = aA; gl_Position = projectionMatrix * viewMatrix * vec4(aA.xy + position.xy * aA.z, 0.0, 1.0); }",
        fragmentShader = @"layout(location = 1) out highp vec4 gScatter;
varying vec4 vA;
void main() { gl_FragColor = vec4(vec3(1.0, 0.5, 0.25) * vA.w, 1.0); gScatter = vec4(0.0, vA.w, 0.0, 1.0); }",
        transparent = true, depthTest = false, depthWrite = false, blending = AdditiveBlending,
    });
    var lights = new Mesh(lg, lm); lights.frustumCulled = false;
    var lightScene = new Scene(); lightScene.add(lights);

    // data textures (Dive or Die's field: half-float SDF, RG material ids, float params)
    var half = new Uint16Array(4);
    double[] hv = { 0, 1, 2, 10 };
    for (int i = 0; i < 4; i++) half[i] = DataUtils.toHalfFloat(hv[i]);
    var sdf = new DataTexture(half, 4, 1, RedFormat, HalfFloatType);
    sdf.minFilter = sdf.magFilter = LinearFilter; sdf.needsUpdate = true;
    var mat = new DataTexture(new Uint8Array(new byte[] { 3, 200, 17, 255 }), 2, 1, RGFormat, UnsignedByteType);
    mat.minFilter = mat.magFilter = NearestFilter; mat.needsUpdate = true;
    var prm = new DataTexture(new Float32Array(new float[] { 1234.5678f, -0.001234f, 131008f, 1e-5f, 0.1f, 0.2f, 0.3f, 0.4f }), 2, 1, RGBAFormat, FloatType);
    prm.minFilter = prm.magFilter = NearestFilter; prm.needsUpdate = true;
    var mData = new ShaderMaterial(new
    {
        uniforms = new { uSdf = new { value = (Texture)sdf }, uMat = new { value = (Texture)mat }, uPrm = new { value = (Texture)prm } },
        vertexShader = VS,
        fragmentShader = @"uniform sampler2D uSdf; uniform sampler2D uMat; uniform sampler2D uPrm;
void main() {
  int px = int(gl_FragCoord.x);
  vec4 o = vec4(0.0);
  if (px == 0) o = vec4(texture2D(uSdf, vec2(0.5, 0.5)).r, 0.0, 0.0, 1.0);
  else if (px == 1) o = vec4(texture2D(uSdf, vec2(0.3125, 0.5)).r, 0.0, 0.0, 1.0);
  else if (px == 2) o = vec4(floor(texture2D(uMat, vec2(0.25, 0.5)).rg * 255.0 + 0.5), 0.0, 1.0);
  else if (px == 3) o = vec4(floor(texture2D(uMat, vec2(0.75, 0.5)).rg * 255.0 + 0.5), 0.0, 1.0);
  else if (px == 4) o = texture2D(uPrm, vec2(0.25, 0.5));
  else if (px == 5) o = texture2D(uPrm, vec2(0.75, 0.5));
  else if (px == 6) o = texture2D(uSdf, vec2(0.875, 0.5));
  else o = vec4(texture2D(uMat, vec2(0.25, 0.5)).ba, 0.0, 1.0);
  gl_FragColor = o;
}",
        depthTest = false, depthWrite = false,
    });

    var comp = new ShaderMaterial(new
    {
        uniforms = new
        {
            t0 = new { value = rt3.textures[0] }, t1 = new { value = rt3.textures[1] }, t2 = new { value = rt3.textures[2] },
            l0 = new { value = rtL.textures[0] }, l1 = new { value = rtL.textures[1] },
        },
        vertexShader = VS,
        fragmentShader = @"uniform sampler2D t0, t1, t2, l0, l1; varying vec2 vUv;
void main() {
  vec2 q = fract(vUv * vec2(3.0, 2.0)); int cx = int(vUv.x * 3.0); bool top = vUv.y > 0.5;
  vec3 c;
  if (!top) c = cx == 0 ? texture2D(t0, q).rgb : cx == 1 ? texture2D(t1, q).rgb * 0.25 : texture2D(t2, q).rgb;
  else c = cx == 0 ? texture2D(l0, q).rgb : cx == 1 ? texture2D(l1, q).rgb : vec3(q, 0.0);
  gl_FragColor = vec4(c, 1.0);
}",
        depthTest = false, depthWrite = false,
    });

    int pass = 0, fail = 0;
    void Check(string name, double[] got, double[] want, double tol)
    {
        bool ok = got.Length == want.Length;
        for (int i = 0; ok && i < got.Length; i++) ok = Math.abs(got[i] - want[i]) <= tol * Math.max(1, Math.abs(want[i]));
        if (ok) pass++; else fail++;
        console.log($"MRTCHECK {name} {(ok ? "ok" : "FAIL")} got {string.Join(",", got.Select(v => v.ToString("0.#####")))} want {string.Join(",", want.Select(v => v.ToString("0.#####")))}");
    }
    double[] ReadHalf(WebGLRenderTarget rt, int x, int y, int index)
    {
        var b = new Uint16Array(4);
        renderer.readRenderTargetPixels(rt, x, y, 1, 1, b, null, index);
        return Enumerable.Range(0, 4).Select(i => DataUtils.fromHalfFloat(b[i])).ToArray();
    }
    double[] ReadFloat(WebGLRenderTarget rt, int x, int y)
    {
        var b = new Float32Array(4);
        renderer.readRenderTargetPixels(rt, x, y, 1, 1, b);
        return Enumerable.Range(0, 4).Select(i => (double)b[i]).ToArray();
    }

    bool checkedOnce = false;
    app.onFrame(_ =>
    {
        // 1. three attachments
        renderer.setRenderTarget(rt3); renderer.setClearColor(0x000000, 0); renderer.clear(true, false, false);
        Draw(mFull, rt3, -1, -1, 1, 1);
        Draw(mHalf, rt3, -1, -1, 0, 1);       // left half, premultiplied over
        Draw(mPlain, rt3, -1, 0, 1, 1);       // top half: only location 0 written → WebGL 2 draws nothing
        foreach (var (prt, pm) in new[] { (rtPa, (Material)mBasic), (rtPb, mUnwritten), (rtPc, mBranch) })
        {
            renderer.setRenderTarget(prt); renderer.setClearColor(0x000000, 0); renderer.clear(true, false, false);
            Draw(pm, prt, -1, -1, 1, 1);
        }
        // 2. the MRT material into one attachment; then the GLSL3 material into the bottom-right of a second MRT target
        renderer.setRenderTarget(rt1); renderer.setClearColor(0x000000, 0); renderer.clear(true, false, false);
        Draw(mFull, rt1, -1, -1, 1, 1);
        // 3. lights: two instances of eight
        var A = (Float32Array)aA.array;
        float[] inst = { -0.5f, 0f, 1.5f, 0.25f, 0.5f, 0f, 1.5f, 0.5f, 0f, 0f, 2f, 100f, 0f, 0f, 2f, 100f };
        for (int i = 0; i < inst.Length; i++) A[i] = inst[i];
        lg.instanceCount = 2; aA.needsUpdate = true;
        renderer.setRenderTarget(rtL); renderer.setClearColor(0x000000, 1); renderer.clear(true, false, false);
        renderer.render(lightScene, quadCam);
        // 4. data textures
        renderer.setRenderTarget(rtD); renderer.setClearColor(0x000000, 0); renderer.clear(true, false, false);
        Draw(mData, rtD, -1, -1, 1, 1);
        // 5. multisampled MRT (GLSL3 outputs)
        renderer.setRenderTarget(rtM); renderer.setClearColor(0x000000, 0); renderer.clear(true, false, false);
        Draw(mGlsl3, rtM, -1, -1, 1, 1);

        if (!checkedOnce)
        {
            checkedOnce = true;
            // quadrants of rt3: rows from the bottom
            Check("mrt.bl.0", ReadHalf(rt3, 16, 16, 0), new[] { 0.35, 0.325, 1.3, 1.0 }, 0.004);
            Check("mrt.bl.1", ReadHalf(rt3, 16, 16, 1), new[] { 2.5, 0.5, 0.5, 1.0 }, 0.004);
            Check("mrt.bl.2", ReadHalf(rt3, 16, 16, 2), new[] { 0.75, 0.0, 0.0, 1.0 }, 0.004);
            Check("mrt.br.0", ReadHalf(rt3, 48, 16, 0), new[] { 0.5, 0.25, 2.0, 1.0 }, 0.004);
            Check("mrt.br.1", ReadHalf(rt3, 48, 16, 1), new[] { 4.0, 0.0, 1.0, 1.0 }, 0.004);
            Check("mrt.br.2", ReadHalf(rt3, 48, 16, 2), new[] { 1.0, 0.0, 0.0, 1.0 }, 0.004);
            Check("mrt.tl.0.notdrawn", ReadHalf(rt3, 16, 48, 0), new[] { 0.35, 0.325, 1.3, 1.0 }, 0.004);
            Check("mrt.basic.notdrawn", ReadHalf(rtPa, 4, 4, 0), new[] { 0.0, 0.0, 0.0, 0.0 }, 0);
            Check("mrt.unwritten.notdrawn", ReadHalf(rtPb, 4, 4, 0), new[] { 0.0, 0.0, 0.0, 0.0 }, 0);
            Check("mrt.branch.drawn", ReadHalf(rtPc, 4, 4, 0), new[] { 1.0, 1.0, 1.0, 1.0 }, 0);
            Check("mrt.tl.1.kept", ReadHalf(rt3, 16, 48, 1), new[] { 2.5, 0.5, 0.5, 1.0 }, 0.004);
            Check("mrt.tl.2.kept", ReadHalf(rt3, 16, 48, 2), new[] { 0.75, 0.0, 0.0, 1.0 }, 0.004);
            Check("mrt.tr.1.kept", ReadHalf(rt3, 48, 48, 1), new[] { 4.0, 0.0, 1.0, 1.0 }, 0.004);
            Check("single.0", ReadHalf(rt1, 8, 8, 0), new[] { 0.5, 0.25, 2.0, 1.0 }, 0.004);
            // lights: left instance covers x 0..15+ (centre −0.5, size 1.5 → x −1.25..0.25), right one 0.5 ± 0.75
            Check("light.left.0", ReadHalf(rtL, 4, 16, 0), new[] { 0.25, 0.125, 0.0625, 2.0 }, 0.004);
            Check("light.left.1", ReadHalf(rtL, 4, 16, 1), new[] { 0.0, 0.25, 0.0, 2.0 }, 0.004);
            Check("light.mid.0", ReadHalf(rtL, 16, 16, 0), new[] { 0.75, 0.375, 0.1875, 3.0 }, 0.004);
            Check("light.mid.1", ReadHalf(rtL, 16, 16, 1), new[] { 0.0, 0.75, 0.0, 3.0 }, 0.004);
            Check("light.right.1", ReadHalf(rtL, 28, 16, 1), new[] { 0.0, 0.5, 0.0, 2.0 }, 0.004);
            Check("data.sdf.linear.half", ReadFloat(rtD, 0, 0), new[] { 1.5, 0, 0, 1 }, 0.002);
            Check("data.sdf.linear.quarter", ReadFloat(rtD, 1, 0), new[] { 0.75, 0, 0, 1 }, 0.004);
            Check("data.rg8.0", ReadFloat(rtD, 2, 0), new[] { 3.0, 200.0, 0, 1 }, 0);
            Check("data.rg8.1", ReadFloat(rtD, 3, 0), new[] { 17.0, 255.0, 0, 1 }, 0);
            Check("data.float32", ReadFloat(rtD, 4, 0), new[] { 1234.5677490234375, -0.001234, 131008, 1e-5 }, 1e-6);
            Check("data.float32.b", ReadFloat(rtD, 5, 0), new[] { 0.1, 0.2, 0.3, 0.4 }, 1e-6);
            Check("data.red.gba", ReadFloat(rtD, 6, 0), new[] { 10.0, 0, 0, 1 }, 0.002);
            Check("data.rg.ba", ReadFloat(rtD, 7, 0), new[] { 0.0, 1.0, 0, 1 }, 0);
            Check("msaa.glsl3.0", ReadHalf(rtM, 16, 16, 0), new[] { 0.125, 0.5, 0.75, 1.0 }, 0.004);
            Check("msaa.glsl3.1", ReadHalf(rtM, 16, 16, 1), new[] { 3.0, 2.0, 1.0, 1.0 }, 0.004);
            Check("msaa.glsl3.2", ReadHalf(rtM, 16, 16, 2), new[] { 0.0, 0.0, 8.0, 1.0 }, 0.004);
            var cl = rt3.clone();
            Check("clone.count", new double[] { cl.textures.Count, cl.textures[2].type, cl.textures[1].isRenderTargetTexture ? 1 : 0 }, new double[] { 3, HalfFloatType, 1 }, 0);
            cl.dispose();
            console.log($"MRTSUMMARY pass={pass} fail={fail}");
        }
        // 6. window
        renderer.setRenderTarget(null); renderer.setClearColor(0x000000, 1); renderer.clear();
        Draw(comp, null, -1, -1, 1, 1);
    }, takesOverRendering: true);
});
