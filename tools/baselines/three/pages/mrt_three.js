// three.js r186 reference for sketches/mrt_three.cs (tools/check_three_rt.cs): multiple render targets (count 3 / 2,
// premultiplied CustomBlending into every attachment, WebGL 2's "missing fragment shader outputs" rule, a GLSL3
// ShaderMaterial into a multisampled count 3 target, readRenderTargetPixels(..., textureIndex)) and Dive or Die's data
// textures (RedFormat HalfFloat linear, RGFormat UnsignedByte nearest, RGBAFormat FloatType nearest). Prints the same
// `MRTCHECK name ok|FAIL` lines as the sketch (Chrome 155: 31/31); ts_mrt_three.png is its window (800x450).
export default async ({ THREE, renderer, onFrame }) => {
  renderer.autoClear = false;
  const quadScene = new THREE.Scene(), quadCam = new THREE.OrthographicCamera(-1, 1, 1, -1, 0, 1);
  const quad = new THREE.Mesh(new THREE.PlaneGeometry(1, 1)); quad.frustumCulled = false; quadScene.add(quad);
  function draw(m, rt, x0, y0, x1, y1) { quad.material = m; quad.scale.set(x1 - x0, y1 - y0, 1); quad.position.set((x0 + x1) / 2, (y0 + y1) / 2, 0); renderer.setRenderTarget(rt); renderer.render(quadScene, quadCam); }
  const VS = 'varying vec2 vUv; void main() { vUv = uv; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }';
  const MRT_FS = `layout(location = 1) out highp vec4 gEmissive;
  layout(location = 2) out highp vec4 gOcc;
  uniform vec4 uA; uniform vec4 uB; uniform vec4 uC;
  void main() { gl_FragColor = uA; gEmissive = uB; gOcc = uC; }`;
  function mrt(a, b, c) {
    const m = new THREE.ShaderMaterial({ uniforms: { uA: { value: a }, uB: { value: b }, uC: { value: c } }, vertexShader: VS, fragmentShader: MRT_FS, depthTest: false, depthWrite: false, transparent: true });
    m.blending = THREE.CustomBlending; m.blendSrc = THREE.OneFactor; m.blendDst = THREE.OneMinusSrcAlphaFactor;
    m.blendSrcAlpha = THREE.OneFactor; m.blendDstAlpha = THREE.OneMinusSrcAlphaFactor; m.premultipliedAlpha = true; return m;
  }
  const V = (x, y, z, w) => new THREE.Vector4(x, y, z, w);
  const mFull = mrt(V(0.5, 0.25, 2.0, 1.0), V(4.0, 0.0, 1.0, 1.0), V(1.0, 0.0, 0.0, 1.0));
  const mHalf = mrt(V(0.1, 0.2, 0.3, 0.5), V(0.5, 0.5, 0.0, 0.5), V(0.25, 0.0, 0.0, 0.5));
  const mPlain = new THREE.ShaderMaterial({ vertexShader: VS, fragmentShader: 'void main() { gl_FragColor = vec4(0.0, 1.0, 0.0, 1.0); }', depthTest: false, depthWrite: false });
  const mGlsl3 = new THREE.ShaderMaterial({ glslVersion: THREE.GLSL3, vertexShader: 'out vec2 vUv; void main() { vUv = uv; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }',
    fragmentShader: `layout(location = 0) out vec4 gColor;
  layout(location = 1) out vec4 gNormal;
  layout(location = 2) out vec4 gThird;
  in vec2 vUv;
  void main() { gColor = vec4(0.125, 0.5, 0.75, 1.0); gNormal = vec4(3.0, 2.0, 1.0, 1.0); gThird = vec4(0.0, 0.0, 8.0, 1.0); }`, depthTest: false, depthWrite: false });
  const mBasic = new THREE.MeshBasicMaterial({ color: 0xffffff });
  const mUnwritten = new THREE.ShaderMaterial({ vertexShader: VS, depthTest: false, depthWrite: false, fragmentShader: 'layout(location = 1) out highp vec4 g1; layout(location = 2) out highp vec4 g2; void main() { gl_FragColor = vec4(1.0); }' });
  const mBranch = new THREE.ShaderMaterial({ uniforms: { k: { value: 0 } }, vertexShader: VS, depthTest: false, depthWrite: false, fragmentShader: 'layout(location = 1) out highp vec4 g1; layout(location = 2) out highp vec4 g2; uniform float k; void main() { gl_FragColor = vec4(1.0); if (k > 5.0) { g1 = vec4(2.0); g2 = vec4(3.0); } }' });
  const mk8 = () => new THREE.WebGLRenderTarget(8, 8, { type: THREE.HalfFloatType, count: 3, depthBuffer: false });
  const rtPa = mk8(), rtPb = mk8(), rtPc = mk8();
  const rt3 = new THREE.WebGLRenderTarget(64, 64, { type: THREE.HalfFloatType, count: 3, depthBuffer: false });
  const rt1 = new THREE.WebGLRenderTarget(16, 16, { type: THREE.HalfFloatType, depthBuffer: false });
  const rtL = new THREE.WebGLRenderTarget(32, 32, { type: THREE.HalfFloatType, count: 2, depthBuffer: false });
  const rtD = new THREE.WebGLRenderTarget(8, 1, { type: THREE.FloatType, depthBuffer: false, minFilter: THREE.NearestFilter, magFilter: THREE.NearestFilter });
  const rtM = new THREE.WebGLRenderTarget(32, 32, { type: THREE.HalfFloatType, count: 3, samples: 4, depthBuffer: false });
  const MAX = 8;
  const lg = new THREE.InstancedBufferGeometry(); const lq = new THREE.PlaneGeometry(1, 1);
  lg.index = lq.index; lg.setAttribute('position', lq.attributes.position);
  const aA = new THREE.InstancedBufferAttribute(new Float32Array(MAX * 4), 4).setUsage(THREE.DynamicDrawUsage); lg.setAttribute('aA', aA); lg.instanceCount = 0;
  const lm = new THREE.ShaderMaterial({
    vertexShader: `attribute vec4 aA; varying vec4 vA;
  void main() { vA = aA; gl_Position = projectionMatrix * viewMatrix * vec4(aA.xy + position.xy * aA.z, 0.0, 1.0); }`,
    fragmentShader: `layout(location = 1) out highp vec4 gScatter;
  varying vec4 vA;
  void main() { gl_FragColor = vec4(vec3(1.0, 0.5, 0.25) * vA.w, 1.0); gScatter = vec4(0.0, vA.w, 0.0, 1.0); }`,
    transparent: true, depthTest: false, depthWrite: false, blending: THREE.AdditiveBlending });
  const lights = new THREE.Mesh(lg, lm); lights.frustumCulled = false; const lightScene = new THREE.Scene(); lightScene.add(lights);
  const half = new Uint16Array(4); [0, 1, 2, 10].forEach((v, i) => half[i] = THREE.DataUtils.toHalfFloat(v));
  const sdf = new THREE.DataTexture(half, 4, 1, THREE.RedFormat, THREE.HalfFloatType); sdf.minFilter = sdf.magFilter = THREE.LinearFilter; sdf.needsUpdate = true;
  const mat = new THREE.DataTexture(new Uint8Array([3, 200, 17, 255]), 2, 1, THREE.RGFormat, THREE.UnsignedByteType); mat.minFilter = mat.magFilter = THREE.NearestFilter; mat.needsUpdate = true;
  const prm = new THREE.DataTexture(new Float32Array([1234.5678, -0.001234, 131008, 1e-5, 0.1, 0.2, 0.3, 0.4]), 2, 1, THREE.RGBAFormat, THREE.FloatType); prm.minFilter = prm.magFilter = THREE.NearestFilter; prm.needsUpdate = true;
  const mData = new THREE.ShaderMaterial({ uniforms: { uSdf: { value: sdf }, uMat: { value: mat }, uPrm: { value: prm } }, vertexShader: VS,
    fragmentShader: `uniform sampler2D uSdf; uniform sampler2D uMat; uniform sampler2D uPrm;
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
  }`, depthTest: false, depthWrite: false });
  const comp = new THREE.ShaderMaterial({ uniforms: { t0: { value: rt3.textures[0] }, t1: { value: rt3.textures[1] }, t2: { value: rt3.textures[2] }, l0: { value: rtL.textures[0] }, l1: { value: rtL.textures[1] } }, vertexShader: VS,
    fragmentShader: `uniform sampler2D t0, t1, t2, l0, l1; varying vec2 vUv;
  void main() {
    vec2 q = fract(vUv * vec2(3.0, 2.0)); int cx = int(vUv.x * 3.0); bool top = vUv.y > 0.5;
    vec3 c;
    if (!top) c = cx == 0 ? texture2D(t0, q).rgb : cx == 1 ? texture2D(t1, q).rgb * 0.25 : texture2D(t2, q).rgb;
    else c = cx == 0 ? texture2D(l0, q).rgb : cx == 1 ? texture2D(l1, q).rgb : vec3(q, 0.0);
    gl_FragColor = vec4(c, 1.0);
  }`, depthTest: false, depthWrite: false });
  let pass = 0, fail = 0; window.__mrt = [];
  const f5 = v => String(+v.toFixed(5));
  function check(name, got, want, tol) {
    let ok = got.length === want.length;
    for (let i = 0; ok && i < got.length; i++) ok = Math.abs(got[i] - want[i]) <= tol * Math.max(1, Math.abs(want[i]));
    ok ? pass++ : fail++;
    const line = `MRTCHECK ${name} ${ok ? 'ok' : 'FAIL'} got ${got.map(f5).join(',')} want ${want.map(f5).join(',')}`; console.log(line); window.__mrt.push(line);
  }
  const readHalf = (rt, x, y, i) => { const b = new Uint16Array(4); renderer.readRenderTargetPixels(rt, x, y, 1, 1, b, undefined, i); return [...b].map(v => THREE.DataUtils.fromHalfFloat(v)); };
  const readFloat = (rt, x, y) => { const b = new Float32Array(4); renderer.readRenderTargetPixels(rt, x, y, 1, 1, b); return [...b]; };
  let checked = false;
  function frame() {
    renderer.setRenderTarget(rt3); renderer.setClearColor(0x000000, 0); renderer.clear(true, false, false);
    draw(mFull, rt3, -1, -1, 1, 1); draw(mHalf, rt3, -1, -1, 0, 1); const gl = renderer.getContext(); gl.getError(); draw(mPlain, rt3, -1, 0, 1, 1); { const e = gl.getError(); if (e && !checked) window.__mrt.push('glError after plain draw: 0x' + e.toString(16)); }
    for (const [prt, pm] of [[rtPa, mBasic], [rtPb, mUnwritten], [rtPc, mBranch]]) { renderer.setRenderTarget(prt); renderer.setClearColor(0x000000, 0); renderer.clear(true, false, false); draw(pm, prt, -1, -1, 1, 1); }
    renderer.setRenderTarget(rt1); renderer.setClearColor(0x000000, 0); renderer.clear(true, false, false);
    draw(mFull, rt1, -1, -1, 1, 1);
    const inst = [-0.5, 0, 1.5, 0.25, 0.5, 0, 1.5, 0.5, 0, 0, 2, 100, 0, 0, 2, 100];
    aA.array.set(inst); lg.instanceCount = 2; aA.needsUpdate = true;
    renderer.setRenderTarget(rtL); renderer.setClearColor(0x000000, 1); renderer.clear(true, false, false);
    renderer.render(lightScene, quadCam);
    renderer.setRenderTarget(rtD); renderer.setClearColor(0x000000, 0); renderer.clear(true, false, false);
    draw(mData, rtD, -1, -1, 1, 1);
    renderer.setRenderTarget(rtM); renderer.setClearColor(0x000000, 0); renderer.clear(true, false, false);
    draw(mGlsl3, rtM, -1, -1, 1, 1);
    if (!checked) {
      checked = true;
      check('mrt.bl.0', readHalf(rt3, 16, 16, 0), [0.35, 0.325, 1.3, 1.0], 0.004);
      check('mrt.bl.1', readHalf(rt3, 16, 16, 1), [2.5, 0.5, 0.5, 1.0], 0.004);
      check('mrt.bl.2', readHalf(rt3, 16, 16, 2), [0.75, 0, 0, 1], 0.004);
      check('mrt.br.0', readHalf(rt3, 48, 16, 0), [0.5, 0.25, 2.0, 1.0], 0.004);
      check('mrt.br.1', readHalf(rt3, 48, 16, 1), [4.0, 0, 1, 1], 0.004);
      check('mrt.br.2', readHalf(rt3, 48, 16, 2), [1, 0, 0, 1], 0.004);
      check('mrt.tl.0.notdrawn', readHalf(rt3, 16, 48, 0), [0.35, 0.325, 1.3, 1.0], 0.004);
      check('mrt.basic.notdrawn', readHalf(rtPa, 4, 4, 0), [0, 0, 0, 0], 0);
      check('mrt.unwritten.notdrawn', readHalf(rtPb, 4, 4, 0), [0, 0, 0, 0], 0);
      check('mrt.branch.drawn', readHalf(rtPc, 4, 4, 0), [1, 1, 1, 1], 0);
      check('mrt.tl.1.kept', readHalf(rt3, 16, 48, 1), [2.5, 0.5, 0.5, 1.0], 0.004);
      check('mrt.tl.2.kept', readHalf(rt3, 16, 48, 2), [0.75, 0, 0, 1], 0.004);
      check('mrt.tr.1.kept', readHalf(rt3, 48, 48, 1), [4, 0, 1, 1], 0.004);
      check('single.0', readHalf(rt1, 8, 8, 0), [0.5, 0.25, 2.0, 1.0], 0.004);
      check('light.left.0', readHalf(rtL, 4, 16, 0), [0.25, 0.125, 0.0625, 2.0], 0.004);
      check('light.left.1', readHalf(rtL, 4, 16, 1), [0, 0.25, 0, 2.0], 0.004);
      check('light.mid.0', readHalf(rtL, 16, 16, 0), [0.75, 0.375, 0.1875, 3.0], 0.004);
      check('light.mid.1', readHalf(rtL, 16, 16, 1), [0, 0.75, 0, 3.0], 0.004);
      check('light.right.1', readHalf(rtL, 28, 16, 1), [0, 0.5, 0, 2.0], 0.004);
      check('data.sdf.linear.half', readFloat(rtD, 0, 0), [1.5, 0, 0, 1], 0.002);
      check('data.sdf.linear.quarter', readFloat(rtD, 1, 0), [0.75, 0, 0, 1], 0.004);
      check('data.rg8.0', readFloat(rtD, 2, 0), [3, 200, 0, 1], 0);
      check('data.rg8.1', readFloat(rtD, 3, 0), [17, 255, 0, 1], 0);
      check('data.float32', readFloat(rtD, 4, 0), [1234.5677490234375, -0.001234, 131008, 1e-5], 1e-6);
      check('data.float32.b', readFloat(rtD, 5, 0), [0.1, 0.2, 0.3, 0.4], 1e-6);
      check('data.red.gba', readFloat(rtD, 6, 0), [10, 0, 0, 1], 0.002);
      check('data.rg.ba', readFloat(rtD, 7, 0), [0, 1, 0, 1], 0);
      check('msaa.glsl3.0', readHalf(rtM, 16, 16, 0), [0.125, 0.5, 0.75, 1.0], 0.004);
      check('msaa.glsl3.1', readHalf(rtM, 16, 16, 1), [3, 2, 1, 1], 0.004);
      check('msaa.glsl3.2', readHalf(rtM, 16, 16, 2), [0, 0, 8, 1], 0.004);
      const cl = rt3.clone();
      check('clone.count', [cl.textures.length, cl.textures[2].type, cl.textures[1].isRenderTargetTexture ? 1 : 0], [3, THREE.HalfFloatType, 1], 0);
      cl.dispose();
      console.log(`MRTSUMMARY pass=${pass} fail=${fail}`); window.__mrt.push(`MRTSUMMARY pass=${pass} fail=${fail}`);
    }
    renderer.setRenderTarget(null); renderer.setClearColor(0x000000, 1); renderer.clear();
    draw(comp, null, -1, -1, 1, 1);
  }
  onFrame(frame, true);
};
