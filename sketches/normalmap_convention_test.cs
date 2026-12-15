#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Normal-map convention check (glTF / OpenGL: green points UP the image). A glTF-style quad
// (v = 0 at its top edge) lit from above must get BRIGHTER with a green-up map and DARKER with a
// green-down one. Measured offscreen with Snapshot, so it needs no window reading.
//   dotnet run sketches/normalmap_convention_test.cs -- --shot /tmp/nmc.png --frames 3
using BdvEngine;
using System.Numerics;

Sketch.Run(title: "normal map convention", setup: w =>
{
    var q = new float[] {
        -0.5f,  0.5f, 0, 0,0,1, 0,0,   0.5f,  0.5f, 0, 0,0,1, 1,0,
         0.5f, -0.5f, 0, 0,0,1, 1,1,  -0.5f, -0.5f, 0, 0,0,1, 0,1 };
    var mesh = new Mesh(q, new ushort[] { 0, 3, 2, 0, 2, 1 });

    Texture Map(string name, byte g)
    {
        var px = new byte[4 * 4 * 4];
        for (int i = 0; i < 16; i++) { px[i * 4] = 128; px[i * 4 + 1] = g; px[i * 4 + 2] = 160; px[i * 4 + 3] = 255; }
        return Texture.Create(name, 4, 4, px, TextureOptions.Data);
    }

    var cam = new Camera();
    cam.Perspective(30f);
    cam.Position = new Vector3(0, 0, 2.2f);
    cam.Target = Vector3.Zero;
    var env = new WorldEnvironment { Ambient = Vector3.Zero, Sky = Vector3.Zero };
    env.Shadows.Enabled = false;
    env.Sun = new DirectionalLight(Vector3.Normalize(new Vector3(0, -1, -1)), new Vector3(1.2f));

    float Brightness(Texture? map)
    {
        var scene = new Scene();
        var o = new SimObject(w.NextId(), "quad");
        var mat = Materials.New(color: new Color(200, 200, 200)).WithPbr(0, 0.8f);
        if (map != null) mat.WithMaps(normal: map);
        o.AddComponent(new MeshComponent(mesh, mat));
        scene.AddObject(o);
        var img = Snapshot.Render(scene, cam, env, 32, 32, transparentBackground: false, supersample: 1);
        float sum = 0; int n = 0;
        for (int y = 12; y < 20; y++) for (int x = 12; x < 20; x++) { int i = (y * 32 + x) * 4; sum += img[i] + img[i + 1] + img[i + 2]; n += 3; }
        return sum / n;
    }

    float flat = Brightness(null), up = Brightness(Map("nmc_up", 230)), down = Brightness(Map("nmc_down", 26));
    bool pass = up > flat * 1.05f && down < flat * 0.6f;
    Console.WriteLine($"NORMALMAP flat={flat:F1} greenUp={up:F1} greenDown={down:F1}");
    Console.WriteLine(pass ? "NORMALMAP PASS — green points up the image (glTF/OpenGL)" : "NORMALMAP FAIL — green channel inverted");
});
