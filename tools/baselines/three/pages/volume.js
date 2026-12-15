// three.js r186 reference for sketches/three_volume.cs (tools/check_three.cs): Data3DTexture (RGBA bytes, linear, repeat
// wraps incl. wrapR) and a WebGL3DRenderTarget filled slice by slice (setRenderTarget(rt, z) + FullScreenQuad, as MALLEUS's
// sky/noise.ts), both sampled by a ShaderMaterial through `uniform sampler3D` (precision highp sampler3D; texture and
// textureLod), plus a bare `new THREE.Camera()` full-screen pass into a target (trees/impostor.ts).
export default async ({ THREE, renderer, scene, camera, onFrame }) => {
  const { FullScreenQuad } = await import('three/addons/postprocessing/Pass.js');
  const N = 8, data = new Uint8Array(N * N * N * 4);
  for (let z = 0; z < N; z++) for (let y = 0; y < N; y++) for (let x = 0; x < N; x++) {
    const o = ((z * N + y) * N + x) * 4;
    data[o] = x * 32; data[o + 1] = y * 32; data[o + 2] = z * 32; data[o + 3] = 255;
  }
  const vol = new THREE.Data3DTexture(data, N, N, N);
  vol.format = THREE.RGBAFormat; vol.type = THREE.UnsignedByteType; vol.minFilter = vol.magFilter = THREE.LinearFilter;
  vol.wrapS = vol.wrapT = vol.wrapR = THREE.RepeatWrapping; vol.unpackAlignment = 1; vol.needsUpdate = true;
  const rt = new THREE.WebGL3DRenderTarget(16, 16, 16, { format: THREE.RGBAFormat, type: THREE.UnsignedByteType, depthBuffer: false });
  rt.texture.wrapS = rt.texture.wrapT = rt.texture.wrapR = THREE.RepeatWrapping; rt.texture.minFilter = rt.texture.magFilter = THREE.LinearFilter;
  const fill = new FullScreenQuad(new THREE.ShaderMaterial({
    uniforms: { uZ: { value: 0 } }, depthTest: false, depthWrite: false,
    vertexShader: 'varying vec2 vUv; void main() { vUv = uv; gl_Position = vec4(position.xy, 0.0, 1.0); }',
    fragmentShader: 'uniform float uZ; varying vec2 vUv; void main() { float r = length(vec3(vUv, uZ) - 0.5); gl_FragColor = vec4(step(r, 0.42), fract(vUv.x * 3.0), uZ, 1.0); }',
  }));
  // a bare Camera (identity projection) full-screen pass into a 2D target
  const rt2 = new THREE.WebGLRenderTarget(32, 32, { depthBuffer: false });
  const q2 = new THREE.Mesh(new THREE.PlaneGeometry(2, 2), new THREE.ShaderMaterial({
    depthTest: false, depthWrite: false,
    vertexShader: 'varying vec2 vUv; void main() { vUv = uv; gl_Position = vec4(position.xy, 0.0, 1.0); }',
    fragmentShader: 'varying vec2 vUv; void main() { gl_FragColor = vec4(vUv, 0.5, 1.0); }',
  })); q2.frustumCulled = false;
  const sc2 = new THREE.Scene(); sc2.add(q2);
  let filled = false;
  const mat = new THREE.ShaderMaterial({
    uniforms: { uVol: { value: vol }, uRT: { value: rt.texture }, uFlat: { value: rt2.texture }, uW: { value: 0.3 } },
    vertexShader: 'varying vec2 vUv; void main() { vUv = uv; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }',
    fragmentShader: `precision highp sampler3D;
uniform sampler3D uVol, uRT;
uniform sampler2D uFlat;
uniform float uW;
varying vec2 vUv;
void main() {
  vec2 p = vUv * 2.0;
  vec4 c;
  if (vUv.x < 0.5 && vUv.y < 0.5) c = texture(uVol, vec3(p * 1.5, uW));
  else if (vUv.y < 0.5) c = textureLod(uVol, vec3(p.x - 1.0, p.y, fract(vUv.x * 4.0)), 0.0);
  else if (vUv.x < 0.5) c = texture(uRT, vec3(p.x, p.y - 1.0, uW + 0.17));
  else if (vUv.x < 0.75) c = textureLod(uRT, vec3(p.x * 2.0, p.y - 1.0, fract(vUv.y * 3.0)), 0.0);
  else c = texture(uFlat, p - vec2(1.5, 1.0));
  gl_FragColor = vec4(c.rgb, 1.0);
}`,
  });
  const plane = new THREE.Mesh(new THREE.PlaneGeometry(4, 4), mat);
  scene.add(plane);
  camera.position.set(0, 0, 5); camera.lookAt(0, 0, 0);
  onFrame(() => {
    if (!filled) {
      for (let z = 0; z < 16; z++) { fill.material.uniforms.uZ.value = (z + 0.5) / 16; renderer.setRenderTarget(rt, z); fill.render(renderer); }
      renderer.setRenderTarget(rt2); renderer.render(sc2, new THREE.Camera());
      renderer.setRenderTarget(null); filled = true;
    }
  });
};
