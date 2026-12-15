using System.Numerics;
using ImGuiNET;

namespace BdvEngine.Editor;

internal enum DialogKind
{
    None, SaveSceneAs, InstanceScene, OpenScene, NewFromTemplate, Preferences, AttachScript, ConfirmDiscard
}

/// <summary>The editor's small modal dialogs.</summary>
internal static class Dialogs
{
    private static DialogKind _kind;
    private static bool _openRequest;
    private static string _path = "", _name = "", _folder = "", _error = "", _filter = "";
    private static TemplateInfo? _template;
    private static bool _attachNew = true;

    public static void Open(DialogKind k, EditorShell s)
    {
        _kind = k;
        _openRequest = true;
        _error = "";
        _filter = "";
        _path = k switch
        {
            DialogKind.SaveSceneAs => s.Model.ScenePath(s.World) ?? "res://scenes/main.scene.json",
            _ => "",
        };
    }

    /// <summary>Close whatever dialog is open (HTTP).</summary>
    public static void CloseAll()
    {
        _openRequest = false;
        _closeRequest = _kind != DialogKind.None;
    }
    private static bool _closeRequest;

    public static void OpenNew(TemplateInfo t, EditorShell s)
    {
        _template = t;
        _name = t.DefaultName;
        _folder = t.Folder;
        _error = "";
        _attachNew = s.Selected != null && EditorTemplates.IsScript(t) && s.Model.IsStandard;
        Open(DialogKind.NewFromTemplate, s);
    }

    /// <summary>The language "New Script…" starts with: the one picked last in this session, else TypeScript when the
    /// project already has TypeScript scripts, else C#.</summary>
    private static bool? _preferTs;
    public static TemplateInfo? ScriptTemplate(EditorShell s)
    {
        var all = s.Model.Templates();
        bool ts = _preferTs ?? EditorTemplates.UsesTypeScript(s.ProjectRoot);
        return all.FirstOrDefault(t => t.Kind == (ts ? "script-ts" : "script")) ?? all.FirstOrDefault(EditorTemplates.IsScript);
    }

    /// <summary>"The scene has unsaved edits": Save / Discard / Cancel before opening <paramref name="next"/>.</summary>
    public static void ConfirmDiscard(EditorShell s, string next)
    {
        Open(DialogKind.ConfirmDiscard, s);
        _path = next;
        _name = s.Model.ScenePath(s.World) ?? "The scene";
    }

    public static void InstancePath(EditorShell s, string path) => s.InstanceAt(path, s.Selected ?? s.Model.EditedSceneRoot(s.World) ?? s.World.Scene.Root);

