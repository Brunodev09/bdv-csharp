#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// First-person plumbing self-check: PointerLockControls basis + same-frame camera follow, and the
// MathX helpers that game feel depends on. Prints FPSCONTROLS PASS/FAIL.
//   dotnet run sketches/fps_controls_test.cs -- --shot /tmp/fps.png --frames 30
using BdvEngine;
using System.Numerics;

var look = new PointerLockControls(eye: new Vector3(0, 1.7f, 4f));
var fails = new List<string>();
void Check(bool ok, string what) { if (!ok) fails.Add(what); }
bool Near(float a, float b, float eps = 1e-4f) => MathF.Abs(a - b) <= eps;
bool NearV(Vector3 a, Vector3 b, float eps = 1e-4f) => (a - b).Length() <= eps;

// Basis: orthonormal, yaw 0 looks down -Z, positive yaw turns left, YawOf inverts it.
foreach (float yaw in new[] { 0f, 0.7f, -2.1f, 3.0f })
{
    look.Yaw = yaw; look.Pitch = 0.3f;
    Check(Near(look.Forward.Length(), 1f), $"forward unit at yaw {yaw}");
    Check(Near(Vector3.Dot(look.FlatForward, look.FlatRight), 0f), $"flat basis orthogonal at yaw {yaw}");
    Check(NearV(Vector3.Cross(look.FlatForward, Vector3.UnitY), look.FlatRight), $"right = forward x up at yaw {yaw}");
    Check(Near(MathX.DeltaAngle(MathX.YawOf(look.FlatForward), yaw), 0f), $"YawOf round-trips yaw {yaw}");
}
look.Yaw = 0; look.Pitch = 0;
Check(NearV(look.FlatForward, -Vector3.UnitZ), "yaw 0 looks down -Z");
look.Yaw = MathF.PI / 2;
Check(NearV(look.FlatForward, -Vector3.UnitX), "positive yaw turns left");
look.Yaw = 0;

// MathX: damping is frame-rate independent; angles take the short way.
float a60 = 0, a144 = 0;
for (int i = 0; i < 60; i++) a60 = MathX.Damp(a60, 10f, 5f, 1f / 60f);
for (int i = 0; i < 144; i++) a144 = MathX.Damp(a144, 10f, 5f, 1f / 144f);
Check(Near(a60, a144, 1e-3f), $"Damp 60Hz {a60:F4} vs 144Hz {a144:F4}");
Check(Near(MathX.DeltaAngle(3.0f, -3.0f), MathF.Tau - 6f, 1e-4f), "DeltaAngle wraps across ±π");
Check(Near(MathX.Approach(0f, 1f, 0.3f), 0.3f) && Near(MathX.Approach(0.9f, 1f, 0.3f), 1f), "Approach clamps at target");
Check(Near(MathX.Remap(15f, 10f, 20f, 0f, 100f), 50f) && Near(MathX.Remap(99f, 10f, 20f, 0f, 1f), 1f), "Remap maps and clamps");

int frame = 0;
Vector3 setLastFrame = Vector3.Zero;
bool followChecked = false, followOk = true;

Sketch.Run(title: "fps controls", setup: w =>
{
    w.Camera.Perspective(fovDegrees: 70);
    w.Camera.AddControls(look);
    look.ClickToLock = false;   // headless: never grab the cursor
    w.Environment.Sky = new Vector3(0.08f, 0.09f, 0.12f);
    w.Environment.Ambient = new Vector3(0.25f);
    var floor = Materials.New("fps_floor", new Color(90, 90, 100)).WithPbr(0, 0.9f);
    w.Add(Primitives.Plane(30).Mesh, floor);
    for (int i = 0; i < 8; i++)
        w.Add(Primitives.Cube().Mesh, Materials.New($"fps_pillar{i}", Color.FromFloats(0.4f + i * 0.07f, 0.5f, 0.7f - i * 0.05f)).WithPbr(0, 0.6f))
            .At(i % 2 == 0 ? -2f : 2f, 1.5f, -2f - i * 2.5f).Scale(0.6f, 3f, 0.6f);
    w.AddPointLight(new Vector3(0, 2.8f, -4f), new Color(255, 220, 180), 20f, 14f, LightFalloff.Physical);
    w.AddPointLight(new Vector3(0, 2.8f, -12f), new Color(180, 200, 255), 20f, 14f, LightFalloff.Physical);
},
update: (w, dt) =>
{
    frame++;
    look.Yaw = 0.15f * MathF.Sin(frame * 0.05f);
    look.MoveForward(0.05f);               // walk down the corridor
    setLastFrame = look.Position;
    if (frame == 25)
    {
        Check(followChecked && followOk, "camera follows the eye in the same frame");
        Check(look.Position.Z < 4f - 1f, "MoveForward walks along -Z");
        Console.WriteLine(fails.Count == 0 ? "FPSCONTROLS PASS — look basis, same-frame follow, MathX"
                                           : "FPSCONTROLS FAIL: " + string.Join("; ", fails));
    }
},
draw: w =>
{
    // At render time the camera must already sit at the eye this frame's update set — controls
    // run after the update. (Run before it, the frame would show the previous eye.)
    if (frame >= 2)
    {
        followChecked = true;
        if (!NearV(w.Camera.Position, setLastFrame, 1e-5f)) followOk = false;
    }
});
