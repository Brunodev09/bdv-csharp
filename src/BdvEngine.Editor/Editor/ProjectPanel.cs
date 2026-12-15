using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>Project settings — <c>project.json</c> edited as forms: name and main scene, the look preset (pick, apply,
/// capture the current look into a preset), autoloads, and the input map with key capture. Saving writes the file
/// (other keys untouched) and applies the input map and look live. Also: the project's resources and "New …".</summary>
internal sealed class ProjectPanel : Panel
{
    protected override string Title => DockLayout.Project;
    private ProjectInfo? _info;
    private JsonObject? _edit;          // the working copy of project.json
    private bool _dirty;
    private double _age = -100;
    private string _raw = "";
    private string _resFilter = "", _newAction = "", _newAutoload = "", _newAutoloadTarget = "", _captureName = "";
    private (string Action, int Index)? _capturing;   // Index = -1: append
    private double _captureStart;

    public ProjectPanel(EditorShell s) : base(s) { }

    /// <summary>The project.json working copy (null for a code-first project).</summary>
    public JsonObject? Working => _edit;
    public bool Dirty => _dirty;

    private void Refresh(bool force = false)
    {
        if (!force && (_dirty || ImGui.GetTime() - _age < 5))
            return;
        _age = ImGui.GetTime();
        _info = S.Model.Project(S.ProjectRoot);
        _edit = _info?.Raw?.DeepClone() as JsonObject;
        _raw = _edit?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "";
        _dirty = false;
    }

    protected override void DrawContent()
    {
        Refresh();
        ImGui.TextUnformatted(S.ProjectName);
        ImGui.SameLine();
        EditorTheme.Dim(S.Model.IsStandard ? "standard project (project.json)" : "code-first project");
        EditorTheme.Dim(S.ProjectRoot);
        if (S.Host != null)
            EditorTheme.Dim($"{S.Host.TargetKind} · {S.Host.AssemblyName}");
        ImGui.Separator();

        if (_info == null || _edit == null)
            CodeFirst();
        else
        {
            SaveBar();
            if (ImGui.CollapsingHeader("General", ImGuiTreeNodeFlags.DefaultOpen))
                General();
            if (ImGui.CollapsingHeader("Look (render.environment)", ImGuiTreeNodeFlags.DefaultOpen))
                Look();
            if (ImGui.CollapsingHeader($"Autoloads ({Autoloads().Count})", ImGuiTreeNodeFlags.DefaultOpen))
                AutoloadsSection();
            if (ImGui.CollapsingHeader($"Input map ({InputMap().Count})", ImGuiTreeNodeFlags.DefaultOpen))
                InputSection();
            if (ImGui.CollapsingHeader("Raw project.json"))
                RawSection();
        }
        if (ImGui.CollapsingHeader("New", ImGuiTreeNodeFlags.DefaultOpen))
        {
            foreach (var t in S.Model.Templates())
            {
                if (ImGui.Button($"{t.Title}…"))
                    Dialogs.OpenNew(t, S);
                ImGui.SameLine();
            }
            ImGui.NewLine();
            if (ImGui.Button("Instance Scene…"))
                Dialogs.Open(DialogKind.InstanceScene, S);
            ImGui.SameLine();
            if (ImGui.Button("Save Scene As…"))
                Dialogs.Open(DialogKind.SaveSceneAs, S);
        }
        if (ImGui.CollapsingHeader("Resources"))
            ResourcesSection();
        CaptureKeys();
    }

    private void CodeFirst()
    {
        EditorTheme.Hint("No project.json: a code-first project. Everything is built in C#;\nthe editor still inspects, tweaks and traces it.");
        if (ImGui.Button("Create project.json"))
        {
            var f = Path.Combine(S.ProjectRoot, "project.json");
            File.WriteAllText(f, $$"""
                {
                  "name": "{{S.ProjectName}}",
                  "mainScene": "res://scenes/main.scene.json",
                  "autoload": [],
                  "input": { "move_left": ["A", "Left"], "move_right": ["D", "Right"], "jump": ["Space"] }
                }

                """);
            Refresh(force: true);
            S.Notify("Created project.json");
        }
    }

    private void SaveBar()
    {
        ImGui.BeginDisabled(!_dirty);
        if (ImGui.Button($"{Icons.Check} Save project.json"))
            Save();
        ImGui.SameLine();
        if (ImGui.Button("Revert"))
            Refresh(force: true);
        ImGui.EndDisabled();
        if (_dirty)
        {
            ImGui.SameLine();
            EditorTheme.Colored(EditorTheme.Warn, "unsaved");
        }
        EditorTheme.Tooltip("Writes project.json (keys the editor doesn't show are kept) and applies the input map and look now. Autoloads and window size apply on the next start.");
    }

    // ── general ──

    private void General()
    {
        if (!ObjectInspector.BeginProps("pgen"))
            return;
        StrRow("Name", _edit!, "name");
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Main scene");
        EditorTheme.Tooltip("The scene the game starts in (mainScene)");
        ImGui.TableSetColumnIndex(1);
        var main = JsonNum.Str(_edit!["mainScene"]) ?? "";
        ImGui.SetNextItemWidth(-60);
        if (ImGui.BeginCombo("##main", main.Length > 0 ? main : "(none)", ImGuiComboFlags.HeightLarge))
        {
            foreach (var r in ResourceCatalog.Files(S).Where(r => r.Kind == "scene"))
            {
                var res = ProjectPaths.Canonical(r.Path);
                if (ImGui.Selectable(res, res == main))
                {
                    _edit["mainScene"] = res;
                    _dirty = true;
                }
            }
            ImGui.EndCombo();
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("Edit") && main.Length > 0)
            S.OpenScene(main);
        EditorTheme.Tooltip("Open the main scene in the editor");
        var win = _edit["window"] as JsonObject;
        if (win != null)
        {
            StrRow("Window title", win, "title");
            IntRow("Width", win, "width");
            IntRow("Height", win, "height");
        }
        ObjectInspector.EndProps();
    }

    private void StrRow(string label, JsonObject o, string key)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        ImGui.TableSetColumnIndex(1);
        var v = JsonNum.Str(o[key]) ?? "";
        ImGui.SetNextItemWidth(-float.Epsilon);
        if (ImGui.InputText($"##{key}", ref v, 256))
        {
            o[key] = v;
            _dirty = true;
        }
    }

    private void IntRow(string label, JsonObject o, string key)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        ImGui.TableSetColumnIndex(1);
        int v = o[key] is { } n ? (int)JsonNum.D(n) : 0;
        ImGui.SetNextItemWidth(-float.Epsilon);
        if (ImGui.DragInt($"##{key}", ref v, 1, 0, 16384))
        {
            o[key] = v;
            _dirty = true;
        }
    }

    // ── look ──

    private void Look()
    {
        var render = _edit!["render"] as JsonObject;
        var env = render != null ? JsonNum.Str(render["environment"]) : null;
        ImGui.SetNextItemWidth(-90);
        if (ImGui.BeginCombo("##env", env ?? "(engine defaults)", ImGuiComboFlags.HeightLarge))
        {
            if (ImGui.Selectable("(engine defaults)", env == null))
            {
                render?.Remove("environment");
                _dirty = true;
            }
            foreach (var r in ResourceCatalog.Files(S).Where(r => r.Kind == "environment"))
            {
                var res = ProjectPaths.Canonical(r.Path);
                if (ImGui.Selectable(res, res == env))
                {
                    if (render == null)
                        _edit["render"] = render = new JsonObject();
                    render["environment"] = res;
                    _dirty = true;
                }
            }
            ImGui.EndCombo();
        }
        ImGui.SameLine();
        ImGui.BeginDisabled(env == null);
        if (ImGui.Button("Apply now") && env != null)
        {
            try
            {
                global::BdvEngine.Resources.Load<EnvironmentPreset>(env).ApplyTo(S.World.Environment);
                S.Notify($"Applied {env}", EditorTheme.Ok);
            }
            catch (Exception e) { S.Notify(e.Message, EditorTheme.Err); }
        }
        ImGui.EndDisabled();
        EditorTheme.Tooltip("Apply the preset to the running world (a scene's own \"environment\" overrides it)");
        EditorTheme.Dim("Tune the look live in Inspector > World, then capture it:");
        ImGui.SetNextItemWidth(-130);
        if (_captureName.Length == 0)
            _captureName = env ?? "res://resources/look.env.json";
        ImGui.InputText("##cap", ref _captureName, 256);
        ImGui.SameLine();
        if (ImGui.Button("Capture look"))
        {
            try
            {
                S.Notify(CaptureLook(S.World.Environment, _captureName), EditorTheme.Ok);
            }
            catch (Exception e) { S.Notify($"Capture failed: {e.Message}", EditorTheme.Err); }
        }
        EditorTheme.Tooltip("Write every environment value that differs from the engine defaults into this .env.json");
    }

    /// <summary>Write <paramref name="env"/> as a look preset. Over an existing file only the changed values are rewritten,
    /// and keys the settings reflection can't read back (kept as the file has them) survive the capture.</summary>
    internal static string CaptureLook(WorldEnvironment env, string path)
    {
        var key = ProjectPaths.Canonical(path);
        var file = ProjectPaths.ToFilePath(key);
        var preset = new EnvironmentPreset();
        preset.CaptureFrom(env);
        JsonObject? orig = null;
        string? text = File.Exists(file) ? File.ReadAllText(file) : null;
        try
        {
            if (text != null)
                orig = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) as JsonObject;
        }
        catch { }
        if (orig == null)
        {
            global::BdvEngine.Resources.Save(preset, key);
            return $"Saved the current look to {key}";
        }
        // which of the file's keys can be read back at all? the others are kept verbatim
        var body = (JsonObject)orig.DeepClone();
        body.Remove("type");
        body.Remove("version");
        var probe = new WorldEnvironment();
        SettingsJson.Apply(probe, body, key + " (capture)");
        var readable = SettingsJson.Diff(probe, new WorldEnvironment());
        // compare in canonical form (what the file means), write in the file's own spelling where nothing changed
        var merged = (JsonObject)orig.DeepClone();
        foreach (var (k, cv) in preset.Values)
        {
            var rv = readable[k];
            if (JsonNode.DeepEquals(rv, cv))
                continue;   // unchanged: keep "#8FB1D3" as written
            if (cv is JsonObject co && rv is JsonObject ro && merged[k] is JsonObject mo)
            {
                foreach (var (sk, scv) in co)
                if (!JsonNode.DeepEquals(ro[sk], scv))
                    mo[sk] = scv?.DeepClone();
                foreach (var sk in ro.Select(x => x.Key).ToList())
                if (co[sk] == null)
                    mo.Remove(sk);   // now the default
                continue;
            }
            merged[k] = cv?.DeepClone();
        }
        var kept = new List<string>();
        foreach (var k in orig.Select(kv => kv.Key).ToList())
        {
            if (k is "type" or "version" || preset.Values[k] != null)
                continue;
            if (readable[k] != null)
                merged.Remove(k);   // it was set, now it is the engine default
            else
                kept.Add(k);                            // a default written out, or a key the reflection can't read: as written
        }
        global::BdvEngine.Resources.WriteText(key, JsonTextPatch.Patch(text!, merged));
        global::BdvEngine.Resources.Stamp(key);
        return $"Saved the current look to {key}" + (kept.Count > 0 ? $" (kept as written: {string.Join(", ", kept)})" : "");
    }

    // ── autoloads ──

    private JsonArray Autoloads()
    {
        if (_edit!["autoload"] is not JsonArray a)
            _edit["autoload"] = a = new JsonArray();
        return a;
    }

    private void AutoloadsSection()
    {
        var a = Autoloads();
        EditorTheme.Dim("Created in order before the main scene; each lives at /root/<Name>.");
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i] is not JsonObject o)
                continue;
            ImGui.PushID(i);
            var name = JsonNum.Str(o["name"]) ?? "";
            var what = JsonNum.Str(o["script"]) ?? JsonNum.Str(o["scene"]) ?? "";
            ImGui.SetNextItemWidth(110);
            if (ImGui.InputText("##n", ref name, 64))
            {
                o["name"] = name;
                _dirty = true;
            }
            ImGui.SameLine();
            EditorTheme.Dim(o["script"] != null ? $"{Icons.Script} {what}" : $"{Icons.Scene} {what}");
            ImGui.SameLine(MathF.Max(ImGui.GetCursorPosX() + 4, ImGui.GetWindowWidth() - 80));
            if (EditorTheme.IconButton("↑##up", "Move up") && i > 0)
            {
                Swap(a, i, i - 1);
                _dirty = true;
            }
            ImGui.SameLine(0, 2);
            if (EditorTheme.IconButton("↓##dn", "Move down") && i < a.Count - 1)
            {
                Swap(a, i, i + 1);
                _dirty = true;
            }
            ImGui.SameLine(0, 2);
            if (EditorTheme.IconButton($"{Icons.Error}##rm", "Remove"))
            {
                a.RemoveAt(i);
                _dirty = true;
                ImGui.PopID();
                break;
            }
            ImGui.PopID();
        }
        ImGui.SetNextItemWidth(110);
        ImGui.InputTextWithHint("##aln", "Name", ref _newAutoload, 64);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(MathF.Max(120, ImGui.GetContentRegionAvail().X - 60));
        if (ImGui.BeginCombo("##alt", _newAutoloadTarget.Length > 0 ? _newAutoloadTarget : "script or scene", ImGuiComboFlags.HeightLarge))
        {
            foreach (var t in ClassDB.ScriptTypes)
            {
                var n = ClassDB.NameOf(t);
                if (ImGui.Selectable($"{Icons.Script} {n}", n == _newAutoloadTarget))
                    _newAutoloadTarget = n;
            }
            foreach (var r in ResourceCatalog.Files(S).Where(r => r.Kind == "scene"))
            {
                var res = ProjectPaths.Canonical(r.Path);
                if (ImGui.Selectable($"{Icons.Scene} {res}", res == _newAutoloadTarget))
                    _newAutoloadTarget = res;
            }
            ImGui.EndCombo();
        }
        ImGui.SameLine();
        ImGui.BeginDisabled(_newAutoload.Trim().Length == 0 || _newAutoloadTarget.Length == 0);
        if (ImGui.Button("Add##al"))
        {
            var o = new JsonObject { ["name"] = _newAutoload.Trim() };
            o[_newAutoloadTarget.StartsWith("res://", StringComparison.Ordinal) ? "scene" : "script"] = _newAutoloadTarget;
            a.Add(o);
            _newAutoload = _newAutoloadTarget = "";
            _dirty = true;
        }
        ImGui.EndDisabled();
    }

    private static void Swap(JsonArray a, int i, int j)
    {
        var x = a[i]!.DeepClone();
        var y = a[j]!.DeepClone();
        a[i] = y;
        a[j] = x;
    }

    // ── input map ──

    private JsonObject InputMap()
    {
        if (_edit!["input"] is not JsonObject m)
            _edit["input"] = m = new JsonObject();
        return m;
    }

    private static JsonArray BindingsOf(JsonObject map, string action)
    {
        switch (map[action])
        {
            case JsonArray arr:
                return arr;
            case JsonObject o:
                if (o["bindings"] is not JsonArray b)
                    o["bindings"] = b = new JsonArray();
                return b;
            case JsonValue v:
                var single = new JsonArray(JsonNum.Str(v) ?? "");
                map[action] = single;
                return single;
            default:
                var fresh = new JsonArray();
                map[action] = fresh;
                return fresh;
        }
    }

    private void InputSection()
    {
        var map = InputMap();
        EditorTheme.Dim("Actions the game reads with Input.IsActionPressed(\"name\"). Click + and press a key, mouse button or wheel.");
        foreach (var action in map.Select(kv => kv.Key).ToList())
        {
            ImGui.PushID(action);
            var b = BindingsOf(map, action);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(action);
            bool live = Input.HasAction(action);
            if (live && Input.IsActionPressed(action))
            {
                ImGui.SameLine();
                EditorTheme.Colored(EditorTheme.Ok, Icons.Dot);
                EditorTheme.Tooltip("Pressed right now");
            }
            ImGui.SameLine(130);
            for (int i = 0; i < b.Count; i++)
            {
                var text = JsonNum.Str(b[i]) ?? "";
                bool cap = _capturing is { } c && c.Action == action && c.Index == i;
                ImGui.PushStyleColor(ImGuiCol.Button, cap ? EditorTheme.WithAlpha(EditorTheme.Accent, 0.6f) : new Vector4(0.2f, 0.25f, 0.34f, 1));
                if (ImGui.SmallButton(cap ? "press…##b" + i : $"{text}##b{i}"))
                    Capture(action, i);
                ImGui.PopStyleColor();
                EditorTheme.Tooltip("Click to rebind (press the new key); right-click to remove");
                if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
                {
                    b.RemoveAt(i);
                    _dirty = true;
                    break;
                }
                ImGui.SameLine(0, 3);
            }
            bool capNew = _capturing is { } cn && cn.Action == action && cn.Index == -1;
            if (ImGui.SmallButton(capNew ? "press…##add" : "+##add"))
                Capture(action, -1);
            EditorTheme.Tooltip("Add a binding: press a key, a mouse button or the wheel (Esc cancels). Gamepad: type it in Raw (Pad:A, Pad:LeftX-)");
            ImGui.SameLine(ImGui.GetWindowWidth() - 30);
            if (EditorTheme.IconButton($"{Icons.Error}##ra", "Remove this action"))
            {
                map.Remove(action);
                _dirty = true;
            }
            ImGui.PopID();
        }
        ImGui.SetNextItemWidth(160);
        bool enter = ImGui.InputTextWithHint("##na", "new action name", ref _newAction, 64, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        if ((ImGui.Button("Add action") || enter) && _newAction.Trim().Length > 0 && map[_newAction.Trim()] == null)
        {
            map[_newAction.Trim()] = new JsonArray();
            Capture(_newAction.Trim(), -1);
            _newAction = "";
            _dirty = true;
        }
    }

    private void Capture(string action, int index)
    {
        _capturing = (action, index);
        _captureStart = ImGui.GetTime();
    }

    /// <summary>Key capture: the first key / mouse button / wheel pressed after the click (raw input, so it works whoever
    /// owns the keyboard).</summary>
    private void CaptureKeys()
    {
        if (_capturing is not { } c)
            return;
        if (ImGui.GetTime() - _captureStart < 0.25)
            return;   // the click that started it
        if (ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            _capturing = null;
            return;
        }
        string? binding = null;
        foreach (var k in Enum.GetValues<Key>())
        {
            if (k == Key.Unknown)
                continue;
            if (InputManager.IsKeyDownRaw(k))
            {
                binding = k.ToString();
                break;
            }
        }
        var io = ImGui.GetIO();
        if (binding == null && ImGui.GetTime() - _captureStart > 0.4)
        {
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                binding = "Mouse:Left";
            else if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
                binding = "Mouse:Right";
            else if (ImGui.IsMouseClicked(ImGuiMouseButton.Middle))
                binding = "Mouse:Middle";
            else if (io.MouseWheel > 0)
                binding = "Mouse:WheelUp";
            else if (io.MouseWheel < 0)
                binding = "Mouse:WheelDown";
        }
        if (binding == null)
            return;
        var map = InputMap();
        var b = BindingsOf(map, c.Action);
        if (c.Index >= 0 && c.Index < b.Count)
            b[c.Index] = binding;
        else if (!b.Any(x => JsonNum.Str(x) == binding))
            b.Add(binding);
        _capturing = null;
        _dirty = true;
        S.Notify($"{c.Action} ← {binding}");
    }

    // ── raw ──

    private void RawSection()
    {
        if (!_dirty)
            _raw = _edit!.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        if (ImGui.InputTextMultiline("##raw", ref _raw, 200_000, new Vector2(-1, 200)))
        {
            try
            {
                if (JsonNode.Parse(_raw) is JsonObject o)
                {
                    _edit = o;
                    _dirty = true;
                }
            }
            catch { /* keep typing */ }
        }
    }

    // ── resources ──

    private void ResourcesSection()
    {
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##rfilter", $"{Icons.Search} filter", ref _resFilter, 100);
        foreach (var g in ResourceCatalog.Files(S).GroupBy(r => r.Kind).OrderBy(g => g.Key))
        {
            var items = g.Where(r => _resFilter.Length == 0 || r.Path.Contains(_resFilter, StringComparison.OrdinalIgnoreCase)).ToList();
            if (items.Count == 0)
                continue;
            if (!ImGui.TreeNodeEx($"{g.Key} ({items.Count})##res{g.Key}", ImGuiTreeNodeFlags.SpanFullWidth))
                continue;
            foreach (var r in items.Take(300))
            {
                var rel = CreationSites.Relative(r.Path, S.ProjectRoot);
                if (ImGui.Selectable($"{rel}##{r.Path}"))
                {
                    if (r.Kind is not ("texture" or "model" or "audio" or "font"))
                        S.Source.Show(r.Path, 1);
                }
                EditorDragDrop.FileSource(r.Path, rel);
                if (ImGui.BeginPopupContextItem($"rc{r.Path}"))
                {
                    if (r.Kind is "scene" && S.Model.IsStandard && ImGui.MenuItem("Open scene (edit)"))
                        S.OpenScene(r.Path);
                    if (r.Kind is "scene" or "prefab" or "model" && ImGui.MenuItem("Instance into the scene"))
                        Dialogs.InstancePath(S, r.Path);
                    if (r.Kind == "material" && ImGui.MenuItem("Load material library (retune in place)"))
                    {
                        try
                        {
                            MaterialLibrary.Load(r.Path);
                            S.Notify($"Loaded {rel}", EditorTheme.Ok);
                        }
                        catch (Exception e) { S.Notify(e.Message, EditorTheme.Err); }
                    }
                    if (ImGui.MenuItem("Open in code editor"))
                        S.OpenInEditor(r.Path, 1, 1);
                    ImGui.EndPopup();
                }
            }
            ImGui.TreePop();
        }
    }

    // ── save + apply ──

    /// <summary>Write project.json and apply what can change live (input map, look). Returns an error or null.</summary>
    public string? Save()
    {
        if (_edit == null || _info?.File == null)
            return "no project.json";
        try
        {
            var oldActions = InputActionNames(_info.Raw);
            // only the changed values are re-formatted: the file keeps its layout and the diff stays small
            var text = JsonTextPatch.Patch(File.ReadAllText(_info.File), _edit);
            File.WriteAllText(_info.File, text);
            if (global::BdvEngine.Project.IsLoaded)
            {
                global::BdvEngine.Project.Load(global::BdvEngine.Project.Root!);
                var s = global::BdvEngine.Project.Settings;
                foreach (var a in oldActions)
                    Input.RemoveAction(a);
                foreach (var a in InputActionNames(s.Input))
                    Input.RemoveAction(a);
                Input.LoadMap(s.Input);
            }
            S.Notify("Saved project.json — input map applied", EditorTheme.Ok);
            Refresh(force: true);
            return null;
        }
        catch (Exception e) { S.Notify($"project.json: {e.Message}", EditorTheme.Err); return e.Message; }
    }

    private static List<string> InputActionNames(JsonNode? projectOrInput)
    {
        var map = projectOrInput is JsonObject o && o["input"] is JsonObject m ? m : projectOrInput as JsonObject;
        return map?.Select(kv => kv.Key).Where(k => k is not ("name" or "mainScene")).ToList() ?? new List<string>();
    }

    /// <summary>Set one action's bindings and save (HTTP <c>/editor/project/input</c>).</summary>
    public string? SetInputAction(string action, string[]? bindings)
    {
        Refresh(force: !_dirty);
        if (_edit == null)
            return "no project.json";
        var map = InputMap();
        if (bindings == null)
            map.Remove(action);
        else
            map[action] = new JsonArray(bindings.Select(b => (JsonNode)JsonValue.Create(b)!).ToArray());
        _dirty = true;
        return Save();
    }

    /// <summary>Set a top-level key (mainScene, name…) and save.</summary>
    public string? SetKey(string key, string? value)
    {
        Refresh(force: !_dirty);
        if (_edit == null)
            return "no project.json";
        if (value == null)
            _edit.Remove(key);
        else
            _edit[key] = value;
        _dirty = true;
        return Save();
    }
}
