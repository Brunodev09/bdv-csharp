// three.js r186 reference for sketches/pipeline_test.cs --mode mirror --fixedres (tools/check_pipeline.cs): a Reflector
// (MALLEUS's mirror settings: 384² target, color 0xb8b2a6, clipBias 0.003, 4× MSAA) in a frame over flat-coloured
// geometry, drawn into a HalfFloat composer with AgX output.
import { flat, floorAndBoxes } from './pipeline_composer.js';
export default async ({ THREE, renderer, scene, camera, onFrame }) => {
  const { Reflector } = await import('three/addons/objects/Reflector.js');
  const { EffectComposer } = await import('three/addons/postprocessing/EffectComposer.js');
  const { RenderPass } = await import('three/addons/postprocessing/RenderPass.js');
  const { OutputPass } = await import('three/addons/postprocessing/OutputPass.js');
  renderer.toneMapping = THREE.AgXToneMapping;
  renderer.setClearColor(0x000000, 1);   // (MALLEUS: no scene.background — a Color background clears every render, the overlay passes too)
  floorAndBoxes(THREE, scene);
  const frame = new THREE.Mesh(new THREE.BoxGeometry(2.3, 1.9, 0.08), flat(THREE, new THREE.Color(0x806040))); frame.position.set(0, 1.3, -1.56); scene.add(frame);
  const mirror = new Reflector(new THREE.PlaneGeometry(2.0, 1.6), { textureWidth: 384, textureHeight: 384, color: 0xb8b2a6, clipBias: 0.003 });
  mirror.position.set(0, 1.3, -1.5); scene.add(mirror);
  camera.position.set(1.2, 2.2, 5.2); camera.lookAt(0, 0.8, 0);
  const size = renderer.getDrawingBufferSize(new THREE.Vector2());
  const composer = new EffectComposer(renderer, new THREE.WebGLRenderTarget(size.x, size.y, { type: THREE.HalfFloatType }));
  composer.addPass(new RenderPass(scene, camera));
  composer.addPass(new OutputPass());
  onFrame(() => composer.render(), true);
};
