using System.Numerics;
using System.Text.Json.Nodes;
using ImGuiNET;

namespace BdvEngine.Editor;

// The chosen scene: what it holds while it runs (fields, timers, listeners, assets, objects) and what its code does.
internal sealed partial class GameScenesPanel
{
    private string _addName = "";
    private string _addAsset = "";
    private int _addKind;

    private void Details(SceneEntry scene)
    {
        var code = Scripts.Of(scene.Name);
        ImGui.PushID(scene.Type.FullName);
        ImGui.SeparatorText(scene.Name);
        CodeLinks(scene, code);
        Flow(scene, code);
        if (scene is { Running: true, Scene: { } running })
        {
            Fields(running);
            Timers(running, code);
            Listeners(running, code);
            Assets(running);
            Objects(running);
        }
        else
            EditorTheme.Hint("Not running: start it to see its fields, timers, listeners and objects.");
        ImGui.PopID();
    }

    // ── its code ─────────────────────────────────────────────────────────

    private void CodeLinks(SceneEntry scene, JsonObject? code)
    {
        if (code == null)
        {
            if (Scripts.Problem != null)
                EditorTheme.Colored(EditorTheme.Warn, $"Its code could not be read: {Scripts.Problem}");
            else
                EditorTheme.Dim("reading the code…");
            return;
        }
        if (Link(Path.GetFileName(code["file"]?.ToString() ?? scene.Name), "The class"))
            ShowAt(code);
        foreach (var method in SceneScripts.Methods(code).Where(method => method["override"]?.GetValue<bool>() == true))
        {
            WrapNext(method["name"] + "  ");
            if (Link(method["name"]!.ToString(), $"line {method["line"]}"))
                ShowAt(method);
        }
    }

    /// <summary>Where this scene goes and what leads to it, from the code: <c>Update → Launch PauseScene</c>.</summary>
    private void Flow(SceneEntry scene, JsonObject? code)
    {
        if (code == null)
            return;
        var goes = SceneScripts.Calls(code, "scene").ToList();
        var from = Scripts.LeadingTo(scene.Name).Where(lead => lead.Scene != scene.Name).ToList();
        if (goes.Count + from.Count == 0 || !ImGui.CollapsingHeader("Where it leads", ImGuiTreeNodeFlags.DefaultOpen))
            return;
        for (int i = 0; i < goes.Count; i++)
        {
            ImGui.PushID(i);
            EditorTheme.Dim($"{goes[i]["method"]}  {Icons.Arrow}  {goes[i]["call"]}");
            ImGui.SameLine();
            if (Link(goes[i]["target"]?.ToString() ?? "?", $"line {goes[i]["line"]}"))
                ShowAt(goes[i]);
            ImGui.PopID();
        }
        for (int i = 0; i < from.Count; i++)
        {
            ImGui.PushID(1000 + i);
            EditorTheme.Dim($"{Icons.Back} {from[i].Verb} from");
            string caller = $"{from[i].Scene}.{from[i].Call["method"]}";
            WrapNext(caller);
            if (Link(caller, $"line {from[i].Call["line"]}"))
                ShowAt(from[i].Call);
            ImGui.PopID();
        }
    }

    // ── what it holds ────────────────────────────────────────────────────

    private void Fields(GameScene scene)
    {
        var fields = Board.Fields(scene.GetType());
        if (fields.Count == 0
            || !ImGui.CollapsingHeader($"Fields ({fields.Count})###fields", ImGuiTreeNodeFlags.DefaultOpen))
            return;
        if (!ObjectInspector.BeginProps("fields"))
            return;
        foreach (var field in fields)
            _inspector.Member(scene, field, "scene", null);
        ObjectInspector.EndProps();
    }

