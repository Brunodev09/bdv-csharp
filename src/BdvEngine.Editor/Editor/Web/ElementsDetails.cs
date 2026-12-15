using System.Numerics;
using BdvEngine.Dom;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>The Elements view's lower half: the selected element's breadcrumb, Styles (inline style, editable, + matched
/// rules), Computed (box model diagram + computed style) and Attributes (+ text).</summary>
internal sealed partial class ElementsPanel
{
    private int _tab;
    private bool _tabRestored;
    private bool _showAll;
    private string _computedFilter = "";
    private Element? _computedFor, _rulesFor;
    private double _computedAt, _rulesAt;
    private int _computedVer = -1, _rulesVer = -1;
    private bool _computedAllFor;
    private List<(string Name, string Value)> _computed = new();
    private List<RuleView> _rules = new();
    private string? _editKey;
    private string _editBuf = "";
    private string _addDecl = "", _addAttr = "";
    private Element? _textFor;
    private string _textBuf = "";
    private bool _textActive;

    private static readonly Vector4 PropColor = new(0.95f, 0.58f, 0.58f, 1f);
    private static readonly Vector4 AttrColor = new(0.98f, 0.76f, 0.46f, 1f);
    private static readonly Vector4 ValueColor = new(0.66f, 0.78f, 1.00f, 1f);

    private void DrawDetails(Document doc)
    {
        var el = Selected;
        if (el == null)
        {
            EditorTheme.Dim($"Select an element: click a row, search, or pick one in the viewport ({Icons.Target}).");
            return;
        }
        if (!el._connected)
            EditorTheme.Colored(EditorTheme.Warn, _selSelector != null ? $"Not in the page any more (waiting for {_selSelector})" : "Not in the page any more");
        Breadcrumb(el);
        Header(el);
        if (!ImGui.BeginTabBar("##eltabs"))
            return;
        string[] names = { "Styles", "Computed", "Attributes" };
        for (int i = 0; i < names.Length; i++)
        {
            var flags = !_tabRestored && i == _tab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
            if (!FeatureUi.BeginTabItem(names[i], flags))
                continue;
            if (_tab != i && _tabRestored)
            {
                _tab = i;
                SaveStateSoon();
            }
            ImGui.BeginChild("##eltab" + i, Vector2.Zero, ImGuiChildFlags.None);
            try
            {
                switch (i)
                {
                    case 0:
                        StylesTab(el);
                        break;
                    case 1:
                        ComputedTab(el);
                        break;
                    default:
                        AttributesTab(el);
                        break;
                }
            }
            catch (Exception e) { EditorTheme.Colored(EditorTheme.Err, $"{e.GetType().Name}: {e.Message}"); }
            ImGui.EndChild();
            ImGui.EndTabItem();
        }
        _tabRestored = true;
        ImGui.EndTabBar();
    }

    /// <summary>Show a details tab (0 Styles, 1 Computed, 2 Attributes) — from the HTTP API (screenshots).</summary>
    internal void ShowTab(int tab)
    {
        _tab = Math.Clamp(tab, 0, 2);
        _tabRestored = false;
        SaveStateSoon();
    }

    private static string Short(Element e)
        => e._local + (e._id.Length > 0 ? "#" + e._id : e._classes.Length > 0 ? "." + e._classes[0] : "");

    private void Breadcrumb(Element el)
    {
        var path = ElementsDom.PathOf(el);
        ImGui.PushFont(EditorTheme.Or(EditorTheme.SmallFont));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(3, 2));
        int from = Math.Max(0, path.Count - 7);
        if (from > 0)
        {
            EditorTheme.Dim("…");
            ImGui.SameLine();
        }
        for (int i = from; i < path.Count; i++)
        {
            var e = path[i];
            var label = Short(e);
            if (i > from)
            {
                ImGui.SameLine();
                if (ImGui.GetContentRegionAvail().X < ImGui.CalcTextSize(label).X + 16)
                    ImGui.NewLine();
                EditorTheme.Dim("›");
                ImGui.SameLine();
            }
            ImGui.PushID(i);
            if (i == path.Count - 1)
                EditorTheme.Colored(TagColor, label);
            else if (EditorTheme.LinkText(label, ElementsDom.Label(e)))
                Select(e);
            if (ImGui.IsItemHovered())
            {
                _rowHover = e;
                _rowHoverFrame = S.Frame;
            }
            ImGui.PopID();
        }
        ImGui.PopStyleVar();
        ImGui.PopFont();
    }

    private void Header(Element el)
    {
        var sel = _selSelector ?? SafeSelector(el) ?? ElementsDom.Label(el);
        ImGui.PushFont(EditorTheme.Or(EditorTheme.MonoFont));
        EditorTheme.Wrapped(sel);
        ImGui.PopFont();
        if (ImGui.IsItemHovered())
            EditorTheme.TipNow("The selector the view finds this element by (and restores it with after a reload).");
        if (ImGui.SmallButton($"{Icons.Copy} Selector"))
            Copy(Edits.SelectorFor(el), "Selector");
        ImGui.SameLine();
        if (ImGui.SmallButton("Copy CSS"))
            Copy(Edits.CopyCss(el), "CSS");
        EditorTheme.Tooltip("selector { prop: value; … } — the inline style changed in this view (all of it when nothing was edited). Edits are live only: paste it into the game's CSS to keep it.");
        ImGui.SameLine();
        if (ImGui.SmallButton("Copy TS"))
            Copy(Edits.CopyTs(el), "TypeScript");
        EditorTheme.Tooltip("TypeScript that makes the same changes: document.querySelector<HTMLElement>('…')!.style.color = 'red'; setAttribute / textContent.");
        ImGui.SameLine();
        bool edited = Edits.IsEdited(el);
        ImGui.BeginDisabled(!edited);
        if (ImGui.SmallButton($"{Icons.Reload} Reset"))
            Edits.Reset(el);
        ImGui.EndDisabled();
        EditorTheme.Tooltip("Put back the page's own attributes, inline style and text of this element (from before its first edit). Undoable.");
        if (edited)
        {
            ImGui.SameLine();
            FeatureUi.Tag("edited", EditorTheme.Override);
        }
    }

    // ── a text field that commits on Enter or when it loses focus ──

    private bool EditField(string key, string live, float width, out string value)
    {
        string v = _editKey == key ? _editBuf : live;
        ImGui.SetNextItemWidth(MathF.Max(40, width));
        bool enter = ImGui.InputText("##" + key, ref v, 8192, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);
        bool active = ImGui.IsItemActive();
        bool after = ImGui.IsItemDeactivatedAfterEdit();
        value = v;
        if (active)
        {
            _editKey = key;
            _editBuf = v;
        }
        if (enter)
        {
            _editKey = null;
            return v != live;
        }
        if (!active && _editKey == key)
        {
            _editKey = null;
            return after && v != live;
        }
        return false;
    }

    private void Fail(string? error)
    {
        if (error != null)
            S.Notify(error, EditorTheme.Warn);
    }

    private static void Swatch(string value, float rowH)
    {
        if (ElementsDom.ColorOf(value) is not { } c)
            return;
        var p = ImGui.GetCursorScreenPos();
        float s = ImGui.GetTextLineHeight() * 0.72f;
        var o = p + new Vector2(0, (rowH - s) * 0.5f);
        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(o, o + new Vector2(s, s), EditorTheme.U32(new Vector4(0.8f, 0.8f, 0.8f, 1f)));
        dl.AddRectFilled(o, o + new Vector2(s, s), EditorTheme.U32(c));
        dl.AddRect(o, o + new Vector2(s, s), EditorTheme.U32(new Vector4(0, 0, 0, 0.6f)));
        ImGui.Dummy(new Vector2(s, rowH));
        ImGui.SameLine(0, 4);
    }

    private static void Strike()
    {
        var mn = ImGui.GetItemRectMin();
        var mx = ImGui.GetItemRectMax();
        float y = (mn.Y + mx.Y) * 0.5f;
        ImGui.GetWindowDrawList().AddLine(new Vector2(mn.X, y), new Vector2(mx.X, y), EditorTheme.U32(EditorTheme.TextDim));
    }

    // ═════════════════════════════════════════════════════════════════════
    //  Styles
    // ═════════════════════════════════════════════════════════════════════

    private void RefreshRules(Element el)
    {
        if (ReferenceEquals(_rulesFor, el) && _rulesVer == Edits.Version && Now - _rulesAt < 0.25)
            return;
        _rulesFor = el;
        _rulesVer = Edits.Version;
        _rulesAt = Now;
        try
        {
            _rules = el._connected ? ElementsDom.MatchedRules(el) : new();
        }
        catch { _rules = new(); }
    }

    private void StylesTab(Element el)
    {
        RefreshRules(el);
        ImGui.PushFont(EditorTheme.Or(EditorTheme.MonoFont));
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(4, 1));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(5, 3));
        EditorTheme.Colored(TagColor, "element.style {");
        if (el is HTMLElement)
        {
            var inline = _rules.FirstOrDefault(r => r.Inline);
            var entries = ElementsDom.InlineEntries(el);
            foreach (var (name, value, imp) in entries)
                StyleRow(el, name, value, imp, enabled: true, overridden: inline?.Decls.FirstOrDefault(d => d.Name == name)?.Overridden ?? false);
            foreach (var d in Edits.DisabledOf(el).ToList())
                StyleRow(el, d.Name, d.Value, d.Important, enabled: false, overridden: false);
            ImGui.Indent(14);
            ImGui.SetNextItemWidth(-1);
            if (ImGui.InputTextWithHint("##adddecl", "+ name: value;   (Enter adds; several with ;)", ref _addDecl, 4096, ImGuiInputTextFlags.EnterReturnsTrue))
            {
                int n = Edits.AddDeclarations(el, _addDecl, out var err);
                if (n > 0)
                    _addDecl = "";
                Fail(err);
                ImGui.SetKeyboardFocusHere(-1);
            }
            ImGui.Unindent(14);
        }
        else
            EditorTheme.Dim("  (no inline style)");
        EditorTheme.Colored(TagColor, "}");
        foreach (var rule in _rules)
        {
            if (rule.Inline)
                continue;
            ImGui.Spacing();
            ImGui.PushTextWrapPos(0);
            EditorTheme.Colored(rule.UserAgent ? EditorTheme.TextDim : ClassColor, rule.Selector + " {");
            ImGui.PopTextWrapPos();
            if (rule.UserAgent)
            {
                ImGui.SameLine();
                EditorTheme.Dim("  user agent stylesheet");
            }
            foreach (var d in rule.Decls)
            {
                ImGui.Indent(14);
                var col = d.Overridden ? EditorTheme.TextDim : PropColor;
                EditorTheme.Colored(col, d.Name);
                if (d.Overridden)
                    Strike();
                ImGui.SameLine(0, 0);
                EditorTheme.Colored(EditorTheme.TextDim, ": ");
                ImGui.SameLine(0, 0);
                ImGui.PushTextWrapPos(0);
                EditorTheme.Colored(d.Overridden ? EditorTheme.TextDim : EditorTheme.Text, d.Value + (d.Important ? " !important" : "") + ";");
                ImGui.PopTextWrapPos();
                if (d.Overridden)
                {
                    Strike();
                    EditorTheme.Tooltip("Overridden by another declaration");
                }
                ImGui.Unindent(14);
            }
            EditorTheme.Colored(rule.UserAgent ? EditorTheme.TextDim : ClassColor, "}");
        }
        if (_rules.Count(r => !r.Inline) == 0)
        {
            ImGui.Spacing();
            EditorTheme.Dim("No style rules match this element.");
        }
        ImGui.PopStyleVar(2);
        ImGui.PopFont();
    }

    private void StyleRow(Element el, string name, string value, bool imp, bool enabled, bool overridden)
    {
        ImGui.PushID((enabled ? "on:" : "off:") + name);
        ImGui.Indent(4);
        bool on = enabled;
        if (ImGui.Checkbox("##on", ref on))
        {
            Edits.ToggleStyle(el, name, on, out var err);
            Fail(err);
        }
        EditorTheme.Tooltip(enabled ? "Switch this property off (kept here to switch back on)" : "Switch this property back on");
        ImGui.SameLine();
        EditorTheme.Colored(enabled && !overridden ? PropColor : EditorTheme.TextDim, name);
        if (!enabled || overridden)
            Strike();
        if (overridden)
            EditorTheme.Tooltip("Overridden (an !important rule wins)");
        ImGui.SameLine(0, 0);
        EditorTheme.Dim(":");
        ImGui.SameLine();
        Swatch(value, ImGui.GetFrameHeight());
        string shown = value + (imp ? " !important" : "");
        if (enabled)
        {
            if (EditField("v:" + name, shown, ImGui.GetContentRegionAvail().X - 26, out var nv))
            {
                if (!Edits.SetStyle(el, name, nv, null, out var err))
                    Fail(err ?? $"{name}: value not accepted");
            }
        }
        else
        {
            EditorTheme.Dim(shown);
            Strike();
        }
        ImGui.SameLine();
        if (EditorTheme.IconButton($"{Icons.Error}##rm", "Remove this property"))
        {
            Edits.RemoveStyle(el, name, out var err);
            Fail(err);
        }
        ImGui.Unindent(4);
        ImGui.PopID();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  Computed
    // ═════════════════════════════════════════════════════════════════════

    private void RefreshComputed(Element el)
    {
        if (ReferenceEquals(_computedFor, el) && _computedVer == Edits.Version && _computedAllFor == _showAll && Now - _computedAt < 0.25)
            return;
        _computedFor = el;
        _computedVer = Edits.Version;
        _computedAllFor = _showAll;
        _computedAt = Now;
        try
        {
            _computed = el._connected ? ElementsDom.Computed(el, _showAll) : new();
        }
        catch (Exception e) { _computed = new() { ("(error)", e.Message) }; }
    }

    private unsafe void ComputedTab(Element el)
    {
        BoxDiagram(el);
        ImGui.Spacing();
        if (ImGui.Checkbox("Show all", ref _showAll))
            SaveStateSoon();
        EditorTheme.Tooltip("Off: only properties some rule sets (on the element, or inherited from an ancestor's rules) — DevTools' default. On: every property.");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##cfilter", $"{Icons.Search} filter", ref _computedFilter, 128);
        RefreshComputed(el);
        var f = _computedFilter.Trim();
        var rows = f.Length == 0 ? _computed
            : _computed.Where(c => c.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || c.Value.Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
        ImGui.PushFont(EditorTheme.Or(EditorTheme.MonoFont));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(5, 2));
        float rowH = ImGui.GetTextLineHeightWithSpacing();
        var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper_ImGuiListClipper());
        clipper.Begin(rows.Count, rowH);
        while (clipper.Step())
            for (int i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
            {
                var (name, value) = rows[i];
                ImGui.PushID(i);
                ImGui.BeginGroup();
                EditorTheme.Colored(name.StartsWith("--") ? ClassColor : PropColor, name);
                ImGui.SameLine(0, 0);
                EditorTheme.Dim(": ");
                ImGui.SameLine(0, 0);
                Swatch(value, ImGui.GetTextLineHeight());
                if (value.Length == 0)
                    EditorTheme.Dim("—");
                else
                    ImGui.TextUnformatted(value.Length > 300 ? value[..300] + "…" : value);
                ImGui.EndGroup();
                if (ImGui.IsItemHovered())
                {
                    if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                        Copy($"{name}: {value};", name);
                    ComputedTip(el, name, value);
                }
                ImGui.PopID();
            }
        clipper.End();
        clipper.Destroy();
        if (rows.Count == 0)
            EditorTheme.Dim(f.Length > 0 ? "No property matches the filter." : "No computed style (not in the page).");
        ImGui.PopStyleVar();
        ImGui.PopFont();
    }

    private void ComputedTip(Element el, string name, string value)
    {
        RefreshRules(el);
        var sb = new System.Text.StringBuilder();
        sb.Append(name).Append(": ").Append(value).Append('\n');
        int n = 0;
        foreach (var r in _rules)
            foreach (var d in r.Decls)
            {
                if (d.Name != name && !ElementsDom.Longhands(d.Name).Contains(name))
                    continue;
                sb.Append('\n').Append(d.Overridden ? "  (overridden) " : "  ").Append(r.Selector).Append("  →  ").Append(d.Name).Append(": ").Append(d.Value);
                if (r.UserAgent)
                    sb.Append("   [user agent]");
                if (++n >= 8)
                    break;
            }
        if (n == 0)
            sb.Append(name.StartsWith("--") ? "\ncustom property (maybe inherited)" : "\nnot set on this element: inherited or the initial value");
        if (value.Length == 0)
            sb.Append("\n(the engine's getComputedStyle does not serialise this property yet)");
        sb.Append("\n\nDouble-click: copy");
        EditorTheme.TipNow(sb.ToString());
    }

    // ── the box model diagram (DevTools' colours and layout) ──

    private static readonly Vector4 DPosition = new(0.86f, 0.86f, 0.86f, 1f);
    private static readonly Vector4 DMargin = new(0.976f, 0.800f, 0.616f, 1f);
    private static readonly Vector4 DBorder = new(0.992f, 0.867f, 0.608f, 1f);
    private static readonly Vector4 DPadding = new(0.765f, 0.816f, 0.545f, 1f);
    private static readonly Vector4 DContent = new(0.549f, 0.714f, 0.753f, 1f);

    private void BoxDiagram(Element el)
    {
        var box = ElementsDom.BoxOf(el);
        if (box is not { Rendered: true } b)
        {
            EditorTheme.Dim("Not rendered: no box (display: none, or not in the page).");
            return;
        }
        var cs = DOM.getComputedStyle(el);
        string pos = cs.getPropertyValue("position");
        bool positioned = pos is not ("static" or "");
        ImGui.PushFont(EditorTheme.Or(EditorTheme.SmallFont));
        float lh = ImGui.GetTextLineHeight();
        int layers = positioned ? 4 : 3;
        float W = MathF.Min(ImGui.GetContentRegionAvail().X, 460);
        float padX = Math.Clamp((W - 90) / (2 * layers), 22, 40), padY = lh + 6;
        float H = layers * 2 * padY + lh + 16;
        var p0 = ImGui.GetCursorScreenPos();
        float x0 = p0.X + MathF.Max(0, (ImGui.GetContentRegionAvail().X - W) * 0.5f);
        ImGui.InvisibleButton("##boxdiag", new Vector2(MathF.Max(1, ImGui.GetContentRegionAvail().X), H));
        if (ImGui.IsItemHovered())
        {
            _detailsHover = true;
            _detailsHoverFrame = S.Frame;
        }
        var dl = ImGui.GetWindowDrawList();
        var mn = new Vector2(x0, p0.Y);
        var mx = new Vector2(x0 + W, p0.Y + H);
        var ink = EditorTheme.U32(new Vector4(0.10f, 0.10f, 0.12f, 1f));
        var line = EditorTheme.U32(new Vector4(0.25f, 0.25f, 0.28f, 1f));
        string Px(string v) => v.EndsWith("px") ? PxNum(v[..^2]) : v == "auto" ? "auto" : v;

        void Layer(string label, Vector4 fill, string t, string r, string bo, string l)
        {
            dl.AddRectFilled(mn, mx, EditorTheme.U32(fill));
            dl.AddRect(mn, mx, line);
            dl.AddText(mn + new Vector2(4, 2), ink, label);
            float cx = (mn.X + mx.X) * 0.5f, cy = (mn.Y + mx.Y) * 0.5f - lh * 0.5f;
            void Num(string s, float x, float y) => dl.AddText(new Vector2(x, y), ink, s);
            Num(t, cx - ImGui.CalcTextSize(t).X * 0.5f, mn.Y + 3);
            Num(bo, cx - ImGui.CalcTextSize(bo).X * 0.5f, mx.Y - lh - 3);
            Num(l, mn.X + (padX - ImGui.CalcTextSize(l).X) * 0.5f, cy);
            Num(r, mx.X - padX + (padX - ImGui.CalcTextSize(r).X) * 0.5f, cy);
            mn += new Vector2(padX, padY);
            mx -= new Vector2(padX, padY);
        }
        static string D(float v) => MathF.Abs(v) < 0.005f ? "-" : Fmt(v);
        if (positioned)
            Layer("position", DPosition, Px(cs.getPropertyValue("top")), Px(cs.getPropertyValue("right")), Px(cs.getPropertyValue("bottom")), Px(cs.getPropertyValue("left")));
        Layer("margin", DMargin, D(b.MT), D(b.MR), D(b.MB), D(b.ML));
        Layer("border", DBorder, D(b.BT), D(b.BR), D(b.BB), D(b.BL));
        Layer("padding", DPadding, D(b.PT), D(b.PR), D(b.PB), D(b.PL));
        dl.AddRectFilled(mn, mx, EditorTheme.U32(DContent));
        dl.AddRect(mn, mx, line);
        var txt = $"{Fmt(b.ContentW)} × {Fmt(b.ContentH)}";
        var ts = ImGui.CalcTextSize(txt);
        dl.AddText(new Vector2((mn.X + mx.X - ts.X) * 0.5f, (mn.Y + mx.Y - ts.Y) * 0.5f), ink, txt);
        ImGui.PopFont();
        var scale = MathF.Abs(b.Sx - 1) > 0.005f || MathF.Abs(b.Sy - 1) > 0.005f ? $"   ·   drawn ×{Fmt(b.Sx)}" + (MathF.Abs(b.Sx - b.Sy) > 0.005f ? $"/{Fmt(b.Sy)}" : "") + " (transforms)" : "";
        EditorTheme.Dim($"on screen {Fmt(b.W)} × {Fmt(b.H)} at ({Fmt(b.X)}, {Fmt(b.Y)}){scale}   ·   position: {pos}   ·   display: {cs.getPropertyValue("display")}");
    }

    private static string PxNum(string num)
        => float.TryParse(num, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f) ? (MathF.Abs(f) < 0.005f ? "0" : Fmt(f)) : num;

    // ═════════════════════════════════════════════════════════════════════
    //  Attributes (+ text)
    // ═════════════════════════════════════════════════════════════════════

    private void AttributesTab(Element el)
    {
        ImGui.PushFont(EditorTheme.Or(EditorTheme.MonoFont));
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(4, 1));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(5, 3));
        EditorTheme.Colored(TagColor, $"<{el._local}>");
        var names = el.getAttributeNames();
        if (el is HTMLElement h && !names.Contains("style") && (h._style?.length ?? 0) > 0)
            names.Add("style");
        foreach (var n in names)
        {
            ImGui.PushID("a:" + n);
            ImGui.Indent(14);
            EditorTheme.Colored(AttrColor, n);
            ImGui.SameLine(0, 0);
            EditorTheme.Dim("=");
            ImGui.SameLine(0, 2);
            var v = ElementsEdits.AttrValue(el, n) ?? "";
            if (EditField("a:" + n, v, ImGui.GetContentRegionAvail().X - 26, out var nv))
            {
                Edits.SetAttr(el, n, nv, out var err);
                Fail(err);
            }
            if (n == "style")
                EditorTheme.Tooltip("The live inline style (el.style.cssText)");
            ImGui.SameLine();
            if (EditorTheme.IconButton($"{Icons.Error}##rm", $"Remove the {n} attribute"))
            {
                Edits.SetAttr(el, n, null, out var err);
                Fail(err);
            }
            ImGui.Unindent(14);
            ImGui.PopID();
        }
        ImGui.Indent(14);
        ImGui.SetNextItemWidth(-1);
        if (ImGui.InputTextWithHint("##addattr", "+ name=\"value\"   (Enter adds)", ref _addAttr, 4096, ImGuiInputTextFlags.EnterReturnsTrue))
        {
            var t = _addAttr.Trim();
            int eq = t.IndexOf('=');
            string name = eq < 0 ? t : t[..eq].Trim();
            string val = eq < 0 ? "" : t[(eq + 1)..].Trim();
            if (val.Length >= 2 && (val[0] == '"' && val[^1] == '"' || val[0] == '\'' && val[^1] == '\''))
                val = val[1..^1];
            if (name.Length > 0 && Edits.SetAttr(el, name, val, out var err))
                _addAttr = "";
            else
                Fail($"invalid attribute name '{name}'");
            ImGui.SetKeyboardFocusHere(-1);
        }
        ImGui.Unindent(14);
        ImGui.PopStyleVar(2);
        ImGui.Spacing();
        ImGui.SeparatorText("Text");
        if (ElementsDom.CanEditText(el))
        {
            var live = el.textContent ?? "";
            if (!ReferenceEquals(_textFor, el) || !_textActive)
            {
                _textFor = el;
                _textBuf = live;
            }
            float lines = Math.Clamp(_textBuf.Count(c => c == '\n') + 2, 2, 8);
            ImGui.InputTextMultiline("##text", ref _textBuf, 65536, new Vector2(-1, lines * ImGui.GetTextLineHeight() + 8));
            _textActive = ImGui.IsItemActive();
            if (ImGui.IsItemDeactivatedAfterEdit() && _textBuf != live)
            {
                Edits.SetTextContent(el, _textBuf, out var err);
                Fail(err);
            }
            EditorTheme.Dim("Applied when the field loses focus. Undo: Ctrl+Z.");
        }
        else if (ElementsDom.HasElementChild(el))
            EditorTheme.Dim("Has element children: select one to edit its text.");
        else
            EditorTheme.Dim($"<{el._local}> has no editable text.");
        ImGui.PopFont();
        ImGui.Spacing();
        ImGui.SeparatorText("Element");
        var rect = el._connected ? el.getBoundingClientRect() : new DOMRect();
        EditorTheme.Dim($"{ElementsDom.ElementChildCount(el)} element children · {(ElementsDom.Rendered(el) ? "rendered" : "not rendered")} · " +
                        $"rect {Fmt((float)rect.x)}, {Fmt((float)rect.y)}  {Fmt((float)rect.width)} × {Fmt((float)rect.height)}");
        if (ImGui.SmallButton("Copy outerHTML"))
            Copy(el.outerHTML, "outerHTML");
    }
}
