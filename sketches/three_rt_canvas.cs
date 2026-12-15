#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// A second WebGLRenderer with its own canvas (pairs with threejs-ref/pages/three_rt_canvas.js), Delvehold's icons/thumbs.ts
// pattern: new WebGLRenderer(new { canvas, alpha = true, preserveDrawingBuffer = true }) on a 48×48 Canvas2D,
// NeutralToneMapping + shadows, a colour pass, a depth pass (scene.overrideMaterial writing gl_FragCoord.z, white clear),
// each read back through ctx.drawImage(renderer.domElement) + getImageData, a CPU post (hard alpha + depth-step darkening)
// put into an output canvas; everything blitted ×4 (no smoothing) into a 2D canvas shown through a CanvasTexture.
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;
using HTMLCanvasElement = BdvEngine.Canvas2D;

ThreeApp.Run(app =>
{
    var renderer = app.renderer;
    int W = (int)window.innerWidth, H = (int)window.innerHeight, N = 48;
    var canvas = new HTMLCanvasElement(N, N);
    var r = new WebGLRenderer(new { canvas, alpha = true, antialias = false, preserveDrawingBuffer = true });
    r.setPixelRatio(1); r.setSize(N, N, false); r.setClearColor(0x000000, 0);
    r.toneMapping = NeutralToneMapping; r.outputColorSpace = SRGBColorSpace;
    r.shadowMap.enabled = true; r.shadowMap.type = PCFShadowMap;
    var scene = new Scene();
    scene.add(new HemisphereLight(0xe2e4f0, 0x5e5446, 1.3));
    var sun = new DirectionalLight(0xfff0dc, 1.9); sun.position.set(-2, 5, 3); sun.castShadow = true;
    sun.shadow.camera.left = -2; sun.shadow.camera.right = 2; sun.shadow.camera.top = 2; sun.shadow.camera.bottom = -2; sun.shadow.mapSize.set(512, 512);
    scene.add(sun);
    var holder = new Group(); scene.add(holder);
    var cam = new OrthographicCamera(-1.2, 1.2, 1.2 * Math.SQRT1_2, -1.2 * Math.SQRT1_2, 0.1, 60);
    cam.position.set(0, 0.5 + 30 * Math.SQRT1_2, 30 * Math.SQRT1_2); cam.lookAt(0, 0.5, 0); cam.updateMatrixWorld();
    var depthMat = new ShaderMaterial(new
    {
        vertexShader = "void main() { gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }",
        fragmentShader = "void main() { float d = gl_FragCoord.z; float hi = floor(d * 255.0) / 255.0; gl_FragColor = vec4(hi, fract(d * 255.0), 0.0, 1.0); }",
    });
    var c2 = new HTMLCanvasElement(N, N);
    var ctx = c2.getContext("2d", new { willReadFrequently = true });
    var models = new List<Func<Object3D>>
    {
        () => { var g = new Group(); var b = new Mesh(new BoxGeometry(1, 0.8, 0.8), new MeshStandardMaterial { color = 0x8a5a30, roughness = 1 }); b.position.y = 0.4; g.add(b);
            var lid = new Mesh(new BoxGeometry(1.1, 0.15, 0.9), new MeshStandardMaterial { color = 0x6a4020, roughness = 1 }); lid.position.y = 0.87; g.add(lid); return g; },
        () => { var g = new Group(); var p = new Mesh(new CylinderGeometry(0.08, 0.1, 1.3, 8), new MeshStandardMaterial { color = 0x4a3020, roughness = 1 }); p.position.y = 0.65; g.add(p);
            var f = new Mesh(new SphereGeometry(0.2, 12, 8), new MeshStandardMaterial { color = 0x000000, emissive = 0xffa040, emissiveIntensity = 2 }); f.position.y = 1.4; g.add(f); return g; },
        () => { var g = new Group(); var s = new Mesh(new ConeGeometry(0.6, 1.6, 7), new MeshStandardMaterial { color = 0x2f5a30, roughness = 1 }); s.position.y = 0.9; g.add(s);
            var t = new Mesh(new CylinderGeometry(0.1, 0.12, 0.3, 6), new MeshStandardMaterial { color = 0x5a3a20, roughness = 1 }); t.position.y = 0.15; g.add(t); return g; },
    };
    var big = new HTMLCanvasElement(W, H);
    var bctx = big.getContext("2d");
    bctx.fillStyle = "#26242b"; bctx.fillRect(0, 0, W, H);
    bctx.imageSmoothingEnabled = false;
    for (int i = 0; i < models.Count; i++)
    {
        holder.clear();
        var obj = models[i](); holder.add(obj);
        obj.traverse(o => { if (o is Mesh) { o.castShadow = true; o.receiveShadow = true; } });
        r.setRenderTarget(null); r.clear(); r.render(scene, cam);
        ctx.clearRect(0, 0, N, N); ctx.drawImage(r.domElement, 0, 0);
        var col = ctx.getImageData(0, 0, N, N).data;
        bctx.drawImage(r.domElement, 0, 0, N, N, 20 + i * 260, 20, N * 4, N * 4);   // the raw renderer canvas
        scene.overrideMaterial = depthMat;
        bool sm = r.shadowMap.enabled; r.shadowMap.enabled = false;
        r.setClearColor(0xffffff, 1); r.clear(); r.render(scene, cam);
        r.setClearColor(0x000000, 0); r.shadowMap.enabled = sm; scene.overrideMaterial = null;
        ctx.clearRect(0, 0, N, N); ctx.drawImage(r.domElement, 0, 0);
        var dep = ctx.getImageData(0, 0, N, N).data;
        var @out = ctx.createImageData(N, N);
        for (int p = 0; p < N * N; p++)
        {
            int k = p * 4; if (col[k + 3] < 128) continue;
            double d = dep[k] / 255 + dep[k + 1] / 255 / 255;
            double right = p % N < N - 1 ? dep[k + 4] / 255 + dep[k + 5] / 255 / 255 : d;
            double e = right - d > 0.002 ? 0.5 : 1;
            @out.data[k] = col[k] * e; @out.data[k + 1] = col[k + 1] * e; @out.data[k + 2] = col[k + 2] * e; @out.data[k + 3] = 255;
        }
        ctx.putImageData(@out, 0, 0);
        bctx.drawImage(c2, 0, 0, N, N, 20 + i * 260, 230, N * 4, N * 4);   // post-processed
    }
    {
        // the canvas Uint8ClampedArray and three's typed arrays port verbatim in both directions (live views)
        var rgba = new Uint8ClampedArray(2 * 2 * 4); rgba[0] = 300; rgba[3] = 255;
        var probe = ctx.createImageData(2, 2);
        probe.data.set(rgba);                                   // imageData.data.set(uint8ClampedArray)
        probe.data.set(new Uint8Array(16));                     // imageData.data.set(uint8Array)
        var fromImage = new DataTexture(probe.data, 2, 2);      // new DataTexture(imageData.data, w, h)
        var img2 = new BdvEngine.ImageData(rgba, 2, 2);         // new ImageData(uint8ClampedArray, w, h)
        if (fromImage.image is not DataImage || img2.data.Bytes[0] != 255) console.error("typed array bridge broken");
    }
    var tex = new CanvasTexture(big);
    tex.colorSpace = SRGBColorSpace; tex.magFilter = NearestFilter; tex.minFilter = NearestFilter; tex.generateMipmaps = false;
    var qs = new Scene(); var qc = new OrthographicCamera(-1, 1, 1, -1, 0, 1);
    var q = new Mesh(new PlaneGeometry(2, 2), new MeshBasicMaterial { map = tex }); q.frustumCulled = false; qs.add(q);
    app.onFrame(_ => renderer.render(qs, qc), takesOverRendering: true);
});