    private void Timers(GameScene scene, JsonObject? code)
    {
        var timers = scene.Timers.Waiting.ToList();
        if (!ImGui.CollapsingHeader($"Timers ({timers.Count})###timers"))
            return;
        for (int i = 0; i < timers.Count; i++)
        {
            var timer = timers[i];
            ImGui.PushID(i);
            MethodLink(code, timer.Callback ?? (Delegate?)timer.FrameCallback);
            ImGui.SameLine();
            if (timer.FrameCallback != null)
                EditorTheme.Dim("every frame");
            else
            {
                string times = timer.CallsLeft < 0 ? "" : $" · {timer.CallsLeft} left";
                EditorTheme.Dim($"in {MathF.Max(0, timer.Remaining):0.0} s, every {timer.Interval:0.##} s{times}");
                ImGui.SameLine();
                if (ImGui.SmallButton("Fire"))
                    Try(() => SceneBoard.Manager!.RunAs(scene, () => timer.Callback?.Invoke()));
                EditorTheme.Tooltip("Call it now; it still fires when it is due");
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("Cancel"))
                timer.Cancel();
            ImGui.PopID();
        }
        if (scene.Tweens.ActiveCount > 0)
            EditorTheme.Dim($"{scene.Tweens.ActiveCount} tweens running");
    }

    private void Listeners(GameScene scene, JsonObject? code)
    {
        var listeners = scene.Events.Listeners.ToList();
        var sends = SceneScripts.Calls(code, "send").ToList();
        if (!ImGui.CollapsingHeader($"Events ({listeners.Count} heard, {sends.Count} sent)###events"))
            return;
        for (int i = 0; i < listeners.Count; i++)
        {
            var (name, handler, once) = listeners[i];
            ImGui.PushID(i);
            ImGui.TextUnformatted(ShortEvent(name));
            EditorTheme.Tooltip(name);
            ImGui.SameLine();
            EditorTheme.Dim(once ? $"{Icons.Arrow} once" : Icons.Arrow);
            ImGui.SameLine();
            MethodLink(code, handler);
            if (SceneBoard.PayloadOf(handler) is { } payload)
            {
                ImGui.SameLine();
                EditorTheme.Dim($"({ReflectionEditorModel.ShortType(payload)})");
            }
            else
            {
                ImGui.SameLine();
                if (ImGui.SmallButton("Send"))
                    Try(() => scene.Events.Emit(name));
            }
            ImGui.PopID();
        }
        for (int i = 0; i < sends.Count; i++)
        {
            ImGui.PushID(1000 + i);
            EditorTheme.Dim($"{sends[i]["method"]} sends");
            ImGui.SameLine();
            if (Link(sends[i]["target"]?.ToString() ?? "?", $"line {sends[i]["line"]}"))
                ShowAt(sends[i]);
            ImGui.PopID();
        }
    }

    private static void Assets(GameScene scene)
    {
        var keys = scene.Load.Keys;
        if (keys.Count == 0 || !ImGui.CollapsingHeader($"Assets ({keys.Count})###assets"))
            return;
        foreach (string key in keys)
        {
            ImGui.TextUnformatted(key);
            ImGui.SameLine();
            if (AssetLoader.Describe(key) is { } asset)
                EditorTheme.Dim($"{asset.Type.ToString().ToLowerInvariant()}  {asset.Path}");
        }
    }

    // ── its objects ──────────────────────────────────────────────────────

    private void Objects(GameScene scene)
    {
        ImGui.Spacing();
        if (ImGui.Button("+ Add object…"))
        {
            _addName = "";
            ImGui.OpenPopup(AddPopup);
        }
        EditorTheme.Tooltip("Writes the line that makes it into the scene's Create(), and the game reloads");
        ImGui.SameLine();
        if (ImGui.Button("Show in tree"))
        {
            S.Select(scene.Root);
            S.Tree.Focus();
        }
        ImGui.SameLine();
        EditorTheme.Dim($"{scene.Root.Children.Count} objects");
        if (!ImGui.BeginPopup(AddPopup))
            return;
        AddForm(scene);
        ImGui.EndPopup();
    }

