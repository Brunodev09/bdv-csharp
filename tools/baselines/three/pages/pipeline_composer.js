// three.js r186 reference for sketches/pipeline_test.cs --mode composer (tools/check_pipeline.cs): an EffectComposer chain
// with custom passes — RenderPass → UnrealBloomPass → ShaderPass (warp) → ShaderPass (chromatic split) → ShaderPass (dread
// vignette / tunnel / red edge) → OutputPass (AgX + sRGB) → FXAA — over flat-coloured geometry (no lighting: the pixels
// depend only on the passes). ?msaa=4 renders the scene multisampled and drops the FXAA, like the sketch.
export const flat = (THREE, c) => new THREE.ShaderMaterial({
  uniforms: { c: { value: c } },
  vertexShader: 'void main() { gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }',
  fragmentShader: 'uniform vec3 c; void main() { gl_FragColor = vec4(c, 1.0); }',
});
export const floorAndBoxes = (THREE, scene) => {
  const floor = new THREE.Mesh(new THREE.PlaneGeometry(20, 20), flat(THREE, new THREE.Color(0x707060)));
  floor.rotation.x = -Math.PI / 2; scene.add(floor);
  const cols = [0xd04030, 0x30a050, 0x3050d0, 0xd0b030];
  for (let i = 0; i < 4; i++) {
    const h = 0.6 + i * 0.3;
    const m = new THREE.Mesh(new THREE.BoxGeometry(0.6, h, 0.6), flat(THREE, new THREE.Color(cols[i])));
    m.position.set(-1.5 + i, h / 2, 1.2 - i * 0.4); scene.add(m);
  }
};
const FS_VERT = 'varying vec2 vUv; void main() { vUv = uv; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }';
export default async ({ THREE, renderer, scene, camera, params, onFrame }) => {
  const { EffectComposer } = await import('three/addons/postprocessing/EffectComposer.js');
  const { RenderPass } = await import('three/addons/postprocessing/RenderPass.js');
  const { UnrealBloomPass } = await import('three/addons/postprocessing/UnrealBloomPass.js');
  const { ShaderPass } = await import('three/addons/postprocessing/ShaderPass.js');
  const { OutputPass } = await import('three/addons/postprocessing/OutputPass.js');
  const { FXAAShader } = await import('three/addons/shaders/FXAAShader.js');
  const msaa = +(params.get('msaa') || 0);
  renderer.toneMapping = THREE.AgXToneMapping;
  renderer.setClearColor(0x000000, 1);   // (MALLEUS: no scene.background — a Color background clears every render, the overlay passes too)
  floorAndBoxes(THREE, scene);
  const hot = new THREE.Mesh(new THREE.BoxGeometry(1.2, 0.25, 0.25), flat(THREE, new THREE.Color().setRGB(4.0, 2.6, 1.2)));
  hot.position.set(0.6, 1.6, -0.6); scene.add(hot);
  const hot2 = new THREE.Mesh(new THREE.BoxGeometry(0.2, 1.8, 0.2), flat(THREE, new THREE.Color().setRGB(0.6, 1.8, 5.0)));
  hot2.position.set(-1.8, 0.9, -1.2); scene.add(hot2);
  const size = renderer.getDrawingBufferSize(new THREE.Vector2());
  const rt = new THREE.WebGLRenderTarget(size.x, size.y, { type: THREE.HalfFloatType, samples: msaa });
  const composer = new EffectComposer(renderer, rt);
  composer.addPass(new RenderPass(scene, camera));
  composer.addPass(new UnrealBloomPass(new THREE.Vector2(size.x, size.y), 0.8, 0.4, 0.85));
  const aspect = size.x / size.y;
  composer.addPass(new ShaderPass({ uniforms: { tDiffuse: { value: null }, amount: { value: 0.6 }, phase: { value: 1.3 }, aspect: { value: aspect } }, vertexShader: FS_VERT,
    fragmentShader: `uniform sampler2D tDiffuse; uniform float amount, phase, aspect; varying vec2 vUv;
      void main() { vec2 uv = vUv; vec2 c = uv - 0.5; float r = length(c * vec2(aspect, 1.0)) * 0.85;
        uv += c * amount * 0.03 * sin(phase * 1.3 + r * 6.0) * smoothstep(0.2, 0.8, r); gl_FragColor = texture2D(tDiffuse, uv); }` }));
  composer.addPass(new ShaderPass({ uniforms: { tDiffuse: { value: null }, amount: { value: 0.004 } }, vertexShader: FS_VERT,
    fragmentShader: `uniform sampler2D tDiffuse; uniform float amount; varying vec2 vUv;
      void main() { vec2 uv = vUv; vec2 d = (uv - 0.5) * amount * 2.0; vec4 s = texture2D(tDiffuse, uv);
        gl_FragColor = vec4(texture2D(tDiffuse, uv + d).r, s.g, texture2D(tDiffuse, uv - d).b, s.a); }` }));
  composer.addPass(new ShaderPass({ uniforms: { tDiffuse: { value: null }, vignette: { value: 0.55 }, tunnel: { value: 0.25 }, redEdge: { value: 0.3 }, aspect: { value: aspect } }, vertexShader: FS_VERT,
    fragmentShader: `uniform sampler2D tDiffuse; uniform float vignette, tunnel, redEdge, aspect; varying vec2 vUv;
      void main() { vec4 s = texture2D(tDiffuse, vUv); vec3 col = s.rgb; vec2 c = vUv - 0.5; float r = length(c * vec2(aspect, 1.0)) * 0.85;
        float l = dot(col, vec3(0.2126, 0.7152, 0.0722));
        float vig = smoothstep(1.05, 0.2, r * (1.0 + tunnel * 0.9));
        col *= mix(1.0 - vignette, 1.0, vig);
        col *= 1.0 - tunnel * smoothstep(0.25, 0.75, r);
        col = mix(col, vec3(0.30, 0.0, 0.0) * (0.5 + l), redEdge * smoothstep(0.3, 0.95, r));
        gl_FragColor = vec4(col, s.a); }` }));
  composer.addPass(new OutputPass());
  if (msaa === 0) { const fx = new ShaderPass(FXAAShader); fx.uniforms.resolution.value.set(1 / size.x, 1 / size.y); composer.addPass(fx); }
  onFrame(() => composer.render(), true);
};
