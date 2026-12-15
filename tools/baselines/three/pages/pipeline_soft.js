// three.js r186 reference for sketches/pipeline_test.cs --mode soft (tools/check_pipeline.cs): MALLEUS's FX pass — the FX
// layer drawn after the world into the composer's 4× MSAA read buffer with the world's resolved depth texture bound
// (read.depthTexture), soft particles fading where they meet the scene (vfx/shared.ts GLSL_SOFT). AgX output.
import { flat, floorAndBoxes } from './pipeline_composer.js';
export const FX_VERT = 'varying vec2 vUv; varying float vDepth; void main() { vUv = uv; vec4 mv = modelViewMatrix * vec4(position, 1.0); vDepth = -mv.z; gl_Position = projectionMatrix * mv; }';
export const SOFT = `uniform sampler2D uSceneDepth; uniform vec2 uDepthNF;
float sceneDist() { vec2 suv = gl_FragCoord.xy / vec2(textureSize(uSceneDepth, 0)); float d = texture2D(uSceneDepth, suv).x;
  return (uDepthNF.x * uDepthNF.y) / (uDepthNF.y - (uDepthNF.y - uDepthNF.x) * d); }
float vfxSoft(float fragDist, float softDist) { return clamp((sceneDist() - fragDist) / max(softDist, 1e-3), 0.0, 1.0); }`;
export const fxComposer = async (THREE, renderer, scene, camera) => {
  const { EffectComposer } = await import('three/addons/postprocessing/EffectComposer.js');
  const { RenderPass } = await import('three/addons/postprocessing/RenderPass.js');
  const { OutputPass } = await import('three/addons/postprocessing/OutputPass.js');
  const { Pass } = await import('three/addons/postprocessing/Pass.js');
  const size = renderer.getDrawingBufferSize(new THREE.Vector2());
  const rt = new THREE.WebGLRenderTarget(size.x, size.y, { type: THREE.HalfFloatType, samples: 4 });
  rt.depthTexture = new THREE.DepthTexture(size.x, size.y, THREE.UnsignedIntType);
  const g = { sceneDepth: { value: null }, sceneColor: { value: null }, depthParams: { value: new THREE.Vector2(camera.near, camera.far) } };
  const fxCam = camera.clone(); scene.add(camera); camera.add(fxCam); fxCam.position.set(0, 0, 0); fxCam.rotation.set(0, 0, 0); fxCam.layers.set(2);
  class FxPass extends Pass {
    constructor() { super(); this.needsSwap = false; }
    render(r, _w, read) {
      g.sceneColor.value = read.texture; g.sceneDepth.value = read.depthTexture;
      const old = r.autoClear; r.autoClear = false; r.setRenderTarget(read); r.render(scene, fxCam); r.autoClear = old;
    }
  }
  const composer = new EffectComposer(renderer, rt);
  composer.addPass(new RenderPass(scene, camera));
  composer.addPass(new FxPass());
  composer.addPass(new OutputPass());
  return { composer, g };
};
export default async ({ THREE, renderer, scene, camera, onFrame }) => {
  renderer.toneMapping = THREE.AgXToneMapping;
  renderer.setClearColor(0x000000, 1);   // (MALLEUS: no scene.background — a Color background clears every render, the overlay passes too)
  floorAndBoxes(THREE, scene);
  const { composer, g } = await fxComposer(THREE, renderer, scene, camera);
  const mat = new THREE.ShaderMaterial({
    uniforms: { c: { value: new THREE.Color().setRGB(1.0, 0.55, 0.18) }, uSceneDepth: g.sceneDepth, uDepthNF: g.depthParams },
    vertexShader: FX_VERT,
    fragmentShader: SOFT + `uniform vec3 c; varying vec2 vUv; varying float vDepth;
      void main() { vec2 d = vUv - 0.5; float a = 0.65 * smoothstep(0.5, 0.2, length(d)) * vfxSoft(vDepth, 0.6); gl_FragColor = vec4(c, a); }`,
    transparent: true, depthWrite: false, side: THREE.DoubleSide,
  });
  const xs = [-1.5, 0.0, 1.3];
  for (let i = 0; i < 3; i++) { const q = new THREE.Mesh(new THREE.PlaneGeometry(1.8, 1.8), mat); q.position.set(xs[i], 0.55, 1.0 - i * 0.4); q.layers.set(2); scene.add(q); }
  onFrame(() => composer.render(), true);
};
