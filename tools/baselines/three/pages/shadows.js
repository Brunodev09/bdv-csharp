// three.js r186 references for tools/check_shadows.cs ([shadows] agent): the scenes of sketches/shadow_gate.cs with the
// same geometry, lights and cameras, rendered by three's own shadow maps (SunLight cascades as MALLEUS uses them —
// 2 cascades, mapSize 2048, bias −0.0003, normalBias 0.04, radius 3 — and cube-map PointLight shadows: mapSize 512,
// bias −0.002, normalBias 0.03, near 0.15). Lighting is linear and unambient (Lambert, no ambient, LinearSRGB output,
// no tone mapping), so a render with shadows divided by the same render without them is three's shadow visibility.
//
//   node tools/baselines/three/ref.mjs "shadows?scene=csm&shadow=1" "shadows?scene=csm&shadow=0"   → ts_shadows_csm_1.png …
//   scenes: csm, point, foliage, skinned; perf=1 → the perf scene (tools/baselines/three/bench_shadows.mjs)
export default async ({ THREE, renderer, scene, camera, params, onFrame }) => {
  const { SunLight } = await import('three/addons/lights/SunLight.js');
  const name = params.get('scene') || 'csm';
  const shadows = params.get('shadow') !== '0';
  const only = params.has('light') ? +params.get('light') : -1;   // keep only light N (point: 0 / 1; skinned: 0 sun, 1 point)
  renderer.shadowMap.enabled = true; renderer.shadowMap.type = THREE.PCFShadowMap;
  renderer.outputColorSpace = THREE.LinearSRGBColorSpace;
  renderer.toneMapping = THREE.NoToneMapping;
  scene.background = new THREE.Color().setRGB(0.05, 0.06, 0.08, THREE.LinearSRGBColorSpace);
  const mat = (hex) => new THREE.MeshLambertMaterial({ color: hex });
  const cam = (fov, p, t, near = 0.1, far = 400) => { camera.fov = fov; camera.near = near; camera.far = far; camera.updateProjectionMatrix(); camera.position.set(...p); camera.lookAt(...t); };
  const box = (x, y, z, sx, sy, sz, hex) => { const m = new THREE.Mesh(new THREE.BoxGeometry(sx, sy, sz), mat(hex)); m.position.set(x, y + sy / 2, z); m.castShadow = m.receiveShadow = true; scene.add(m); return m; };
  const ground = (size, hex = 0x808080) => { const g = new THREE.Mesh(new THREE.PlaneGeometry(size, size), mat(hex)); g.rotation.x = -Math.PI / 2; g.receiveShadow = true; scene.add(g); return g; };
  const sun = (intensity = 3) => {
    const s = new SunLight(0xffffff, intensity);
    s.castShadow = shadows; s.shadow.mapSize.set(2048, 2048); s.shadow.bias = -0.0003; s.shadow.normalBias = 0.04; s.shadow.radius = 3;
    s.shadow.camera.far = 100; s.position.set(0.45, 0.8, 0.35); scene.add(s); return s;
  };
  const point = (p, hex, intensity, range) => {
    // × 1.5π: three's Lambert divides by π where the engine's Lit model does not — the same brightness for the 8-bit captures
    const l = new THREE.PointLight(hex, intensity * 1.5 * Math.PI, range, 2); l.position.set(...p); l.castShadow = shadows;
    l.shadow.mapSize.set(512, 512); l.shadow.bias = -0.002; l.shadow.normalBias = 0.03; l.shadow.camera.near = 0.15; l.shadow.radius = 1.5;
    scene.add(l); return l;
  };
  // the sketch's integer LCG (same sequence in C#)
  let seed = 0;
  const rnd = () => { seed = (Math.imul(seed, 1664525) + 1013904223) >>> 0; return (seed >>> 8) / 16777216; };
  const leafTexture = () => {
    const data = new Uint8Array(16 * 16 * 4);
    for (let y = 0; y < 16; y++) for (let x = 0; x < 16; x++) {
      const dx = x - 7.5, dy = y - 7.5, r = Math.sqrt(dx * dx + dy * dy), on = r < 7.5 && !(r >= 4 && r <= 5.2), o = (y * 16 + x) * 4;
      data[o] = data[o + 1] = data[o + 2] = 255; data[o + 3] = on ? 255 : 0;
    }
    const t = new THREE.DataTexture(data, 16, 16); t.magFilter = t.minFilter = THREE.NearestFilter; t.needsUpdate = true; return t;
  };
  const leafGeometry = () => {
    const pos = [], nrm = [], uv = [], idx = [];
    for (let j = 0; j <= 2; j++) for (let i = 0; i <= 2; i++) { const u = i / 2, t = j / 2; pos.push(-0.3 + 0.6 * u, 0.6 * t, 0); nrm.push(0, 0, 1); uv.push(u, 1 - t); }
    for (let j = 0; j < 2; j++) for (let i = 0; i < 2; i++) { const a = j * 3 + i, b = a + 1, c = a + 3, d = a + 4; idx.push(a, b, d, a, d, c); }
    const g = new THREE.BufferGeometry();
    g.setAttribute('position', new THREE.Float32BufferAttribute(pos, 3)); g.setAttribute('normal', new THREE.Float32BufferAttribute(nrm, 3));
    g.setAttribute('uv', new THREE.Float32BufferAttribute(uv, 2)); g.setIndex(idx); return g;
  };
  const sway = (shader) => {
    shader.uniforms.uSway = { value: 0.8 };
    shader.vertexShader = 'uniform float uSway;\n' + shader.vertexShader.replace('#include <begin_vertex>',
      '#include <begin_vertex>\n#ifdef USE_INSTANCING\n transformed.x += position.y * 0.35 * sin(uSway + instanceMatrix[3].x * 1.7 + instanceMatrix[3].z * 0.9);\n#endif');
  };
  const leaves = (count, place) => {
    const map = leafTexture();
    const m = new THREE.MeshLambertMaterial({ color: 0x50a046, map, alphaTest: 0.5, side: THREE.DoubleSide }); m.onBeforeCompile = sway;
    const depth = new THREE.MeshDepthMaterial({ depthPacking: THREE.RGBADepthPacking, map, alphaTest: 0.5, side: THREE.DoubleSide }); depth.onBeforeCompile = sway;
    const inst = new THREE.InstancedMesh(leafGeometry(), m, count);
    const mm = new THREE.Matrix4();
    for (let i = 0; i < count; i++) { place(i, mm); inst.setMatrixAt(i, mm); }
    inst.castShadow = inst.receiveShadow = true; inst.customDepthMaterial = depth; scene.add(inst); return inst;
  };
  const tube = (x, z, bend) => {
    const g = new THREE.BoxGeometry(0.5, 3, 0.5, 1, 6, 1); g.translate(0, 1.5, 0);
    const si = [], sw = [], pa = g.attributes.position;
    for (let i = 0; i < pa.count; i++) { const w1 = Math.min(1, Math.max(0, pa.getY(i) - 1)); si.push(0, 1, 0, 0); sw.push(1 - w1, w1, 0, 0); }
    g.setAttribute('skinIndex', new THREE.Uint16BufferAttribute(si, 4)); g.setAttribute('skinWeight', new THREE.Float32BufferAttribute(sw, 4));
    const b0 = new THREE.Bone(), b1 = new THREE.Bone(); b1.position.y = 1.5; b0.add(b1);
    const sk = new THREE.SkinnedMesh(g, mat(0xb06090)); sk.add(b0); sk.bind(new THREE.Skeleton([b0, b1]));
    sk.position.set(x, 0, z); b1.rotation.z = bend; sk.castShadow = sk.receiveShadow = true; scene.add(sk); return sk;
  };

  if (params.get('perf') === '1') {
    // the perf scene of the sketch (--scene perf): N boxes, 3000 swaying leaf cards, 12 skinned tubes, 2 point lights
    const s = sun(); s.shadow.camera.far = 120;
    cam(60, [0, 2.5, 30], [0, 1, 0]);
    ground(400);
    const n = +(params.get('n') || 4000), side = Math.ceil(Math.sqrt(n));
    seed = 777;
    const bg = new THREE.BoxGeometry(1, 1, 1); bg.translate(0, 0.5, 0);
    const bm = mat(0x967864);
    for (let i = 0; i < n; i++) {
      const x = -100 + (i % side) * 200 / side + rnd() * 2, z = -100 + Math.floor(i / side) * 200 / side + rnd() * 2;
      const m = new THREE.Mesh(bg, bm); m.position.set(x, 0, z); m.scale.set(0.6 + rnd(), 0.5 + rnd() * 3, 0.6 + rnd());
      m.castShadow = m.receiveShadow = true; scene.add(m);
    }
    leaves(3000, (i, mm) => { const a = rnd() * 6.28; mm.makeRotationY(a); mm.setPosition(-20 + rnd() * 40, 0.5 + rnd() * 2, -20 + rnd() * 40); });
    for (let k = 0; k < 12; k++) tube(-12 + k * 2.2, 8, 0.3 + k * 0.07);
    if (params.get('nopoint') !== '1') { point([-4, 1.5, 18], 0xffaa5a, 8, 10); point([5, 1.5, 16], 0x96b4ff, 8, 10); }
    return;
  }

  if (name === 'csm') {
    sun();
    cam(55, [0, 3.2, 9], [0, 0.6, -8]);
    ground(200);
    box(-2, 0, 4, 1, 1, 1, 0xc05030); box(2.2, 0, 2, 0.6, 2.5, 0.6, 0x3060c0); box(0, 0, -6, 3, 1.5, 0.5, 0xd0a040);
    box(-6, 0, -20, 2, 4, 2, 0x808080); box(5, 0, -35, 3, 6, 3, 0x909070); box(-10, 0, -60, 4, 10, 4, 0xa07050);
    box(9, 0, -80, 3, 12, 3, 0x788ca0);
    for (let i = 0; i < 12; i++) box(-7 + i * 1.3, 0, -3 - i * 1.6, 0.3, 2, 0.3, 0x6a4a30);
    box(-4, 1.2, -10, 6, 0.05, 2, 0x969696);
    for (let i = 0; i < 20; i++) box(2 + i * 0.35, 0, -14, 0.08, 1.6, 0.08, 0x5a5a5a);
  } else if (name === 'point') {
    cam(60, [0, 2.2, 5.5], [0, 1, 0], 0.05, 100);
    ground(12, 0xc8c8c8);
    box(0, 0, -3, 12, 4, 0.2, 0xc8c8c8); box(-4, 0, 0, 0.2, 4, 12, 0xc8c8c8); box(4, 0, 0, 0.2, 4, 12, 0xc8c8c8);
    box(-0.8, 0, -0.5, 0.8, 0.8, 0.8, 0xc85a32); box(1.1, 0, -0.2, 0.3, 1.6, 0.3, 0x466ec8);
    box(0.2, 1.22, -1.4, 1.2, 0.06, 0.8, 0x785a3c); box(-2.2, 0, 0.8, 0.5, 0.5, 0.5, 0x96965a);
    if (only !== 1) point([-0.2, 1.1, 0.6], 0xffaa5a, 6, 9);
    if (only !== 0) point([2.4, 2.4, -1.6], 0x96b4ff, 5, 9);
  } else if (name === 'foliage') {
    sun();
    if (params.get('top') === '1') { cam(50, [0.01, 9, 0.6], [0, 0, 0.5]); } else cam(50, [0, 4.5, 7], [0, 0.3, 0]);
    ground(60);
    seed = 12345;
    leaves(400, (i, mm) => {
      const x = -4 + (i % 20) * 0.4 + rnd() * 0.2, z = -4 + Math.floor(i / 20) * 0.4 + rnd() * 0.2;
      const a = rnd() * 6.2831853, t = 0.3 + rnd() * 0.5, y = 0.9 + rnd() * 0.6;
      mm.makeTranslation(x, y, z).multiply(new THREE.Matrix4().makeRotationY(a)).multiply(new THREE.Matrix4().makeRotationX(-t));
    });
  } else if (name === 'skinned') {
    if (only !== 1) sun();
    cam(50, [1.5, 3.5, 6], [-0.5, 1, 0]);
    ground(60);
    tube(-1, 0, 1.0);
    if (only !== 0) point([0.6, 1.6, 1.4], 0xffc88c, 4, 8);
  }
};
