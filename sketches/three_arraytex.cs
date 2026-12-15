#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// DataArrayTexture parity (pairs with tools/baselines/three/pages/arraytex.js): an sRGB RGBA8 array with repeat + mipmaps
// sampled as sampler2DArray in a ShaderMaterial, a layer re-uploaded later through addLayerUpdate, and a float
// DataTexture refreshed with addUpdateRange.
using BdvEngine.Three;
using static BdvEngine.Three.THREE;

Action? tick = null;
ThreeApp.Run((scene, camera, renderer) =>
{
    scene.background = new Color(0x202428);
    camera.position.set(0, 0, 6); camera.lookAt(0, 0, 0);
    const int S = 32, L = 4;
    var data = new Uint8Array(S * S * 4 * L);
    void Paint(int layer, Func<int, int, (int r, int g, int b)> f)
    {
        for (int y = 0; y < S; y++) for (int x = 0; x < S; x++)
        {
            int o = ((layer * S + y) * S + x) * 4;
            var (r, g, b) = f(x, y);
            data[o] = r; data[o + 1] = g; data[o + 2] = b; data[o + 3] = 255;
        }
    }
    Paint(0, (x, y) => ((x >> 2) + (y >> 2)) % 2 != 0 ? (200, 60, 40) : (240, 220, 200));
    Paint(1, (x, y) => (x * 8, y * 8, 128));
    Paint(2, (x, y) => (40, 160 + (x % 8) * 10, 60));
    Paint(3, (x, y) => (x + y) % 6 < 3 ? (30, 60, 200) : (220, 220, 255));
    var tex = new DataArrayTexture(data, S, S, L);
    tex.format = RGBAFormat; tex.type = UnsignedByteType; tex.colorSpace = SRGBColorSpace;
    tex.wrapS = tex.wrapT = RepeatWrapping;
    tex.magFilter = LinearFilter; tex.minFilter = LinearMipmapLinearFilter; tex.generateMipmaps = true;
    tex.needsUpdate = true;
    var fdata = new Float32Array(4 * 4);
    for (int i = 0; i < 4; i++) fdata.set(new double[] { 1, 1, 1, 1 }, i * 4);
    var ftex = new DataTexture(fdata, 4, 1, RGBAFormat, FloatType);
    ftex.needsUpdate = true;
    var mat = new ShaderMaterial
    {
        uniforms = new { tLayers = new { value = (Texture)tex }, tTint = new { value = (Texture)ftex }, uLayer = new { value = 0.0 }, uRep = new { value = 1.0 } },
        vertexShader = "varying vec2 vUv; void main() { vUv = uv; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }",
        fragmentShader = @"precision highp sampler2DArray;
uniform highp sampler2DArray tLayers; uniform sampler2D tTint; uniform float uLayer; uniform float uRep; varying vec2 vUv;
void main() {
  vec2 uv = vUv * uRep;
  vec3 c = uLayer < 3.5 ? texture(tLayers, vec3(uv, uLayer)).rgb : mix(texture(tLayers, vec3(uv, 0.0)).rgb, texture(tLayers, vec3(uv, 3.0)).rgb, smoothstep(0.3, 0.7, vUv.x));
  c *= texelFetch(tTint, ivec2(int(min(uLayer, 3.0)), 0), 0).rgb;
  gl_FragColor = vec4(c, 1.0);
  #include <colorspace_fragment>
}",
    };
    for (int i = 0; i < 5; i++)
    {
        var m = (ShaderMaterial)mat.clone();
        m.uniforms.tLayers.value = tex; m.uniforms.tTint.value = ftex;
        m.uniforms.uLayer.value = (double)i; m.uniforms.uRep.value = i == 1 ? 3.0 : 1.0;
        var q = new Mesh(new PlaneGeometry(1.5, 1.5), m);
        q.position.set((i % 3 - 1) * 1.8, i < 3 ? 0.9 : -0.9, 0);
        if (i == 3) q.rotation.x = -1.1;
        scene.add(q);
    }
    int frame = 0;
    tick = () =>
    {
        if (++frame != 3) return;
        Paint(2, (x, y) => (250, 200 - y * 4, 30));
        tex.addLayerUpdate(2); tex.needsUpdate = true;
        fdata.set(new double[] { 1.0, 0.5, 0.5, 1 }, 1 * 4);
        ftex.addUpdateRange(4, 4); ftex.needsUpdate = true;
    };
}, _ => tick?.Invoke());
