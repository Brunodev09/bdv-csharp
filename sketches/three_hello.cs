#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Port of threejs-ref/pages/hello.js — the smallest BdvEngine.Three sketch.
using BdvEngine.Three;
using static BdvEngine.Three.THREE;

ThreeApp.Run((scene, camera, renderer) =>
{
    renderer.toneMapping = NeutralToneMapping;
    scene.background = new Color(0x202028);
    scene.add(new HemisphereLight(0xffffff, 0x404040, 1.2));
    var sun = new DirectionalLight(0xffffff, 2); sun.position.set(3, 5, 2); scene.add(sun);
    var box = new Mesh(new BoxGeometry(1, 1, 1), new MeshStandardMaterial { color = 0xc95a30, roughness = 0.6 });
    box.position.y = 0.5; box.rotation.set(0.2, 0.6, 0); scene.add(box);
});
