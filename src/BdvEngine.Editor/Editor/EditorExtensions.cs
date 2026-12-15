using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text.Json.Nodes;
using ImGuiNET;

namespace BdvEngine.Editor;

// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────
//  Game extensions: a game teaches the editor its domain in one small class (no editor code changes):
//    • lists     — "Characters", "Settlements", "Creatures"… live collections of the game's objects; click to
//                  inspect, double-click to focus the camera
//    • commands  — "Step 6 hours", "Grant mana", "Spawn wolf here"… buttons with typed parameters
//    • focus     — move the game's OWN camera to an object (strategy cameras ignore the editor camera)
//  Put it in <Game>/EditorExt/ and implement IEditorExtension; the editor finds it by reflection in the game's
//  assembly. Everything is also on HTTP: /editor/ext, /editor/ext/list, /editor/ext/run (docs/EDITOR.md).
// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>A game's editor extension: domain lists, commands and camera focus. Public parameterless constructor;
/// discovered in the game's assembly. Every member is optional.</summary>
public interface IEditorExtension
{
    /// <summary>Shown as the section title in the Game panel (and the <c>ext</c> name on HTTP).</summary>
    string Name
    {
        get;
    }
    /// <summary>Live collections of domain objects (evaluated when drawn — keep them cheap).</summary>
    IEnumerable<EditorList> Lists() => Array.Empty<EditorList>();
    /// <summary>Buttons with parameters.</summary>
    IEnumerable<EditorCommand> Commands() => Array.Empty<EditorCommand>();
    /// <summary>Point the game's own camera at <paramref name="target"/> (an object from a list, the inspected object,
    /// or a world position as <see cref="Vector3"/>). Return false to let the editor camera frame it instead.</summary>
    bool Focus(object target) => false;
    /// <summary>A short status line under the section title (time of day, gold, wave…), or null.</summary>
    string? Status() => null;
}

/// <summary>A domain list: a name, the items (re-evaluated when drawn) and how to label one.</summary>
public sealed record EditorList(string Name, Func<IEnumerable<object>> Items, Func<object, string>? Label = null, string? Tooltip = null);

/// <summary>A command parameter: its default decides the widget (int, float, bool, string; <see cref="Choices"/> = a combo).</summary>
public sealed record EditorParam(string Name, object Default, string[]? Choices = null, string? Tooltip = null);

/// <summary>What a command runs with: the parameter values, the editor's selection/inspected object and the ground
/// point under the viewport's centre (or the last viewport click).</summary>
public sealed class EditorCommandContext
{
    public required IReadOnlyDictionary<string, object?> Args
    {
        get; init;
    }
    public object? Selected
    {
        get; init;
    }
    public SimObject? SelectedNode
    {
        get; init;
    }
    /// <summary>A world point to act at: the last ground click in the viewport, else the point under its centre.</summary>
    public Vector3? Point
    {
        get; init;
    }
    public T Get<T>(string name, T fallback = default!)
    {
        if (!Args.TryGetValue(name, out var v) || v == null)
            return fallback;
        if (v is T t)
            return t;
        try
        {
            return (T)Convert.ChangeType(v, typeof(T), CultureInfo.InvariantCulture);
        }
        catch { return fallback; }
    }
}

/// <summary>A command: <see cref="Run"/> returns a message for the status bar (or null).</summary>
public sealed record EditorCommand(string Name, Func<EditorCommandContext, string?> Run, string? Tooltip = null, params EditorParam[] Params)
{
    public string? Category
    {
        get; init;
    }
}

