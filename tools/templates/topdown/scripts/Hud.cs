using BdvEngine;
using BdvEngine.Gui;

namespace __NS__;

/// <summary>Score display (engine game UI). Runs while paused (processMode "Always" in main.scene.json).</summary>
public sealed class Hud : NodeScript
{
    [Export] public string Label = "Score";

    private Root _ui = null!;
    private Box _score = null!, _paused = null!;

    public override void Ready()
    {
        _ui = new Root { ScaleMode = CanvasScaleMode.ScaleWithScreenSize };
        _ui.Styles.AddCss(UiTheme.DarkFantasyCss);
        var panel = _ui.Add(new Box().Class("panel").Row(12).At(Anchor.TopLeft, 20, 20));
        panel.Add(new Box(Label).FontSize(16));
        _score = panel.Add(new Box("0").FontSize(22).Bold());
        _paused = _ui.Add(new Box("Paused").FontSize(48).At(Anchor.MiddleCenter));
        Tree.Autoload<GameState>().ScoreChanged.Connect(s => _score.Text = s.ToString());
    }

    public override void ExitTree() => Node.Tree?.Autoload<GameState>().ScoreChanged.DisconnectTarget(this);

    public override void Process(float dt)
    {
        _paused.Visible = Tree.Paused;
        _ui.Update(World, dt);
    }

    public override void OnHud() => _ui.Render(World);
}
