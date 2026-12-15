// three.js r186 references for tools/check_materials2.cs (pairs with sketches/materials2_test.cs --scene <mode>).
//   node tools/baselines/three/ref.mjs "materials2?mode=env" "materials2?mode=lights" "materials2?mode=fog" …
// Every scene: 800x450, ACESFilmicToneMapping, sRGB output, camera fov 35 at (0, 0, 7.2).
// The environment is an analytic equirectangular sky (envAt, identical in the sketch) prefiltered by PMREMGenerator.
export function envAt(x, y, z) {
  let r, g, b;
  if (y >= 0) { const t = Math.pow(y, 0.5); r = 1.0 + (0.18 - 1.0) * t; g = 0.85 + (0.38 - 0.85) * t; b = 0.7 + (0.95 - 0.7) * t; }
  else { const t = Math.min(1, -y * 4); r = 0.32 + (0.12 - 0.32) * t; g = 0.27 + (0.1 - 0.27) * t; b = 0.2 + (0.08 - 0.2) * t; }
  const sl = Math.hypot(0.48, 0.62, 0.62), d = (x * 0.48 + y * 0.62 + z * 0.62) / sl;
  if (d > 0.99756) { r += 60; g += 56; b += 48; }
  const az = Math.atan2(z, x);
  if (Math.abs(az + 1.6) < 0.25 && y > 0.05 && y < 0.45) { r += 3; g += 3; b += 3.2; }
  return [r, g, b];
}
function equirect(THREE) {
  const W = 512, H = 256, data = new Float32Array(W * H * 4);
  for (let j = 0; j < H; j++) for (let i = 0; i < W; i++) {
    // three: u = atan(z, x) / 2π + 0.5, v = asin(y) / π + 0.5, data row 0 = v 0 (straight down)
    const u = (i + 0.5) / W, v = (j + 0.5) / H;
    const phi = (u - 0.5) * 2 * Math.PI, lat = (v - 0.5) * Math.PI;
    const x = Math.cos(lat) * Math.cos(phi), y = Math.sin(lat), z = Math.cos(lat) * Math.sin(phi);
    const c = envAt(x, y, z), o = (j * W + i) * 4;
    data[o] = c[0]; data[o + 1] = c[1]; data[o + 2] = c[2]; data[o + 3] = 1;
  }
  const t = new THREE.DataTexture(data, W, H, THREE.RGBAFormat, THREE.FloatType);
  t.mapping = THREE.EquirectangularReflectionMapping; t.magFilter = THREE.LinearFilter; t.minFilter = THREE.LinearFilter;
  t.needsUpdate = true;
  return t;
}
const srgb = (THREE, hex) => new THREE.Color(hex);
function spheres(THREE, scene) {
  const geo = new THREE.SphereGeometry(0.48, 64, 32);
  const R = [0, 0.25, 0.5, 0.75, 1];
  const mats = [
    ...R.map(r => new THREE.MeshStandardMaterial({ color: 0xd8b070, metalness: 1, roughness: r })),
    ...R.map(r => new THREE.MeshStandardMaterial({ color: 0x2a5cc8, metalness: 0, roughness: r })),
    new THREE.MeshPhysicalMaterial({ color: 0x8a1a1a, roughness: 0.6, clearcoat: 1, clearcoatRoughness: 0.05 }),
    new THREE.MeshPhysicalMaterial({ color: 0x301018, roughness: 0.9, sheen: 1, sheenColor: 0xffb0c0, sheenRoughness: 0.4 }),
    new THREE.MeshPhysicalMaterial({ color: 0x101010, metalness: 1, roughness: 0.25, iridescence: 1, iridescenceIOR: 1.3, iridescenceThicknessRange: [100, 400] }),
    new THREE.MeshPhysicalMaterial({ color: 0xc0c0c0, roughness: 0.3, specularIntensity: 0.5, specularColor: 0xff8040, ior: 1.8 }),
    new THREE.MeshLambertMaterial({ color: 0xc8c8c8 }),
  ];
  mats.forEach((m, k) => {
    const mesh = new THREE.Mesh(geo, m);
    mesh.position.set((k % 5 - 2) * 1.15, 1.15 - Math.floor(k / 5) * 1.15, 0);
    scene.add(mesh);
  });
}
// texel (u, v) of the prims scene's textures (v = 0 at the bottom): a round soft dot, and a gradient arrow for sprites
export function dotAt(u, v) { const d = Math.hypot(u - 0.5, v - 0.5) * 2; const a = Math.max(0, Math.min(1, (1 - d) * 3)); return [255, 255, 255, Math.round(a * 255)]; }
export function arrowAt(u, v) {
  const inArrow = (v > 0.5 && Math.abs(u - 0.5) < (1 - v) * 0.9) || (v <= 0.5 && Math.abs(u - 0.5) < 0.15);
  return inArrow ? [Math.round(255 * u), Math.round(255 * v), 200, 255] : [0, 0, 0, 0];
}
function dataTex(THREE, fn, n) {
  const d = new Uint8Array(n * n * 4);
  for (let j = 0; j < n; j++) for (let i = 0; i < n; i++) { const c = fn((i + 0.5) / n, (j + 0.5) / n), o = (j * n + i) * 4; d[o] = c[0]; d[o + 1] = c[1]; d[o + 2] = c[2]; d[o + 3] = c[3]; }
  const t = new THREE.DataTexture(d, n, n); t.colorSpace = THREE.SRGBColorSpace; t.magFilter = THREE.LinearFilter; t.minFilter = THREE.LinearFilter; t.needsUpdate = true;
  return t;
}
async function prims(THREE, scene, renderer) {
  const { Line2 } = await import('three/addons/lines/Line2.js');
  const { LineMaterial } = await import('three/addons/lines/LineMaterial.js');
  const { LineGeometry } = await import('three/addons/lines/LineGeometry.js');
  // points: a coloured spiral (square points, attenuated) and a ring of round dots (fixed pixel size, blended)
  const N = 240, pos = [], col = [];
  for (let k = 0; k < N; k++) { const t = k / N, a = t * 18; pos.push(-2.2 + Math.cos(a) * 0.9 * t, 0.9 + Math.sin(a) * 0.9 * t, -t); col.push(t, 1 - t, 0.5 + 0.5 * Math.sin(a)); }
  const g1 = new THREE.BufferGeometry(); g1.setAttribute('position', new THREE.Float32BufferAttribute(pos, 3)); g1.setAttribute('color', new THREE.Float32BufferAttribute(col, 3));
  scene.add(new THREE.Points(g1, new THREE.PointsMaterial({ size: 0.06, vertexColors: true })));
  const ring = [];
  for (let k = 0; k < 36; k++) { const a = k / 36 * Math.PI * 2; ring.push(-2.2 + Math.cos(a) * 1.05, -1.0 + Math.sin(a) * 0.55, 0); }
  const g2 = new THREE.BufferGeometry(); g2.setAttribute('position', new THREE.Float32BufferAttribute(ring, 3));
  scene.add(new THREE.Points(g2, new THREE.PointsMaterial({ size: 14, sizeAttenuation: false, color: 0xffc040, map: dataTex(THREE, dotAt, 32), transparent: true, depthWrite: false })));
  // thin line segments with vertex colours
  const seg = [], segc = [];
  for (let k = 0; k < 12; k++) { const x = -0.6 + k * 0.1; seg.push(x, 0.3, 0, x + 0.25, 1.5, 0); segc.push(1, 0.2, 0.2, 0.2, 0.4, 1); }
  const g3 = new THREE.BufferGeometry(); g3.setAttribute('position', new THREE.Float32BufferAttribute(seg, 3)); g3.setAttribute('color', new THREE.Float32BufferAttribute(segc, 3));
  scene.add(new THREE.LineSegments(g3, new THREE.LineBasicMaterial({ vertexColors: true })));
  // a dashed circle (thin)
  const circ = [];
  for (let k = 0; k <= 64; k++) { const a = k / 64 * Math.PI * 2; circ.push(0.0 + Math.cos(a) * 0.7, -1.0 + Math.sin(a) * 0.7, 0); }
  const g4 = new THREE.BufferGeometry(); g4.setAttribute('position', new THREE.Float32BufferAttribute(circ, 3));
  const dl = new THREE.Line(g4, new THREE.LineDashedMaterial({ color: 0x80ff80, dashSize: 0.18, gapSize: 0.1 })); dl.computeLineDistances(); scene.add(dl);
  // a fat line (8 px, round caps) zig-zag
  const zz = [];
  for (let k = 0; k < 7; k++) zz.push(1.2 + k * 0.3, 1.2 + (k % 2 ? -0.35 : 0.35), 0);
  const lg = new LineGeometry(); lg.setPositions(zz);
  const lm = new LineMaterial({ color: 0x40c0ff, linewidth: 8 }); lm.resolution.set(800, 450);
  scene.add(new Line2(lg, lm));
  // sprites: default, rotated with a bottom anchor, constant screen size
  const arrow = dataTex(THREE, arrowAt, 64);
  const s1 = new THREE.Sprite(new THREE.SpriteMaterial({ map: arrow })); s1.position.set(1.3, -0.9, 0); s1.scale.set(0.8, 0.8, 1); scene.add(s1);
  const s2 = new THREE.Sprite(new THREE.SpriteMaterial({ map: arrow, rotation: 0.6, color: 0xff8080 })); s2.position.set(2.2, -1.3, 0); s2.center.set(0.5, 0); s2.scale.set(0.7, 1.0, 1); scene.add(s2);
  const s3 = new THREE.Sprite(new THREE.SpriteMaterial({ map: arrow, sizeAttenuation: false })); s3.position.set(3.0, -0.6, -2); s3.scale.set(0.12, 0.12, 1); scene.add(s3);
}
// custom-shader injection: the same edits as sketches/materials2_test.cs's SurfaceHooks (vertex, colour, roughness, per-light
// wrap, emissive, final), on a standard material, an InstancedMesh with instance colours + an instanced attribute
function hooks(THREE, scene) {
  scene.add(new THREE.HemisphereLight(0x8090b0, 0x403020, 0.8));
  const sun = new THREE.DirectionalLight(0xfff0d8, 2.6); sun.position.set(3, 4, 2); scene.add(sun);
  const uWet = { value: new THREE.Vector4(0.8, 0, 0, 0) };
  const m = new THREE.MeshStandardMaterial({ color: 0x8a7050, roughness: 0.7 });
  m.onBeforeCompile = (sh) => {
    sh.uniforms.uWet = uWet;
    sh.vertexShader = sh.vertexShader.replace('#include <common>', '#include <common>\nvarying vec3 vObjP;')
      .replace('#include <begin_vertex>', '#include <begin_vertex>\ntransformed.y += 0.12 * sin(position.x * 8.0);\nvObjP = position;');
    sh.fragmentShader = sh.fragmentShader.replace('#include <common>', '#include <common>\nvarying vec3 vObjP;\nuniform vec4 uWet;')
      .replace('#include <color_fragment>', '#include <color_fragment>\ndiffuseColor.rgb *= 0.6 + 0.4 * step(0.5, fract(vObjP.x * 3.0 + 10.0));')
      .replace('#include <roughnessmap_fragment>', '#include <roughnessmap_fragment>\n{ float wet = uWet.x * step(0.0, vObjP.y); roughnessFactor = mix(roughnessFactor, roughnessFactor * 0.35, wet); diffuseColor.rgb *= mix(1.0, 0.66, wet); }')
      .replace('#include <lights_physical_pars_fragment>', THREE.ShaderChunk.lights_physical_pars_fragment.replace(
        'reflectedLight.directDiffuse += irradiance * BRDF_Lambert( material.diffuseContribution ) * ( 1.0 - F );',
        'reflectedLight.directDiffuse += irradiance * BRDF_Lambert( material.diffuseContribution ) * ( 1.0 - F );\n{ float nl = dot(geometryNormal, directLight.direction); float w = saturate((nl + 0.5) / 1.5) - saturate(nl); reflectedLight.directDiffuse += directLight.color * w * vec3(0.7, 0.25, 0.15) * BRDF_Lambert(material.diffuseContribution); }'))
      .replace('#include <emissivemap_fragment>', '#include <emissivemap_fragment>\ntotalEmissiveRadiance += vec3(0.0, 0.25, 0.5) * smoothstep(0.25, 0.45, vObjP.y);')
      .replace('#include <opaque_fragment>', 'outgoingLight *= vec3(1.0, 0.95, 0.9);\n#include <opaque_fragment>');
  };
  const sphere = new THREE.Mesh(new THREE.SphereGeometry(0.9, 64, 32), m); sphere.position.set(-1.6, 0.3, 0); scene.add(sphere);
  const box = new THREE.Mesh(new THREE.BoxGeometry(1.2, 1.2, 1.2, 24, 24, 24), m); box.position.set(0.3, 0.3, 0); box.rotation.set(0.4, 0.6, 0); scene.add(box);
  // instanced: colour per instance + aSeed scaling the instance and tinting it
  const im = new THREE.MeshStandardMaterial({ color: 0xffffff, roughness: 0.5 });
  im.onBeforeCompile = (sh) => {
    sh.vertexShader = sh.vertexShader.replace('#include <common>', '#include <common>\nattribute float aSeed;\nvarying float vSeed;')
      .replace('#include <begin_vertex>', '#include <begin_vertex>\ntransformed *= 0.6 + 0.4 * aSeed;\nvSeed = aSeed;');
    sh.fragmentShader = sh.fragmentShader.replace('#include <common>', '#include <common>\nvarying float vSeed;')
      .replace('#include <color_fragment>', '#include <color_fragment>\ndiffuseColor.rgb *= vec3(1.0, vSeed, 1.0 - vSeed);');
  };
  const ig = new THREE.BoxGeometry(0.45, 0.45, 0.45);
  const seeds = new Float32Array(12);
  const inst = new THREE.InstancedMesh(ig, im, 12);
  const mtx = new THREE.Matrix4(), q = new THREE.Quaternion(), e = new THREE.Euler();
  for (let k = 0; k < 12; k++) {
    seeds[k] = (k % 4) / 3;
    e.set(k * 0.3, k * 0.5, 0); q.setFromEuler(e);
    mtx.compose(new THREE.Vector3(1.6 + (k % 3) * 0.55, 1.2 - Math.floor(k / 3) * 0.6, 0), q, new THREE.Vector3(1, 1, 1));
    inst.setMatrixAt(k, mtx);
    inst.setColorAt(k, new THREE.Color().setHSL(k / 12, 0.6, 0.55));
  }
  ig.setAttribute('aSeed', new THREE.InstancedBufferAttribute(seeds, 1));
  scene.add(inst);
}
// transmission: glass spheres refracting a checker wall
export function checkerAt(u, v) { const c = (Math.floor(u * 8) + Math.floor(v * 8)) % 2 ? [230, 220, 200] : [40, 60, 90]; if (Math.abs(u - 0.5) < 0.02) return [220, 40, 40]; return c; }
function glass(THREE, scene) {
  scene.add(new THREE.HemisphereLight(0x8090b0, 0x403020, 1.0));
  const sun = new THREE.DirectionalLight(0xfff0d8, 2.4); sun.position.set(2, 4, 5); scene.add(sun);
  const n = 64, d = new Uint8Array(n * n * 4);
  for (let j = 0; j < n; j++) for (let i = 0; i < n; i++) { const c = checkerAt((i + 0.5) / n, (j + 0.5) / n), o = (j * n + i) * 4; d[o] = c[0]; d[o + 1] = c[1]; d[o + 2] = c[2]; d[o + 3] = 255; }
  const tex = new THREE.DataTexture(d, n, n); tex.colorSpace = THREE.SRGBColorSpace; tex.needsUpdate = true;
  const wall = new THREE.Mesh(new THREE.PlaneGeometry(9, 5), new THREE.MeshBasicMaterial({ map: tex })); wall.position.set(0, 0, -2); scene.add(wall);
  const geo = new THREE.SphereGeometry(0.85, 64, 32);
  const mats = [
    new THREE.MeshPhysicalMaterial({ transmission: 1, roughness: 0, thickness: 0, ior: 1.5 }),
    new THREE.MeshPhysicalMaterial({ transmission: 1, roughness: 0.2, thickness: 1.2, ior: 1.5, attenuationColor: 0x40a0ff, attenuationDistance: 1.0 }),
    new THREE.MeshPhysicalMaterial({ color: 0xffd0a0, transmission: 0.9, roughness: 0.55, thickness: 0.8, ior: 1.4 }),
  ];
  mats.forEach((m, k) => { const s = new THREE.Mesh(geo, m); s.position.set((k - 1) * 2.0, 0, 0); scene.add(s); });
}
// texture arrays and 3D textures sampled by custom shaders (linear filtering), coordinates from object positions
function textures(THREE, scene) {
  const A = 32, L = 4, arr = new Uint8Array(A * A * L * 4);
  for (let l = 0; l < L; l++) for (let j = 0; j < A; j++) for (let i = 0; i < A; i++) { const o = ((l * A + j) * A + i) * 4; arr[o] = (i * 8 + l * 60) % 256; arr[o + 1] = (j * 8) % 256; arr[o + 2] = l * 80; arr[o + 3] = 255; }
  const at = new THREE.DataArrayTexture(arr, A, A, L); at.magFilter = at.minFilter = THREE.LinearFilter; at.needsUpdate = true;
  const V = 16, vol = new Uint8Array(V * V * V * 4);
  for (let k = 0; k < V; k++) for (let j = 0; j < V; j++) for (let i = 0; i < V; i++) { const o = ((k * V + j) * V + i) * 4; vol[o] = i * 16; vol[o + 1] = j * 16; vol[o + 2] = k * 16; vol[o + 3] = 255; }
  const vt = new THREE.Data3DTexture(vol, V, V, V); vt.magFilter = vt.minFilter = THREE.LinearFilter; vt.needsUpdate = true;
  const vs = 'varying vec2 vQ; void main() { vQ = position.xy + 0.5; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }';
  const plane = new THREE.PlaneGeometry(1, 1);
  for (let l = 0; l < 4; l++) {
    const m = new THREE.ShaderMaterial({ uniforms: { uArr: { value: at }, uLayer: { value: l } }, vertexShader: vs,
      fragmentShader: 'precision highp sampler2DArray; uniform sampler2DArray uArr; uniform float uLayer; varying vec2 vQ; void main() { gl_FragColor = vec4(texture(uArr, vec3(vQ, uLayer)).rgb, 1.0); }' });
    const q = new THREE.Mesh(plane, m); q.position.set(-1.8 + l * 1.2, 1.1, 0); scene.add(q);
  }
  for (let k = 0; k < 4; k++) {
    const m = new THREE.ShaderMaterial({ uniforms: { uVol: { value: vt }, uZ: { value: (k + 0.5) / 4 } }, vertexShader: vs,
      fragmentShader: 'precision highp sampler3D; uniform sampler3D uVol; uniform float uZ; varying vec2 vQ; void main() { gl_FragColor = vec4(texture(uVol, vec3(vQ, uZ)).rgb, 1.0); }' });
    const q = new THREE.Mesh(plane, m); q.position.set(-1.8 + k * 1.2, -0.1, 0); scene.add(q);
  }
  const m = new THREE.ShaderMaterial({ uniforms: { uVol: { value: vt } }, vertexShader: vs,
    fragmentShader: 'precision highp sampler3D; uniform sampler3D uVol; varying vec2 vQ; void main() { gl_FragColor = vec4(texture(uVol, vec3(vQ.x, vQ.y, vQ.x * 0.7 + 0.15)).rgb, 1.0); }' });
  const q = new THREE.Mesh(new THREE.PlaneGeometry(1, 1), m); q.position.set(0, -1.3, 0); q.scale.set(4.6, 0.9, 1); scene.add(q);
}
// scene-wide shader patches (MALLEUS gfx/globals.ts style): a height-fog replacement of fog_fragment, a global tint on every
// standard material that a define opts out of, MeshNormalMaterial, a custom point shader
function hooks2(THREE, scene) {
  const C = THREE.ShaderChunk;
  C.fog_pars_vertex = '#ifdef USE_FOG\n varying float vFogDepth; varying vec3 vFogW;\n#endif';
  C.fog_vertex = '#ifdef USE_FOG\n vFogDepth = - mvPosition.z; vFogW = (modelMatrix * vec4(transformed, 1.0)).xyz;\n#endif';
  C.fog_pars_fragment = '#ifdef USE_FOG\n uniform vec3 fogColor; varying float vFogDepth; varying vec3 vFogW; uniform float fogDensity;\n#endif';
  C.fog_fragment = '#ifdef USE_FOG\n { float d = fogDensity * vFogDepth; float h = clamp((vFogW.y + 0.5) / 2.0, 0.0, 1.0); float f = (1.0 - exp(-d * d)) * (1.0 - h); gl_FragColor.rgb = mix(gl_FragColor.rgb, fogColor, f); }\n#endif';
  C.color_fragment = C.color_fragment + '\n#ifndef NO_TINT\n diffuseColor.rgb *= vec3(1.0, 0.55, 0.45);\n#endif';
  scene.fog = new THREE.FogExp2(0x8090a0, 0.09);
  scene.add(new THREE.HemisphereLight(0xc0d0e0, 0x504030, 1.2));
  const sun = new THREE.DirectionalLight(0xfff0d8, 2.0); sun.position.set(-3, 6, 2); scene.add(sun);
  const ground = new THREE.Mesh(new THREE.PlaneGeometry(60, 60), new THREE.MeshStandardMaterial({ color: 0x909090, roughness: 1 }));
  ground.rotation.x = -Math.PI / 2; ground.position.y = -1; scene.add(ground);
  const box = new THREE.BoxGeometry(0.8, 2.4, 0.8);
  for (let k = 0; k < 8; k++) {
    const m = new THREE.MeshStandardMaterial({ color: 0xc0c0c0, roughness: 0.7 });
    if (k % 2) m.defines = { NO_TINT: '' };
    const b = new THREE.Mesh(box, m); b.position.set(-2.6 + (k % 4) * 1.1, 0.2, -1 - Math.floor(k / 4) * 6); scene.add(b);
  }
  const n = new THREE.Mesh(new THREE.SphereGeometry(0.6, 64, 32), new THREE.MeshNormalMaterial()); n.position.set(1.9, 0.4, 0.5); scene.add(n);
  const N = 200, pos = [], sz = [];
  for (let k = 0; k < N; k++) { const a = k * 0.37, r = 0.3 + (k / N) * 1.2; pos.push(1.9 + Math.cos(a) * r, 1.6 + Math.sin(a) * r * 0.35, -1); sz.push(4 + (k % 5) * 3); }
  const g = new THREE.BufferGeometry(); g.setAttribute('position', new THREE.Float32BufferAttribute(pos, 3)); g.setAttribute('aSize', new THREE.Float32BufferAttribute(sz, 1));
  const pm = new THREE.ShaderMaterial({ transparent: true, depthWrite: false,
    vertexShader: 'attribute float aSize; varying float vK; void main() { vec4 mv = modelViewMatrix * vec4(position, 1.0); gl_PointSize = aSize * 6.0 / -mv.z; vK = aSize / 16.0; gl_Position = projectionMatrix * mv; }',
    fragmentShader: 'varying float vK; void main() { float d = length(gl_PointCoord - 0.5); if (d > 0.5) discard; gl_FragColor = vec4(vec3(1.0, 0.8 * vK + 0.2, 0.3) * (1.0 - d), 1.0 - d); }' });
  scene.add(new THREE.Points(g, pm));
}
export default async function ({ THREE, scene, camera, renderer, params }) {
  const mode = params.get('mode') || 'env';
  renderer.toneMapping = THREE.ACESFilmicToneMapping;
  camera.fov = 35; camera.position.set(0, 0, 7.2); camera.lookAt(0, 0, 0); camera.updateProjectionMatrix();
  scene.background = new THREE.Color(0x101014);
  if (mode === 'env') {
    const pmrem = new THREE.PMREMGenerator(renderer);
    scene.environment = pmrem.fromEquirectangular(equirect(THREE)).texture;
    pmrem.dispose();
    spheres(THREE, scene);
  } else if (mode === 'lights') {
    const hemi = new THREE.HemisphereLight(0x8090b0, 0x403020, 0.9); scene.add(hemi);
    const sun = new THREE.DirectionalLight(0xfff0d8, 2.4); sun.position.set(-3, 4, 5); scene.add(sun);
    const p = new THREE.PointLight(0xff8040, 6, 0, 2); p.position.set(1.6, 0.4, 1.4); scene.add(p);
    const s = new THREE.SpotLight(0x60a0ff, 30, 0, Math.PI / 7, 0.4, 2); s.position.set(-2.5, 2.5, 3); s.target.position.set(-1.2, -1.1, 0); scene.add(s, s.target);
    spheres(THREE, scene);
  } else if (mode === 'bench') {
    const pmrem = new THREE.PMREMGenerator(renderer);
    scene.environment = pmrem.fromEquirectangular(equirect(THREE)).texture;   // 512-wide equirect → 128 cube
    pmrem.dispose();
    const sun = new THREE.DirectionalLight(0xfff0d8, 2.0); sun.position.set(-3, 4, 5); scene.add(sun);
    const p1 = new THREE.PointLight(0xff8040, 8, 0, 2); p1.position.set(-3, 1, 3); scene.add(p1);
    const p2 = new THREE.PointLight(0x4080ff, 8, 0, 2); p2.position.set(3, -1, 3); scene.add(p2);
    camera.position.set(0, 0, 16); camera.lookAt(0, 0, 0);
    const geo = new THREE.SphereGeometry(0.3, 32, 16);
    const n = +(params.get('count') || 20), shared = params.get('shared') === '1', cache = new Map();
    for (let j = 0; j < n; j++) for (let i = 0; i < n; i++) {
      const k = j * n + i;
      const key = shared ? `${k % 4}_${i % 5}_${j % 5}` : `${k}`;
      if (cache.has(key)) { const s = new THREE.Mesh(geo, cache.get(key)); s.position.set((i - (n - 1) / 2) * 0.75, (j - (n - 1) / 2) * 0.42, 0); scene.add(s); continue; }
      const m = k % 4 === 0 ? new THREE.MeshStandardMaterial({ color: 0xd8b070, metalness: 1, roughness: (i % 5) / 4 })
        : k % 4 === 1 ? new THREE.MeshStandardMaterial({ color: 0x2a5cc8, metalness: 0, roughness: (j % 5) / 4 })
        : k % 4 === 2 ? new THREE.MeshPhysicalMaterial({ color: 0x8a1a1a, roughness: 0.6, clearcoat: 1, clearcoatRoughness: 0.05 })
        : new THREE.MeshPhysicalMaterial({ color: 0x301018, roughness: 0.9, sheen: 1, sheenColor: 0xffb0c0, sheenRoughness: 0.4 });
      cache.set(key, m);
      const s = new THREE.Mesh(geo, m); s.position.set((i - (n - 1) / 2) * 0.75, (j - (n - 1) / 2) * 0.42, 0); scene.add(s);
    }
  } else if (mode === 'probebench') {
    // bench.mjs times window.__benchFn: one PMREMGenerator.fromScene of a sky dome (128², MALLEUS's sky/envmap.ts) per call
    const sky = new THREE.Scene();
    const dome = new THREE.Mesh(new THREE.SphereGeometry(500, 128, 64), new THREE.ShaderMaterial({ side: THREE.BackSide,
      vertexShader: 'varying vec3 vW; void main() { vW = (modelMatrix * vec4(position, 1.0)).xyz; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }',
      fragmentShader: `varying vec3 vW;
vec3 envAt(vec3 d) {
  vec3 c;
  if (d.y >= 0.0) { float t = pow(d.y, 0.5); c = vec3(1.0 + (0.18 - 1.0) * t, 0.85 + (0.38 - 0.85) * t, 0.7 + (0.95 - 0.7) * t); }
  else { float t = min(1.0, -d.y * 4.0); c = vec3(0.32 + (0.12 - 0.32) * t, 0.27 + (0.1 - 0.27) * t, 0.2 + (0.08 - 0.2) * t); }
  if (dot(d, normalize(vec3(0.48, 0.62, 0.62))) > 0.99756) c += vec3(60.0, 56.0, 48.0);
  return c;
}
void main() { gl_FragColor = vec4(envAt(normalize(vW)), 1.0); }` }));
    sky.add(dome);
    const pmrem = new THREE.PMREMGenerator(renderer);
    let rt = null;
    const bake = () => { const r = pmrem.fromScene(sky, 0, 1, 3000, { size: 128 }); rt?.dispose(); rt = r; scene.environment = r.texture; };
    // ?frame=1: a frame = one bake + rendering the scene (as the native --rebake sync run); default: the bake alone
    window.__benchFn = params.get('frame') === '1' ? () => { bake(); renderer.render(scene, camera); } : bake;
    bake();
    scene.add(new THREE.Mesh(new THREE.SphereGeometry(1, 32, 16), new THREE.MeshStandardMaterial({ metalness: 1, roughness: 0.3 })));
  } else if (mode === 'textures') {
    textures(THREE, scene);
  } else if (mode === 'hooks2') {
    renderer.toneMapping = THREE.NoToneMapping; renderer.outputColorSpace = THREE.LinearSRGBColorSpace;
    scene.background = new THREE.Color(0x8090a0);
    camera.position.set(0, 1.2, 6); camera.lookAt(0, 0.4, -2);
    hooks2(THREE, scene);
  } else if (mode === 'glass') {
    renderer.toneMapping = THREE.NoToneMapping;
    glass(THREE, scene);
  } else if (mode === 'hooks') {
    hooks(THREE, scene);
  } else if (mode === 'prims') {
    renderer.toneMapping = THREE.NoToneMapping;
    await prims(THREE, scene, renderer);
  } else if (mode === 'fog') {
    // linear output, no tone mapping: three mixes the fog after its output encoding on a canvas (the engine fogs in
    // linear light, as three does into an EffectComposer target) — linear output compares the fog formula itself
    renderer.toneMapping = THREE.NoToneMapping; renderer.outputColorSpace = THREE.LinearSRGBColorSpace;
    scene.background = new THREE.Color(0x8090a0);
    scene.fog = new THREE.FogExp2(0x8090a0, 0.045);
    camera.position.set(0, 1.6, 6); camera.lookAt(0, 1, -10);
    scene.add(new THREE.HemisphereLight(0xc0d0e0, 0x504030, 1.2));
    const sun = new THREE.DirectionalLight(0xfff0d8, 2.0); sun.position.set(-3, 6, 2); scene.add(sun);
    const ground = new THREE.Mesh(new THREE.PlaneGeometry(200, 200), new THREE.MeshStandardMaterial({ color: 0x4a5a38, roughness: 1 }));
    ground.rotation.x = -Math.PI / 2; scene.add(ground);
    const box = new THREE.BoxGeometry(1, 2, 1);
    for (let k = 0; k < 12; k++) {
      const m = new THREE.Mesh(box, new THREE.MeshStandardMaterial({ color: 0xa08060, roughness: 0.8 }));
      m.position.set((k % 2 ? 1 : -1) * (1.5 + (k % 3) * 0.7), 1, -2 - k * 3.2);
      m.rotation.y = k * 0.7;
      scene.add(m);
    }
  }
}