    private void AddForm(GameScene scene)
    {
        var kinds = SceneObjectCode.Kinds;
        ImGui.SetNextItemWidth(220);
        if (ImGui.BeginCombo("kind", kinds[_addKind].Label))
        {
            for (int i = 0; i < kinds.Length; i++)
            {
                if (ImGui.Selectable(kinds[i].Label, i == _addKind))
                    _addKind = i;
            }
            ImGui.EndCombo();
        }
        string kind = kinds[_addKind].Kind;
        ImGui.SetNextItemWidth(220);
        ImGui.InputTextWithHint("name", kind, ref _addName, 64);
        bool needsAsset = SceneObjectCode.NeedsAsset(kind);
        if (needsAsset)
        {
            ImGui.SetNextItemWidth(220);
            ImGui.InputTextWithHint("asset", "a loaded key, or models/coach.glb", ref _addAsset, 200);
        }
        var at = NewObjectPlace();
        EditorTheme.Dim($"at {at.X:0.##}, {at.Y:0.##}, {at.Z:0.##} (your last click on the ground)");
        ImGui.BeginDisabled(needsAsset && _addAsset.Length == 0);
        if (ImGui.Button("Add"))
        {
            string name = _addName.Length > 0 ? _addName : kind;
            Try(() => AddObject(scene.GetType().Name, kind, name, at, needsAsset ? _addAsset : null, write: true));
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
    }

    /// <summary>Where a new object goes: the last ground click, else the ground at the middle of the view; for a 2D
    /// game the middle of the camera.</summary>
    public Vector3 NewObjectPlace()
    {
        var camera = S.World.Camera;
        if (camera.Mode == ProjectionMode.Orthographic)
            return new Vector3(camera.Position.X, camera.Position.Y, 0);
        return S.Viewport.LastGroundPoint ?? S.Viewport.CenterGroundPoint() ?? Vector3.Zero;
    }

    /// <summary>Write the lines that make a new object into the scene's class (or only work them out).</summary>
    public IReadOnlyList<CodeChange> AddObject(string scene, string kind, string name, Vector3 at, string? asset,
        bool write)
    {
        var lines = SceneObjectCode.Lines(kind, name, at, asset);
        var changes = Scripts.AddLines(scene, lines, write);
        if (!write)
            return changes;
        SceneArrival.Expect(S, scene, name);
        var first = changes[0];
        S.Notify($"Added {name} at {CreationSites.Relative(first.File, S.ProjectRoot)}:{first.Line} — reloading",
            EditorTheme.Ok);
        return changes;
    }

    // ── small helpers ────────────────────────────────────────────────────

    private void MethodLink(JsonObject? code, Delegate? callback)
    {
        string name = SceneBoard.NameOf(callback);
        string method = name[(name.LastIndexOf('.') + 1)..].Replace(" λ", "");
        var declared = SceneScripts.Methods(code).FirstOrDefault(known => known["name"]?.ToString() == method);
        if (declared == null)
            ImGui.TextUnformatted(name);
        else if (Link(name.Contains('λ') ? $"in {method}" : method, $"line {declared["line"]}"))
            ShowAt(declared);
    }

    /// <summary>An event named after its data's type: without the namespace.</summary>
    private static string ShortEvent(string name) => name.Contains(':') ? name : name[(name.LastIndexOf('.') + 1)..];

    private static bool Link(string text, string tip) => EditorTheme.LinkText(text, tip);

    private static void WrapNext(string text)
    {
        ImGui.SameLine(0, 10);
        if (ImGui.GetContentRegionAvail().X < ImGui.CalcTextSize(text).X)
            ImGui.NewLine();
    }

    private void ShowAt(JsonObject place)
    {
        if (place["file"]?.ToString() is { Length: > 0 } file)
            S.Source.Show(file, place["line"]?.GetValue<int>() ?? 1);
    }

    private void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception problem)
        {
            S.Notify(problem.GetBaseException().Message, EditorTheme.Err);
        }
    }
}
