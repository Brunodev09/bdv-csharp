using System.Collections;
using System.Numerics;
using System.Reflection;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>A value the inspector edits: a getter, an optional setter (null = read-only), its metadata and an undo key.</summary>
public sealed class Slot
{
    public required string Label;
    public required Type Type;
    public required Func<object?> Get;
    public Action<object?>? Set;
    public MemberDesc? Desc;
    public object? Key;            // (target, member) — consecutive edits of one slot merge into one undo step
    public string? Tooltip;
    public bool Overridden;
    public Action? Revert;
    /// <summary>The node whose scene an edit dirties (the inspected node, for its scripts/components).</summary>
    public SimObject? Node;
    /// <summary>The object that owns the value (resource dirty tracking).</summary>
    public object? Owner;
}

/// <summary>
/// Reflection-driven property editor: a two-column (label | value) table, typed widgets (numbers with ranges, vectors,
/// colours, enums, quaternions as three.js XYZ Euler, strings, nullable, resources with a picker), nested objects and
/// collections that expand in place, links to nodes and to other objects. Every edit is undoable.
/// <para>Only fields and auto-properties are read every frame; computed properties sit in a collapsed "Computed"
/// row and are evaluated only while it is open (a getter can be expensive or have side effects).</para>
/// </summary>
public sealed class ObjectInspector
{
    private readonly EditorShell _s;
    private readonly HashSet<string> _open = new();
    private readonly Dictionary<string, int> _pageSize = new();
    private int _depthGuard;
    public const int MaxDepth = 10;

    public ObjectInspector(EditorShell s) => _s = s;

    /// <summary>The node being inspected — edits made through this inspector dirty its scene.</summary>
    public SimObject? ContextNode;

    // ═════════════════════════════════════════════════════════════════════
    //  tables
    // ═════════════════════════════════════════════════════════════════════

    public static bool BeginProps(string id)
    {
        var flags = ImGuiTableFlags.Resizable | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.NoSavedSettings;
        if (!ImGui.BeginTable(id, 2, flags))
            return false;
        ImGui.TableSetupColumn("name", ImGuiTableColumnFlags.WidthStretch, 0.40f);
        ImGui.TableSetupColumn("value", ImGuiTableColumnFlags.WidthStretch, 0.60f);
        return true;
    }

    public static void EndProps() => ImGui.EndTable();

