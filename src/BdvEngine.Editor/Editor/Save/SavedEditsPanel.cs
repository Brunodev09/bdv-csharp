// [editor-save] The Saved Edits panel, the Ctrl+S dialog and /editor/edits, /editor/overrides: docs/EDITOR.md "Saving inspector edits".
using System.Numerics;
using System.Text.Json.Nodes;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>
/// What Ctrl+S will save in a code-first game, and what it saved as overrides. <b>Unsaved edits</b>: each inspector edit with
/// where it goes (the line of code it traces to, with the diff, or an override) — pick per edit. <b>Overrides</b>: every saved
/// value of <c>editor/overrides.json</c>, live or not (an orphan's node no longer exists: remove it), with the game's own value
/// and Revert. The Ctrl+S dialog shows the same list with the diffs; "Always apply" skips it from then on.
/// </summary>
[EditorPanel("Saved Edits", 35, openByDefault: true, Dock = DockArea.Right, Key = "savededits")]
internal sealed class SavedEditsPanel : FeaturePanel
{
    protected override string Title => "Saved Edits###bdv_savededits";
    protected override Vector2 Padding => new(6, 6);
    private static SavedEditsPanel? _current;
    private bool _dialog;
    /// <summary>The Ctrl+S dialog was drawn this frame (HTTP: <c>edits/dialog</c>).</summary>
    public bool DialogShown
    {
        get; private set;
    }
    private string _ovFilter = "";

    public SavedEditsPanel(EditorShell s) : base(s)
    {
        _current = this;
        EditorApiRoutes.Register("edits", HandleEdits,
            "list (pending inspector edits, traced: where each goes, the diff) | save?mode=auto|code|override&only=i,j | choose?i=&to=code|override|skip | discard | verify (after a save to code: what the reload gave) | dialog?open=1");
        EditorApiRoutes.Register("overrides", HandleOverrides,
            "list (editor/overrides.json: entries, live node, applied, game values, orphans) | revert?path=&member= (all members without member) | remove?node= (an entry by its saved path) | removeorphans | reload | file");
    }

    /// <summary>Ctrl+S in a code-first game: the dialog, or straight to saving when "Always apply" is on.</summary>
    public static void BeginSave(EditorShell s)
    {
        var l = s.Ledger;
        if (!l.Dirty)
        {
            s.Notify("Nothing to save: no inspector edits");
            return;
        }
        if (s.Settings.AlwaysApplySaves || l.Items.Count == 0)
        {
            l.Commit();
            return;
        }
        l.TraceAll();
        if (s.Plugin<SavedEditsPanel>() is { } p)
            p._dialog = true;
        else
            l.Commit();
    }

    protected override void Tick()
    {
        if (_dialog || (Open && Visible))
            S.Ledger.TraceAll();
    }

    protected override void DrawPanel()
    {
        var l = S.Ledger;
        if (!l.Enabled && AuthoringOverrides.Entries.Count == 0)
        {
            EditorTheme.Hint(S.Model.IsStandard
                ? "A standard project saves its scenes (Ctrl+S). While playing, edits you make show here: Ctrl+S keeps them in the edited scene."
                : "Inspector edits of this game show here. Ctrl+S writes each into the code (when one line sets it) or saves it as an override.");
            return;
        }
        // ── unsaved ──
        ImGui.PushFont(EditorTheme.Or(EditorTheme.HeadFont));
        ImGui.TextUnformatted($"Unsaved edits ({l.Items.Count})");
        ImGui.PopFont();
        if (l.Items.Count == 0)
            EditorTheme.Dim(l.OverridesDirty ? "Override changes wait for Ctrl+S." : "None: edit a value in the Inspector.");
        else
        {
            if (ImGui.Button($"Save… (Ctrl+S)"))
                BeginSave(S);
            ImGui.SameLine();
            if (ImGui.Button("Discard"))
            {
                S.Ledger.Clear();
                S.Notify("Unsaved edits forgotten (the values stay until the game sets them again; Ctrl+Z still undoes them)");
            }
            EditorTheme.Tooltip("Forget them for saving. The live values stay as they are.");
            PendingList(compact: false);
        }
        ImGui.Separator();
        OverridesList();
    }

    /// <summary>The Ctrl+S dialog: drawn by the shell every frame (also while this panel's tab is hidden).</summary>
    internal static void DrawPopups(EditorShell s) => s.Plugin<SavedEditsPanel>()?.DrawDialog();

