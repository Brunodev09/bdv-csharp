using BdvEngine;

namespace __NS__;

/// <summary>Global game state — an autoload (project.json), reachable as Tree.Autoload&lt;GameState&gt;().</summary>
public sealed class GameState : NodeScript
{
    public readonly Signal<int> ScoreChanged = new();
    public int Score { get; private set; }

    public override void EnterTree() => Node.ProcessMode = ProcessMode.Always;

    public void AddScore(int points)
    {
        Score += points;
        ScoreChanged.Emit(Score);
    }

    public override void OnUnhandledInput(InputEvent e)
    {
        if (e.IsActionPressed("pause")) Tree.Paused = !Tree.Paused;
    }
}
