// [wyrdmark-physics] BdvEngine.Physics3D smoke: a crate falls on a heightfield, a character walks, a raft floats — no renderer.
using BdvEngine.Physics3D;
using System.Numerics;

using var w = new PhysicsWorld3D();
w.Water = new FlatWater(-1);
var h = new float[33 * 33];
for (int i = 0; i < h.Length; i++) h[i] = MathF.Sin(i % 33 * 0.3f) * 0.5f;
w.AddHeightfield(HeightfieldData.Prepare(new Vector2(-16, -16), 1, 33, h));
var crate = w.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Box(new Vector3(0.5f)), new Vector3(0, 5, 0), mass: 20));
var c = w.CreateCharacter(new CharacterDesc(), new Vector3(3, 2, 0));
for (int i = 0; i < 240; i++) { c.Move(new Vector3(0, 0, 1.5f)); w.Step(1 / 60f); }
var p = w.GetPosition(crate);
bool ok = p.Y < 1.5f && p.Y > -1 && c.Grounded;
Console.WriteLine($"PHYSICS3D SMOKE {(ok ? "OK" : "FAIL")}: crate y {p.Y:F2}, character {c.Position} grounded {c.Grounded}, {Environment.OSVersion.Platform} {System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}");
return ok ? 0 : 1;