    private void PendingList(bool compact)
    {
        var l = S.Ledger;
        int i = 0;
        foreach (var p in l.Items.ToList())
        {
            ImGui.PushID($"pe{i++}");
            ImGui.TextUnformatted(p.Node?.Name ?? $"static {p.StaticType?.Name}");
            ImGui.SameLine();
            EditorTheme.Colored(EditorTheme.Accent, p.Member);
            if (ImGui.IsItemClicked() && p.Node != null)
                S.Select(p.Node);
            EditorTheme.Tooltip(p.Node != null ? NodePaths.PathOf(p.Node) + "\nclick: select" : $"{p.StaticType?.FullName}.{p.Member} (a static member)");
            ImGui.SameLine();
            EditorTheme.Dim($"{Fmt(p.GameValue)} {Icons.Arrow} {Fmt(p.Current)}");
            // where it goes
            var eff = p.Effective;
            string[] opts = { "auto", "code", "override", "don't save" };
            int cur = (int)p.Choice;
            ImGui.SetNextItemWidth(110);
            if (ImGui.Combo("##to", ref cur, opts, opts.Length))
                p.Choice = (SaveTarget)cur;
            EditorTheme.Tooltip("auto: into the code when one line sets it and that line makes only this object; else an override");
            ImGui.SameLine();
            if (p.TraceTask != null || p.Trace == null)
                EditorTheme.Dim($"tracing {FeatureUi.Spinner}");
            else if (eff == SaveTarget.Code && p.Traced)
            {
                var t = p.Trace!;
                EditorTheme.Colored(EditorTheme.Ok, $"{Icons.Code} code: {CreationSites.Relative(t["file"]!.ToString(), S.ProjectRoot)}:{t["line"]}");
                if (ImGui.IsItemClicked())
                    S.Source.Show(t["file"]!.ToString(), t["line"]!.GetValue<int>(), t["col"]?.GetValue<int>() ?? 1);
                EditorTheme.Tooltip(string.Join("\n", (t["steps"] as JsonArray ?? new JsonArray()).Select(x => x?.ToString())) + "\nclick: show the line");
            }
            else if (eff == SaveTarget.Override)
            {
                EditorTheme.Colored(EditorTheme.Override, $"override");
                var why = p.Traced ? (p.SiteCount > 1 ? $"one line makes {p.SiteCount} of these: writing it there changes all of them" : "the code sets it as a class default")
                                   : p.Trace?["why"]?.ToString() ?? p.Why ?? "";
                if (why.Length > 0)
                    EditorTheme.Tooltip(why);
            }
            else
                EditorTheme.Colored(EditorTheme.Warn, $"{Icons.Warning} not saved: {p.Why ?? p.Trace?["why"]?.ToString() ?? "no line of code sets it, and a " + p.Acc.Type.Name + " can't be an override"}");
            if (!compact && eff == SaveTarget.Code && p.Traced)
                DiffBlock(l.Diff(p));
            else if (compact && eff == SaveTarget.Code && p.Traced)
                DiffBlock(l.Diff(p));
            else if (eff == SaveTarget.Override && !compact && p.Trace?["why"] is { } w)
            {
                ImGui.PushTextWrapPos(0);
                EditorTheme.Dim("  " + w);
                ImGui.PopTextWrapPos();
            }
            ImGui.PopID();
            ImGui.Spacing();
        }
    }

    private static void DiffBlock(string diff)
    {
        if (diff.Length == 0)
            return;
        ImGui.PushFont(EditorTheme.Or(EditorTheme.MonoFont));
        foreach (var line in diff.Split('\n'))
        {
            var c = line.StartsWith("- ") ? EditorTheme.Err : line.StartsWith("+ ") ? EditorTheme.Ok : EditorTheme.TextDim;
            ImGui.PushTextWrapPos(0);
            EditorTheme.Colored(c, line);
            ImGui.PopTextWrapPos();
        }
        ImGui.PopFont();
    }

    private void OverridesList()
    {
        var entries = AuthoringOverrides.Entries;
        ImGui.PushFont(EditorTheme.Or(EditorTheme.HeadFont));
        ImGui.TextUnformatted($"Overrides ({entries.Sum(e => e.Values.Count)})");
        ImGui.PopFont();
        ImGui.SameLine();
        EditorTheme.Dim(AuthoringOverrides.FilePath != null ? CreationSites.Relative(AuthoringOverrides.FilePath, S.ProjectRoot) + (S.Ledger.OverridesDirty ? "  ● unsaved" : "") : "(no project folder)");
        EditorTheme.Tooltip("Applied by the engine every time the game builds the node — in the editor and in a plain run. Commit it with the project.");
        if (AuthoringOverrides.LoadError is { } le)
            EditorTheme.Colored(EditorTheme.Err, le);
        if (entries.Count == 0)
        {
            EditorTheme.Dim("None. Edits that don't trace to one line of code are saved here.");
            return;
        }
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##ovf", $"{Icons.Search} filter", ref _ovFilter, 100);
        int orphans = 0;
        int i = 0;
        foreach (var e in entries.ToList())
        {
            if (_ovFilter.Length > 0 && !e.Node.Contains(_ovFilter, StringComparison.OrdinalIgnoreCase) && !e.Values.Keys.Any(k => k.Contains(_ovFilter, StringComparison.OrdinalIgnoreCase)))
                continue;
            ImGui.PushID($"ov{i++}");
            var node = AuthoringOverrides.Find(S.World, e);
            if (node == null)
                orphans++;
            var color = node != null ? EditorTheme.Override : EditorTheme.TextDim;
            EditorTheme.Colored(color, (node != null ? Icons.Dot : Icons.Warning) + " " + e.Node);
            if (node != null && ImGui.IsItemClicked())
                S.Select(node);
            EditorTheme.Tooltip(node != null ? $"made at {e.Site} · applied {e.Applied}× this run · click: select" : $"no node at this path now (made at {e.Site}): built later, streamed out, or gone from the code — remove it if it's gone");
            ImGui.SameLine();
            if (ImGui.SmallButton(node != null ? "Revert all" : e.IsStatic ? "Revert" : "Remove"))
            {
                if (node != null)
                    S.Ledger.RevertOverride(node, null);
                else
                    S.Ledger.RemoveEntry(e.Node);
            }
            foreach (var (m, v) in e.Values)
            {
                ImGui.TextUnformatted("    " + m + " = ");
                ImGui.SameLine(0, 0);
                EditorTheme.Colored(EditorTheme.Override, v?.ToJsonString() ?? "null");
                if (node != null && AuthoringOverrides.TryGetOriginal(node, m, out var g))
                {
                    ImGui.SameLine();
                    EditorTheme.Dim($"(game: {Fmt(g)})");
                }
                if (e.Errors.TryGetValue(m, out var err))
                {
                    ImGui.SameLine();
                    EditorTheme.Colored(EditorTheme.Err, err);
                }
                // the game keeps setting it: an override can't hold it
                if (node != null && e.Applied > 0 && LiveDiffers(node, m, v))
                {
                    ImGui.SameLine();
                    EditorTheme.Colored(EditorTheme.Warn, Icons.Warning);
                    EditorTheme.Tooltip("The game sets this value again after it was applied (every frame?): an override can't hold it. Write it into the code instead.");
                }
                ImGui.SameLine();
                if (ImGui.SmallButton($"×##{m}"))
                {
                    if (node != null)
                        S.Ledger.RevertOverride(node, m);
                    else
                        S.Ledger.RemoveEntry(e.Node);
                }
                EditorTheme.Tooltip(node != null ? "Revert to the game's value (Ctrl+S writes the file; undoable)" : "Remove (Ctrl+S writes the file; undoable)");
            }
            ImGui.PopID();
        }
        if (orphans > 0 && ImGui.SmallButton($"Remove {orphans} orphan(s)"))
            foreach (var e in entries.Where(e => AuthoringOverrides.Find(S.World, e) == null).ToList())
                S.Ledger.RemoveEntry(e.Node);
        if (S.Ledger.OverridesDirty)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("Save overrides"))
                S.Ledger.Commit();
        }
    }

    private static bool LiveDiffers(SimObject node, string member, JsonNode? v)
    {
        try
        {
            var acc = MemberPath.Resolve(null, node, member);
            return !JsonNode.DeepEquals(AuthoringOverrides.ToJson(acc.Get()), v);
        }
        catch { return false; }
    }

    internal static string Fmt(object? v) => AuthoringOverrides.ToJsonSafe(v)?.ToJsonString() ?? v?.ToString() ?? "null";

    // ═════════════════════════════════════════════════════════════════════
    //  the Ctrl+S dialog
    // ═════════════════════════════════════════════════════════════════════

    private void DrawDialog()
    {
        if (_dialog && !ImGui.IsPopupOpen("Save inspector edits##saveedits"))
            ImGui.OpenPopup("Save inspector edits##saveedits");
        var vp = ImGui.GetMainViewport();
        float rows = S.Ledger.Items.Sum(p => p.Effective == SaveTarget.Code && p.Traced ? 4.2f : 2.2f);
        ImGui.SetNextWindowSize(new Vector2(MathF.Min(900, vp.WorkSize.X * 0.8f), MathF.Min(MathF.Min(620, vp.WorkSize.Y * 0.75f), 150 + rows * ImGui.GetTextLineHeightWithSpacing())), ImGuiCond.Appearing);
        bool open = true;
        DialogShown = false;
        if (ImGui.BeginPopupModal("Save inspector edits##saveedits", ref open))
        {
            if (!_dialog)
            {
                ImGui.CloseCurrentPopup();
                ImGui.EndPopup();
                return;
            }   // closed over HTTP
            DialogShown = true;
            var l = S.Ledger;
            EditorTheme.Dim("Each edit goes into the line of code that sets it (diff below), or into editor/overrides.json when no single line does.");
            ImGui.BeginChild("##sl", new Vector2(0, -ImGui.GetFrameHeightWithSpacing() * 1.6f), ImGuiChildFlags.Borders);
            PendingList(compact: true);
            if (l.OverridesDirty)
                EditorTheme.Colored(EditorTheme.Override, "Override changes (reverts / removals) are written too.");
            ImGui.EndChild();
            bool always = S.Settings.AlwaysApplySaves;
            if (ImGui.Checkbox("Always apply without asking", ref always))
            {
                S.Settings.AlwaysApplySaves = always;
                S.Settings.Save();
            }
            ImGui.SameLine();
            bool tracing = l.Items.Any(p => p.Trace == null);
            ImGui.BeginDisabled(tracing);
            if (ImGui.Button(tracing ? $"Tracing {FeatureUi.Spinner}" : "Save"))
            {
                _dialog = false;
                ImGui.CloseCurrentPopup();
                l.Commit();
            }
            ImGui.EndDisabled();
            ImGui.SameLine();
            if (ImGui.Button("Cancel") || ImGui.IsKeyPressed(ImGuiKey.Escape))
            {
                _dialog = false;
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }
        if (!open)
            _dialog = false;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  HTTP
    // ═════════════════════════════════════════════════════════════════════

    private static JsonObject PendingJson(EditorShell s, EditLedger.Pending p, int i) => new()
    {
        ["i"] = i,
        ["node"] = p.Node != null ? NodePaths.PathOf(p.Node) : null,
        ["identity"] = p.Identity,
        ["site"] = p.Node != null ? AuthoringOverrides.SiteOf(p.Node) : null,
        ["member"] = p.Member,
        ["game"] = AuthoringOverrides.ToJsonSafe(p.GameValue),
        ["value"] = AuthoringOverrides.ToJsonSafe(p.Current),
        ["choice"] = p.Choice.ToString().ToLowerInvariant(),
        ["to"] = p.Effective.ToString().ToLowerInvariant(),
        ["siteCount"] = p.SiteCount,
        ["trace"] = p.Trace?.DeepClone(),
        ["diff"] = s.Ledger.Diff(p),
        ["canOverride"] = p.CanOverride,
    };

    private static JsonObject HandleEdits(EditorShell s, string cmd, IDictionary<string, string> q)
    {
        var l = s.Ledger;
        switch (cmd)
        {
            case "" or "list":
                l.TraceAllNow();
                return new JsonObject
                {
                    ["enabled"] = l.Enabled,
                    ["dirty"] = l.Dirty,
                    ["overridesDirty"] = l.OverridesDirty,
                    ["edits"] = new JsonArray(l.Items.Select((p, i) => (JsonNode)PendingJson(s, p, i)).ToArray()),
                };
            case "choose":
                {
                    int i = EditorApiRoutes.I(q, "i") ?? throw new ArgumentException("i= is required");
                    var to = EditorApiRoutes.Q(q, "to") ?? "auto";
                    l.Items[i].Choice = to switch
                    {
                        "code" => SaveTarget.Code,
                        "override" => SaveTarget.Override,
                        "skip" => SaveTarget.Skip,
                        _ => SaveTarget.Auto
                    };
                    return PendingJson(s, l.Items[i], i);
                }
            case "save":
                {
                    var mode = EditorApiRoutes.Q(q, "mode") ?? "auto";
                    var force = mode switch
                    {
                        "code" => SaveTarget.Code,
                        "override" => SaveTarget.Override,
                        _ => SaveTarget.Auto
                    };
                    HashSet<int>? only = EditorApiRoutes.Q(q, "only") is { } o ? o.Split(',').Select(int.Parse).ToHashSet() : null;
                    var items = l.Items.ToList();
                    var res = l.Commit(force, only != null ? p => only.Contains(items.IndexOf(p)) : null);
                    return res ?? new JsonObject { ["nothing"] = true };
                }
            case "discard":
                l.Clear();
                return new JsonObject { ["pending"] = 0 };
            case "verify":
                return new JsonObject { ["results"] = l.VerifyResults.DeepClone(), ["last"] = l.LastSave?.DeepClone() };
            case "dialog":
                {
                    if (s.Plugin<SavedEditsPanel>() is { } p)
                    {
                        p._dialog = EditorApiRoutes.Q(q, "open") is not ("0" or "false");
                        if (p._dialog)
                            l.TraceAll();
                        p.Focus();
                    }
                    return new JsonObject { ["open"] = s.Plugin<SavedEditsPanel>()?._dialog, ["shown"] = s.Plugin<SavedEditsPanel>()?.DialogShown };
                }
        }
        throw new ArgumentException($"unknown edits command '{cmd}'");
    }

    private static JsonObject HandleOverrides(EditorShell s, string cmd, IDictionary<string, string> q)
    {
        switch (cmd)
        {
            case "" or "list":
                return new JsonObject
                {
                    ["file"] = AuthoringOverrides.FilePath,
                    ["exists"] = AuthoringOverrides.FilePath != null && File.Exists(AuthoringOverrides.FilePath),
                    ["dirty"] = s.Ledger.OverridesDirty,
                    ["loadError"] = AuthoringOverrides.LoadError,
                    ["appliedValues"] = AuthoringOverrides.AppliedValues,
                    ["entries"] = new JsonArray(AuthoringOverrides.Entries.Select(e =>
                    {
                        var node = AuthoringOverrides.Find(s.World, e);
                        var game = new JsonObject();
                        if (node != null)
                        foreach (var m in e.Values.Keys)
                        if (AuthoringOverrides.TryGetOriginal(node, m, out var g))
                            game[m] = AuthoringOverrides.ToJsonSafe(g);
                        var live = new JsonObject();
                        if (node != null)
                        foreach (var m in e.Values.Keys)
                        {
                            try
                            {
                                live[m] = AuthoringOverrides.ToJsonSafe(MemberPath.Resolve(s, node, m).Get());
                            }
                            catch { }
                        }
                        return (JsonNode)new JsonObject
                        {
                            ["node"] = e.Node,
                            ["site"] = e.Site,
                            ["values"] = new JsonObject(e.Values.Select(kv => KeyValuePair.Create(kv.Key, kv.Value?.DeepClone()))),
                            ["live"] = node != null ? NodePaths.PathOf(node) : null,
                            ["orphan"] = node == null,
                            ["applied"] = e.Applied,
                            ["game"] = game,
                            ["now"] = live,
                            ["errors"] = new JsonObject(e.Errors.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))),
                        };
                    }).ToArray()),
                };
            case "revert":
                {
                    var path = EditorApiRoutes.Q(q, "path") ?? throw new ArgumentException("path= is required");
                    var node = NodePaths.Find(s.World, path) ?? throw new ArgumentException($"no node at {path}");
                    bool ok = s.Ledger.RevertOverride(node, EditorApiRoutes.Q(q, "member"));
                    return new JsonObject { ["reverted"] = ok, ["dirty"] = s.Ledger.OverridesDirty };
                }
            case "remove":
                {
                    var n = EditorApiRoutes.Q(q, "node") ?? throw new ArgumentException("node= (the saved path) is required");
                    return new JsonObject { ["removed"] = s.Ledger.RemoveEntry(n), ["dirty"] = s.Ledger.OverridesDirty };
                }
            case "removeorphans":
                {
                    int n = 0;
                    foreach (var e in AuthoringOverrides.Entries.Where(e => AuthoringOverrides.Find(s.World, e) == null).ToList())
                    if (s.Ledger.RemoveEntry(e.Node))
                        n++;
                    return new JsonObject { ["removed"] = n };
                }
            case "reload":
                AuthoringOverrides.Load();
                AuthoringOverrides.Pump(s.World);
                s.Ledger.MarkOverridesSaved();
                return new JsonObject { ["entries"] = AuthoringOverrides.Entries.Count };
            case "file":
                return new JsonObject { ["file"] = AuthoringOverrides.FilePath, ["text"] = AuthoringOverrides.FilePath != null && File.Exists(AuthoringOverrides.FilePath) ? File.ReadAllText(AuthoringOverrides.FilePath) : null };
        }
        throw new ArgumentException($"unknown overrides command '{cmd}'");
    }
}
