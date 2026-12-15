#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// BdvEngine.Dom over a three.js scene (ThreeApp): THREE.document IS the DOM; the UI draws automatically in the HUD pass, the
// page background stays transparent over the 3D view, and clicks on the UI don't reach the game (DOM.wantsPointer).
//   dotnet run sketches/dom_three.cs -- --shot out.png --size 800x450 --nostats
using BdvEngine.Three;
using static BdvEngine.Three.THREE;

ThreeApp.Run(app =>
{
    var (scene, camera, renderer) = (app.scene, app.camera, app.renderer);
    scene.background = new Color(0x304050);
    camera.position.set(0, 1.5, 4); camera.lookAt(0, 0.5, 0);
    scene.add(new HemisphereLight(0xffffff, 0x404030, 1.0));
    var cube = new Mesh(new BoxGeometry(1, 1, 1), new MeshStandardMaterial { color = 0xc88a58 });
    cube.position.y = 0.5; scene.add(cube);
    // the UI: plain DOM through THREE.document
    var style = document.createElement("style");
    style.textContent = """
        body { margin: 0; background: #000 }      /* the canvas background is NOT painted over the 3D scene */
        .hud { position: fixed; left: 12px; top: 12px; padding: 8px 14px; font: 600 16px Georgia; color: #e6dcc8;
               background: linear-gradient(180deg, rgba(26,25,30,.92), rgba(21,20,25,.8)); border-bottom: 2px solid #a06a44 }
        .hud b { color: #e8b830 }
        button { position: fixed; right: 12px; bottom: 12px; font: 15px Georgia; padding: 4px 14px; color: #fff; background: #6e1414; border: 1px solid #c86a4a }
        """;
    document.head.appendChild(style);
    var hud = document.createElement("div"); hud.className = "hud";
    var spins = document.createElement("b"); spins.textContent = "0";
    hud.append("Spins: ", spins);
    var btn = document.createElement("button"); btn.textContent = "Reset";
    int n = 0;
    btn.addEventListener("click", () => { n = 0; cube.rotation.y = 0; });
    document.body.append(hud, btn);
    app.onFrame(dt =>
    {
        cube.rotation.y += dt;
        if (cube.rotation.y > Math.PI * 2 * (n + 1)) { n++; spins.textContent = n.ToString(); }
        renderer.render(scene, camera);
    }, takesOverRendering: true);
});
