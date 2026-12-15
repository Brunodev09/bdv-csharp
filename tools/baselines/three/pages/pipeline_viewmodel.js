// three.js r186 reference for sketches/pipeline_test.cs --mode viewmodel (tools/check_pipeline.cs): MALLEUS's view-model
// pass — a second RenderPass through a camera parented to the main one (FOV 58, near 0.01, far 8, layer 1) drawn after a
// depth clear, so the held box reaching through the wall stays in front of it. 4× MSAA HalfFloat composer, AgX output.
import { flat } from './pipeline_composer.js';
export default async ({ THREE, renderer, scene, camera, onFrame }) => {
  const { EffectComposer } = await import('three/addons/postprocessing/EffectComposer.js');
  const { RenderPass } = await import('three/addons/postprocessing/RenderPass.js');
  const { OutputPass } = await import('three/addons/postprocessing/OutputPass.js');
  renderer.toneMapping = THREE.AgXToneMapping;
  renderer.setClearColor(0x000000, 1);   // (MALLEUS: no scene.background — a Color background clears every render, the overlay passes too)
  const floor = new THREE.Mesh(new THREE.PlaneGeometry(20, 20), flat(THREE, new THREE.Color(0x707060)));
  floor.rotation.x = -Math.PI / 2; scene.add(floor);
  const wall = new THREE.Mesh(new THREE.BoxGeometry(6, 3, 0.2), flat(THREE, new THREE.Color(0x8a8070))); wall.position.set(0, 1.5, 2.6); scene.add(wall);
  const far = new THREE.Mesh(new THREE.BoxGeometry(0.6, 1, 0.6), flat(THREE, new THREE.Color(0x3050d0))); far.position.set(-1.2, 0.5, 1.5); scene.add(far);
  camera.position.set(0, 1.5, 4); camera.lookAt(0, 1.5, 0);
  const size = renderer.getDrawingBufferSize(new THREE.Vector2());
  const vm = new THREE.PerspectiveCamera(58, size.x / size.y, 0.01, 8);
  scene.add(camera); camera.add(vm); vm.layers.set(1); camera.layers.set(0);
  const held = new THREE.Mesh(new THREE.BoxGeometry(1, 1, 1), flat(THREE, new THREE.Color(0xd04030)));
  held.scale.set(0.25, 0.25, 1.8); held.position.set(0.35, -0.3, -1.4); held.layers.set(1); vm.add(held);
  const composer = new EffectComposer(renderer, new THREE.WebGLRenderTarget(size.x, size.y, { type: THREE.HalfFloatType, samples: 4 }));
  composer.addPass(new RenderPass(scene, camera));
  const vp = new RenderPass(scene, vm); vp.clear = false; vp.clearDepth = true; composer.addPass(vp);
  composer.addPass(new OutputPass());
  onFrame(() => composer.render(), true);
};