public static class EditorExtensions
{
    /// <summary>Every <see cref="IEditorExtension"/> in the game's assembly (and the entry assembly).</summary>
    internal static IReadOnlyList<IEditorExtension> Discover(EditorShell s)
    {
        var result = new List<IEditorExtension>();
        var asms = new List<Assembly>();
        void Add(Assembly? a)
        {
            if (a != null && a != typeof(SimObject).Assembly && !asms.Contains(a))
                asms.Add(a);
        }
        Add(s.Game.GameAssembly);
        Add(Assembly.GetEntryAssembly());
        foreach (var t in ClassDB.ScriptTypes)
            Add(t.Assembly);   // a standard project's scripts assembly
        foreach (var a in asms)
        {
            Type[] types;
            try
            {
                types = a.GetTypes();
            }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray()!; }
            foreach (var t in types.Where(t => !t.IsAbstract && !t.IsInterface && typeof(IEditorExtension).IsAssignableFrom(t)).OrderBy(t => t.FullName))
            {
                try
                {
                    if (Activator.CreateInstance(t) is IEditorExtension x)
                        result.Add(x);
                }
                catch (Exception e) { System.Console.Error.WriteLine($"[editor] extension {t.Name}: {e.InnerException?.Message ?? e.Message}"); }
            }
        }
        return result;
    }

    internal static string Label(EditorList l, object o)
    {
        try
        {
            return l.Label?.Invoke(o) ?? ObjectTitle(o);
        }
        catch (Exception e) { return $"({e.GetType().Name})"; }
    }

    /// <summary>A readable one-line title: <see cref="IInspectable.InspectorTitle"/>, an overridden ToString, else the type name.</summary>
    public static string ObjectTitle(object o)
    {
        if (o is IInspectable ii)
            return ii.InspectorTitle;
        if (o is SimObject so)
            return so.Name;
        string? s = null;
        try
        {
            s = o.ToString();
        }
        catch { }
        if (!string.IsNullOrEmpty(s) && s != o.GetType().FullName && s != o.GetType().ToString())
            return s;
        // a domain object with a name: "Fallen Legionary (Creature)"
        foreach (var m in new[] { "Name", "Title", "DisplayName", "Id" })
        {
            var mi = (System.Reflection.MemberInfo?)o.GetType().GetProperty(m) ?? o.GetType().GetField(m);
            object? v = null;
            try
            {
                v = mi switch
                {
                    System.Reflection.PropertyInfo pi when pi.GetIndexParameters().Length == 0 => pi.GetValue(o),
                    System.Reflection.FieldInfo fi => fi.GetValue(o),
                    _ => null
                };
            }
            catch { }
            if (v is string { Length: > 0 } name)
                return $"{name} ({Inspectables.TitleOf(o)})";
        }
        return Inspectables.TitleOf(o);
    }

    /// <summary>Run a command with string arguments (HTTP) or typed ones (panel): missing ones take their defaults.</summary>
    internal static string? Run(EditorShell s, EditorCommand c, IDictionary<string, string>? textArgs = null, IDictionary<string, object?>? args = null)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var p in c.Params)
        {
            object? v = p.Default;
            if (args != null && args.TryGetValue(p.Name, out var a))
                v = a;
            else if (textArgs != null && textArgs.TryGetValue(p.Name, out var t))
                v = Parse(t, p.Default);
            values[p.Name] = v;
        }
        var ctx = new EditorCommandContext
        {
            Args = values,
            Selected = s.InspectedObject ?? (object?)s.Selected,
            SelectedNode = s.Selected,
            Point = s.Viewport.LastGroundPoint ?? s.Viewport.CenterGroundPoint(),
        };
        return c.Run(ctx);
    }

    private static object? Parse(string t, object def) => def switch
    {
        int => int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : def,
        float => float.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : def,
        double => double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : def,
        bool => t is "1" or "true" or "yes",
        _ => t,
    };

    /// <summary>JSON description of every extension (HTTP <c>/editor/ext</c>).</summary>
    internal static JsonArray Describe(EditorShell s, bool counts = true)
    {
        var arr = new JsonArray();
        foreach (var x in s.Extensions)
        {
            var lists = new JsonArray();
            foreach (var l in Safe(x.Lists))
            {
                var o = new JsonObject { ["name"] = l.Name };
                if (counts)
                {
                    try
                    {
                        o["count"] = l.Items().Count();
                    }
                    catch (Exception e) { o["error"] = e.Message; }
                }
                lists.Add(o);
            }
            var cmds = new JsonArray();
            foreach (var c in Safe(x.Commands))
            {
                var ps = new JsonArray();
                foreach (var p in c.Params)
                {
                    var po = new JsonObject { ["name"] = p.Name, ["default"] = JsonValue.Create(p.Default?.ToString()) };
                    if (p.Choices != null)
                        po["choices"] = new JsonArray(p.Choices.Select(ch => (JsonNode)JsonValue.Create(ch)!).ToArray());
                    ps.Add(po);
                }
                cmds.Add(new JsonObject { ["name"] = c.Name, ["tooltip"] = c.Tooltip, ["params"] = ps });
            }
            string? status = null;
            try
            {
                status = x.Status();
            }
            catch { }
            arr.Add(new JsonObject { ["name"] = x.Name, ["type"] = x.GetType().FullName, ["status"] = status, ["lists"] = lists, ["commands"] = cmds });
        }
        return arr;
    }

    internal static IReadOnlyList<T> Safe<T>(Func<IEnumerable<T>> f)
    {
        try
        {
            return f().ToList();
        }
        catch (Exception e) { System.Console.Error.WriteLine($"[editor] extension: {e.GetType().Name}: {e.Message}"); return Array.Empty<T>(); }
    }

    /// <summary>Focus: the extension that knows the object moves the game camera; otherwise the editor camera frames it.</summary>
    internal static bool Focus(EditorShell s, object target)
    {
        foreach (var x in s.Extensions)
        {
            try
            {
                if (x.Focus(target))
                    return true;
            }
            catch (Exception e) { s.Notify($"{x.Name}: focus failed: {e.Message}", EditorTheme.Err); }
        }
        return false;
    }
}