    public static void Draw(EditorShell s)
    {
        if (_kind == DialogKind.None)
            return;
        string title = _kind switch
        {
            DialogKind.SaveSceneAs => "Save Scene As",
            DialogKind.InstanceScene => "Instance Scene / Prefab / Model",
            DialogKind.OpenScene => s.Model.IsStandard ? "Open Scene" : "Load Scene File",
            DialogKind.NewFromTemplate => $"New {_template?.Title}###newtpl",   // stable id: the language toggle changes the title
            DialogKind.Preferences => "Preferences",
            DialogKind.AttachScript => "Attach Script",
            DialogKind.ConfirmDiscard => "Unsaved Changes",
            _ => "Dialog",
        };
        if (_closeRequest)
        {
            _closeRequest = false;
            if (ImGui.BeginPopupModal(title))
            {
                ImGui.CloseCurrentPopup();
                ImGui.EndPopup();
            }
            _kind = DialogKind.None;
            return;
        }
        if (_openRequest)
        {
            ImGui.OpenPopup(title);
            _openRequest = false;
        }
        ImGui.SetNextWindowSize(new Vector2(560, 0), ImGuiCond.Appearing);
        ImGui.SetNextWindowPos(ImGui.GetMainViewport().GetCenter(), ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        bool open = true;
        if (!ImGui.BeginPopupModal(title, ref open, ImGuiWindowFlags.AlwaysAutoResize))
        {
            if (!open)
                _kind = DialogKind.None;
            return;
        }
        switch (_kind)
        {
            case DialogKind.SaveSceneAs:
                EditorTheme.Dim(s.Model.IsStandard ? "Writes the edited scene to a new file, which becomes the scene you edit." : "Writes the scene file (code-built content that can't round-trip is reported).");
                ImGui.SetNextItemWidth(520);
                ImGui.InputText("##path", ref _path, 512);
                if (ImGui.Button("Save", new Vector2(120, 0)))
                {
                    if (s.SaveScene(_path))
                        Close();
                }
                break;
            case DialogKind.InstanceScene:
            case DialogKind.OpenScene:
                {
                    bool openScene = _kind == DialogKind.OpenScene;
                    EditorTheme.Dim(openScene
                        ? s.Model.IsStandard ? "Edit another scene (it replaces the current one in the editor)." : "Load a .scene.json into the world (as a child of the root)."
                        : $"Instance under: {(s.Selected?.Name ?? s.Model.EditedSceneRoot(s.World)?.Name ?? "the root")}  ·  or drag a file from Files into the viewport");
                    ImGui.SetNextItemWidth(520);
                    ImGui.InputTextWithHint("##path", "res://scenes/x.scene.json · prefabs/x.prefab.json · models/x.glb", ref _path, 512);
                    ImGui.SetNextItemWidth(520);
                    ImGui.InputTextWithHint("##flt", $"{Icons.Search} filter", ref _filter, 128);
                    ImGui.BeginChild("pick", new Vector2(520, 240), ImGuiChildFlags.Borders);
                    foreach (var r in ResourceCatalog.Files(s).Where(r => r.Kind is "scene" or "prefab" || (!openScene && r.Kind == "model")).Take(800))
                    {
                        var shown = global::BdvEngine.Project.IsLoaded ? ProjectPaths.Canonical(r.Path) : Path.GetRelativePath(Directory.GetCurrentDirectory(), r.Path);
                        if (_filter.Length > 0 && !shown.Contains(_filter, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (ImGui.Selectable($"{r.Kind,-7} {shown}##{r.Path}", _path == shown, ImGuiSelectableFlags.AllowDoubleClick))
                        {
                            _path = shown;
                            if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                            {
                                Act();
                                break;
                            }
                        }
                    }
                    ImGui.EndChild();
                    if (ImGui.Button(openScene ? "Open" : "Instance", new Vector2(120, 0)) && _path.Length > 0)
                        Act();
                    void Act()
                    {
                        if (openScene)
                        {
                            if (s.Model.IsStandard)
                            {
                                Close();
                                s.OpenScene(_path);
                                return;
                            }
                            try
                            {
                                var n = s.World.LoadScene(_path);
                                s.Undo.Push(new AddNodeCommand(n, s.World.Scene.Root, $"Load {Path.GetFileName(_path)}"), execute: false);
                                s.Select(n);
                                Close();
                            }
                            catch (Exception e) { _error = e.Message; }
                        }
                        else
                        {
                            InstancePath(s, _path);
                            Close();
                        }
                    }
                    break;
                }
            case DialogKind.NewFromTemplate when _template != null:
                {
                    ImGui.SetNextItemWidth(260);
                    ImGui.InputText("Name", ref _name, 128);
                    ImGui.SetNextItemWidth(260);
                    ImGui.InputText("Folder", ref _folder, 256);
                    // C# ⇄ TypeScript (scripts and resource types): same class, same place in ClassDB and the inspector
                    if (EditorTemplates.IsCode(_template) && EditorTemplates.OtherLanguage(_template, s.Model.Templates()) is { } other)
                    {
                        bool ts = _template.Extension == ".ts";
                        ImGui.AlignTextToFramePadding();
                        EditorTheme.Dim("Language");
                        ImGui.SameLine();
                        if (ImGui.RadioButton("C#", !ts) && ts)
                        {
                            _template = other;
                            _preferTs = false;
                        }
                        ImGui.SameLine();
                        if (ImGui.RadioButton("TypeScript", ts) && !ts)
                        {
                            _template = other;
                            _preferTs = true;
                        }
                        EditorTheme.Tooltip("A TypeScript class compiles to a real C# class of the project (tsnet): same exports, signals and inspector.");
                    }
                    var file = Path.Combine(s.ProjectRoot, _folder, _name + _template.Extension);
                    EditorTheme.Dim(CreationSites.Relative(file, s.ProjectRoot));
                    if (_template.Extension == ".ts" && !EditorTemplates.InTsScripts(s.ProjectRoot, file))
                        EditorTheme.Colored(EditorTheme.Warn, "TypeScript scripts compile from scripts/ (scripts/**/*.ts).");
                    if (_template.Extension == ".ts" && !File.Exists(Path.Combine(s.ProjectRoot, "tsconfig.json")))
                        EditorTheme.Dim("The project's first TypeScript script: this also writes tsconfig.json and adds the TypeScript build step to the .csproj.");
                    if (EditorTemplates.IsScript(_template) && s.Selected != null && s.Model.IsStandard)
                        ImGui.Checkbox($"Attach to {s.Selected.Name} once compiled", ref _attachNew);
                    ImGui.BeginChild("preview", new Vector2(520, 200), ImGuiChildFlags.Borders);
                    ImGui.PushFont(EditorTheme.Or(EditorTheme.MonoFont));
                    ImGui.TextUnformatted(_template.Create(_name));
                    ImGui.PopFont();
                    ImGui.EndChild();
                    if (ImGui.Button("Create", new Vector2(120, 0)))
                    {
                        var created = s.CreateFromTemplate(_template, _name, _folder, _attachNew && EditorTemplates.IsScript(_template) ? s.Selected : null);
                        if (created != null)
                        {
                            if (_template.Kind == "scene" && s.Model.IsStandard)
                                s.OpenScene(created);
                            else
                                s.Source.Show(created, 1);
                            Close();
                        }
                        else
                            _error = "Could not create the file (see the Console)";
                    }
                    break;
                }
            case DialogKind.AttachScript:
                {
                    var node = s.Selected;
                    if (node == null)
                    {
                        Close();
                        break;
                    }
                    EditorTheme.Dim($"Attach a script to {node.Name}");
                    ImGui.SetNextItemWidth(520);
                    if (ImGui.IsWindowAppearing())
                        ImGui.SetKeyboardFocusHere();
                    ImGui.InputTextWithHint("##flt", $"{Icons.Search} script name", ref _filter, 128);
                    ImGui.BeginChild("scripts", new Vector2(520, 260), ImGuiChildFlags.Borders);
                    foreach (var t in s.Model.AttachableScripts())
                    {
                        var name = ClassDB.NameOf(t);
                        if (_filter.Length > 0 && !name.Contains(_filter, StringComparison.OrdinalIgnoreCase))
                            continue;
                        bool has = node.Behaviors.Any(b => b.GetType() == t);
                        var exports = ClassDB.ExportsOf(t).Count;
                        if (ImGui.Selectable($"{Icons.Script} {name}{(has ? "  (attached)" : "")}##{t.FullName}", false, ImGuiSelectableFlags.AllowDoubleClick))
                        {
                            s.AddScript(node, t);
                            Close();
                            break;
                        }
                        ImGui.SameLine(300);
                        var src = SourceIndex.FindType(s, t.Name);
                        EditorTheme.Dim($"{exports} export(s) · {t.Namespace}{(src is { } at && at.File.StartsWith(s.ProjectRoot, StringComparison.Ordinal) ? " · " + CreationSites.Relative(at.File, s.ProjectRoot) : "")}");
                    }
                    ImGui.EndChild();
                    if (ImGui.Button($"New Script…", new Vector2(160, 0)))
                    {
                        var tpl = ScriptTemplate(s);
                        if (tpl != null)
                        {
                            Close();
                            OpenNew(tpl, s);
                            _name = string.IsNullOrWhiteSpace(_filter) ? EditorTemplates.Identifier(node.Name) + "Script" : EditorTemplates.Identifier(_filter);
                        }
                    }
                    EditorTheme.Tooltip("Create a new NodeScript (C# or TypeScript) from the template; the editor compiles it and attaches it here");
                    break;
                }
            case DialogKind.ConfirmDiscard:
                {
                    ImGui.TextUnformatted($"{_name} has unsaved edits.");
                    EditorTheme.Dim($"Open {_path}?");
                    if (ImGui.Button("Save and open", new Vector2(140, 0)))
                    {
                        var p = _path;
                        if (s.SaveScene())
                        {
                            Close();
                            s.OpenScene(p, force: true);
                        }
                    }
                    ImGui.SameLine();
                    if (ImGui.Button("Discard edits", new Vector2(140, 0)))
                    {
                        var p = _path;
                        Close();
                        s.OpenScene(p, force: true);
                    }
                    break;
                }
            case DialogKind.Preferences:
                {
                    var st = s.Settings;
                    EditorTheme.Dim("Open-in-editor command ({file} {line} {col}):");
                    ImGui.SetNextItemWidth(520);
                    ImGui.InputText("##cmd", ref st.OpenCommand, 1024);
                    if (ImGui.SmallButton("VS Code"))
                        st.OpenCommand = $"\"{EditorSettings.VsCode}\" -g {{file}}:{{line}}:{{col}}";
                    ImGui.SameLine();
                    if (ImGui.SmallButton("Cursor"))
                        st.OpenCommand = $"\"{EditorSettings.Cursor}\" -g {{file}}:{{line}}:{{col}}";
                    ImGui.SameLine();
                    if (ImGui.SmallButton("Rider"))
                        st.OpenCommand = "rider --line {line} {file}";
                    ImGui.DragFloat("Snap: move (m)", ref st.SnapMove, 0.01f, 0.01f, 100f);
                    ImGui.DragFloat("Snap: rotate (°)", ref st.SnapRotateDeg, 0.5f, 1f, 90f);
                    ImGui.DragFloat("Snap: scale", ref st.SnapScale, 0.01f, 0.01f, 10f);
                    ImGui.Checkbox("Snap to surface while moving", ref st.SnapToSurface);
                    ImGui.Checkbox("Play switches to the game camera", ref st.PlayInGameCamera);
                    ImGui.DragFloat("Step frame (s)", ref st.StepSeconds, 0.001f, 0.001f, 1f);
                    ImGui.DragFloat("Fly speed (m/s)", ref st.FlySpeed, 0.1f, 0.5f, 500f);
                    EditorTheme.Dim($"Settings file: {Path.Combine(EditorSettings.Dir, "settings.json")}");
                    if (ImGui.Button("Done", new Vector2(120, 0)))
                    {
                        st.Save();
                        Close();
                    }
                    break;
                }
        }
        if (_kind != DialogKind.None)
        {
            ImGui.SameLine();
            if (ImGui.Button("Cancel", new Vector2(120, 0)))
                Close();
            if (_error.Length > 0)
                EditorTheme.Colored(EditorTheme.Err, _error);
        }
        ImGui.EndPopup();

        static void Close()
        {
            _kind = DialogKind.None;
            ImGui.CloseCurrentPopup();
        }
    }
}
