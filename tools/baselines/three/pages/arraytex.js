// DataArrayTexture (pairs with sketches/three_arraytex.cs): Netherreign's terrain layers — an sRGB RGBA8 array with
// repeat wrapping + mipmaps sampled as sampler2DArray in a ShaderMaterial, one layer re-uploaded later through
// addLayerUpdate, plus a float DataTexture refreshed with addUpdateRange.
export default async function ({ THREE, scene, camera, renderer, onFrame }) {
  scene.background = new THREE.Color(0x202428);
  camera.position.set(0, 0, 6); camera.lookAt(0, 0, 0);
  const S = 32, L = 4;
  const data = new Uint8Array(S * S * 4 * L);
  const paint = (layer, f) => {
    for (let y = 0; y < S; y++) for (let x = 0; x < S; x++) {
      const o = ((layer * S + y) * S + x) * 4;
      const [r, g, b] = f(x, y);
      data[o] = r; data[o + 1] = g; data[o + 2] = b; data[o + 3] = 255;
    }
  };
  paint(0, (x, y) => ((x >> 2) + (y >> 2)) % 2 ? [200, 60, 40] : [240, 220, 200]);
  paint(1, (x, y) => [x * 8, y * 8, 128]);
  paint(2, (x, y) => [40, 160 + (x % 8) * 10, 60]);
  paint(3, (x, y) => (x + y) % 6 < 3 ? [30, 60, 200] : [220, 220, 255]);
  const tex = new THREE.DataArrayTexture(data, S, S, L);
  tex.format = THREE.RGBAFormat; tex.type = THREE.UnsignedByteType; tex.colorSpace = THREE.SRGBColorSpace;
  tex.wrapS = tex.wrapT = THREE.RepeatWrapping;
  tex.magFilter = THREE.LinearFilter; tex.minFilter = THREE.LinearMipmapLinearFilter; tex.generateMipmaps = true;
  tex.needsUpdate = true;
  const fdata = new Float32Array(4 * 4);
  for (let i = 0; i < 4; i++) fdata.set([1, 1, 1, 1], i * 4);
  const ftex = new THREE.DataTexture(fdata, 4, 1, THREE.RGBAFormat, THREE.FloatType);
  ftex.needsUpdate = true;
  const mat = new THREE.ShaderMaterial({
    uniforms: { tLayers: { value: tex }, tTint: { value: ftex }, uLayer: { value: 0 }, uRep: { value: 1 } },
    vertexShader: `varying vec2 vUv; void main() { vUv = uv; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }`,
    fragmentShader: `precision highp sampler2DArray;
uniform highp sampler2DArray tLayers; uniform sampler2D tTint; uniform float uLayer; uniform float uRep; varying vec2 vUv;
void main() {
  vec2 uv = vUv * uRep;
  vec3 c = uLayer < 3.5 ? texture(tLayers, vec3(uv, uLayer)).rgb : mix(texture(tLayers, vec3(uv, 0.0)).rgb, texture(tLayers, vec3(uv, 3.0)).rgb, smoothstep(0.3, 0.7, vUv.x));
  c *= texelFetch(tTint, ivec2(int(min(uLayer, 3.0)), 0), 0).rgb;
  gl_FragColor = vec4(c, 1.0);
  #include <colorspace_fragment>
}`,
  });
  const quads = [];
  for (let i = 0; i < 5; i++) {
    const m = mat.clone();
    m.uniforms.tLayers.value = tex; m.uniforms.tTint.value = ftex;
    m.uniforms.uLayer.value = i; m.uniforms.uRep.value = i === 1 ? 3 : 1;
    const q = new THREE.Mesh(new THREE.PlaneGeometry(1.5, 1.5), m);
    q.position.set((i % 3 - 1) * 1.8, i < 3 ? 0.9 : -0.9, 0);
    if (i === 3) q.rotation.x = -1.1;      // minified + anisotropic sampling of a repeated layer
    scene.add(q); quads.push(q);
  }
  let frame = 0;
  onFrame(() => {
    if (++frame !== 3) return;
    paint(2, (x, y) => [250, 200 - y * 4, 30]);
    tex.addLayerUpdate(2); tex.needsUpdate = true;
    fdata.set([1.0, 0.5, 0.5, 1], 1 * 4);
    ftex.addUpdateRange(4, 4); ftex.needsUpdate = true;
  });
}
