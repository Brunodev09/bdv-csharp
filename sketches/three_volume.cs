#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Data3DTexture + WebGL3DRenderTarget (slice renders) sampled as sampler3D, and a bare Camera full-screen pass (pairs with
// tools/baselines/three/pages/volume.js).
using BdvEngine.Three;
using static BdvEngine.Three.THREE;

ThreeApp.Run(app =>
{
    var (scene, camera, renderer) = (app.scene, app.camera, app.renderer);
    int N = 8; var data = new Uint8Array(N * N * N * 4);
    for (int z = 0; z < N; z++) for (int y = 0; y < N; y++) for (int x = 0; x < N; x++)
    {
        int o = ((z * N + y) * N + x) * 4;
        data[o] = x * 32; data[o + 1] = y * 32; data[o + 2] = z * 32; data[o + 3] = 255;
    }
    var vol = new Data3DTexture(data, N, N, N);
    vol.format = RGBAFormat; vol.type = UnsignedByteType; vol.minFilter = vol.magFilter = LinearFilter;
    vol.wrapS = vol.wrapT = vol.wrapR = RepeatWrapping; vol.unpackAlignment = 1; vol.needsUpdate = true;
    var rt = new WebGL3DRenderTarget(16, 16, 16, new { format = RGBAFormat, type = UnsignedByteType, depthBuffer = false });
    rt.texture.wrapS = rt.texture.wrapT = RepeatWrapping; ((Data3DTexture)rt.texture).wrapR = RepeatWrapping; rt.texture.minFilter = rt.texture.magFilter = LinearFilter;
    var fillMat = new ShaderMaterial(new
    {
        uniforms = new { uZ = new { value = 0.0 } }, depthTest = false, depthWrite = false,
        vertexShader = "varying vec2 vUv; void main() { vUv = uv; gl_Position = vec4(position.xy, 0.0, 1.0); }",
        fragmentShader = "uniform float uZ; varying vec2 vUv; void main() { float r = length(vec3(vUv, uZ) - 0.5); gl_FragColor = vec4(step(r, 0.42), fract(vUv.x * 3.0), uZ, 1.0); }",
    });
    var fill = new FullScreenQuad(fillMat);
    var rt2 = new WebGLRenderTarget(32, 32, new { depthBuffer = false });
    var q2 = new Mesh(new PlaneGeometry(2, 2), new ShaderMaterial(new
    {
        depthTest = false, depthWrite = false,
        vertexShader = "varying vec2 vUv; void main() { vUv = uv; gl_Position = vec4(position.xy, 0.0, 1.0); }",
        fragmentShader = "varying vec2 vUv; void main() { gl_FragColor = vec4(vUv, 0.5, 1.0); }",
    })) { frustumCulled = false };
    var sc2 = new Scene(); sc2.add(q2);
    bool filled = false;
    var mat = new ShaderMaterial(new
    {
        uniforms = new { uVol = new { value = (Texture)vol }, uRT = new { value = rt.texture }, uFlat = new { value = rt2.texture }, uW = new { value = 0.3 } },
        vertexShader = "varying vec2 vUv; void main() { vUv = uv; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }",
        fragmentShader = @"precision highp sampler3D;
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
}",
    });
    scene.add(new Mesh(new PlaneGeometry(4, 4), mat));
    camera.position.set(0, 0, 5); camera.lookAt(0, 0, 0);
    app.onFrame(_ =>
    {
        if (!filled)
        {
            for (int z = 0; z < 16; z++) { fillMat.uniforms.uZ.value = (z + 0.5) / 16; renderer.setRenderTarget(rt, z); fill.render(renderer); }
            renderer.setRenderTarget(rt2); renderer.render(sc2, new Camera());
            renderer.setRenderTarget(null); filled = true;
        }
        renderer.render(scene, camera);
    }, takesOverRendering: true);
});
