#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// WebGLRenderer constructor options / getContext() / readPixels / extra renderers (checked by tools/check_three.cs):
// prints "CTX ok <name>" or "CTX FAIL <name>: <detail>" lines.
using BdvEngine.Three;
using static BdvEngine.Three.THREE;

int frame = 0;
WebGLRenderer? main = null;
Scene? redScene = null; OrthographicCamera? cam = null;
void Check(string name, bool ok, string detail = "") => Console.WriteLine(ok ? $"CTX ok {name}" : $"CTX FAIL {name}: {detail}");

ThreeApp.Run((scene, camera, renderer) =>
{
    main = renderer;
    scene.background = new Color(0x000000);
    scene.add(new Mesh(new BoxGeometry(), new MeshBasicMaterial { color = 0x00ff00 }));
    redScene = new Scene();
    redScene.add(new Mesh(new PlaneGeometry(2, 2), new MeshBasicMaterial { color = 0xff0000 }));
    cam = new OrthographicCamera(-1, 1, 1, -1, 0.1, 10); cam.position.z = 1;
    var attrs = renderer.getContextAttributes();
    Check("harness renderer preserves its drawing buffer", attrs.preserveDrawingBuffer);
}, _ =>
{
    if (++frame != 3) return;
    // a JS-literal option bag (what tsnet emits for `{ alpha: true, preserveDrawingBuffer: true, powerPreference: 'low-power' }`)
    var opts = BdvEngine.Js.JsObject.Of("alpha", true, "preserveDrawingBuffer", true, "powerPreference", "low-power", "antialias", true);
    var portrait = new WebGLRenderer(opts);
    Check("portrait renderer gets its own canvas", WebGLRenderer.Current == main && portrait.domElement is BdvEngine.Dom.HTMLCanvasElement,
          $"Current is main: {WebGLRenderer.Current == main}, domElement {((object)portrait.domElement).GetType().Name}");
    var a = portrait.getContextAttributes();
    Check("context attributes", a.alpha && a.preserveDrawingBuffer && a.powerPreference == "low-power" && a.antialias, $"{a.alpha} {a.preserveDrawingBuffer} {a.powerPreference}");
    portrait.setSize(32, 16);
    Check("setSize sizes the canvas", portrait.domElement.width == 32 && portrait.domElement.height == 16, $"{portrait.domElement.width}x{portrait.domElement.height}");
    portrait.render(redScene!, cam!);
    var gl = portrait.getContext();
    Check("drawingBuffer size", gl.drawingBufferWidth == 32 && gl.drawingBufferHeight == 16, $"{gl.drawingBufferWidth}x{gl.drawingBufferHeight}");
    var buf = new Uint8Array(4 * 4);
    gl.readPixels(15, 7, 2, 2, gl.RGBA, gl.UNSIGNED_BYTE, buf);
    Check("readPixels reads the canvas drawing buffer", buf[0] == 255 && buf[1] == 0 && buf[2] == 0 && buf[3] == 255, $"{buf[0]},{buf[1]},{buf[2]},{buf[3]}");
    // render target: readPixels reads the bound target, rows bottom-up
    var rt = new WebGLRenderTarget(8, 8, BdvEngine.Js.JsObject.Of("type", (double)FloatType));
    portrait.setRenderTarget(rt);
    portrait.setClearColor(new Color(0, 0, 1), 1);
    portrait.clear();
    var f = new Float32Array(4);
    gl.readPixels(0, 0, 1, 1, gl.RGBA, gl.FLOAT, f);
    Check("readPixels reads the current render target", Math.Abs(f[2] - 1) < 1e-6 && f[0] == 0, $"{f[0]},{f[1]},{f[2]},{f[3]}");
    portrait.setRenderTarget(null);
    Check("extensions / parameters", gl.getExtension("EXT_color_buffer_float") != null && gl.getExtension("NOPE") == null
          && (int)gl.getParameter(gl.MAX_TEXTURE_SIZE)! >= 4096 && !gl.isContextLost());
    // canvas renderer from a DOM canvas element
    var el = (BdvEngine.Dom.HTMLCanvasElement)BdvEngine.Dom.DOM.document.createElement("canvas");
    el.width = 16; el.height = 16;
    var cr = new WebGLRenderer(BdvEngine.Js.JsObject.Of("canvas", el, "alpha", true));
    cr.render(redScene!, cam!);
    var px = el.canvas.getImageData(8, 8, 1, 1).data;
    Check("HTMLCanvasElement canvas option", ReferenceEquals(cr.domElement, el) && px[0] == 255 && px[1] == 0, $"{px[0]},{px[1]},{px[2]},{px[3]}");
    Check("renderer.info.programs", main!.info.programs.Count > 0 && main.info.programs[0].cacheKey.Length > 0);
    portrait.dispose(); cr.dispose();
    Console.WriteLine("CTX done");
});
