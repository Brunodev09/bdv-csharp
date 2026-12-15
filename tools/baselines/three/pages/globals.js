// three.js r186 reference for sketches/three_globals.cs (tools/check_three.cs): MALLEUS's gfx/globals.ts pattern — plain
// { x, y, z, w } objects and a Float32Array(16) shared by reference, Object.assign'ed into EVERY ShaderLib entry's uniforms and
// UniformsLib.fog, declared by a patched `common` chunk and used by patched chunks of built-in materials (emissive tint,
// a mat4 sway in begin_vertex) and by a ShaderMaterial built from UniformsUtils.merge([UniformsLib.fog, …]); values changed
// after the materials compiled (live by reference). Also: DataTexture.mipmaps (a hand-made chain, one colour per level),
// MeshSurfaceSampler (seeded generator) and DecalGeometry.
export default async ({ THREE, scene, camera, onFrame }) => {
  const { MeshSurfaceSampler } = await import('three/addons/math/MeshSurfaceSampler.js');
  const { DecalGeometry } = await import('three/addons/geometries/DecalGeometry.js');
  const G = { tint: { x: 0, y: 0, z: 0, w: 0 }, m: new Float32Array(16) };
  G.m.set([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]);
  const UNI = { uTint: { value: G.tint }, uSway: { value: G.m } };
  const C = THREE.ShaderChunk;
  C.common = C.common + '\nuniform vec4 uTint;\nuniform mat4 uSway;\n';
  C.emissivemap_fragment = C.emissivemap_fragment + '\ntotalEmissiveRadiance += uTint.rgb * uTint.w;\n';
  C.begin_vertex = C.begin_vertex + '\ntransformed = ( uSway * vec4( transformed, 1.0 ) ).xyz;\n';
  for (const k of Object.keys(THREE.ShaderLib)) Object.assign(THREE.ShaderLib[k].uniforms, UNI);
  Object.assign(THREE.UniformsLib.fog, UNI);
  scene.background = new THREE.Color(0x202830);
  scene.add(new THREE.HemisphereLight(0xffffff, 0x404040, 1.2));
  const dl = new THREE.DirectionalLight(0xffffff, 1.5); dl.position.set(3, 5, 4); scene.add(dl);
  const std = new THREE.Mesh(new THREE.SphereGeometry(0.6, 24, 16), new THREE.MeshStandardMaterial({ color: 0x8080a0, roughness: 0.6 }));
  std.position.set(-1.6, 0.6, 0); scene.add(std);
  const lam = new THREE.Mesh(new THREE.BoxGeometry(0.9, 0.9, 0.9), new THREE.MeshLambertMaterial({ color: 0xa08060 }));
  lam.position.set(0, 0.5, 0); scene.add(lam);
  const smat = new THREE.ShaderMaterial({
    uniforms: THREE.UniformsUtils.merge([THREE.UniformsLib.fog, { uBase: { value: new THREE.Color(0x206040) } }]),
    vertexShader: '#include <common>\nvoid main() {\n#include <begin_vertex>\ngl_Position = projectionMatrix * modelViewMatrix * vec4(transformed, 1.0); }',
    fragmentShader: '#include <common>\nuniform vec3 uBase;\nvoid main() { gl_FragColor = vec4(uBase + uTint.rgb * uTint.w, 1.0); }',
  });
  const sm = new THREE.Mesh(new THREE.TorusGeometry(0.45, 0.15, 12, 32), smat); sm.position.set(1.6, 0.6, 0); scene.add(sm);
  // DataTexture with a user mip chain: level i is a flat colour
  const cols = [[255, 0, 0], [0, 255, 0], [0, 0, 255], [255, 255, 0], [0, 255, 255], [255, 0, 255], [255, 255, 255]];
  const mk = (s, c) => { const d = new Uint8Array(s * s * 4); for (let i = 0; i < s * s; i++) { d[i * 4] = c[0]; d[i * 4 + 1] = c[1]; d[i * 4 + 2] = c[2]; d[i * 4 + 3] = 255; } return d; };
  const base = mk(64, cols[0]);
  const mt = new THREE.DataTexture(base, 64, 64, THREE.RGBAFormat, THREE.UnsignedByteType);
  mt.mipmaps = [64, 32, 16, 8, 4, 2, 1].map((s, i) => ({ data: i === 0 ? base : mk(s, cols[i]), width: s, height: s }));
  mt.generateMipmaps = false; mt.minFilter = THREE.LinearMipmapLinearFilter; mt.magFilter = THREE.LinearFilter; mt.needsUpdate = true;
  const floor = new THREE.Mesh(new THREE.PlaneGeometry(40, 40), new THREE.MeshBasicMaterial({ map: mt }));
  floor.rotation.x = -Math.PI / 2; floor.position.y = -0.01; mt.repeat.set(40, 40); mt.wrapS = mt.wrapT = THREE.RepeatWrapping; scene.add(floor);
  // MeshSurfaceSampler with a seeded generator
  let seed = 12345; const rnd = () => { seed = (seed * 1664525 + 1013904223) >>> 0; return seed / 4294967296; };
  const torus = new THREE.TorusKnotGeometry(0.35, 0.1, 64, 8);
  const sampler = new MeshSurfaceSampler(new THREE.Mesh(torus)).setRandomGenerator(rnd).build();
  const pts = [], p = new THREE.Vector3(), n = new THREE.Vector3();
  for (let i = 0; i < 400; i++) { sampler.sample(p, n); pts.push(p.x + n.x * 0.02, p.y + n.y * 0.02 + 1.7, p.z + n.z * 0.02); }
  const pg = new THREE.BufferGeometry(); pg.setAttribute('position', new THREE.Float32BufferAttribute(pts, 3));
  scene.add(new THREE.Points(pg, new THREE.PointsMaterial({ color: 0xffd040, size: 4, sizeAttenuation: false })));
  // DecalGeometry projected onto the standard sphere
  std.updateMatrixWorld();
  const dg = new DecalGeometry(std, new THREE.Vector3(-1.6, 0.6, 0.6), new THREE.Euler(0, 0, 0.4), new THREE.Vector3(0.7, 0.4, 0.8));
  const decal = new THREE.Mesh(dg, new THREE.MeshBasicMaterial({ color: 0xff3020, polygonOffset: true, polygonOffsetFactor: -4 }));
  scene.add(decal);
  camera.position.set(0, 2.2, 4.2); camera.lookAt(0, 0.6, 0);
  let f = 0;
  onFrame(() => {
    // live by reference: change the shared objects after the programs exist
    if (++f === 3) { G.tint.x = 0.9; G.tint.y = 0.3; G.tint.z = 0.1; G.tint.w = 0.5; G.m[12] = 0.25; G.m[13] = 0.1; }
  });
};
