using System.Numerics;
using BdvEngine;

namespace My3DGameApp;

/// <summary>
/// Migrated onto the unified engine (Q2 clean-cut): no more Game3D / Engine3D / hand-pumped Scene /
/// Render override. Objects are authored through the fluent World.Add(...) API; the engine owns the
/// loop and renders the scene. Same parent → child → grandchild hierarchy with Phong lighting.
/// </summary>
public sealed class My3DGame : Game
{
    private ObjectHandle _cube = null!;
    private SimObject _child = null!;
    private SimObject _grand = null!;
    private double _elapsed;
    private int _frame;

    public override void Init()
    {
        MaterialManager.Register(new Material("crate", "textures/block.png", Color.White));
        MaterialManager.Register(new Material("white", "textures/block.png", new Color(200, 200, 220, 255)));

        Camera.Perspective(fovDegrees: 45f);   // perspective is a mode on the one Camera now

        // Cube → child → grandchild. Top-level via the fluent API; nested nodes via AddChild.
        _cube = World.Add(Primitives.Cube()).At(0, 0.5f, 0).Material("crate");

        _child = new SimObject(2, "child");
        _child.Transform.Position = new Vector3(2, 0, 0);
        _child.Transform.Scale = new Vector3(0.4f);
        _child.AddComponent(new MeshComponent(Mesh.Cube(), "crate"));
        _cube.Object.AddChild(_child);

        _grand = new SimObject(5, "grandchild");
        _grand.Transform.Position = new Vector3(1.5f, 0, 0);
        _grand.Transform.Scale = new Vector3(0.5f);
        _grand.AddComponent(new MeshComponent(Mesh.Sphere(12, 8), "white"));
        _child.AddChild(_grand);

        World.Add(Primitives.Sphere(24, 16)).At(-2, 0.5f, 0).Material("white");
        World.Add(Primitives.Plane(1)).At(0, 0, 0).Scale(10, 1, 10).Material("white");

        var panel = UI.Panel(UIAnchor.TopLeft);
        UI.Heading(panel, "BdvEngine 3D");
        UI.Text(panel, "Parent → child → grandchild hierarchy with Phong lighting");
    }

    public override void Update(double deltaTime)
    {
        _elapsed += deltaTime;

        // Rotate via retained refs (no more per-frame GetObjectByName). The engine rebakes
        // matrices before drawing, so these mutations are not one frame stale.
        _cube.Object.Transform.Rotation = new Vector3(0, (float)(_elapsed * 0.8), 0);
        _child.Transform.Rotation = new Vector3(0, (float)(_elapsed * 3), 0);
        _grand.Transform.Rotation = new Vector3((float)(_elapsed * 2), 0, 0);

        float a = (float)(_elapsed * 0.3);
        Camera.Position = new Vector3(MathF.Cos(a) * 6f, 3f, MathF.Sin(a) * 6f);
        Camera.LookAt(new Vector3(0, 0.5f, 0));

        // Headless verify hook: UNIFIED_SHOT=<path.ppm> captures a frame then exits.
        if (System.Environment.GetEnvironmentVariable("UNIFIED_SHOT") is { } shot)
        {
            _frame++;
            if (_frame == 60) Screenshot.PendingPath = shot;
            else if (_frame == 75) System.Environment.Exit(0);
        }
    }
}