/// <summary>The "Game" panel: every extension's status, commands (with parameters) and domain lists.</summary>
internal sealed class GamePanel : Panel
{
    protected override string Title => DockLayout.Game;
    private readonly Dictionary<string, object?> _values = new();
    private readonly Dictionary<string, string> _filters = new();
    private object? _hovered;

    public GamePanel(EditorShell s) : base(s) { }

    protected override void DrawContent()
    {
        if (S.Extensions.Count == 0)
        {
            EditorTheme.Hint("This game has no editor extension.\nAdd a class implementing IEditorExtension (e.g. in <Game>/EditorExt/)\nto list its domain objects here and give it commands. See docs/EDITOR.md.");
            return;
        }
        foreach (var x in S.Extensions)
        {
            ImGui.PushID(x.GetType().FullName);
            if (ImGui.CollapsingHeader(x.Name, ImGuiTreeNodeFlags.DefaultOpen))
            {
                string? status = null;
                try
                {
                    status = x.Status();
                }
                catch (Exception e) { status = $"status: {e.Message}"; }
                if (status != null)
                    EditorTheme.Dim(status);
                var cmds = EditorExtensions.Safe(x.Commands);
                if (cmds.Count > 0)
                {
                    ImGui.SeparatorText("Commands");
                    foreach (var c in cmds)
                        CommandRow(x, c);
                }
                var lists = EditorExtensions.Safe(x.Lists);
                if (lists.Count > 0)
                    ImGui.SeparatorText("Lists");
                foreach (var l in lists)
                    ListNode(x, l);
            }
            ImGui.PopID();
        }
    }

    private string _comboFilter = "";

