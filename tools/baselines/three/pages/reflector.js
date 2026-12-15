// three.js r186 reference for sketches/three_reflector.cs (tools/check_three.cs): Reflector (MALLEUS's hand mirror: a
// CircleGeometry, textureWidth/Height 384, color 0xb8b2a6, clipBias 0.003) next to a ground Reflector, the scene lit and
// shadowed by a SunLight (the reflection reuses the shadow maps: shadowMap.autoUpdate is off during it), AgX tone mapping.
export default async ({ THREE, renderer, scene, camera }) => {
  const { Reflector } = await import('three/addons/objects/Reflector.js');
  const { SunLight } = await import('three/addons/lights/SunLight.js');
  renderer.shadowMap.enabled = true; renderer.toneMapping = THREE.AgXToneMapping;
  scene.background = new THREE.Color(0x405060);
  scene.add(new THREE.HemisphereLight(0xb0c0d0, 0x403020, 0.8));
  const sun = new SunLight(0xffeedd, 2.5); sun.position.set(0.3, 0.8, 0.5); sun.castShadow = true; sun.shadow.camera.far = 30; scene.add(sun);
  const floor = new THREE.Mesh(new THREE.PlaneGeometry(20, 20), new THREE.MeshStandardMaterial({ color: 0x707060, roughness: 0.9 }));
  floor.rotation.x = -Math.PI / 2; floor.receiveShadow = true; scene.add(floor);
  const cols = [0xd04030, 0x30a050, 0x3050d0, 0xd0b030];
  for (let i = 0; i < 4; i++) {
    const m = new THREE.Mesh(new THREE.BoxGeometry(0.6, 0.6 + i * 0.3, 0.6), new THREE.MeshStandardMaterial({ color: cols[i], roughness: 0.5 }));
    m.position.set(-1.5 + i, (0.6 + i * 0.3) / 2, 1.2 - i * 0.4); m.rotation.y = i * 0.5; m.castShadow = m.receiveShadow = true; scene.add(m);
  }
  const ball = new THREE.Mesh(new THREE.SphereGeometry(0.4, 24, 16), new THREE.MeshStandardMaterial({ color: 0xe0e0e0, roughness: 0.2, metalness: 0.3 }));
  ball.position.set(1.4, 0.4, 1.6); ball.castShadow = true; scene.add(ball);
  const mirror = new Reflector(new THREE.CircleGeometry(1.1, 48), { textureWidth: 384, textureHeight: 384, color: 0xb8b2a6, clipBias: 0.003 });
  mirror.position.set(0, 1.3, -1.5); mirror.rotation.y = 0.25; scene.add(mirror);
  const frame = new THREE.Mesh(new THREE.TorusGeometry(1.15, 0.06, 8, 48), new THREE.MeshStandardMaterial({ color: 0x806040, metalness: 0.6, roughness: 0.4 }));
  frame.position.copy(mirror.position); frame.rotation.copy(mirror.rotation); frame.castShadow = true; scene.add(frame);
  const pool = new Reflector(new THREE.PlaneGeometry(2.2, 1.4), { textureWidth: 256, textureHeight: 256, color: 0x8899aa });
  pool.rotation.x = -Math.PI / 2; pool.position.set(1.8, 0.01, 2.8); scene.add(pool);
  camera.position.set(1.2, 2.2, 5.2); camera.lookAt(0, 0.8, 0);
};
