// BatchedMesh (pairs with sketches/three_batched.cs): Netherreign's nature layer pattern — several geometries in one
// BatchedMesh, instances added / deleted / re-pointed (setGeometryIdAt) / hidden, per-instance colours, a per-instance
// float data texture read through getIndirectIndex( gl_DrawID ) in onBeforeCompile, batchingMatrix in the vertex shader,
// shadows, setInstanceCount / setGeometrySize growth.
export default async function ({ THREE, scene, camera, renderer, onFrame }) {
  renderer.shadowMap.enabled = true;
  renderer.toneMapping = THREE.ACESFilmicToneMapping;
  scene.background = new THREE.Color(0x9fb4c8);
  camera.position.set(0, 7, 10); camera.lookAt(0, 0, 0);
  scene.add(new THREE.HemisphereLight(0xdde8ff, 0x403830, 1.2));
  const sun = new THREE.DirectionalLight(0xfff2e0, 2.2);
  sun.position.set(-5, 9, 4); sun.castShadow = true;
  sun.shadow.mapSize.set(2048, 2048);
  Object.assign(sun.shadow.camera, { left: -9, right: 9, top: 9, bottom: -9, near: 0.5, far: 30 });
  sun.shadow.bias = -0.0005;
  scene.add(sun);
  const ground = new THREE.Mesh(new THREE.PlaneGeometry(30, 30), new THREE.MeshStandardMaterial({ color: 0x6a7a50, roughness: 1 }));
  ground.rotation.x = -Math.PI / 2; ground.receiveShadow = true; scene.add(ground);

  // per-instance data: one RGBA32F texel per instance (tint), 64 per row
  const W = 64;
  const data = new Float32Array(W * 4 * 4);
  const tex = new THREE.DataTexture(data, W, 4, THREE.RGBAFormat, THREE.FloatType);
  tex.magFilter = tex.minFilter = THREE.NearestFilter; tex.generateMipmaps = false; tex.needsUpdate = true;
  const mat = new THREE.MeshStandardMaterial({ color: 0xffffff, roughness: 0.7, metalness: 0 });
  const dataU = { value: tex };
  mat.onBeforeCompile = shader => {
    shader.uniforms.tData = dataU;
    shader.vertexShader = shader.vertexShader
      .replace('#include <common>', '#include <common>\nuniform highp sampler2D tData;\nvarying vec3 vTint;')
      .replace('#include <begin_vertex>', `#include <begin_vertex>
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
#endif`);
    shader.fragmentShader = shader.fragmentShader
      .replace('#include <common>', '#include <common>\nvarying vec3 vTint;')
      .replace('#include <color_fragment>', '#include <color_fragment>\ndiffuseColor.rgb *= vTint;');
  };
  mat.customProgramCacheKey = () => 'batched-test-1';

  const box = new THREE.BoxGeometry(0.6, 0.6, 0.6); box.translate(0, 0.3, 0);
  const cone = new THREE.ConeGeometry(0.35, 1.2, 12); cone.translate(0, 0.6, 0);
  const ball = new THREE.SphereGeometry(0.33, 16, 12); ball.translate(0, 0.33, 0);
  const tall = new THREE.CylinderGeometry(0.12, 0.2, 1.8, 10); tall.translate(0, 0.9, 0);

  const bm = new THREE.BatchedMesh(20, 2000, 6000, mat);
  bm.castShadow = true; bm.receiveShadow = true; bm.frustumCulled = false; bm.sortObjects = false;
  scene.add(bm);
  const gBox = bm.addGeometry(box), gCone = bm.addGeometry(cone), gBall = bm.addGeometry(ball);
  const m = new THREE.Matrix4(), q = new THREE.Quaternion(), p = new THREE.Vector3(), s = new THREE.Vector3();
  const ids = [];
  for (let i = 0; i < 40; i++) {
    if (bm.instanceCount >= bm.maxInstanceCount) bm.setInstanceCount(bm.maxInstanceCount * 2);
    const g = [gBox, gCone, gBall][i % 3];
    const id = bm.addInstance(g);
    ids.push(id);
    const x = (i % 8 - 3.5) * 1.6, z = (Math.floor(i / 8) - 2) * 1.6;
    q.setFromAxisAngle(new THREE.Vector3(0, 1, 0), i * 0.7);
    const k = 0.8 + (i % 5) * 0.12;
    m.compose(p.set(x, 0, z), q, s.set(k, k, k));
    bm.setMatrixAt(id, m);
    if (i % 4 === 1) bm.setColorAt(id, new THREE.Color().setHSL((i * 0.13) % 1, 0.6, 0.55));
    // tint data for every third instance
    if (i % 3 === 0) data.set([0.9, 0.3 + (i % 7) * 0.08, 0.2, 0.85], id * 4);
  }
  // growth: a fourth geometry after enlarging the buffers (Netherreign's geometryId path)
  if (bm.unusedVertexCount < 400) bm.setGeometrySize(4000, 12000);
  const gTall = bm.addGeometry(tall);
  // delete, re-point, hide
  bm.deleteInstance(ids[5]); bm.deleteInstance(ids[17]);
  bm.setGeometryIdAt(ids[9], gTall); bm.setGeometryIdAt(ids[22], gTall); bm.setGeometryIdAt(ids[30], gBall);
  bm.setVisibleAt(ids[12], false);
  // a reused id (lowest free) gets a fresh instance
  const re = bm.addInstance(gTall);
  m.compose(p.set(0.8, 0, 4.2), q.identity(), s.set(1.3, 1.3, 1.3)); bm.setMatrixAt(re, m);
  // later frames: a partial data-texture upload (addUpdateRange) and a moved instance
  let frame = 0;
  onFrame(() => {
    if (++frame !== 3) return;
    data.set([0.2, 0.4, 1.0, 1.0], re * 4);
    tex.addUpdateRange(re * 4, 4);
    tex.needsUpdate = true;
    m.compose(p.set(-5.2, 0, 4.0), q.setFromAxisAngle(new THREE.Vector3(0, 1, 0), 0.4), s.set(1.5, 1.5, 1.5));
    bm.setMatrixAt(ids[0], m);
  });
}
