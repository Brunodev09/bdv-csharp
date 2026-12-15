// PMREM environment lighting (pairs with sketches/three_pmrem.cs): PMREMGenerator.fromScene(new RoomEnvironment(), 0.04)
// as scene.environment (Nova Roma / Darker Below), a custom emissive-panel scene with a blur (Netherreign's overlord stage)
// as a material envMap, an equirectangular DataTexture envMap converted on the fly (Darker Below's liquids),
// environmentIntensity / envMapIntensity / envMapRotation, Standard / Physical / Lambert / Phong.
import { RoomEnvironment } from 'three/addons/environments/RoomEnvironment.js';
export default async function ({ THREE, scene, camera, renderer }) {
  renderer.toneMapping = THREE.ACESFilmicToneMapping;
  scene.background = new THREE.Color(0x202024);
  camera.position.set(0.4, 0.25, 4.6); camera.lookAt(0.4, 0.15, 0);
  const pmrem = new THREE.PMREMGenerator(renderer);
  scene.environment = pmrem.fromScene(new RoomEnvironment(), 0.04).texture;
  scene.environmentIntensity = 0.8;
  // Netherreign's overlord stage environment: emissive panels in a dark sphere, blurred
  const s = new THREE.Scene();
  s.add(new THREE.Mesh(new THREE.SphereGeometry(50, 32, 16), new THREE.MeshBasicMaterial({ color: new THREE.Color(0.035, 0.02, 0.05), side: THREE.BackSide })));
  const panel = (w, h, c, pos) => {
    const m = new THREE.Mesh(new THREE.PlaneGeometry(w, h), new THREE.MeshBasicMaterial({ color: new THREE.Color(...c), side: THREE.DoubleSide }));
    m.position.set(...pos); m.lookAt(0, 0, 0); s.add(m);
  };
  panel(14, 12, [3.2, 2.7, 2.2], [-14, 16, 18]);
  panel(12, 26, [3.0, 0.5, 2.4], [20, 6, -16]);
  panel(12, 26, [1.2, 0.5, 2.8], [-22, 4, -12]);
  panel(30, 10, [1.0, 0.15, 0.8], [0, -22, 8]);
  const stageEnv = pmrem.fromScene(s, 0.03).texture;
  pmrem.dispose();
  // Darker Below's liquid: a tiny equirectangular sRGB DataTexture as envMap
  const eq = new THREE.DataTexture(new Uint8Array([
    10, 12, 14, 255, 14, 16, 18, 255, 10, 12, 14, 255, 14, 16, 18, 255,
    4, 5, 6, 255, 5, 6, 7, 255, 4, 5, 6, 255, 5, 6, 7, 255,
  ]), 4, 2);
  eq.mapping = THREE.EquirectangularReflectionMapping; eq.colorSpace = THREE.SRGBColorSpace; eq.needsUpdate = true;
  const sun = new THREE.DirectionalLight(0xfff0d8, 1.2); sun.position.set(-3, 5, 4); scene.add(sun);
  const geo = new THREE.SphereGeometry(0.45, 48, 32);
  const mats = [
    // row 1: roughness sweep, metal
    ...[0, 0.2, 0.4, 0.7, 1].map(r => new THREE.MeshStandardMaterial({ color: 0xd8c0a0, metalness: 1, roughness: r })),
    // row 2: dielectrics + other models
    new THREE.MeshStandardMaterial({ color: 0x3060c0, metalness: 0, roughness: 0.15 }),
    new THREE.MeshStandardMaterial({ color: 0x3060c0, metalness: 0, roughness: 0.6, envMapIntensity: 2.2 }),
    new THREE.MeshPhysicalMaterial({ color: 0xa02020, metalness: 0, roughness: 0.4, clearcoat: 1, clearcoatRoughness: 0.05 }),
    new THREE.MeshLambertMaterial({ color: 0xc0c0c0 }),
    new THREE.MeshPhongMaterial({ color: 0xc0c0c0, shininess: 60 }),
    // row 3: own envMaps
    new THREE.MeshStandardMaterial({ color: 0xffffff, metalness: 1, roughness: 0.1, envMap: stageEnv }),
    new THREE.MeshStandardMaterial({ color: 0xffffff, metalness: 1, roughness: 0.45, envMap: stageEnv, envMapIntensity: 1.5 }),
    new THREE.MeshStandardMaterial({ color: 0x081014, roughness: 0.08, metalness: 0.15, envMap: eq, envMapIntensity: 1 }),
    new THREE.MeshStandardMaterial({ color: 0xd8c0a0, metalness: 1, roughness: 0.25, envMapRotation: new THREE.Euler(0, Math.PI / 2, 0) }),
    new THREE.MeshBasicMaterial({ color: 0x40ff80 }),
  ];
  mats.forEach((m, i) => {
    const mesh = new THREE.Mesh(geo, m);
    mesh.position.set((i % 5 - 2) * 1.1, 1.25 - Math.floor(i / 5) * 1.1, 0);
    scene.add(mesh);
  });
  // a box with flat faces shows the environment's layout
  const box = new THREE.Mesh(new THREE.BoxGeometry(0.7, 0.7, 0.7), new THREE.MeshStandardMaterial({ color: 0xffffff, metalness: 1, roughness: 0.05 }));
  box.position.set(3.2, 0.2, 0); box.rotation.set(0.5, 0.7, 0); scene.add(box);
}
