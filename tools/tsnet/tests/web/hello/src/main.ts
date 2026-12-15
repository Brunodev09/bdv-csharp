// tsnet phase 2 web fixture: a three.js page with a DOM menu (the shape of a real Vite game's main.ts).
// cs/main.cs is what the compiler should make of it; tools/check_webapp.cs runs that through the web host.
import * as THREE from 'three';
import './style.css';

const params = new URLSearchParams(location.search);
const app = document.getElementById('app')!;

const renderer = new THREE.WebGLRenderer({ antialias: false, preserveDrawingBuffer: true });
renderer.setPixelRatio(Math.min(devicePixelRatio, 2));
renderer.setSize(innerWidth, innerHeight);
renderer.toneMapping = THREE.ACESFilmicToneMapping;
renderer.outputColorSpace = THREE.SRGBColorSpace;
renderer.shadowMap.enabled = true;
app.appendChild(renderer.domElement);

const scene = new THREE.Scene();
scene.background = new THREE.Color(0x1d2330);
const camera = new THREE.PerspectiveCamera(50, innerWidth / innerHeight, 0.1, 100);
camera.position.set(3, 2.2, 4);
camera.lookAt(0, 0.4, 0);

scene.add(new THREE.HemisphereLight(0xdfe8ff, 0x302820, 1.2));
const sun = new THREE.DirectionalLight(0xffffff, 2.2);
sun.position.set(3, 5, 2);
sun.castShadow = true;
scene.add(sun);

const box = new THREE.Mesh(new THREE.BoxGeometry(1, 1, 1), new THREE.MeshStandardMaterial({ color: 0xc95a30, roughness: 0.55 }));
box.position.y = 0.6;
box.castShadow = true;
scene.add(box);
const ground = new THREE.Mesh(new THREE.PlaneGeometry(8, 8), new THREE.MeshStandardMaterial({ color: 0x55606e, roughness: 0.9 }));
ground.rotation.x = -Math.PI / 2;
ground.receiveShadow = true;
scene.add(ground);

// the DOM menu over the canvas
const menu = document.createElement('div');
menu.className = 'menu';
menu.innerHTML = '<h1>Hello Web</h1><p class="status" id="status">Ready when you are.</p>' +
  '<button id="start">Start</button><button id="options">Options</button><span class="badge waiting" id="badge">waiting…</span>';
document.body.appendChild(menu);
document.getElementById('options')!.addEventListener('click', () => { throw new Error('options are not implemented'); });
const status = document.getElementById('status')!;
let clicks = 0;
document.getElementById('start')!.addEventListener('click', () => {
  clicks++;
  status.textContent = `Started! (${clicks})`;
  console.log('start clicked', clicks);
});
let spin = true;
let canvasDowns = 0;
renderer.domElement.addEventListener('pointerdown', (e: PointerEvent) => {
  canvasDowns++;
  console.log(`canvas pointerdown ${e.clientX},${e.clientY} #${canvasDowns}`);
});
window.addEventListener('keydown', (e: KeyboardEvent) => {
  console.log('keydown', e.key);
  if (e.key === ' ') spin = !spin;
});
window.addEventListener('resize', () => {
  camera.aspect = innerWidth / innerHeight;
  camera.updateProjectionMatrix();
  renderer.setSize(innerWidth, innerHeight);
});
renderer.domElement.addEventListener('wheel', (e: WheelEvent) => console.log('canvas wheel', e.deltaY > 0 ? 'down' : 'up'));
setTimeout(() => {
  const badge = document.getElementById('badge')!;
  badge.textContent = 'timer fired';
  badge.classList.remove('waiting');
  console.log('timeout fired at', Math.round(performance.now()));
}, 250);
if (params.get('throw')) setTimeout(() => { throw new Error('boom from a timer'); }, 100);
if (params.get('reject')) Promise.reject(new Error('boom from a promise'));
if (params.get('close')) setTimeout(() => window.close(), 300);
let last = performance.now();
let frames = 0;
function animate(t: number) {
  const dt = (t - last) / 1000;
  last = t;
  if (spin) box.rotation.y += dt * 1.2;
  frames++;
  if (frames === 30) console.log('frame 30 at', t.toFixed(1), 'ms, box.rotation.y', box.rotation.y.toFixed(4));
  renderer.render(scene, camera);
  requestAnimationFrame(animate);
}
requestAnimationFrame(animate);
console.log('module evaluated', location.search);
if (params.get('entrythrow')) throw new Error('boom from the module script');
