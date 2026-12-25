#:project ../src/BdvEngine/BdvEngine.csproj
// [underhock] Add.Canvas: canvases as objects of a 2D scene, for tools/check_canvas_scene.cs.
//   --raster gpu|cpu   what the canvases draw with
// An opaque 160x90 stage at twice its size, redrawn every frame with the mixing modes, and over it a see-through canvas
// at twice its size, one more moved and faded, and one sorted between two others by its lower edge.
using BdvEngine;

BdvGame.Run(new GameConfig
{
    Title = "canvas in a scene",
    Width = 640,
    Height = 360,
    StartScene = typeof(CanvasInScene),
    Editor = false,
    ShowStats = false,
});

public sealed class CanvasInScene : GameScene
{
    private Canvas2D _stage = null!;
    private Canvas2D _glass = null!;
    private int _frame;

    private static bool OnGpu => !Environment.GetCommandLineArgs().Contains("cpu");

    public override void Create()
    {
        _stage = Surface(160, 90);
        _glass = Surface(60, 40);
        Add.Canvas(_stage, SpriteLayer.Ground, "stage", 320, 180);
        Add.Canvas(_glass, SpriteLayer.WorldOverlay, "glass", 120, 80).At(20, 20);
        var faded = Add.Canvas(_glass, SpriteLayer.WorldOverlay, "faded").At(200, 30);
        faded.GetComponent<CanvasComponent>()!.Tint = new Color(255, 255, 255, 128);
        Add.Canvas(Plain("#c04040"), SpriteLayer.Object, "front").At(250, 110);
        Add.Canvas(Plain("#40c040"), SpriteLayer.Object, "behind").At(262, 98);
        Cameras.Main.Use2D(2f).CenterOn(160, 90);
    }

    public override void Update(float deltaTime)
    {
        _frame++;
        Paint(_stage);
        PaintGlass(_glass);
        if (_frame == 20)
            Console.WriteLine($"CANVASSCENE gpu={_stage.IsGpuRaster} glass={_glass.IsGpuRaster}");
    }

    private static Canvas2D Surface(int width, int height)
        => new(width, height) { Accelerated = OnGpu, imageSmoothingEnabled = false };

    private static Canvas2D Plain(string color)
    {
        var canvas = Surface(24, 24);
        canvas.fillStyle = color;
        canvas.fillRect(0, 0, 24, 24);
        return canvas;
    }

    private static void Paint(Canvas2D g)
    {
        g.globalCompositeOperation = "source-over";
        g.fillStyle = "#506880";
        g.fillRect(0, 0, 160, 90);
        string[] modes = { "multiply", "screen", "overlay", "soft-light", "difference", "luminosity" };
        for (int i = 0; i < modes.Length; i++)
        {
            g.globalCompositeOperation = modes[i];
            g.fillStyle = "rgba(220, 150, 60, 0.8)";
            g.fillRect(4 + i * 26, 60, 22, 24);
        }
    }

    private static void PaintGlass(Canvas2D g)
    {
        g.clearRect(0, 0, 60, 40);
        g.fillStyle = "#ffffff";
        g.fillRect(1, 1, 1, 1);
        g.fillStyle = "rgba(255, 200, 80, 0.5)";
        g.fillRect(10, 10, 20, 20);
        g.fillStyle = "rgba(60, 220, 255, 0.25)";
        g.fillRect(25, 5, 30, 30);
    }
}
