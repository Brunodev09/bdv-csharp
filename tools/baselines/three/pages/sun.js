// three.js r186 reference for sketches/three_sun.cs (tools/check_three.cs): SunLight + SunLightShadow (MALLEUS's daylight:
// 2 cascades fitted to the view camera up to shadow.camera.far, mapSize 1024 per cascade, bias −0.0003, normalBias 0.04,
// radius 3) over a long field seen by a low perspective camera (both cascades and their fade band on screen), casters near
// and far: boxes, an InstancedMesh row, a DoubleSide card, a SkinnedMesh-free leaf card with a customDepthMaterial
// (alpha-tested map + onBeforeCompile vertex sway, as MALLEUS's trees), a mesh with castShadow but material.visible = false
// (casts nothing), receivers with receiveShadow = false. ?mode=point adds a shadow-casting PointLight (cube shadow; the leaf
// casts it through a customDistanceMaterial).
export default async ({ THREE, renderer, scene, camera, params }) => {
  const { SunLight } = await import('three/addons/lights/SunLight.js');
  renderer.shadowMap.enabled = true; renderer.shadowMap.type = THREE.PCFShadowMap;
  renderer.toneMapping = THREE.AgXToneMapping;
  scene.background = new THREE.Color(0x8aa0b8);
  camera.fov = 55; camera.near = 0.1; camera.far = 400; camera.updateProjectionMatrix();
  camera.position.set(0, 3.2, 9); camera.lookAt(0, 0.6, -8);
  scene.add(new THREE.HemisphereLight(0x8899aa, 0x332211, 0.6));
  const sun = new SunLight(0xfff0d8, 3);
  sun.castShadow = true; sun.shadow.mapSize.set(1024, 1024); sun.shadow.bias = -0.0003; sun.shadow.normalBias = 0.04; sun.shadow.radius = 3;
  sun.shadow.camera.far = 100;
  sun.position.set(0.45, 0.8, 0.35);
  scene.add(sun);
  const ground = new THREE.Mesh(new THREE.PlaneGeometry(200, 200), new THREE.MeshStandardMaterial({ color: 0x7a8a60, roughness: 1 }));
  ground.rotation.x = -Math.PI / 2; ground.receiveShadow = true; scene.add(ground);
  const box = (x, y, z, w, h, d, color) => { const m = new THREE.Mesh(new THREE.BoxGeometry(w, h, d), new THREE.MeshStandardMaterial({ color, roughness: 0.8 })); m.position.set(x, y + h / 2, z); m.castShadow = m.receiveShadow = true; scene.add(m); return m; };
  box(-2, 0, 4, 1, 1, 1, 0xc05030); box(2.2, 0, 2, 0.6, 2.5, 0.6, 0x3060c0); box(0, 0, -6, 3, 1.5, 0.5, 0xd0a040);
  box(-6, 0, -20, 2, 4, 2, 0x808080); box(5, 0, -35, 3, 6, 3, 0x909070); box(-10, 0, -60, 4, 10, 4, 0xa07050);
  const nos = box(3.5, 0, 5, 0.8, 0.8, 0.8, 0x40c040); nos.receiveShadow = false;   // receives no shadow
  const hidden = box(-3.5, 0, 1, 1, 3, 1, 0xffffff); hidden.material.visible = false;   // castShadow, invisible material: no shadow
  // InstancedMesh row of posts
  const inst = new THREE.InstancedMesh(new THREE.CylinderGeometry(0.15, 0.2, 2, 8), new THREE.MeshStandardMaterial({ color: 0x6a4a30, roughness: 1 }), 12);
  const m4 = new THREE.Matrix4();
  for (let i = 0; i < 12; i++) { m4.makeTranslation(-7 + i * 1.3, 1, -3 - i * 1.6); inst.setMatrixAt(i, m4); }
  inst.castShadow = inst.receiveShadow = true; scene.add(inst);
  // DoubleSide card
  const card = new THREE.Mesh(new THREE.PlaneGeometry(1.6, 1.2), new THREE.MeshStandardMaterial({ color: 0xe0e0e0, side: THREE.DoubleSide }));
  card.position.set(-1, 1.2, -1); card.rotation.y = 0.7; card.castShadow = card.receiveShadow = true; scene.add(card);
  // leaf card: alpha-tested checker map, swayed by onBeforeCompile; its customDepthMaterial sways the same way
  const N = 16, data = new Uint8Array(N * N * 4);
  for (let y = 0; y < N; y++) for (let x = 0; x < N; x++) { const o = (y * N + x) * 4, on = ((x >> 2) + (y >> 2)) % 2 === 0 || (x - 8) * (x - 8) + (y - 8) * (y - 8) < 9; data[o] = 60; data[o + 1] = 150; data[o + 2] = 50; data[o + 3] = on ? 255 : 0; }
  const leafTex = new THREE.DataTexture(data, N, N); leafTex.needsUpdate = true; leafTex.magFilter = THREE.NearestFilter;
  const sway = (shader) => { shader.vertexShader = shader.vertexShader.replace('#include <begin_vertex>', '#include <begin_vertex>\n transformed.x += position.y * 0.6;'); };
  const leafMat = new THREE.MeshStandardMaterial({ map: leafTex, alphaTest: 0.5, side: THREE.DoubleSide }); leafMat.onBeforeCompile = sway;
  const leafDepth = new THREE.MeshDepthMaterial({ depthPacking: THREE.RGBADepthPacking, map: leafTex, alphaTest: 0.5 }); leafDepth.onBeforeCompile = sway;
  const leaf = new THREE.Mesh(new THREE.PlaneGeometry(2, 2, 2, 2), leafMat); leaf.position.set(1.2, 1.6, 0.5); leaf.castShadow = leaf.receiveShadow = true;
  leaf.customDepthMaterial = leafDepth; scene.add(leaf);
  // a SkinnedMesh caster (2 bones, bent): its shadow follows the skinned pose
  const sg = new THREE.CylinderGeometry(0.25, 0.25, 3, 8, 6); sg.translate(0, 1.5, 0);
  const si = [], sw = []; const pa = sg.attributes.position;
  for (let i = 0; i < pa.count; i++) { const y = pa.getY(i), w = Math.min(1, Math.max(0, (y - 1) / 1)); si.push(0, 1, 0, 0); sw.push(1 - w, w, 0, 0); }
  sg.setAttribute('skinIndex', new THREE.Uint16BufferAttribute(si, 4)); sg.setAttribute('skinWeight', new THREE.Float32BufferAttribute(sw, 4));
  const b0 = new THREE.Bone(), b1 = new THREE.Bone(); b1.position.y = 1.5; b0.add(b1);
  const sk = new THREE.SkinnedMesh(sg, new THREE.MeshStandardMaterial({ color: 0xb06090, roughness: 0.7 }));
  sk.add(b0); sk.bind(new THREE.Skeleton([b0, b1])); b1.rotation.z = 1.0; sk.position.set(-4, 0, 1); sk.castShadow = sk.receiveShadow = true; scene.add(sk);
  if (params.get('mode') === 'point') {
    const p = new THREE.PointLight(0xffa040, 8, 12, 2); p.position.set(0.5, 1.4, 3); p.castShadow = true;
    p.shadow.mapSize.set(256, 256); p.shadow.bias = -0.002; p.shadow.normalBias = 0.03; p.shadow.camera.near = 0.15; scene.add(p);
    // the leaf's point-light shadow through a customDistanceMaterial (cut by the same map, swayed the same way)
    const leafDist = new THREE.MeshDistanceMaterial({ map: leafTex, alphaTest: 0.5 }); leafDist.onBeforeCompile = sway;
    leaf.customDistanceMaterial = leafDist;
  }
};
