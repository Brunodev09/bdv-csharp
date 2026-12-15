// three.js r186 reference for sketches/pipeline_test.cs --mode ripple (tools/check_pipeline.cs): MALLEUS's "air_ripple"
// (vfx/shapes.ts RIPPLE_FRAG): an FX-layer quad that refracts the resolved world colour (read.texture) around a ring,
// softened against the world depth, premultiplied blending. 4× MSAA HalfFloat composer, AgX output.
import { flat, floorAndBoxes } from './pipeline_composer.js';
import { FX_VERT, SOFT, fxComposer } from './pipeline_soft.js';
export default async ({ THREE, renderer, scene, camera, onFrame }) => {
  renderer.toneMapping = THREE.AgXToneMapping;
  renderer.setClearColor(0x000000, 1);   // (MALLEUS: no scene.background — a Color background clears every render, the overlay passes too)
  floorAndBoxes(THREE, scene);
  for (let i = 0; i < 9; i++) {
    const s = new THREE.Mesh(new THREE.BoxGeometry(0.5, 3, 0.1), flat(THREE, new THREE.Color((i & 1) === 0 ? 0xe8e0d0 : 0x202830)));
    s.position.set(-2 + i * 0.5, 1.5, -2.5); scene.add(s);
  }
  const { composer, g } = await fxComposer(THREE, renderer, scene, camera);
  const mat = new THREE.ShaderMaterial({
    uniforms: { uSceneColor: g.sceneColor, uSceneDepth: g.sceneDepth, uDepthNF: g.depthParams, uStr: { value: 1.0 }, uR: { value: 0.55 }, uW: { value: 0.16 } },
    vertexShader: FX_VERT,
    fragmentShader: SOFT + `uniform sampler2D uSceneColor; uniform float uStr, uR, uW; varying vec2 vUv; varying float vDepth;
      void main() {
        vec2 res = vec2(textureSize(uSceneColor, 0));
        vec2 d = vUv - 0.5; float r = length(d) * 2.0;
        float band = exp(-pow((r - uR) / uW, 2.0)) * smoothstep(1.0, 0.82, r);
        band *= vfxSoft(vDepth, 0.4);
        if (band < 0.01) discard;
        vec2 dir = d / max(length(d), 1e-3);
        float px = uStr * band * clamp(42.0 / max(vDepth, 0.6), 3.0, 30.0);
        vec2 suv = (gl_FragCoord.xy + dir * px) / res;
        gl_FragColor = vec4(texture2D(uSceneColor, suv).rgb * band, band);
      }`,
    transparent: true, depthWrite: false, side: THREE.DoubleSide,
    blending: THREE.CustomBlending, blendEquation: THREE.AddEquation, blendSrc: THREE.OneFactor, blendDst: THREE.OneMinusSrcAlphaFactor,
    blendSrcAlpha: THREE.OneFactor, blendDstAlpha: THREE.OneMinusSrcAlphaFactor,
  });
  const q = new THREE.Mesh(new THREE.PlaneGeometry(2.4, 2.4), mat);
  q.position.set(0.2, 1.1, 1.6); q.lookAt(camera.position); q.layers.set(2); scene.add(q);
  onFrame(() => composer.render(), true);
};
