#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-physics] The rigid-body gate's scenes, lit and drawn: ragdolls tumbling down a flight of stairs, a box stack,
// a hanging chain swinging, a hinged door pushed by its motor against its limit.
//
//   dotnet run -c Release sketches/dynamics_scene.cs -- --shot out.png --frames 120 --size 1280x720 --fixed-dt 0.016667
using BdvEngine;
using BdvEngine.Dynamics;
using System.Numerics;

var level = new Level();
var world = new DynamicsWorld { Statics = level };
var shown = new List<(BodyId Id, SimObject O)>();

Sketch.Run(setup: w =>
{
    w.Camera.Perspective(fovDegrees: 50);
    w.Camera.AddControls(new OrbitControls(target: new Vector3(0.6f, 1.0f, 2.2f), distance: 7.4f, yaw: -0.95f, pitch: 0.3f));
    w.Environment.Sky = new Vector3(0.42f, 0.5f, 0.62f);
    w.Environment.Ambient = new Vector3(0.30f, 0.30f, 0.34f);
    w.Add(new DirectionalLight(new Vector3(-0.45f, -1f, -0.3f)));
    w.Environment.Shadows.Distance = 30f;
    string ground = Materials.Standard("dyn.ground", new Color(92, 98, 84));
    string stone = Materials.Standard("dyn.stone", new Color(150, 142, 128));
    string flesh = Materials.Standard("dyn.flesh", new Color(196, 150, 120));
    string cloth = Materials.Standard("dyn.cloth", new Color(70, 64, 84));
    string wood = Materials.Standard("dyn.wood", new Color(150, 110, 70));
    string iron = Materials.Standard("dyn.iron", new Color(90, 92, 98));
    w.Add(Primitives.Plane(40)).Material(ground);
    // the stairs (static pieces of the level)
    for (int i = 0; i < 8; i++)
    {
        float h = (8 - i) * 0.3f;
        var c = new Vector3(0, h * 0.5f, i * 0.35f + 0.175f); var half = new Vector3(1.2f, h * 0.5f, 0.175f);
        level.Boxes.Add(StaticShape.Box(c, half, Quaternion.Identity, 100 + i));
        w.Add(Primitives.Cube()).At(c).Scale(half.X * 2, half.Y * 2, half.Z * 2).Material(stone);
    }
    // three ragdolls, one after another off the top step
    var def = Human.Def(); int n = def.Parts.Length;
    var pos = new Vector3[n]; var rot = new Quaternion[n]; var vel = new Vector3[n]; var av = new Vector3[n];
    for (int r = 0; r < 3; r++)
    {
        var at = new Vector3(-0.7f + r * 0.7f, 2.4f + 1.0f + r * 1.3f, 0.15f - r * 0.1f); var face = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.3f - r * 0.4f);
        for (int i = 0; i < n; i++) { pos[i] = at + Vector3.Transform(def.Parts[i].RestPos - new Vector3(0, 0.98f, 0), face); rot[i] = face; vel[i] = new Vector3(0.2f * r, 0, 1.5f + 0.3f * r); }
        var rd = new Ragdoll(world, def, 1, pos, rot, vel, av);
        for (int i = 0; i < n; i++) Show(w, rd.Bodies[i], i is 0 or 1 or 2 ? cloth : flesh);
    }
    // a stack of crates
    for (int i = 0; i < 6; i++) Show(w, world.CreateBody(BodyDesc.Dynamic(ShapeDef.Box(new Vector3(0.25f), 400), new Vector3(-3.2f, 0.25f + i * 0.5f, 1.5f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, i * 0.15f))), wood);
    // a chain hanging from a beam, released sideways
    w.Add(Primitives.Cube()).At(3.2f, 4.0f, 1.0f).Scale(0.2f, 0.2f, 1.2f).Material(wood);
    BodyId prev = BodyId.None;
    for (int i = 0; i < 12; i++)
    {
        var b = world.CreateBody(BodyDesc.Dynamic(ShapeDef.CapsuleBetween(Vector3.Zero, new Vector3(0.22f, 0, 0), 0.035f, 2000), new Vector3(3.2f + i * 0.22f, 3.9f, 1.0f)));
        world.CreateJoint(JointDesc.Ball(prev, b, prev.IsNone ? new Vector3(3.2f, 3.9f, 1.0f) : new Vector3(0.22f, 0, 0), Vector3.Zero));
        Show(w, b, iron); prev = b;
    }
},
update: (w, dt) =>
{
    world.Step(1 / 60f);
    foreach (var (id, o) in shown)
    {
        ref var b = ref world.Body(id);
        o.Transform.Position = b.Origin + Vector3.Transform(b.Shape.LocalPos, b.Rotation);
        o.Transform.Orientation = b.Rotation * b.Shape.LocalRot;
    }
});

void Show(World w, BodyId id, string mat)
{
    ref var b = ref world.Body(id); var s = b.Shape;
    var h = s.Kind switch
    {
        ShapeKind.Sphere => w.Add(Primitives.Sphere()).Scale(s.Radius * 2),
        ShapeKind.Capsule => w.Add(Primitives.Capsule(s.Radius, s.HalfHeight * 2)),
        _ => w.Add(Primitives.Cube()).Scale(s.HalfExtents.X * 2, s.HalfExtents.Y * 2, s.HalfExtents.Z * 2),
    };
    h.Material(mat); h.Object.Transform.UseOrientation = true;
    shown.Add((id, h.Object));
}

