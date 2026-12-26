using System.Numerics;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>
/// The scenes of a <see cref="BdvGame"/> game (the Phaser way of structuring one): the running stack, top scene first,
/// then the ones that rest; start, launch, pause, restart or stop any of them; and for the chosen one what it holds
/// right now (fields, timers, listeners, assets) next to what its code does. docs/EDITOR.md "Game scenes".
/// </summary>
[EditorPanel("Game Scenes", 5, openByDefault: true, Dock = DockArea.Left, Key = "gamescenes")]
internal sealed partial class GameScenesPanel : FeaturePanel
{
    private const string AddPopup = "Add to scene";
    private const string StartWords = Icons.Play + " Start";
    private const string LaunchWord = "Launch";
    private const float ButtonGap = 4;
    private readonly ObjectInspector _inspector;
    private string? _chosen;
    private bool _arrived;
    /// <summary>Whether the list has room for the state and the buttons in words.</summary>
    private bool _words;

    public GameScenesPanel(EditorShell shell)
        : base(shell)
    {
        _inspector = new ObjectInspector(shell);
        Scripts = new SceneScripts(shell);
        SceneStartPin.Apply(shell);
        EditorApiRoutes.Register("scenes", new GameScenesApi(this).Handle, GameScenesApi.Help);
    }

    public SceneBoard Board { get; } = new();

    public SceneScripts Scripts
    {
        get;
    }

    protected override string Title => "Game Scenes###bdv_gamescenes";

    protected override Vector2 Padding => new(6, 6);

    protected override void Tick()
    {
        if (!_arrived)
            _arrived = SceneArrival.Select(S);
    }

    protected override void DrawPanel()
    {
        if (SceneBoard.Manager == null)
        {
            EditorTheme.Hint(
                "This game is not built from GameScenes.\nA game started with BdvGame.Run shows its scenes here.");
            return;
        }
        var scenes = Board.All();
        Toolbar(scenes);
        SceneList(scenes);
        var chosen = scenes.FirstOrDefault(scene => scene.Name == _chosen)
            ?? scenes.FirstOrDefault(scene => scene.Running);
        if (chosen == null)
            return;
        ImGui.Spacing();
        Details(chosen);
    }

    /// <summary>Show a scene's details (HTTP, the inspector's scene link).</summary>
    public void Choose(string name)
    {
        _chosen = name;
        Focus();
    }

    private void Toolbar(IReadOnlyList<SceneEntry> scenes)
    {
        if (ImGui.Button($"{Icons.Code} New scene…") && SceneTemplate.ForRunningGame() is { } template)
            Dialogs.OpenNew(template, S);
        EditorTheme.Tooltip("A new GameScene class next to the others; it can be started from here once it compiles");
        string count = $"{scenes.Count(scene => scene.Running)} running · {scenes.Count} scenes";
        WrapNext(count);
        EditorTheme.Dim(count);
        if (SceneStartPin.Current is not { } pinned)
            return;
        WrapNext($"{Icons.Flag} starts at {pinned}  ×  ");
        if (EditorTheme.IconButton($"{Icons.Flag} starts at {pinned}  ×",
            "Start as the game says again (from the next reload)"))
            SceneStartPin.Set(S, null);
    }

    /// <summary>One row per scene. The name always has room: a panel too narrow for the words shows the state as the
    /// name's color and the buttons as icons.</summary>
    private void SceneList(IReadOnlyList<SceneEntry> scenes)
    {
        const ImGuiTableFlags Look = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH
            | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.SizingStretchProp;
        float names = scenes.Max(scene => ImGui.CalcTextSize(NameText(scene)).X);
        float state = ImGui.CalcTextSize("sleeping").X;
        float words = ButtonsWidth(StartWords, LaunchWord);
        float between = ImGui.GetStyle().CellPadding.X * 6;
        _words = ImGui.GetContentRegionAvail().X >= names + state + words + between;
        if (!ImGui.BeginTable("scenes", _words ? 3 : 2, Look))
            return;
        ImGui.TableSetupColumn("scene", ImGuiTableColumnFlags.WidthStretch, 1f);
        if (_words)
            ImGui.TableSetupColumn("state", ImGuiTableColumnFlags.WidthFixed, state);
        float icons = ButtonsWidth(Icons.Pause, Icons.Reload, Icons.Stop);
        ImGui.TableSetupColumn("actions", ImGuiTableColumnFlags.WidthFixed, _words ? MathF.Max(words, icons) : icons);
        foreach (var scene in scenes)
        {
            ImGui.PushID(scene.Type.FullName);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            NameCell(scene);
            if (_words)
            {
                ImGui.TableNextColumn();
                EditorTheme.Colored(ColorOf(scene.State), scene.Running ? StateText(scene) : "");
            }
            ImGui.TableNextColumn();
            Actions(scene);
            ImGui.PopID();
        }
        ImGui.EndTable();
    }

