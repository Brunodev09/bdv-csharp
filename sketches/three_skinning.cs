#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// SkinnedMesh + Skeleton + AnimationMixer parity (pairs with threejs-ref/pages/three_skinning.js). --t 0.7 (pose time); --play animates
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;

ThreeApp.Run(app =>
{
    var (scene, camera, renderer) = (app.scene, app.camera, app.renderer);
    double t = app.@params.TryGetValue("t", out var ts) ? double.Parse(ts, System.Globalization.CultureInfo.InvariantCulture) : 0.7;
    renderer.toneMapping = NeutralToneMapping;
    renderer.shadowMap.enabled = true;
    scene.background = new Color(0x202530);
    camera.position.set(0, 3, 9); camera.lookAt(0, 2, 0);
    scene.add(new HemisphereLight(0xffffff, 0x404040, 1.2));
    var sun = new DirectionalLight(0xffffff, 2); sun.position.set(3, 8, 5); sun.castShadow = true;
    var sc = sun.shadow.camera; sc.left = -6; sc.right = 6; sc.top = 6; sc.bottom = -6; scene.add(sun);
    var floor = new Mesh(new PlaneGeometry(14, 8), new MeshStandardMaterial { color = 0x606870 }); floor.rotation.x = -Math.PI / 2; floor.receiveShadow = true; scene.add(floor);
    SkinnedMesh makeArm(double x, int color)
    {
        double segH = 1; int segs = 4; double h = segH * segs;
        var geo = new CylinderGeometry(0.3, 0.45, h, 12, segs * 3, false);
        var pos = geo.attributes["position"]; var v = new Vector3(); var si = new List<double>(); var sw = new List<double>();
        for (int i = 0; i < pos.count; i++)
        {
            v.fromBufferAttribute(pos, i);
            double y = v.y + h / 2; int idx = (int)Math.floor(y / segH); double w = (y % segH) / segH;
            si.push(Math.min(idx, segs - 1), Math.min(idx + 1, segs - 1), 0, 0); sw.push(1 - w, w, 0, 0);
        }
        geo.setAttribute("skinIndex", new Uint16BufferAttribute(si, 4));
        geo.setAttribute("skinWeight", new Float32BufferAttribute(sw, 4));
        var bones = new List<Bone>(); Bone? prev = null;
        for (int i = 0; i < segs; i++) { var b = new Bone { name = "b" + i }; b.position.y = i == 0 ? -h / 2 : segH; prev?.add(b); bones.push(b); prev = b; }
        var mesh = new SkinnedMesh(geo, new MeshStandardMaterial { color = color, roughness = 0.5 });
        mesh.add(bones[0]); mesh.bind(new Skeleton(bones));
        mesh.position.set(x, h / 2, 0); mesh.castShadow = true; scene.add(mesh);
        return mesh;
    }
    var arms = new[] { makeArm(-2.5, 0xe06040), makeArm(0, 0x40c0e0), makeArm(2.5, 0x90e040) };
    double[] q(Vector3 ax, double ang) => new Quaternion().setFromAxisAngle(ax, ang).toArray();
    Vector3 Z = new(0, 0, 1), X = new(1, 0, 0);
    var clipA = new AnimationClip("bend", 2, new[] { 1, 2, 3 }.Select(i => (KeyframeTrack)new QuaternionKeyframeTrack($"b{i}.quaternion", [0, 1, 2], [.. q(Z, 0), .. q(Z, 0.45), .. q(Z, 0)])).ToList());
    var clipB = new AnimationClip("wave", 2, [
        .. new[] { 1, 2, 3 }.Select(i => (KeyframeTrack)new QuaternionKeyframeTrack($"b{i}.quaternion", [0, 0.5, 1.5, 2], [.. q(X, 0), .. q(X, 0.5), .. q(X, -0.5), .. q(X, 0)])),
        new VectorKeyframeTrack(".scale", [0, 2], [1, 1, 1, 1.2, 0.8, 1.2]),
    ]);
    var mixers = arms.Select(a => new AnimationMixer(a)).ToArray();
    mixers[0].clipAction(clipA).play();
    mixers[1].clipAction(clipB).play();
    var a1 = mixers[2].clipAction(clipA); var a2 = mixers[2].clipAction(clipB); a1.play(); a2.play(); a1.setEffectiveWeight(0.6); a2.setEffectiveWeight(0.4);
    foreach (var m in mixers) m.setTime(t);
    var cube = new Mesh(new BoxGeometry(0.6, 0.6, 0.6), new MeshStandardMaterial { color = 0xffffff }) { name = "cube" }; scene.add(cube);
    var clipC = new AnimationClip("c", 2, [new ColorKeyframeTrack(".material.color", [0, 2], [1, 0, 0, 0, 0, 1]), new VectorKeyframeTrack(".position", [0, 1, 2], [-4, 0.3, 2, 0, 1.5, 2, 4, 0.3, 2], InterpolateSmooth)]);
    var mc = new AnimationMixer(cube); mc.clipAction(clipC).play(); mc.setTime(t);
    bool play = app.@params.ContainsKey("play");
    app.onFrame(dt => { if (play) { foreach (var m in mixers) m.update(dt); mc.update(dt); } renderer.render(scene, camera); }, takesOverRendering: true);
});
