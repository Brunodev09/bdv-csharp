// API smoke checks: the JS idioms ported code relies on (dynamic uniforms, JS strings, typed-array semantics, int
// coercions, clone rules, scene-graph helpers, events) behave like JS / three.js.
using System.Runtime.CompilerServices;
using BdvEngine.Three;
using static BdvEngine.Three.THREE;

public static class SmokeTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        void add(string n, Action a) => KitTests.All.Add(("api:" + n, a));
        add("dynamic-uniforms", () =>
        {
            var sm = new ShaderMaterial { uniforms = new { uTime = new { value = 1.0 }, uCol = new { value = new Color(0xff0000) } } };
            sm.uniforms.uTime.value = 2.5;
            sm.uniforms.uExtra = new Uniform(3.0);
            var u = (Uniforms)sm.uniforms;
            Eq(u["uTime"].value, 2.5, "uniforms.uTime.value"); Eq(u.Count, 3, "uniform count");
            var shared = new Uniforms { ["a"] = new Uniform(1.0) };
            var target = new Uniforms(); target.assign(shared); shared["a"].value = 9.0;
            Eq(target["a"].value, 9.0, "Object.assign shares the uniform objects");
        });
        add("js-strings", () =>
        {
            Eq("a b a".replace("a", "x"), "x b a", "replace = first occurrence");
            Eq("#include <x>".replace("#include <x>", "$&\nfoo;"), "#include <x>\nfoo;", "$& = match");
            Eq("a b a".replaceAll("a", "x"), "x b x", "replaceAll");
            Eq("abcdef".slice(-3), "def", "slice(-3)"); Eq("abcdef".substring(4, 1), "bcd", "substring swaps");
            Eq("7".padStart(3, "0"), "007", "padStart"); Eq("a,b".split(",").Count, 2, "split");
        });
        add("typed-arrays", () =>
        {
            var u8 = new Uint8Array(2); u8[0] = 300; u8[1] = -1; Eq(u8[0], 44.0, "Uint8 wraps"); Eq(u8[1], 255.0, "Uint8 wraps negative");
            var c8 = new Uint8ClampedArray(1); c8[0] = 300; Eq(c8[0], 255.0, "clamped");
            var f = new Float32Array(4); f[1] = 0.1; Eq(f[1], (double)0.1f, "float32 rounding");
            var view = f.subarray(1, 3); view[0] = 7; Eq(f[1], 7.0, "subarray is a live view"); Eq(view.length, 2, "subarray length");
            Eq(JsMath.toInt32(4294967301.0), 5, "x | 0 wraps"); Eq(JsMath.ushr(-1, 0), 4294967295.0, "x >>> 0");
            Eq(JsMath.imul(0x7fffffff, 3), 2147483645, "imul");
        });
        add("clone-rules", () =>
        {
            var m = new MeshStandardMaterial { color = 0x123456 };
            m.onBeforeCompile = (s, r) => { };
            var c = (MeshStandardMaterial)m.clone();
            Eq(c.onBeforeCompile == null, true, "clone drops instance onBeforeCompile (three: new Ctor().copy())");
            Eq(c.color.getHex(), 0x123456, "clone copies colour"); c.color.set(0); Eq(m.color.getHex(), 0x123456, "colour not shared");
            var box = new BoxGeometry(1, 1, 1, 2, 2, 2);
            Eq(box.groups.Count, 6, "box groups"); Eq(box.clone() is BoxGeometry, true, "geometry clone keeps type");
        });
        add("batched-mesh", () =>
        {
            // reference: three r186 in node (same sequence)
            var bm = new BatchedMesh(4, 100, 300, new MeshBasicMaterial());
            Eq(bm.maxInstanceCount, 4, "maxInstanceCount"); Eq(bm.unusedVertexCount, 100, "unusedVertexCount"); Eq(bm.unusedIndexCount, 300, "unusedIndexCount");
            int gA = bm.addGeometry(new BoxGeometry(1, 1, 1)), gB = bm.addGeometry(new SphereGeometry(0.5, 8, 6), 70, 250);
            Eq(gA, 0, "geometry id"); Eq(gB, 1, "geometry id 2"); Eq(bm.unusedVertexCount, 6, "unused vertices"); Eq(bm.unusedIndexCount, 14, "unused indices");
            var r = (BatchedMesh.GeometryRange)bm.getGeometryRangeAt(gB);
            Eq($"{r.vertexStart},{r.vertexCount},{r.reservedVertexCount},{r.indexStart},{r.indexCount},{r.reservedIndexCount},{r.start},{r.count}", "24,63,70,36,240,250,36,240", "getGeometryRangeAt");
            int i0 = bm.addInstance(gA), i1 = bm.addInstance(gB), i2 = bm.addInstance(gA);
            Eq($"{i0},{i1},{i2},{bm.instanceCount}", "0,1,2,3", "instance ids");
            bm.deleteInstance(i1);
            int i3 = bm.addInstance(gB);
            Eq($"{i3},{bm.instanceCount}", "1,3", "freed id reused");
            bm.setMatrixAt(i2, new Matrix4().makeTranslation(5, 0, 0));
            bm.setGeometryIdAt(i0, gB);
            Eq($"{bm.getGeometryIdAt(i0)},{bm.getGeometryIdAt(i2)},{bm.getVisibleAt(i2)}", "1,0,True", "geometry ids / visibility");
            bm.setVisibleAt(i2, false);
            var c = new Color(); bm.getColorAt(i0, c); Eq(c.getHex(), 0xffffff, "default colour");
            bm.setColorAt(i0, new Color(1, 0, 0)); bm.getColorAt(i0, c); Eq(c.getHex(), 0xff0000, "setColorAt");
            string err = ""; try { bm.addGeometry(new BoxGeometry(1, 1, 1, 40, 40, 40)); } catch (Exception e) { err = e.Message; }
            Eq(err, "THREE.BatchedMesh: Reserved space request exceeds the maximum buffer size.", "full buffers throw");
            bm.setGeometrySize(5000, 20000);
            Eq($"{bm.unusedVertexCount},{bm.unusedIndexCount}", "4906,19714", "setGeometrySize");
            bm.setInstanceCount(8); Eq(bm.maxInstanceCount, 8, "setInstanceCount");
            bm.computeBoundingBox();
            Eq($"{bm.boundingBox!.min.x},{bm.boundingBox.max.x}", "-0.5,5.5", "computeBoundingBox counts hidden instances");
            bm.setVisibleAt(i2, true);
            bm.updateMatrixWorld();
            var hits = new Raycaster(new Vector3(5, 0, 10), new Vector3(0, 0, -1)).intersectObject(bm);
            Eq(string.Join(" ", hits.Select(h => $"{h.batchId}:{h.distance}:{h.faceIndex}")), "2:9.5:8 2:9.5:9", "raycast batchId");
            bm.deleteGeometry(gB); Eq(bm.instanceCount, 1, "deleteGeometry deletes its instances");
        });
        add("option-bags", () =>
        {
            // tsnet object literals arrive as JsObject (IJsObject): materials, render targets, uniforms, defines
            var m = new MeshStandardMaterial(BdvEngine.Js.JsObject.Of("color", (double)0x336699, "roughness", 0.25, "transparent", true));
            Eq(m.color.getHex(), 0x336699, "JsObject colour"); Eq(m.roughness, 0.25, "JsObject number"); Eq(m.transparent, true, "JsObject bool");
            var rt = new WebGLRenderTarget(8, 8, BdvEngine.Js.JsObject.Of("type", (double)HalfFloatType, "depthBuffer", false));
            Eq(rt.texture.type, HalfFloatType, "render target type"); Eq(rt.depthBuffer, false, "render target depthBuffer");
            var sm = new ShaderMaterial(BdvEngine.Js.JsObject.Of("uniforms", BdvEngine.Js.JsObject.Of("uT", BdvEngine.Js.JsObject.Of("value", 2.0)),
                "defines", BdvEngine.Js.JsObject.Of("N", 3.0)));
            Eq(((Uniforms)sm.uniforms)["uT"].value, 2.0, "uniform { value }"); Eq(sm.defines!["N"], 3.0, "defines bag");
            Eq(UniformsUtils.clone(UniformsLib.fog)["fogFar"].value, 2000.0, "UniformsLib.fog");
            Eq(ShaderChunk.fog_fragment.Contains("fogFactor"), true, "ShaderChunk property"); Eq(ShaderChunk["common"].Length > 100, true, "ShaderChunk index");
            var t = new DataTexture(new Float32Array(16), 4, 1, RGBAFormat, FloatType); t.addUpdateRange(4, 4); Eq(t.updateRanges.Count, 1, "Texture.addUpdateRange");
            Eq(new MeshBasicMaterial().isMeshBasicMaterial && new MeshLambertMaterial().isMeshLambertMaterial, true, "isMeshBasicMaterial flags");
        });
        add("scene-graph", () =>
        {
            var scene = new Scene(); var g = new Group { name = "g" }; var m = new Mesh(new BoxGeometry()) { name = "box" };
            g.add(m); scene.add(g);
            int n = 0; scene.traverse(_ => n++); Eq(n, 3, "traverse");
            Eq(scene.getObjectByName("box") == m, true, "getObjectByName");
            m.userData.hp = 10; Eq((int)m.userData.hp, 10, "dynamic userData");
            g.remove(m); Eq(m.parent == null, true, "remove clears parent");
            Eq(MathUtils.generateUUID().Length, 36, "uuid");
        });
        add("events", () =>
        {
            var o = new Object3D(); int hits = 0; Action<Event> h = e => hits++;
            o.addEventListener("ping", h); o.dispatchEvent(new Event("ping")); o.removeEventListener("ping", h); o.dispatchEvent(new Event("ping"));
            Eq(hits, 1, "add/remove listener");
        });
        add("constants", () =>
        {
            Eq(REVISION, "186", "REVISION"); Eq(DoubleSide, 2, "DoubleSide"); Eq(SRGBColorSpace, "srgb", "SRGBColorSpace");
            Eq(new Color(0xff8000).getHexString(), "ff8000", "hex string round trip");
        });
    }

    static void Eq(object? got, object? want, string what)
    {
        bool ok = got is double gd && want is double wd ? gd == wd || Math.Abs(gd - wd) < 1e-12 : Equals(got, want);
        if (!ok) throw new Exception($"{what}: got {got} want {want}");
    }
}