    /// <summary>A read-only "label | text" row.</summary>
    public static void InfoRow(string label, string value, Vector4? color = null, string? tip = null)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.AlignTextToFramePadding();
        EditorTheme.Dim(label);
        if (tip != null)
            EditorTheme.Tooltip(tip);
        ImGui.TableSetColumnIndex(1);
        ImGui.AlignTextToFramePadding();
        if (color is { } c)
            EditorTheme.Colored(c, value);
        else
            ImGui.TextUnformatted(value);
        if (value.Length > 40 && ImGui.IsItemHovered())
            EditorTheme.TipNow(value);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  objects
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>All members of <paramref name="obj"/> as rows (call inside <see cref="BeginProps"/>).</summary>
    public void Members(object obj, string id, SimObject? node = null, ICollection<string>? skip = null, bool exportsOnly = false)
    {
        if (_depthGuard > MaxDepth)
        {
            InfoRow("…", "(too deep)");
            return;
        }
        var type = obj.GetType();
        var members = _s.Model.Members(type);
        bool anyExport = members.Any(m => m.IsExport);
        string? category = null;
        List<MemberDesc>? computed = null;
        List<MemberDesc>? others = null;
        foreach (var m in members)
        {
            if (skip != null && skip.Contains(m.Name))
                continue;
            if (!m.IsPlain)
            {
                (computed ??= new()).Add(m);
                continue;
            }
            if (anyExport && !m.IsExport)
            {
                (others ??= new()).Add(m);
                continue;
            }
            if (m.Category != null && m.Category != category)
            {
                category = m.Category;
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.Accent);
                ImGui.TextUnformatted(category);
                ImGui.PopStyleColor();
            }
            Member(obj, m, id, node);
        }
        if (others != null && !exportsOnly)
            Group($"Other members ({others.Count})", id + ".others", () => { foreach (var m in others) Member(obj, m, id, node); });
        if (computed != null && !exportsOnly)
            Group($"Computed ({computed.Count})", id + ".computed", () => { foreach (var m in computed) Member(obj, m, id, node); },
                  "Properties with code in their getter: evaluated only while this is open.");
    }

    private void Group(string label, string id, Action body, string? tip = null)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        bool open = ImGui.TreeNodeEx($"{label}##{id}", ImGuiTreeNodeFlags.SpanFullWidth);
        if (tip != null)
            EditorTheme.Tooltip(tip);
        if (!open)
            return;
        body();
        ImGui.TreePop();
    }

    public void Member(object obj, MemberDesc m, string id, SimObject? node)
    {
        var slot = new Slot
        {
            Label = m.Label,
            Type = m.Type,
            Desc = m,
            Get = () => m.Get(obj),
            Set = m.CanWrite ? v => { m.Set(obj, v); } : null,
            Key = (obj, m.Name),
            Tooltip = m.Tooltip,
            Node = node ?? ContextNode,
            Owner = obj,
        };
        if (obj.GetType().IsValueType)
            slot.Set = null;   // a boxed struct copy: edit through the parent instead
        if (node == null && !_s.Model.IsStandard && ContextNode != null)
            node = ContextNode;   // [editor-save] a code-first node's materials / components: its saved overrides
        if (node != null && _s.Model.IsOverridden(node, obj, m))
        {
            slot.Overridden = true;
            slot.Revert = () =>
            {
                object? before = null, after = null;
                try
                {
                    before = m.Get(obj);
                }
                catch { }
                if (!_s.Model.RevertOverride(node, obj, m))
                {
                    _s.Notify($"Can't revert {m.Label} here", EditorTheme.Warn);
                    return;
                }
                if (!_s.Model.IsStandard)
                {
                    _s.Notify($"{m.Label}: back to the game's value (Ctrl+S writes editor/overrides.json)");
                    return;
                }   // [editor-save] (its own undo step)
                try
                {
                    after = m.Get(obj);
                }
                catch { }
                if (m.CanWrite)
                    _s.Undo.Push(new SetValueCommand($"Revert {m.Label}", v => m.Set(obj, v), before, after) { Node = node, Target = obj }, execute: false);
                _s.Notify($"{m.Label} reverted to the scene's value");
            };
        }
        Row(slot, id + "." + m.Name);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  one row
    // ═════════════════════════════════════════════════════════════════════

    public void Row(Slot slot, string id)
    {
        object? value;
        string? error = null;
        try
        {
            value = slot.Get();
        }
        catch (Exception e) { value = null; error = (e.InnerException ?? e).Message; }

        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.PushID(id);
        bool expandable = error == null && value != null && IsExpandable(value, slot);
        bool open = false;
        var labelColor = slot.Overridden ? EditorTheme.Override : slot.Desc?.IsExport == true ? EditorTheme.Text : EditorTheme.TextDim;
        ImGui.PushStyleColor(ImGuiCol.Text, labelColor);
        if (expandable)
        {
            open = ImGui.TreeNodeEx($"{slot.Label}##lbl", ImGuiTreeNodeFlags.SpanFullWidth | (_open.Contains(id) ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None));
            if (open)
                _open.Add(id);
            else
                _open.Remove(id);
        }
        else
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(slot.Label);
        }
        ImGui.PopStyleColor();
        var tip = slot.Tooltip ?? (slot.Desc != null ? $"{slot.Desc.Name} : {ReflectionEditorModel.ShortType(slot.Type)}{(slot.Set == null ? "  (read-only)" : "")}" : null);
        if (tip != null)
            EditorTheme.Tooltip(tip);
        if (slot.Revert != null && ImGui.BeginPopupContextItem("revert"))
        {
            if (ImGui.MenuItem(_s.Model.IsStandard ? "Revert to scene value" : "Revert to the game's value"))
                slot.Revert();
            ImGui.EndPopup();
        }

        ImGui.TableSetColumnIndex(1);
        ImGui.SetNextItemWidth(-float.Epsilon);
        if (error != null)
            EditorTheme.Colored(EditorTheme.Err, $"(threw: {error})");
        else if (expandable)
            Summary(value!, slot, id);
        else
            Widget(slot, value, id);
        ImGui.PopID();

        if (open)
        {
            _depthGuard++;
            try
            {
                Expand(value!, slot, id);
            }
            finally { _depthGuard--; ImGui.TreePop(); }
        }
    }

    private static bool IsExpandable(object v, Slot? slot = null)
    {
        if (slot?.Desc?.Export is { Kind: ExportKind.Node or ExportKind.Resource })
            return false;
        var t = v.GetType();
        if (v is string || t.IsPrimitive || t.IsEnum || v is decimal)
            return false;
        if (v is Vector2 or Vector3 or Vector4 or Quaternion or Color or Delegate or SimObject or Type or MemberInfo or Texture)
            return false;
        if (v is Matrix4x4)
            return true;
        if (t.IsValueType && Nullable.GetUnderlyingType(t) != null)
            return false;
        if (t.IsValueType)
            return MemberCache.For(t).Count > 0;
        return true;
    }

    private void Summary(object v, Slot slot, string id)
    {
        string text;
        switch (v)
        {
            case Array a:
                text = $"{ElementName(v.GetType())}[{a.Length}]";
                break;
            case ICollection c:
                text = $"{ReflectionEditorModel.ShortType(v.GetType())}  ({c.Count})";
                break;
            case not null when ListView.Of(v) is { } gl:
                text = $"{ReflectionEditorModel.ShortType(v.GetType())}  ({gl.Count})";
                break;   // JsArray<T> (TS arrays)
            case Material m:
                text = $"{Icons.Mesh} {m.Name}  ({m.Shading})";
                break;
            case Mesh me:
                text = $"{me.VertexCount:N0} verts, {(me.IndexCount > 0 ? me.IndexCount / 3 : me.VertexCount / 3):N0} tris";
                break;
            case Matrix4x4 mx:
                text = Matrix4x4.Decompose(mx, out var sc, out _, out var tr) ? $"T({tr.X:0.##}, {tr.Y:0.##}, {tr.Z:0.##}) S({sc.X:0.##})" : "matrix";
                break;
            default:
                {
                    var ts = SafeToString(v);
                    var tn = ReflectionEditorModel.ShortType(v.GetType());
                    text = ts == null || ts == v.GetType().FullName || ts == v.GetType().Name ? tn : $"{tn}  {Trunc(ts, 60)}";
                    if (v is IInspectable ii)
                        text = ii.InspectorTitle;
                    else if (Inspectables.IsInspectable(v.GetType()))
                        text = Inspectables.TitleOf(v);
                    break;
                }
        }
        ImGui.AlignTextToFramePadding();
        EditorTheme.Dim(text);
        if (slot.Desc?.Export is { Kind: ExportKind.Array } ae && slot.Set != null && ListView.Of(v) is { } list)
        {
            ImGui.SameLine();
            if (EditorTheme.IconButton($"+##add{id}", "Add an element"))
            {
                var items = list.Cast<object?>().ToList();
                var et = ae.ElementType ?? typeof(object);
                items.Add(et.IsValueType ? Activator.CreateInstance(et) : et == typeof(string) ? "" : null);
                Commit(slot, v, items);
            }
            ImGui.SameLine();
            ImGui.BeginDisabled(list.Count == 0);
            if (EditorTheme.IconButton($"\u2212##rm{id}", "Remove the last element"))
            {
                var items = list.Cast<object?>().ToList();
                items.RemoveAt(items.Count - 1);
                Commit(slot, v, items);
            }
            ImGui.EndDisabled();
        }
        if (!v.GetType().IsValueType && v is not ICollection && ListView.Of(v) == null)
        {
            ImGui.SameLine();
            if (EditorTheme.IconButton($"{Icons.Link}##go", "Inspect this object on its own (Alt+← to come back)"))
                _s.InspectObject(v);
            var node = v is IInspectable { InspectorNode: { } nn } ? nn : null;
            if (node != null)
            {
                ImGui.SameLine();
                if (EditorTheme.IconButton($"{Icons.Target}##node", $"Select node {node.Name}"))
                    _s.Select(node);
            }
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  [Export] rows: node references, res:// resources, arrays, hints
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Widgets that need the engine's export information. Returns false to fall through to the generic widgets.</summary>
    private bool ExportWidget(Slot slot, ExportInfo e, object? value, bool ro)
    {
        switch (e.Kind)
        {
            case ExportKind.Node:
                NodePicker(slot, e, value, ro);
                return true;
            case ExportKind.Resource:
                ResPicker(slot, e, value, ro);
                return true;
            case ExportKind.String when e.Attribute.Hint == "multiline":
                {
                    string t = value as string ?? "";
                    if (ImGui.InputTextMultiline("##ml", ref t, 100_000, new Vector2(-1, ImGui.GetTextLineHeight() * 4)) && !ro)
                        Commit(slot, value, t);
                    return true;
                }
            case ExportKind.Vector3 when e.Attribute.Hint == "color" && value is Vector3 c3:
                if (ImGui.ColorEdit3("##c3", ref c3, ImGuiColorEditFlags.Float | ImGuiColorEditFlags.HDR) && !ro)
                    Commit(slot, value, c3);
                return true;
            case ExportKind.Vector4 when e.Attribute.Hint == "color" && value is Vector4 c4:
                if (ImGui.ColorEdit4("##c4", ref c4, ImGuiColorEditFlags.Float | ImGuiColorEditFlags.HDR | ImGuiColorEditFlags.AlphaBar) && !ro)
                    Commit(slot, value, c4);
                return true;
            case ExportKind.Int when value is int iv && e.Step >= 1 && e.Attribute.HasRange:
                if (ImGui.SliderInt("##i", ref iv, (int)e.Min!.Value, (int)e.Max!.Value) && !ro)
                    Commit(slot, value, iv);
                return true;
            case ExportKind.Float when value is float fv && e.Attribute.HasRange && e.Step > 0:
                {
                    if (ImGui.SliderFloat("##f", ref fv, e.Min!.Value, e.Max!.Value, "%.3f") && !ro)
                        Commit(slot, value, MathF.Round(fv / e.Step) * e.Step);
                    return true;
                }
        }
        return false;
    }

    /// <summary>A node reference: shows the path, picks from the edited scene (or drag a row from the Scene tree onto it).</summary>
    private void NodePicker(Slot slot, ExportInfo e, object? value, bool ro)
    {
        var from = slot.Owner is NodeScript ns && ns.IsAttached ? ns.Node : slot.Node;
        SimObject? target = value switch
        {
            SimObject so => so,
            NodeScript s2 when s2.IsAttached => s2.Node,
            _ => null
        };
        string text = target == null ? "(none)" : from != null && from.GetPathTo(target) is { } rel ? rel : target.Name;
        if (target != null)
        {
            if (EditorTheme.LinkText($"{Icons.Node} {Trunc(text, 34)}", target.GetPath()))
                _s.Select(target);
            ImGui.SameLine();
        }
        if (ro)
            return;
        if (EditorTheme.IconButton($"{Icons.Down}##np", $"Pick a node{(e.Type != typeof(SimObject) ? $" with a {e.Type.Name} script" : "")}"))
        {
            _nodeFilter = "";
            ImGui.OpenPopup("nodepick");
        }
        if (target != null)
        {
            ImGui.SameLine();
            if (EditorTheme.IconButton($"{Icons.Error}##nclr", "Clear"))
                Commit(slot, value, null);
        }
        // drop a Scene-tree row here
        if (ImGui.BeginDragDropTarget())
        {
            unsafe
            {
                var p = ImGui.AcceptDragDropPayload("BDV_NODE");
                if (p.NativePtr != null && _s.Tree.Dragged is { } dropped)
                    SetNodeRef(slot, e, value, from, dropped);
            }
            ImGui.EndDragDropTarget();
        }
        if (!ImGui.BeginPopup("nodepick"))
            return;
        ImGui.SetNextItemWidth(260);
        ImGui.InputTextWithHint("##nf", "filter", ref _nodeFilter, 64);
        var scene = _s.Model.EditedSceneRoot(_s.World) ?? _s.World.Scene.Root;
        int shown = 0;
        foreach (var n in scene.Descendants())
        {
            if (shown > 300)
                break;
            if (e.Type != typeof(SimObject) && !n.Scripts.Any(x => e.Type.IsInstanceOfType(x)))
                continue;
            if (_nodeFilter.Length > 0 && !n.Name.Contains(_nodeFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            shown++;
            var path = from != null ? from.GetPathTo(n) ?? n.GetPath() : n.GetPath();
            if (ImGui.Selectable($"{n.Name}    ({path})##{n.GetHashCode()}", ReferenceEquals(n, target)))
            {
                SetNodeRef(slot, e, value, from, n);
                ImGui.CloseCurrentPopup();
            }
        }
        if (shown == 0)
            EditorTheme.Dim("No matching node.");
        ImGui.EndPopup();
    }

    private string _nodeFilter = "";

    private void SetNodeRef(Slot slot, ExportInfo e, object? old, SimObject? from, SimObject node)
    {
        object? v = e.Type == typeof(SimObject) ? node : node.Scripts.FirstOrDefault(x => e.Type.IsInstanceOfType(x));
        if (v == null)
        {
            _s.Notify($"{node.Name} has no {e.Type.Name} script", EditorTheme.Warn);
            return;
        }
        Commit(slot, old, v);
    }

    /// <summary>A <c>res://</c> resource: material, scene, environment preset or data resource of the right type.</summary>
    private void ResPicker(Slot slot, ExportInfo e, object? value, bool ro)
    {
        string text = value == null ? "(none)" : global::BdvEngine.Resources.PathOf(value) ?? (value is Material m ? m.Name : SafeToString(value) ?? "?");
        if (value is Resource r && r.ResourcePath is { } rp)
        {
            if (EditorTheme.LinkText($"{Icons.File} {Trunc(rp.Replace("res://", ""), 34)}", "Inspect this resource"))
                _s.InspectObject(value);
        }
        else if (value is Material mat)
        {
            if (EditorTheme.LinkText($"{Icons.Mesh} {Trunc(text.Replace("res://", ""), 34)}", "Inspect the material"))
                _s.InspectObject(mat);
        }
        else
            EditorTheme.Dim(Trunc(text, 34));
        if (ro)
            return;
        ImGui.SameLine();
        if (EditorTheme.IconButton($"{Icons.Down}##rp", $"Pick a {ClassDB.NameOf(e.Type)}"))
        {
            _nodeFilter = "";
            ImGui.OpenPopup("respick2");
        }
        if (value != null)
        {
            ImGui.SameLine();
            if (EditorTheme.IconButton($"{Icons.Error}##rclr", "Clear"))
                Commit(slot, value, null);
        }
        if (ImGui.BeginDragDropTarget())
        {
            unsafe
            {
                var p = ImGui.AcceptDragDropPayload("BDV_FILE");
                if (p.NativePtr != null && _s.Files.DraggedPath is { } f)
                    AssignResource(slot, e, value, f);
            }
            ImGui.EndDragDropTarget();
        }
        if (!ImGui.BeginPopup("respick2"))
            return;
        ImGui.SetNextItemWidth(300);
        ImGui.InputTextWithHint("##rf", "filter", ref _nodeFilter, 64);
        int shown = 0;
        foreach (var path in ResourceCatalog.ResPaths(_s, e.Type))
        {
            if (_nodeFilter.Length > 0 && !path.Contains(_nodeFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            if (shown++ > 300)
                break;
            if (ImGui.Selectable(path.Replace("res://", ""), text == path))
            {
                AssignResource(slot, e, value, path);
                ImGui.CloseCurrentPopup();
            }
        }
        if (shown == 0)
            EditorTheme.Dim($"No {ClassDB.NameOf(e.Type)} files in the project.");
        ImGui.EndPopup();
    }

    private void AssignResource(Slot slot, ExportInfo e, object? old, string path)
    {
        try
        {
            Commit(slot, old, global::BdvEngine.Resources.Load(ProjectPaths.Canonical(path), e.Type));
        }
        catch (Exception ex) { _s.Notify($"Can't load {path}: {ex.Message}", EditorTheme.Err); }
    }

    private static string ElementName(Type t) => ReflectionEditorModel.ShortType(t.GetElementType() ?? typeof(object));

    private void Expand(object v, Slot parent, string id)
    {
        switch (v)
        {
            case Matrix4x4 mx:
                for (int r = 0; r < 4; r++)
                    InfoRow($"row {r}", r switch
                    {
                        0 => $"{mx.M11:0.###}  {mx.M12:0.###}  {mx.M13:0.###}  {mx.M14:0.###}",
                        1 => $"{mx.M21:0.###}  {mx.M22:0.###}  {mx.M23:0.###}  {mx.M24:0.###}",
                        2 => $"{mx.M31:0.###}  {mx.M32:0.###}  {mx.M33:0.###}  {mx.M34:0.###}",
                        _ => $"{mx.M41:0.###}  {mx.M42:0.###}  {mx.M43:0.###}  {mx.M44:0.###}",
                    });
                return;
            case IDictionary dict:
                ExpandDictionary(dict, id);
                return;
            case IList list:
                ExpandList(list, id);
                return;
            case string:
                return;
            case not null when ListView.Of(v) is { } gl:
                ExpandList(gl, id);
                return;   // IList<T> only: a TS script's JsArray<T>
            case IEnumerable en when v is not IInspectable:
                ExpandEnumerable(en, id);
                return;
        }
        if (v is IInspectorExtras insp && insp.InspectorRows is { } rows)
            foreach (var kv in rows)
            {
                var val = kv.Value;
                Row(new Slot { Label = kv.Key, Type = val?.GetType() ?? typeof(object), Get = () => val }, id + ".r." + kv.Key);
            }
        var t = v.GetType();
        if (t.IsValueType)
        {
            // edit a struct member through the parent's setter (copy, modify, write back)
            foreach (var m in MemberCache.For(t))
            {
                if (!m.IsPlain)
                    continue;
                var mm = m;
                Row(new Slot
                {
                    Label = m.Label,
                    Type = m.Type,
                    Desc = m,
                    Get = () => mm.Get(parent.Get()),
                    Set = parent.Set != null && m.CanWrite ? nv => { var box = parent.Get(); mm.Set(box, nv); parent.Set(box); } : null,
                    Key = (parent.Key, m.Name),
                }, id + "." + m.Name);
            }
            return;
        }
        Members(v, id);
    }

    private int Page(string id) => _pageSize.TryGetValue(id, out var n) ? n : 50;

    private void MoreRow(string id, int shown, int total)
    {
        if (total <= shown)
            return;
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        if (ImGui.SmallButton($"show more ({total - shown:N0} left)##{id}"))
            _pageSize[id] = Page(id) + 200;
    }

    private void ExpandList(IList list, string id)
    {
        int n = Math.Min(list.Count, Page(id));
        var et = ListView.ElementTypeOf(list);
        bool ro = list.IsReadOnly || list.IsFixedSize && !list.GetType().IsArray;
        for (int i = 0; i < n; i++)
        {
            int idx = i;
            Row(new Slot
            {
                Label = $"[{i}]",
                Type = et,
                Get = () => idx < list.Count ? list[idx] : null,
                Set = ro ? null : v => { if (idx < list.Count) list[idx] = v; },
                Key = (list, idx),
            }, $"{id}[{i}]");
        }
        MoreRow(id, n, list.Count);
    }

    private void ExpandDictionary(IDictionary dict, string id)
    {
        int n = 0, limit = Page(id);
        var vt = dict.GetType().IsGenericType && dict.GetType().GetGenericArguments().Length == 2 ? dict.GetType().GetGenericArguments()[1] : typeof(object);
        foreach (DictionaryEntry e in SafeEnumerate(dict))
        {
            if (n++ >= limit)
                break;
            var key = e.Key;
            Row(new Slot
            {
                Label = $"[{Trunc(SafeToString(key) ?? "null", 28)}]",
                Type = vt,
                Get = () => dict.Contains(key) ? dict[key] : null,
                Set = dict.IsReadOnly ? null : v => dict[key] = v,
                Key = (dict, key),
            }, $"{id}[{n}]");
        }
        MoreRow(id, Math.Min(n, limit), dict.Count);
    }

    private void ExpandEnumerable(IEnumerable en, string id)
    {
        int n = 0, limit = Page(id), total = 0;
        foreach (var item in SafeEnumerate(en))
        {
            total++;
            if (n >= limit)
                continue;
            var it = item;
            // KeyValuePair<K,V> from custom maps → "[key]" rows
            string label = $"[{n}]";
            object? value = it;
            if (it != null && it.GetType() is { IsGenericType: true } gt && gt.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
            {
                label = $"[{Trunc(SafeToString(gt.GetProperty("Key")!.GetValue(it)) ?? "null", 28)}]";
                value = gt.GetProperty("Value")!.GetValue(it);
            }
            var v = value;
            Row(new Slot { Label = label, Type = v?.GetType() ?? typeof(object), Get = () => v }, $"{id}[{n}]");
            n++;
            if (total > 100_000)
                break;
        }
        MoreRow(id, n, total);
    }

    private static IEnumerable SafeEnumerate(IEnumerable e)
    {
        var list = new List<object?>();
        try
        {
            foreach (var x in e)
            {
                list.Add(x);
                if (list.Count > 100_000)
                    break;
            }
        }
        catch { }
        return list;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  leaf widgets
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Apply an edit live and record it (consecutive edits of the same slot merge).</summary>
    public void Commit(Slot slot, object? oldValue, object? newValue)
    {
        if (slot.Set == null)
            return;
        try
        {
            if (slot.Key is ValueTuple<object, string> { Item1: Material mat, Item2: "Color" or "ColorLinear" })
            {
                var before = MaterialColorCommand.Capture(mat);
                slot.Set(newValue);
                _s.Undo.Push(new MaterialColorCommand(mat, before, MaterialColorCommand.Capture(mat)) { Node = slot.Node ?? ContextNode }, execute: false);
                return;
            }
            slot.Set(newValue);
            _s.Undo.Push(new SetValueCommand($"Set {slot.Label}", slot.Set, oldValue, newValue)
            {
                Key = slot.Key,
                Node = slot.Node ?? ContextNode,
                Target = slot.Owner
            }, execute: false);
            _s.SaveStateSoon();
        }
        catch (Exception e) { _s.Notify($"Could not set {slot.Label}: {(e.InnerException ?? e).Message}", EditorTheme.Err); }
    }

    private static bool LooksLikeColor(Slot s) =>
        s.Desc?.Name is { } n && (n.Contains("Color", StringComparison.OrdinalIgnoreCase) || n.Contains("Colour", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Tint", StringComparison.OrdinalIgnoreCase) || n is "Sky" or "Ambient" or "Emissive" or "Ground" or "AmbientGround" or "Albedo"
            || n.EndsWith("Sky", StringComparison.Ordinal) || n.Contains("Fog", StringComparison.Ordinal) && n.Contains("Col"));

    public void Widget(Slot slot, object? value, string id)
    {
        bool ro = slot.Set == null;
        var t = Nullable.GetUnderlyingType(slot.Type) ?? slot.Type;
        var desc = slot.Desc;
        string wid = "##v";
        if (value == null)
        {
            if (Nullable.GetUnderlyingType(slot.Type) != null && !ro)
            {
                ImGui.AlignTextToFramePadding();
                EditorTheme.Dim("(default)");
                ImGui.SameLine();
                if (ImGui.SmallButton("set"))
                    Commit(slot, null, DefaultOf(t));
                return;
            }
            if (desc?.Export is { } ex0 && ExportWidget(slot, ex0, null, ro))
                return;
            if (!ro && desc?.ResourceKind != null)
            {
                ResourcePicker(slot, null);
                return;
            }
            ImGui.AlignTextToFramePadding();
            EditorTheme.Dim("null");
            return;
        }
        if (desc?.Export is { } ex && ExportWidget(slot, ex, value, ro))
            return;
        if (ro)
            ImGui.BeginDisabled(value is not (SimObject or Delegate or Texture));
        try
        {
            switch (value)
            {
                case bool b:
                    if (ImGui.Checkbox(wid, ref b))
                        Commit(slot, value, b);
                    break;
                case float f:
                    {
                        float v = f;
                        bool hit = desc?.Min is float mn && desc.Max is float mx ? ImGui.SliderFloat(wid, ref v, mn, mx, "%.3f") : ImGui.DragFloat(wid, ref v, Speed(f), 0, 0, "%.3f");
                        if (hit)
                            Commit(slot, value, v);
                        break;
                    }
                case double d:
                    {
                        float v = (float)d;
                        bool hit = desc?.Min is float mn && desc.Max is float mx ? ImGui.SliderFloat(wid, ref v, mn, mx, "%.3f") : ImGui.DragFloat(wid, ref v, Speed(v), 0, 0, "%.4f");
                        if (hit)
                            Commit(slot, value, (double)v);
                        break;
                    }
                case int i:
                    {
                        int v = i;
                        bool hit = desc?.Min is float mn && desc.Max is float mx ? ImGui.SliderInt(wid, ref v, (int)mn, (int)mx) : ImGui.DragInt(wid, ref v, 0.2f);
                        if (hit)
                            Commit(slot, value, v);
                        break;
                    }
                case long or short or byte or uint or ulong or ushort or sbyte:
                    {
                        long l = Convert.ToInt64(value);
                        int v = (int)Math.Clamp(l, int.MinValue, int.MaxValue);
                        if (ImGui.DragInt(wid, ref v, 0.2f))
                            Commit(slot, value, Convert.ChangeType(v, value.GetType()));
                        break;
                    }
                case decimal dec:
                    ImGui.TextUnformatted(dec.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case string s:
                    {
                        if (desc?.ResourceKind == "path" && !ro)
                        {
                            ResourcePicker(slot, s);
                            break;
                        }
                        string v = s;
                        if (s.Contains('\n') || s.Length > 80)
                        {
                            if (ImGui.InputTextMultiline(wid, ref v, 100_000, new Vector2(-1, ImGui.GetTextLineHeight() * 5)))
                                Commit(slot, value, v);
                        }
                        else if (ImGui.InputText(wid, ref v, 4096))
                            Commit(slot, value, v);
                        break;
                    }
                case Enum e:
                    {
                        var names = Enum.GetNames(t);
                        if (t.IsDefined(typeof(FlagsAttribute), false))
                        {
                            ImGui.TextUnformatted(e.ToString());
                            if (!ro && ImGui.BeginPopupContextItem("flags", ImGuiPopupFlags.MouseButtonLeft))
                            {
                                long cur = Convert.ToInt64(e);
                                foreach (var nm in names)
                                {
                                    long bit = Convert.ToInt64(Enum.Parse(t, nm));
                                    bool on = bit != 0 ? (cur & bit) == bit : cur == 0;
                                    if (ImGui.Checkbox(nm, ref on))
                                        Commit(slot, value, Enum.ToObject(t, on ? cur | bit : cur & ~bit));
                                }
                                ImGui.EndPopup();
                            }
                            break;
                        }
                        int idx = Array.IndexOf(names, e.ToString());
                        if (ImGui.Combo(wid, ref idx, names, names.Length) && idx >= 0)
                            Commit(slot, value, Enum.Parse(t, names[idx]));
                        break;
                    }
                case Vector2 v2:
                    {
                        var v = v2;
                        if (ImGui.DragFloat2(wid, ref v, Speed(v2.Length()), 0, 0, "%.3f"))
                            Commit(slot, value, v);
                        break;
                    }
                case Vector3 v3:
                    {
                        var v = v3;
                        if (LooksLikeColor(slot))
                        {
                            if (ImGui.ColorEdit3(wid, ref v, ImGuiColorEditFlags.Float | ImGuiColorEditFlags.HDR))
                                Commit(slot, value, v);
                        }
                        else if (ImGui.DragFloat3(wid, ref v, Speed(v3.Length()), 0, 0, "%.3f"))
                            Commit(slot, value, v);
                        break;
                    }
                case Vector4 v4:
                    {
                        var v = v4;
                        if (LooksLikeColor(slot))
                        {
                            if (ImGui.ColorEdit4(wid, ref v, ImGuiColorEditFlags.Float | ImGuiColorEditFlags.HDR | ImGuiColorEditFlags.AlphaBar))
                                Commit(slot, value, v);
                        }
                        else if (ImGui.DragFloat4(wid, ref v, Speed(v4.Length()), 0, 0, "%.3f"))
                            Commit(slot, value, v);
                        break;
                    }
                case Quaternion q:
                    {
                        var deg = EulerMath.ToDeg(EulerMath.ThreeXyzNice(q));
                        if (ImGui.DragFloat3(wid, ref deg, 0.5f, 0, 0, "%.1f°"))
                            Commit(slot, value, EulerMath.QuaternionFromThreeXyz(EulerMath.ToRad(deg)));
                        EditorTheme.Tooltip($"Quaternion shown as three.js XYZ Euler degrees.\n({q.X:0.###}, {q.Y:0.###}, {q.Z:0.###}, {q.W:0.###})");
                        break;
                    }
                case Color c:
                    {
                        var col = new Vector4(c.RFloat, c.GFloat, c.BFloat, c.AFloat);
                        if (ImGui.ColorEdit4(wid, ref col, ImGuiColorEditFlags.AlphaBar | ImGuiColorEditFlags.AlphaPreviewHalf))
                            Commit(slot, value, Color.FromFloats(col.X, col.Y, col.Z, col.W));
                        break;
                    }
                case SimObject node:
                    if (EditorTheme.LinkText($"{Icons.Node} {node.Name}", NodePaths.PathOf(node)))
                        _s.Select(node);
                    break;
                case Texture tex:
                    Thumbnail(tex, 18);
                    ImGui.SameLine();
                    ImGui.TextUnformatted($"{tex.Name}  {tex.Width}×{tex.Height}");
                    if (!ro && desc?.ResourceKind != null)
                    {
                        ImGui.SameLine();
                        ResourcePicker(slot, value);
                    }
                    break;
                case Delegate del:
                    {
                        var inv = del.GetInvocationList();
                        EditorTheme.Dim(inv.Length == 1 ? CreationSites.PrettyMethod(inv[0].Method) : $"{inv.Length} handlers");
                        if (ImGui.IsItemHovered())
                            EditorTheme.TipNow(string.Join("\n", inv.Select(x => $"{x.Target?.GetType().Name ?? "static"} → {CreationSites.PrettyMethod(x.Method)}")));
                        break;
                    }
                case Type ty:
                    ImGui.TextUnformatted(ty.FullName ?? ty.Name);
                    break;
                default:
                    ImGui.TextUnformatted(Trunc(SafeToString(value) ?? "?", 120));
                    break;
            }
        }
        finally { if (ro) ImGui.EndDisabled(); }
        if (slot.Overridden)
        {
            ImGui.SameLine();
            if (EditorTheme.IconButton(Icons.Reload + "##rv", "Overridden on this instance — revert to the scene's value"))
                slot.Revert?.Invoke();
        }
    }

    private static float Speed(float magnitude) => MathF.Max(0.001f, MathF.Abs(magnitude) * 0.005f);

    private static object? DefaultOf(Type t) => t.IsValueType ? Activator.CreateInstance(t) : null;

    /// <summary>Resource reference: shows the current value and offers a picker (materials in use, project files of the
    /// right kind).</summary>
    private void ResourcePicker(Slot slot, object? value)
    {
        var kind = slot.Desc?.ResourceKind ?? "path";
        string text = value switch
        {
            Material m => m.Name,
            Texture t => t.Name,
            string s => s,
            null => "(none)",
            _ => SafeToString(value) ?? "?"
        };
        if (ImGui.Button($"{Trunc(text, 40)}  {Icons.Down}##pick", new Vector2(-1, 0)))
            ImGui.OpenPopup("respick");
        if (!ImGui.BeginPopup("respick"))
            return;
        EditorTheme.Dim($"Pick a {kind}");
        ImGui.Separator();
        if (kind == "material")
        {
            foreach (var m in ResourceCatalog.Materials(_s.World).Take(400))
                if (ImGui.Selectable(m.Name, ReferenceEquals(m, value)))
                    Commit(slot, value, m);
        }
        else
        {
            var root = _s.ProjectRoot;
            foreach (var r in ResourceCatalog.Files(_s).Take(400))
            {
                var rel = Path.GetRelativePath(root, r.Path).Replace('\\', '/');
                if (kind == "texture" && r.Kind != "texture")
                    continue;
                if (ImGui.Selectable($"{rel}##{r.Path}", text == rel))
                {
                    if (slot.Type == typeof(string))
                        Commit(slot, value, rel);
                    else
                        _s.Notify("Assign a texture from code (texture loading is project-specific)", EditorTheme.Warn);
                }
            }
        }
        ImGui.EndPopup();
    }

    public static void Thumbnail(Texture tex, float size)
    {
        if (tex.GlHandle == 0 || tex.IsArray)
        {
            ImGui.Dummy(new Vector2(size, size));
            return;
        }
        float aspect = tex.Height > 0 ? tex.Width / (float)tex.Height : 1;
        var sz = aspect >= 1 ? new Vector2(size, size / aspect) : new Vector2(size * aspect, size);
        ImGui.Image((IntPtr)tex.GlHandle, sz);
        if (ImGui.IsItemHovered())
        {
            ImGui.BeginTooltip();
            float big = 256;
            var bsz = aspect >= 1 ? new Vector2(big, big / aspect) : new Vector2(big * aspect, big);
            ImGui.Image((IntPtr)tex.GlHandle, bsz);
            EditorTheme.Dim($"{tex.Name}  {tex.Width}×{tex.Height}  {tex.Format}{(tex.IsSrgb ? " sRGB" : "")}");
            ImGui.EndTooltip();
        }
    }

    public static string? SafeToString(object? o)
    {
        if (o == null)
            return null;
        try
        {
            return o.ToString();
        }
        catch { return o.GetType().Name; }
    }

    public static string Trunc(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";
}

/// <summary>What resource pickers offer: materials registered with the engine, data files in the project.</summary>
public static class ResourceCatalog
{
    private static List<ResourceInfo>? _files;
    private static double _filesAge = -100;

    public static IEnumerable<Material> Materials(World w)
    {
        var seen = new HashSet<Material>(ReferenceEqualityComparer.Instance);
        foreach (var m in MaterialManager.All.ToList())
        if (seen.Add(m))
            yield return m;
        foreach (var m in SceneMaterials(w.Scene.Root, 0))
        if (seen.Add(m))
            yield return m;
    }

    private static IEnumerable<Material> SceneMaterials(SimObject o, int depth)
    {
        foreach (var c in o.Components)
        {
            var m = c switch
            {
                MeshComponent mc => mc.Material,
                SkinnedMeshComponent s => s.Material,
                InstancedMeshComponent i => i.Material,
                BillboardComponent b => b.Material,
                _ => null
            };
            if (m != null)
                yield return m;
        }
        if (depth > 64)
            yield break;
        foreach (var ch in o.Children)
        foreach (var m in SceneMaterials(ch, depth + 1))
            yield return m;
    }

    private static readonly Dictionary<Type, (double Age, List<string> Paths)> _resPaths = new();

    /// <summary><c>res://</c> paths of the project files a <paramref name="t"/> export can hold: <c>.material.json</c> for
    /// materials, scenes/prefabs for <see cref="PackedScene"/>, <c>.env.json</c> for environment presets, and
    /// <c>.res.json</c> files whose <c>"type"</c> is <paramref name="t"/> (or a subclass) for data resources.</summary>
    public static IReadOnlyList<string> ResPaths(EditorShell s, Type t)
    {
        double now = ImGui.GetTime();
        if (_resPaths.TryGetValue(t, out var c) && now - c.Age < 5)
            return c.Paths;
        var list = new List<string>();
        foreach (var f in Files(s))
        {
            var lower = f.Path.ToLowerInvariant();
            bool ok;
            if (t == typeof(Material))
                ok = lower.EndsWith(".material.json", StringComparison.Ordinal);
            else if (t == typeof(PackedScene))
                ok = lower.EndsWith(".scene.json", StringComparison.Ordinal) || lower.EndsWith(".prefab.json", StringComparison.Ordinal);
            else if (t == typeof(EnvironmentPreset))
                ok = lower.EndsWith(".env.json", StringComparison.Ordinal);
            else if (lower.EndsWith(".res.json", StringComparison.Ordinal) || lower.EndsWith(".json", StringComparison.Ordinal) && f.Kind == "data")
            {
                ok = false;
                try
                {
                    var head = File.ReadAllText(f.Path);
                    var m = System.Text.RegularExpressions.Regex.Match(head, "\"type\"\\s*:\\s*\"([^\"]+)\"");
                    if (m.Success && ClassDB.FindType(m.Groups[1].Value, typeof(Resource)) is { } rt)
                        ok = t.IsAssignableFrom(rt);
                }
                catch { }
            }
            else
                ok = false;
            if (ok)
                list.Add(ProjectPaths.ToResPath(f.Path));
        }
        list.Sort(StringComparer.Ordinal);
        _resPaths[t] = (now, list);
        return list;
    }

    public static IReadOnlyList<ResourceInfo> Files(EditorShell s)
    {
        if (_files == null || ImGui.GetTime() - _filesAge > 10)
        {
            _filesAge = ImGui.GetTime();
            _files = s.Model.Resources(s.ProjectRoot).ToList();
        }
        return _files;
    }
}
