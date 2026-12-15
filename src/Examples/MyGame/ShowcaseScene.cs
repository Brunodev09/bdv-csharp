using System.Numerics;
using BdvEngine;
using BdvEngine.Gui;

namespace MyGameApp;

/// <summary>
/// The 2D engine showcase: an animated duck you move with the arrow keys, a crate drawn with a custom shader, a
/// parent → child → grandchild rotation hierarchy, shapes, fire and spark particles, and a UI panel (score button,
/// speed slider, shapes checkbox). World (0, 0) is the top-left of a 1600 × 900 view.
/// </summary>
public sealed class ShowcaseScene : GameScene
{
    private bool _drawShapes = true;
    private KeyboardMovementBehavior _move = null!;
    private Material _crateMaterial = null!;
    private SimObject _parent = null!;
    private SimObject _child = null!;
    private SimObject _grandchild = null!;
    private ParticleEmitter _fireEmitter = null!;
    private ParticleEmitter _sparkEmitter = null!;
    private double _elapsed;
    private int _score;
    private int _frame;

    public override void Preload()
    {
        Load.Image("duck", "textures/duck.png");
        Load.Image("block", "textures/block.png");
        var tint = new Color(255, 100, 200, 255);
        _crateMaterial = new Material("crate", "textures/block.png", tint, new TintPulseShader());
        MaterialManager.Register(_crateMaterial);
    }

    public override void Create()
    {
        Cameras.Main.Use2D().CenterOn(800, 450);

        _move = new KeyboardMovementBehavior(new KeyboardMovementBehaviorData { Name = "mover", Speed = 150f });
        int[] waddle = { 0, 1, 2, 1 };
        Add.AnimatedSprite("duck", frameWidth: 17, frameHeight: 12, frameCount: 3, waddle, SpriteLayer.Ground)
            .At(100, 100, 0)
            .Scale(8, 8, 1)
            .WithBehavior(_move);
        AddCrate();

        // three 100 × 100 sprites, each spinning inside its parent; Ground: drawn in the order added
        _parent = Add.Sprite("block", SpriteLayer.Ground, "parentBlock", width: 100, height: 100)
            .At(900, 300, 0)
            .Scale(4, 4, 1);
        _child = Add.Sprite("duck", SpriteLayer.Ground, "childBlock", width: 100, height: 100)
            .AttachTo(_parent)
            .At(40, 0, 0)
            .Scale(0.5f, 0.5f, 1);
        _grandchild = Add.Sprite("block", SpriteLayer.Ground, "grandchildBlock", width: 100, height: 100)
            .AttachTo(_child)
            .At(30, 0, 0)
            .Scale(0.5f, 0.5f, 1);

        BuildUi();
        _fireEmitter = new ParticleEmitter(400, 500, FireParticles());
        _sparkEmitter = new ParticleEmitter(700, 500, SparkParticles());
    }

    public override void Update(float dt)
    {
        _elapsed += dt;
        _crateMaterial.SetUniform("u_time", (float)_elapsed);
        _parent.Transform.Rotation = new Vector3(0, 0, (float)(_elapsed * 1.5));
        _child.Transform.Rotation = new Vector3(0, 0, (float)(-_elapsed * 3));
        _grandchild.Transform.Rotation = new Vector3(0, 0, (float)(_elapsed * 5));
        _fireEmitter.Update(dt);
        _sparkEmitter.Update(dt);
    }

    // the shapes and particles draw over the sprites (the sparks over the green circle)
    public override void Render2D()
    {
        if (_drawShapes)
            DrawShapes();
        _fireEmitter.Render();
        _sparkEmitter.Render();
        if (++_frame == 120)
            Screenshot.PendingPath = "/tmp/mygame.ppm";
    }

    private void AddCrate()
    {
        var crateSprite = new AnimatedSpriteComponent(new AnimatedSpriteComponentData
        {
            Name = "crateSprite",
            MaterialName = "crate",
            FrameWidth = 16,
            FrameHeight = 16,
            FrameCount = 1,
            FrameSequence = new[] { 0 },
        });
        Add.Container("crate").At(500, 80, 0).Scale(8, 8, 1).WithComponent(crateSprite);
    }

    private void BuildUi()
    {
        var font = Ui.Root.Font!;
        var dim = new Color(180, 190, 210, 255);
        var panel = new Panel(16, 16, 280, 240)
            .WithBackground(new Color(18, 22, 32, 230))
            .WithBorder(new Color(95, 115, 160, 255), 2f);
        panel.Add(new Label(14, 10, "BdvEngine").WithScale(0.46f));
        panel.Add(new Label(14, 42, "Arrow keys to move the duck").WithScale(0.28f).WithColor(dim));
        panel.Add(new LiveLabel(14, 72, () => $"Score: {_score}")
            .WithScale(0.32f)
            .WithColor(new Color(255, 240, 180, 255)));
        panel.Add(new Button(14, 100, 110, 28, "+10 Score").WithFont(font, 0.28f).OnClick(() => _score += 10));
        panel.Add(new Label(14, 138, "Speed (px/s)").WithScale(0.26f).WithColor(dim));
        panel.Add(new Slider(14, 158, 244, 14, 60f, 1200f, 150f).OnChange(speed => _move.Speed = speed));
        panel.Add(new Checkbox(14, 188, 240, 18, "Show shapes", true).OnChange(show => _drawShapes = show));
        Ui.Add(panel);
    }

    private static void DrawShapes()
    {
        Draw.Rect(400, 300, 120, 80, Color.Red);
        Draw.RectOutline(400, 300, 120, 80, Color.White);
        Draw.Circle(700, 350, 50, Color.Green);
        Draw.CircleOutline(700, 350, 60, Color.White);
        Draw.Triangle(800, 250, 850, 350, 750, 350, Color.Blue);
        Draw.Line(50, 400, 300, 400, new Color(255, 255, 0, 255));
        Draw.Ray(50, 450, 1, 0.5f, 200, new Color(0, 255, 255, 255));
        Draw.Point(600, 450, Color.White, 6);
    }

    private static ParticleConfig FireParticles() => new()
    {
        SpawnRate = 80,
        MaxParticles = 300,
        LifetimeMin = 0.4,
        LifetimeMax = 1.2,
        SpeedMin = 40f,
        SpeedMax = 120f,
        Direction = -MathF.PI / 2f,
        Spread = MathF.PI / 4f,
        SizeMin = 3f,
        SizeMax = 8f,
        ColorStart = new Color(255, 220, 50, 255),
        ColorEnd = new Color(255, 30, 0, 255),
        AlphaStart = 255,
        AlphaEnd = 0,
        Shape = ParticleShape.Circle,
    };

    private static ParticleConfig SparkParticles() => new()
    {
        SpawnRate = 30,
        MaxParticles = 100,
        LifetimeMin = 0.3,
        LifetimeMax = 0.8,
        SpeedMin = 100f,
        SpeedMax = 300f,
        Direction = -MathF.PI / 2f,
        Spread = MathF.PI * 2f,
        SizeMin = 1f,
        SizeMax = 3f,
        ColorStart = new Color(200, 200, 255, 255),
        ColorEnd = new Color(100, 100, 255, 255),
        AlphaStart = 255,
        AlphaEnd = 0,
        Gravity = 300f,
        Shape = ParticleShape.Rect,
    };
}
