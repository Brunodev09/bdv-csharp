#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Full-screen quad interpolation ties (pairs with threejs-ref/pages/three_rt_ties.js). --sx 640 --sy 360 --rt (via a target)
using BdvEngine.Three;
using static BdvEngine.Three.THREE;

ThreeApp.Run(app =>
{
    var renderer = app.renderer;
    string P(string k, string d) => app.@params.TryGetValue(k, out var v) ? v : d;
    double sx = double.Parse(P("sx", "640")), sy = double.Parse(P("sy", "360"));
    var scene = new Scene();
    var cam = new OrthographicCamera(-1, 1, 1, -1, 0, 1);
    var mat = new ShaderMaterial(new
    {
        uniforms = new { uS = new { value = new Vector2(sx, sy) } },
        vertexShader = "varying vec2 vUv; void main() { vUv = uv; gl_Position = vec4(position.xy, 0.0, 1.0); }",
        fragmentShader = "uniform vec2 uS; varying vec2 vUv; void main() { vec2 a = floor(vUv * uS + vec2(1.0)); gl_FragColor = vec4(mod(a, 256.0) / 255.0, 0.0, 1.0); }",
    });
    var geo = new PlaneGeometry(2, 2);
    if (app.@params.ContainsKey("flip"))
    {
        // the same picture from y-mirrored triangles (what a y-flipping backend rasterizes)
        var pos = geo.getAttribute("position")!; var uv = geo.getAttribute("uv")!;
        for (int i = 0; i < pos.count; i++) { pos.setY(i, -pos.getY(i)); uv.setY(i, 1 - uv.getY(i)); }
        mat.side = DoubleSide;
    }
    var q = new Mesh(geo, mat); q.frustumCulled = false; scene.add(q);
    if (P("rt", "0") == "1")
    {
        // the same pattern rendered into a target, then copied 1:1 to the screen with texelFetch (no ties in the copy)
        var rt = new WebGLRenderTarget(window.innerWidth, window.innerHeight, new { minFilter = NearestFilter, magFilter = NearestFilter });
        var cs = new Scene();
        var copy = new Mesh(new PlaneGeometry(2, 2), new ShaderMaterial(new
        {
            uniforms = new { t = new { value = (Texture)rt.texture } },
            vertexShader = "void main() { gl_Position = vec4(position.xy, 0.0, 1.0); }",
            fragmentShader = "uniform sampler2D t; void main() { gl_FragColor = texelFetch(t, ivec2(gl_FragCoord.xy), 0); }",
            toneMapped = false,
        }));
        copy.frustumCulled = false; cs.add(copy);
        app.onFrame(_ => { renderer.setRenderTarget(rt); renderer.render(scene, cam); renderer.setRenderTarget(null); renderer.render(cs, cam); }, takesOverRendering: true);
        return;
    }
    app.onFrame(_ => renderer.render(scene, cam), takesOverRendering: true);
});