sealed class Level : IStaticWorld
{
    public readonly List<StaticShape> Boxes = new();
    public void Query(Vector3 min, Vector3 max, StaticSink sink)
    {
        foreach (var b in Boxes)
        {
            float r = b.Half.Length();
            if (b.Center.X + r < min.X || b.Center.X - r > max.X || b.Center.Y + r < min.Y || b.Center.Y - r > max.Y || b.Center.Z + r < min.Z || b.Center.Z - r > max.Z) continue;
            sink.Add(b);
        }
    }
    public bool Ground(float x, float z, out float h, out Vector3 n) { h = 0; n = Vector3.UnitY; return true; }
    public float Water(float x, float z) => float.NaN;
}

static class Human
{
    public static RagdollDef Def()
    {
        var parts = new List<RagdollPart>();
        int Add(string name, int parent, Vector3 pivot, ShapeDef sh, float mass, JointKind jk = JointKind.Ball, Quaternion? frame = null, float sy = 0.4f, float sz = 0.4f, float t0 = -0.3f, float t1 = 0.3f, float lo = 0, float hi = 0, Quaternion? cone = null)
        {
            parts.Add(new RagdollPart { Name = name, Parent = parent, RestPos = pivot, Shape = sh, Mass = mass, Joint = jk, JointFrame = frame ?? Quaternion.Identity, ConeOffset = cone ?? Quaternion.Identity, SwingY = sy, SwingZ = sz, TwistMin = t0, TwistMax = t1, Lower = lo, Upper = hi, Friction = 2 });
            return parts.Count - 1;
        }
        var up = ShapeDef.FromTo(Vector3.UnitX, Vector3.UnitY); var down = ShapeDef.FromTo(Vector3.UnitX, -Vector3.UnitY);
        int hips = Add("hips", -1, new Vector3(0, 0.98f, 0), Cap(new(-0.09f, 0, 0), new(0.09f, 0, 0), 0.12f), 11);
        int spine = Add("spine", hips, new Vector3(0, 1.08f, 0), Cap(new(-0.08f, 0.1f, 0), new(0.08f, 0.1f, 0), 0.115f), 9, frame: up, sy: 0.35f, sz: 0.3f, t0: -0.25f, t1: 0.25f);
        int chest = Add("chest", spine, new Vector3(0, 1.30f, 0), Cap(new(-0.1f, 0.12f, 0), new(0.1f, 0.12f, 0), 0.13f), 15, frame: up, sy: 0.3f, sz: 0.3f, t0: -0.25f, t1: 0.25f);
        Add("head", chest, new Vector3(0, 1.54f, 0), ShapeDef.Sphere(0.11f) with { LocalPos = new Vector3(0, 0.16f, 0.01f) }, 6, frame: up, sy: 0.6f, sz: 0.5f, t0: -0.8f, t1: 0.8f);
        for (int s = 0; s < 2; s++)
        {
            float x = s == 0 ? 0.19f : -0.19f; string nm = s == 0 ? "_l" : "_r";
            int ua = Add("upperarm" + nm, chest, new Vector3(x, 1.48f, 0), Cap(Vector3.Zero, new(0, -0.27f, 0), 0.05f), 2.5f, frame: down, sy: 1.3f, sz: 1.3f, t0: -1f, t1: 1f, cone: Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (s == 0 ? 1 : -1) * 0.5f));
            Add("forearm" + nm, ua, new Vector3(x, 1.19f, 0), Cap(Vector3.Zero, new(0, -0.3f, 0.02f), 0.045f), 2.0f, JointKind.Hinge, Quaternion.Identity, lo: -2.5f, hi: 0);
            int th = Add("thigh" + nm, hips, new Vector3(x * 0.53f, 0.92f, 0), Cap(Vector3.Zero, new(0, -0.42f, 0), 0.075f), 9, frame: down, sy: 1.0f, sz: 0.6f, t0: -0.4f, t1: 0.4f, cone: Quaternion.CreateFromAxisAngle(Vector3.UnitX, -0.6f));
            int sh = Add("shin" + nm, th, new Vector3(x * 0.53f, 0.48f, 0), Cap(Vector3.Zero, new(0, -0.41f, 0), 0.055f), 4, JointKind.Hinge, Quaternion.Identity, lo: 0, hi: 2.5f);
            Add("foot" + nm, sh, new Vector3(x * 0.53f, 0.05f, 0), ShapeDef.Box(new Vector3(0.045f, 0.035f, 0.12f)) with { LocalPos = new Vector3(0, -0.01f, 0.06f) }, 1.2f, frame: down, sy: 0.4f, sz: 0.3f, t0: -0.2f, t1: 0.2f);
        }
        var def = new RagdollDef { Parts = parts.ToArray() };
        void Ignore(string a, string b) { int ia = def.IndexOf(a), ib = def.IndexOf(b); def.Parts[ia].Ignore |= 1u << ib; def.Parts[ib].Ignore |= 1u << ia; }
        Ignore("spine", "upperarm_l"); Ignore("spine", "upperarm_r"); Ignore("thigh_l", "thigh_r"); Ignore("spine", "thigh_l"); Ignore("spine", "thigh_r");
        return def;
    }
    static ShapeDef Cap(Vector3 a, Vector3 b, float r) => ShapeDef.CapsuleBetween(a, b, r, 985);
}