    private static string NameText(SceneEntry scene) => $"{Icons.Scene} {scene.Name}";

    private static string StateText(SceneEntry scene)
        => scene.State == SceneState.Idle ? "not running" : scene.State.ToString().ToLowerInvariant();

    private static float ButtonsWidth(params string[] labels)
    {
        float padding = ImGui.GetStyle().FramePadding.X * 2;
        return labels.Sum(label => ImGui.CalcTextSize(label).X + padding) + ButtonGap * (labels.Length - 1);
    }

    private void NameCell(SceneEntry scene)
    {
        bool chosen = scene.Name == _chosen;
        var color = !scene.Running ? EditorTheme.TextDim : _words ? EditorTheme.Text : ColorOf(scene.State);
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        bool clicked = ImGui.Selectable(NameText(scene), chosen, ImGuiSelectableFlags.AllowDoubleClick);
        ImGui.PopStyleColor();
        if (clicked && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            ShowCode(scene);
        else if (clicked)
        {
            _chosen = scene.Name;
            if (scene is { Running: true, Scene: { } running })
                S.Select(running.Root);
        }
        EditorTheme.Tooltip(
            $"{scene.Name}: {StateText(scene)}\nClick: what it holds and does. Double-click: its code.");
        if (!ImGui.BeginPopupContextItem("menu"))
            return;
        Menu(scene);
        ImGui.EndPopup();
    }

    private void Menu(SceneEntry scene)
    {
        if (ImGui.MenuItem("Show code"))
            ShowCode(scene);
        ImGui.Separator();
        if (ImGui.MenuItem("Start", "stops the others"))
            Do("start", scene);
        if (ImGui.MenuItem("Launch on top", "", false, !scene.Running))
            Do("launch", scene);
        if (ImGui.MenuItem("Switch to", "the top one sleeps"))
            Do("switch", scene);
        ImGui.Separator();
        if (ImGui.MenuItem("Sleep", "", false, scene.State is SceneState.Active or SceneState.Paused))
            Do("sleep", scene);
        if (ImGui.MenuItem("Wake", "", false, scene.State == SceneState.Sleeping))
            Do("wake", scene);
        ImGui.Separator();
        bool pinned = SceneStartPin.Current == scene.Name;
        if (ImGui.MenuItem("Start here after every reload", "", pinned))
            SceneStartPin.Set(S, pinned ? null : scene.Name);
    }

    private void Actions(SceneEntry scene)
    {
        if (!scene.Running)
        {
            if (ImGui.SmallButton(_words ? StartWords : Icons.Play))
                Do("start", scene);
            EditorTheme.Tooltip("Start: stop the running scenes and run this one");
            ImGui.SameLine(0, ButtonGap);
            if (ImGui.SmallButton(_words ? LaunchWord : Icons.Instance))
                Do("launch", scene);
            EditorTheme.Tooltip("Launch: run it as well, on top of the others");
            return;
        }
        switch (scene.State)
        {
            case SceneState.Paused:
                if (ImGui.SmallButton(Icons.Play))
                    Do("resume", scene);
                EditorTheme.Tooltip("Resume");
                break;
            case SceneState.Sleeping:
                if (ImGui.SmallButton(Icons.Play))
                    Do("wake", scene);
                EditorTheme.Tooltip("Wake");
                break;
            default:
                if (ImGui.SmallButton(Icons.Pause))
                    Do("pause", scene);
                EditorTheme.Tooltip("Pause: frozen, still drawn");
                break;
        }
        ImGui.SameLine(0, ButtonGap);
        if (ImGui.SmallButton(Icons.Reload))
            Do("restart", scene);
        EditorTheme.Tooltip("Restart: Shutdown, then Init, Preload and Create again with the same data");
        ImGui.SameLine(0, ButtonGap);
        if (ImGui.SmallButton(Icons.Stop))
            Do("stop", scene);
        EditorTheme.Tooltip("Stop");
    }

    private void Do(string verb, SceneEntry scene)
    {
        try
        {
            Board.Act(verb, scene);
            S.Notify($"{scene.Name}: {verb}");
        }
        catch (Exception problem)
        {
            S.Notify(problem.Message, EditorTheme.Err);
        }
    }

    private void ShowCode(SceneEntry scene) => S.Source.ShowType(scene.Type);

    private static Vector4 ColorOf(SceneState state) => state switch
    {
        SceneState.Active => EditorTheme.Ok,
        SceneState.Paused => EditorTheme.Warn,
        SceneState.Sleeping => EditorTheme.Accent,
        _ => EditorTheme.TextDim,
    };
}