    /// <summary>One command: its button first (the commands line up), then each parameter as "name [value]".</summary>
    private void CommandRow(IEditorExtension x, EditorCommand c)
    {
        ImGui.PushID(c.Name);
        if (ImGui.Button(c.Name, new Vector2(MathF.Max(150, ImGui.CalcTextSize(c.Name).X + 16), 0)))
        {
            var args = c.Params.ToDictionary(p => p.Name, p => _values.GetValueOrDefault($"{x.Name}/{c.Name}/{p.Name}", p.Default));
            try
            {
                var msg = EditorExtensions.Run(S, c, args: args);
                S.Notify(msg ?? $"{c.Name}: done", EditorTheme.Ok);
            }
            catch (Exception e) { S.Notify($"{c.Name} failed: {e.InnerException?.Message ?? e.Message}", EditorTheme.Err); }
        }
        if (c.Tooltip != null)
            EditorTheme.Tooltip(c.Tooltip);
        foreach (var p in c.Params)
        {
            var key = $"{x.Name}/{c.Name}/{p.Name}";
            if (!_values.TryGetValue(key, out var v))
                _values[key] = v = p.Default;
            ImGui.SameLine(0, 10);
            ImGui.AlignTextToFramePadding();
            EditorTheme.Dim(p.Name);
            if (p.Tooltip != null)
                EditorTheme.Tooltip(p.Tooltip);
            ImGui.SameLine(0, 4);
            ImGui.SetNextItemWidth(80);
            switch (v)
            {
                case int i:
                    if (ImGui.DragInt($"##{p.Name}", ref i, 0.2f))
                        _values[key] = i;
                    break;
                case float f:
                    if (ImGui.DragFloat($"##{p.Name}", ref f, 0.05f))
                        _values[key] = f;
                    break;
                case double d:
                    {
                        float f2 = (float)d;
                        if (ImGui.DragFloat($"##{p.Name}", ref f2, 0.05f))
                            _values[key] = (double)f2;
                        break;
                    }
                case bool b:
                    if (ImGui.Checkbox($"##{p.Name}", ref b))
                        _values[key] = b;
                    break;
                default:
                    {
                        var str = v?.ToString() ?? "";
                        if (p.Choices is { Length: > 0 } ch)
                        {
                            ImGui.SetNextItemWidth(150);
                            if (ImGui.BeginCombo($"##{p.Name}", str, ImGuiComboFlags.HeightLarge))
                            {
                                if (ch.Length > 12)
                                {
                                    if (ImGui.IsWindowAppearing())
                                    {
                                        _comboFilter = "";
                                        ImGui.SetKeyboardFocusHere();
                                    }
                                    ImGui.SetNextItemWidth(-1);
                                    ImGui.InputTextWithHint("##cf", $"{Icons.Search} filter {ch.Length}", ref _comboFilter, 64);
                                }
                                foreach (var o in ch)
                                    if ((_comboFilter.Length == 0 || o.Contains(_comboFilter, StringComparison.OrdinalIgnoreCase)) && ImGui.Selectable(o, o == str))
                                        _values[key] = o;
                                ImGui.EndCombo();
                            }
                        }
                        else if (ImGui.InputText($"##{p.Name}", ref str, 128))
                            _values[key] = str;
                        break;
                    }
            }
            EditorTheme.Tooltip($"{p.Name}{(p.Tooltip != null ? " — " + p.Tooltip : "")}");
        }
        ImGui.PopID();
    }

    private void ListNode(IEditorExtension x, EditorList l)
    {
        List<object> items;
        try
        {
            items = l.Items().ToList();
        }
        catch (Exception e) { EditorTheme.Colored(EditorTheme.Err, $"{l.Name}: {e.Message}"); return; }
        bool open = ImGui.TreeNodeEx($"{l.Name}##{l.Name}", ImGuiTreeNodeFlags.SpanFullWidth);
        ImGui.SameLine();
        EditorTheme.Dim($"{items.Count}");
        if (l.Tooltip != null)
            EditorTheme.Tooltip(l.Tooltip);
        if (!open)
            return;
        var fk = x.Name + "/" + l.Name;
        var filter = _filters.GetValueOrDefault(fk, "");
        if (items.Count > 12)
        {
            ImGui.SetNextItemWidth(-1);
            if (ImGui.InputTextWithHint("##f", $"{Icons.Search} filter", ref filter, 64))
                _filters[fk] = filter;
        }
        int shown = 0;
        for (int i = 0; i < items.Count && shown < 400; i++)
        {
            var o = items[i];
            var label = EditorExtensions.Label(l, o);
            if (filter.Length > 0 && !label.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;
            shown++;
            bool sel = ReferenceEquals(S.InspectedObject, o) || (o is SimObject so && ReferenceEquals(S.Selected, so));
            if (ImGui.Selectable($"{label}##{i}", sel, ImGuiSelectableFlags.AllowDoubleClick))
            {
                if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                    S.FocusObject(o);
                else
                    S.InspectOrSelect(o);
            }
            if (ImGui.IsItemHovered())
                _hovered = o;
            if (ImGui.BeginPopupContextItem($"ctx{i}"))
            {
                if (ImGui.MenuItem("Inspect"))
                    S.InspectOrSelect(o);
                if (ImGui.MenuItem("Focus camera"))
                    S.FocusObject(o);
                if (ImGui.MenuItem("Pin in Data"))
                    S.Data.Pin(o);
                ImGui.EndPopup();
            }
        }
        if (shown >= 400)
            EditorTheme.Dim("… (filter to see more)");
        ImGui.TreePop();
    }

    /// <summary>The list item under the mouse this frame (the viewport highlights it).</summary>
    public object? Hovered
    {
        get
        {
            var h = _hovered;
            _hovered = null;
            return h;
        }
    }
}
