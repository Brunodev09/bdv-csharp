using System.Diagnostics;
using System.Numerics;
using System.Text.Json.Nodes;
using BdvEngine.Dom;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>
/// The Elements view: a DevTools-style inspector for the HTML / CSS UI of a web game (tsnet web page). The element
/// tree of <c>document</c> (lazy, virtualised, searchable by text or CSS selector), a box-model highlight over the game
/// picture for the hovered row, an inspect pick in the viewport, and the selected element's attributes, inline style,
/// matched rules, computed style and box model — with live edits (undoable, never written to files) and Copy as CSS / TS.
/// Not a web page: one dim line, no work. HTTP: <c>/editor/elements/*</c> (<see cref="ElementsApi"/>).
/// </summary>
[EditorPanel("Elements", 50, openByDefault: true, Dock = DockArea.Right)]
internal sealed partial class ElementsPanel : FeaturePanel
{
    protected override string Title => "Elements###bdv_elements";
    protected override Vector2 Padding => new(6, 6);

    internal readonly ElementsEdits Edits;
    internal EditorShell Shell => S;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double Now => _clock.Elapsed.TotalSeconds;

    // ── selection / highlight ──
    /// <summary>The inspected element (null: none).</summary>
    public Element? Selected
    {
        get; private set;
    }
    private string? _selSelector;            // to find it again when the page replaces it (innerHTML re-render, reload)
    private double _reacquireAt;
    private Element? _rowHover;
    private int _rowHoverFrame = -10;
    private Element? _pickHover;
    private bool _detailsHover;
    private int _detailsHoverFrame = -10;
    /// <summary>The box drawn over the viewport when nothing is hovered (<c>/editor/elements/highlight</c>).</summary>
    internal Element? ApiHighlight;
    private readonly PickTool _pick;

    // ── tree ──
    private enum RowKind : byte
    {
        Element, Text, More
    }
    private readonly record struct Row(Node Node, int Depth, bool HasKids, bool Expanded, RowKind Kind, int More = 0);
    private readonly HashSet<Element> _expanded = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Element> _allKids = new(ReferenceEqualityComparer.Instance);
    private readonly List<Row> _rows = new();
    private const int MaxKids = 400;
    private bool _scrollToSel;
    private bool _defaultsExpanded;
    private Document? _doc;
    private float _treeFrac = 0.48f;

    // ── search ──
    private string _search = "", _searchRan = "";
    private double _searchTypedAt;
    private List<Element> _matches = new();
    private HashSet<Element> _matchSet = new(ReferenceEqualityComparer.Instance);
    private int _matchIdx = -1;

    // ── persistence across reloads ──
    private static readonly Dictionary<string, string> _fallbackStore = new();
    private IDictionary<string, string> Store => S.Host?.Store ?? _fallbackStore;
    /// <summary>Keyed by the page's web root (every tsnet game shares the engine's ProjectRoot), else the project.</summary>
    private string StoreKey => "elements:" + (BdvEngine.Web.WebApp.ProjectDir is { Length: > 0 } web ? web : S.ProjectRoot);
    private string? _pendingSel;
    private List<string>? _pendingExp;
    private double _pendingUntil = -1, _pendingPoll;
    private bool _stateDirty;
    private double _stateSavedAt;

    public ElementsPanel(EditorShell s) : base(s)
    {
        Edits = new ElementsEdits(s);
        _pick = new PickTool(this);
        S.Viewport.Overlays.Add(DrawOverlay);
        ElementsApi.Register(this);
        LoadState();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  selection
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Inspect <paramref name="el"/>; <paramref name="reveal"/> expands its ancestors and scrolls the tree to it.</summary>
    internal void Select(Element? el, bool reveal = true)
    {
        if (!ReferenceEquals(el, Selected))
        {
            Selected = el;
            _selSelector = el != null ? SafeSelector(el) : null;
            _editKey = null;
            _textFor = null;
            _computedFor = null;
            _addDecl = _addAttr = "";
            SaveStateSoon();
        }
        if (el != null && reveal)
            Reveal(el);
    }

    private void Reveal(Element el)
    {
        for (var p = el._parent as Element; p != null; p = p._parent as Element)
            _expanded.Add(p);
        _scrollToSel = true;
    }

    private static string? SafeSelector(Element el)
    {
        try
        {
            return el._connected ? ElementsDom.SelectorOf(el) : null;
        }
        catch { return null; }
    }

    internal bool Picking => ReferenceEquals(S.Viewport.Tool, _pick);

    internal void SetPicking(bool on)
    {
        if (on == Picking)
            return;
        S.Viewport.Tool = on ? _pick : null;
    }

    /// <summary>The page replaced the selected element (re-rendered HUD, reload): select the one now at its selector.</summary>
    internal void Reacquire(Document doc, bool now = false)
    {
        if (Selected == null || Selected._connected || _selSelector == null || (!now && Now < _reacquireAt))
            return;
        _reacquireAt = Now + 0.25;
        try
        {
            if (ElementsDom.Query(doc, _selSelector) is { } again)
            {
                var keep = _selSelector;
                Selected = again;
                _selSelector = keep;
                _computedFor = null;
                _textFor = null;
            }
        }
        catch { }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  frame
    // ═════════════════════════════════════════════════════════════════════

    protected override void Tick()
    {
        // trivial unless there is something to restore / save
        if (_pendingSel == null && _pendingExp == null && !_stateDirty)
            return;
        double now = Now;
        if (_stateDirty && now - _stateSavedAt > 0.5)
        {
            using var page = new PageScope(S);
            SaveState();
        }
        if ((_pendingSel != null || _pendingExp != null) && now >= _pendingPoll)
        {
            _pendingPoll = now + 0.25;
            if (ElementsDom.Doc is not { documentElement: not null } doc)
                return;
            if (_pendingUntil < 0)
                _pendingUntil = now + 12;
            using var page = new PageScope(S);
            RestorePending(doc, now > _pendingUntil);
        }
    }

    protected override void DrawPanel()
    {
        var doc = ElementsDom.Doc;
        if (doc?.documentElement == null)
        {
            EditorTheme.Dim("Not a web page: the Elements view inspects the HTML of tsnet web games.");
            if (Picking)
                SetPicking(false);
            return;
        }
        using var page = new PageScope(S);
        if (!ReferenceEquals(doc, _doc))
        {
            _doc = doc;
            _defaultsExpanded = false;
            _rows.Clear();
        }
        if (!_defaultsExpanded)
        {
            _defaultsExpanded = true;
            _expanded.Add(doc.documentElement);
            if (doc.body != null)
                _expanded.Add(doc.body);
        }
        Reacquire(doc);
        Toolbar(doc);

        var io = ImGui.GetIO();
        float avail = ImGui.GetContentRegionAvail().Y;
        float treeH = MathF.Round(Math.Clamp(_treeFrac * avail, 60, MathF.Max(60, avail - 90)));
        ImGui.BeginChild("##eltree", new Vector2(0, treeH), ImGuiChildFlags.Borders, ImGuiWindowFlags.HorizontalScrollbar);
        DrawTree(doc);
        ImGui.EndChild();

        // splitter
        ImGui.InvisibleButton("##elsplit", new Vector2(MathF.Max(1, ImGui.GetContentRegionAvail().X), 7));
        bool hov = ImGui.IsItemHovered(), act = ImGui.IsItemActive();
        if (hov || act)
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeNS);
        if (act && avail > 1)
        {
            _treeFrac = Math.Clamp((treeH + io.MouseDelta.Y) / avail, 0.12f, 0.88f);
            SaveStateSoon();
        }
        var mn = ImGui.GetItemRectMin();
        var mx = ImGui.GetItemRectMax();
        ImGui.GetWindowDrawList().AddLine(new Vector2(mn.X + 20, (mn.Y + mx.Y) * 0.5f), new Vector2(mx.X - 20, (mn.Y + mx.Y) * 0.5f),
            EditorTheme.U32(hov || act ? EditorTheme.Accent : EditorTheme.WithAlpha(EditorTheme.TextDim, 0.35f)), 2f);

        ImGui.BeginChild("##eldetails", Vector2.Zero, ImGuiChildFlags.None);
        DrawDetails(doc);
        ImGui.EndChild();
    }

    private void Toolbar(Document doc)
    {
        if (EditorTheme.Toggle($"{Icons.Target}##elpick", Picking,
                "Pick an element in the viewport (DevTools' inspect): hover to see its box, click to select it. Finds pointer-events:none HUD elements too. Shift+click keeps picking, Esc stops."))
            SetPicking(!Picking);
        ImGui.SameLine(0, 4);
        var io = ImGui.GetIO();
        bool focus = ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && (io.KeyCtrl || io.KeySuper) && ImGui.IsKeyPressed(ImGuiKey.F, false);
        bool searching = _search.Trim().Length > 0;
        float countW = searching ? 128 : 0;
        if (focus)
            ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(MathF.Max(60, ImGui.GetContentRegionAvail().X - countW));
        string before = _search;
        bool enter = ImGui.InputTextWithHint("##elsearch", $"{Icons.Search} tag, #id, .class, text or CSS selector", ref _search, 512, ImGuiInputTextFlags.EnterReturnsTrue);
        if (ImGui.IsItemActive() && ImGui.IsKeyPressed(ImGuiKey.Escape))
            _search = "";
        if (enter)
            ImGui.SetKeyboardFocusHere(-1);   // stay in the field: Enter again = next match
        EditorTheme.Tooltip("Search the page: a CSS selector (#hud .bar, [data-id], div > span) and/or text in tags, ids, classes, attribute values and texts. Enter: next match, Shift+Enter: previous. Ctrl+F focuses it.");
        if (_search != before)
            _searchTypedAt = ImGui.GetTime();
        bool ran = false;
        if (_search != _searchRan && (ImGui.GetTime() - _searchTypedAt > 0.2 || enter))
        {
            RunSearch(doc);
            ran = true;
        }
        if (searching)
        {
            ImGui.SameLine(0, 4);
            EditorTheme.Dim(_matches.Count == 0 ? "no match" : $"{_matchIdx + 1}/{_matches.Count}");
            ImGui.SameLine(0, 2);
            if (EditorTheme.IconButton($"{Icons.Down}##elnext", "Next match (Enter)"))
                NextMatch(+1);
            ImGui.SameLine(0, 0);
            if (EditorTheme.IconButton("▴##elprev", "Previous match (Shift+Enter)"))
                NextMatch(-1);
            ImGui.SameLine(0, 0);
            if (EditorTheme.IconButton($"{Icons.Error}##elclr", "Clear the search"))
            {
                _search = "";
            }
        }
        if (enter && !ran && _matches.Count > 0)
            NextMatch(io.KeyShift ? -1 : +1);
    }

    private void RunSearch(Document doc)
    {
        _searchRan = _search;
        _matches = ElementsDom.Search(doc, _search);
        _matchSet = new HashSet<Element>(_matches, ReferenceEqualityComparer.Instance);
        _matchIdx = -1;
        if (_matches.Count > 0)
            NextMatch(+1);
    }

    private void NextMatch(int dir)
    {
        _matches.RemoveAll(e => !e._connected);
        if (_matches.Count == 0)
        {
            _matchIdx = -1;
            return;
        }
        _matchIdx = ((_matchIdx + dir) % _matches.Count + _matches.Count) % _matches.Count;
        Select(_matches[_matchIdx]);
    }

    /// <summary>Search from the HTTP API: the matches (the first one selected).</summary>
    internal List<Element> SearchFor(Document doc, string q)
    {
        _search = q;
        RunSearch(doc);
        return _matches;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  tree
    // ═════════════════════════════════════════════════════════════════════

    private void BuildRows(Document doc)
    {
        _rows.Clear();
        if (doc.documentElement is { } root)
            AddRow(root, 0);
    }

    private void AddRow(Element e, int depth)
    {
        bool kids = ElementsDom.HasElementChild(e);
        bool exp = kids && _expanded.Contains(e);
        _rows.Add(new Row(e, depth, kids, exp, RowKind.Element));
        if (!exp || depth > 256)
            return;
        int n = 0;
        foreach (var k in ElementsDom.TreeKids(e))
        {
            if (n++ >= MaxKids && !_allKids.Contains(e))
            {
                int rest = ElementsDom.TreeKids(e).Count() - MaxKids;
                _rows.Add(new Row(e, depth + 1, false, false, RowKind.More, rest));
                break;
            }
            if (k is Element ce)
                AddRow(ce, depth + 1);
            else
                _rows.Add(new Row(k, depth + 1, false, false, RowKind.Text));
        }
    }

    private unsafe void DrawTree(Document doc)
    {
        BuildRows(doc);
        ImGui.PushFont(EditorTheme.Or(EditorTheme.MonoFont));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(6, 1));
        float rowH = ImGui.GetTextLineHeightWithSpacing();
        int selIdx = Selected == null ? -1 : _rows.FindIndex(r => ReferenceEquals(r.Node, Selected));
        if (_scrollToSel && selIdx >= 0)
        {
            _scrollToSel = false;
            float y = selIdx * rowH, top = ImGui.GetScrollY(), h = ImGui.GetWindowHeight();
            if (y < top || y + rowH * 2 > top + h)
                ImGui.SetScrollY(MathF.Max(0, y - h * 0.4f));
        }
        else if (_scrollToSel && Selected == null)
            _scrollToSel = false;
        TreeKeys(selIdx);
        float indent = ImGui.GetFontSize() * 0.95f;
        var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper_ImGuiListClipper());
        clipper.Begin(_rows.Count, rowH);
        while (clipper.Step())
            for (int i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                DrawRow(i, indent);
        clipper.End();
        clipper.Destroy();
        ImGui.PopStyleVar();
        ImGui.PopFont();
    }

    private void TreeKeys(int selIdx)
    {
        if (!ImGui.IsWindowFocused() || ImGui.GetIO().WantTextInput || selIdx < 0)
            return;
        var row = _rows[selIdx];
        var el = (Element)row.Node;
        if (ImGui.IsKeyPressed(ImGuiKey.DownArrow))
            SelectRow(selIdx + 1, +1);
        else if (ImGui.IsKeyPressed(ImGuiKey.UpArrow))
            SelectRow(selIdx - 1, -1);
        else if (ImGui.IsKeyPressed(ImGuiKey.RightArrow))
        {
            if (row.HasKids && !row.Expanded)
            {
                _expanded.Add(el);
                SaveStateSoon();
            }
            else if (row.Expanded)
                SelectRow(selIdx + 1, +1);
        }
        else if (ImGui.IsKeyPressed(ImGuiKey.LeftArrow))
        {
            if (row.Expanded)
            {
                _expanded.Remove(el);
                SaveStateSoon();
            }
            else if (el._parent is Element p && p._parent is not Document)
                Select(p);
            else if (el._parent is Element p2)
                Select(p2);
        }
    }

    private void SelectRow(int i, int dir)
    {
        while (i >= 0 && i < _rows.Count && _rows[i].Kind != RowKind.Element)
            i += dir;
        if (i >= 0 && i < _rows.Count)
            Select((Element)_rows[i].Node);
    }

    private static readonly Vector4 TagColor = new(0.80f, 0.55f, 0.95f, 1f);
    private static readonly Vector4 IdColor = new(0.98f, 0.70f, 0.38f, 1f);
    private static readonly Vector4 ClassColor = new(0.45f, 0.80f, 0.82f, 1f);

    private void DrawRow(int i, float indent)
    {
        var row = _rows[i];
        ImGui.PushID(i);
        var start = ImGui.GetCursorScreenPos();
        var dl = ImGui.GetWindowDrawList();
        float lineH = ImGui.GetTextLineHeight();
        var el = row.Node as Element;
        bool sel = row.Kind == RowKind.Element && ReferenceEquals(row.Node, Selected);
        bool tinted = el != null && (_matchSet.Contains(el) || ReferenceEquals(el, _pickHover));
        if (tinted && !sel)
        {
            var c = ReferenceEquals(el, _pickHover) ? EditorTheme.AccentSoft : EditorTheme.WithAlpha(EditorTheme.Warn, 0.13f);
            dl.AddRectFilled(start, start + new Vector2(MathF.Max(ImGui.GetContentRegionAvail().X, 4000), lineH), EditorTheme.U32(c));
        }
        // the row is as wide as its text (horizontal scroll) or the window
        float x0 = start.X + row.Depth * indent;
        float arrowW = ImGui.CalcTextSize(Icons.Right).X + 4;
        var parts = RowParts(row);
        float textW = 0;
        foreach (var (t, _) in parts)
            textW += ImGui.CalcTextSize(t).X;
        float w = MathF.Max(ImGui.GetContentRegionAvail().X, x0 - start.X + arrowW + textW + 16);
        bool clicked = ImGui.Selectable("##r", sel, ImGuiSelectableFlags.AllowDoubleClick, new Vector2(w, lineH));
        bool hovered = ImGui.IsItemHovered();
        if (hovered && el != null)
        {
            _rowHover = el;
            _rowHoverFrame = S.Frame;
        }
        if (row.Kind == RowKind.Text && row.Node._parent is Element tp && hovered)
        {
            _rowHover = tp;
            _rowHoverFrame = S.Frame;
        }
        float mouseX = ImGui.GetIO().MousePos.X;
        if (clicked)
        {
            if (row.Kind == RowKind.More && el != null)
            {
                _allKids.Add(el);
            }
            else if (row.HasKids && el != null && (mouseX < x0 + arrowW || ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)))
            {
                if (!_expanded.Remove(el))
                    _expanded.Add(el);
                if (ImGui.GetIO().KeyAlt)
                    SetExpandedDeep(el, _expanded.Contains(el));
                SaveStateSoon();
                if (mouseX >= x0 + arrowW)
                    Select(el, reveal: false);
            }
            else if (el != null && row.Kind == RowKind.Element)
                Select(el, reveal: false);
            else if (row.Kind == RowKind.Text && row.Node._parent is Element p)
                Select(p, reveal: false);
        }
        if (el != null && row.Kind == RowKind.Element)
            RowMenu(el);
        // content
        bool rendered = el == null || row.Kind != RowKind.Element || ElementsDom.Rendered(el);
        float alpha = rendered ? 1f : 0.5f;
        if (row.HasKids)
            dl.AddText(new Vector2(x0, start.Y), EditorTheme.U32(EditorTheme.WithAlpha(EditorTheme.TextDim, alpha)), row.Expanded ? Icons.Down : Icons.Right);
        float x = x0 + arrowW;
        foreach (var (t, c) in parts)
        {
            dl.AddText(new Vector2(x, start.Y), EditorTheme.U32(EditorTheme.WithAlpha(c, c.W * alpha)), t);
            x += ImGui.CalcTextSize(t).X;
        }
        if (el != null && row.Kind == RowKind.Element && Edits.Tracked(el) && Edits.IsEdited(el))
            dl.AddText(new Vector2(x + 6, start.Y), EditorTheme.U32(EditorTheme.Override), Icons.Dot);
        if (hovered && !rendered)
            EditorTheme.Tooltip("Not rendered (display: none, or inside a display: none element)");
        ImGui.PopID();
    }

    private static List<(string, Vector4)> RowParts(Row row)
    {
        var l = new List<(string, Vector4)>(4);
        if (row.Kind == RowKind.More)
        {
            l.Add(($"… {row.More} more (click to show all)", EditorTheme.TextDim));
            return l;
        }
        if (row.Kind == RowKind.Text)
        {
            l.Add(("\"" + ElementsDom.Preview(((Text)row.Node)._data, 70) + "\"", EditorTheme.SynString));
            return l;
        }
        var e = (Element)row.Node;
        l.Add((e._local, TagColor));
        if (e._id.Length > 0)
            l.Add(("#" + e._id, IdColor));
        if (e._classes.Length > 0)
            l.Add(("." + string.Join(".", e._classes), ClassColor));
        if (ElementsDom.OwnText(e, 50) is { } t)
            l.Add(("  \"" + t + "\"", EditorTheme.WithAlpha(EditorTheme.SynString, 0.85f)));
        else if (!row.Expanded && row.HasKids)
            l.Add(($"  {ElementsDom.ElementChildCount(e)}", EditorTheme.WithAlpha(EditorTheme.TextDim, 0.7f)));
        return l;
    }

    private void SetExpandedDeep(Element el, bool on)
    {
        int n = 0;
        foreach (var node in DOM.Walk(el))
        {
            if (node is not Element e || !ElementsDom.HasElementChild(e))
                continue;
            if (on)
                _expanded.Add(e);
            else
                _expanded.Remove(e);
            if (++n > 3000)
                break;
        }
    }

    private void RowMenu(Element el)
    {
        if (!ImGui.BeginPopupContextItem("##elctx"))
            return;
        EditorTheme.Dim(ElementsDom.Label(el));
        ImGui.Separator();
        if (ImGui.MenuItem("Copy selector"))
            Copy(Edits.SelectorFor(el), "Selector");
        if (ImGui.MenuItem("Copy as CSS"))
            Copy(Edits.CopyCss(el), "CSS");
        if (ImGui.MenuItem("Copy as TS"))
            Copy(Edits.CopyTs(el), "TypeScript");
        if (ImGui.MenuItem("Copy outerHTML"))
            Copy(el.outerHTML, "outerHTML");
        ImGui.Separator();
        if (ImGui.MenuItem("Expand all"))
        {
            SetExpandedDeep(el, true);
            SaveStateSoon();
        }
        if (ImGui.MenuItem("Collapse all"))
        {
            SetExpandedDeep(el, false);
            SaveStateSoon();
        }
        if (ImGui.MenuItem("Hide (visibility: hidden)", null, ((el as HTMLElement)?.style.getPropertyValue("visibility") ?? "") == "hidden"))
        {
            bool hidden = ((el as HTMLElement)?.style.getPropertyValue("visibility") ?? "") == "hidden";
            if (!Edits.SetStyle(el, "visibility", hidden ? "" : "hidden", null, out var err) && err != null)
                S.Notify(err, EditorTheme.Warn);
        }
        if (Edits.Tracked(el) && ImGui.MenuItem("Reset edits"))
            Edits.Reset(el);
        ImGui.EndPopup();
    }

    internal void Copy(string text, string what)
    {
        try
        {
            ImGui.SetClipboardText(text);
            S.Notify($"{what} copied");
        }
        catch (Exception e) { S.Notify($"Copy failed: {e.Message}", EditorTheme.Err); }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  viewport highlight (DevTools' box model colours)
    // ═════════════════════════════════════════════════════════════════════

    private static readonly uint CContent = EditorTheme.U32(new Vector4(111 / 255f, 168 / 255f, 220 / 255f, 0.66f));
    private static readonly uint CPadding = EditorTheme.U32(new Vector4(147 / 255f, 196 / 255f, 125 / 255f, 0.55f));
    private static readonly uint CBorder = EditorTheme.U32(new Vector4(255 / 255f, 229 / 255f, 153 / 255f, 0.66f));
    private static readonly uint CMargin = EditorTheme.U32(new Vector4(246 / 255f, 178 / 255f, 107 / 255f, 0.66f));

    /// <summary>What the viewport highlights now: the pick tool's hover, a hovered tree row, the box model diagram's
    /// element, else the HTTP highlight.</summary>
    internal Element? HighlightTarget()
    {
        if (_pickHover != null)
            return _pickHover;
        if (_rowHover != null && S.Frame - _rowHoverFrame <= 1)
            return _rowHover;
        if (_detailsHover && S.Frame - _detailsHoverFrame <= 1 && Selected != null)
            return Selected;
        return ApiHighlight;
    }

    private void DrawOverlay(ImDrawListPtr dl, RectF r)
    {
        var el = HighlightTarget();
        if (el == null || !el._connected || !ElementsDom.PageRunning)
            return;
        using var page = new PageScope(S);
        if (ElementsDom.BoxOf(el) is not { Rendered: true } b)
            return;
        DrawBox(dl, r.Min, b);
        DrawLabel(dl, r, b, el);
    }

    internal static void DrawBox(ImDrawListPtr dl, Vector2 o, ElementBox b)
    {
        var bMin = o + new Vector2(b.X, b.Y);
        var bMax = bMin + new Vector2(b.W, b.H);
        float sx = b.Sx, sy = b.Sy;
        var mMin = bMin - new Vector2(b.ML * sx, b.MT * sy);
        var mMax = bMax + new Vector2(b.MR * sx, b.MB * sy);
        var pMin = bMin + new Vector2(b.BL * sx, b.BT * sy);
        var pMax = bMax - new Vector2(b.BR * sx, b.BB * sy);
        var cMin = pMin + new Vector2(b.PL * sx, b.PT * sy);
        var cMax = pMax - new Vector2(b.PR * sx, b.PB * sy);
        if (cMax.X < cMin.X)
            cMax.X = cMin.X;
        if (cMax.Y < cMin.Y)
            cMax.Y = cMin.Y;
        Ring(dl, mMin, mMax, bMin, bMax, CMargin);
        Ring(dl, bMin, bMax, pMin, pMax, CBorder);
        Ring(dl, pMin, pMax, cMin, cMax, CPadding);
        if (cMax.X > cMin.X && cMax.Y > cMin.Y)
            dl.AddRectFilled(cMin, cMax, CContent);
        if (b.W <= 0.5f || b.H <= 0.5f)
            dl.AddRect(bMin - new Vector2(1, 1), bMax + new Vector2(1, 1), EditorTheme.U32(new Vector4(111 / 255f, 168 / 255f, 220 / 255f, 1f)));
    }

    private static void Ring(ImDrawListPtr dl, Vector2 oMin, Vector2 oMax, Vector2 iMin, Vector2 iMax, uint col)
    {
        if (oMax.X <= oMin.X || oMax.Y <= oMin.Y)
            return;
        if (iMin.Y > oMin.Y)
            dl.AddRectFilled(oMin, new Vector2(oMax.X, MathF.Min(iMin.Y, oMax.Y)), col);
        if (oMax.Y > iMax.Y)
            dl.AddRectFilled(new Vector2(oMin.X, MathF.Max(iMax.Y, oMin.Y)), oMax, col);
        float y0 = MathF.Max(oMin.Y, iMin.Y), y1 = MathF.Min(oMax.Y, iMax.Y);
        if (y1 <= y0)
            return;
        if (iMin.X > oMin.X)
            dl.AddRectFilled(new Vector2(oMin.X, y0), new Vector2(MathF.Min(iMin.X, oMax.X), y1), col);
        if (oMax.X > iMax.X)
            dl.AddRectFilled(new Vector2(MathF.Max(iMax.X, oMin.X), y0), new Vector2(oMax.X, y1), col);
    }

    private static void DrawLabel(ImDrawListPtr dl, RectF r, ElementBox b, Element el)
    {
        var parts = new List<(string, Vector4)> { (el._local, TagColor) };
        if (el._id.Length > 0)
            parts.Add(("#" + el._id, IdColor));
        if (el._classes.Length > 0)
        {
            var cls = "." + string.Join(".", el._classes);
            if (cls.Length > 48)
                cls = cls[..47] + "…";
            parts.Add((cls, ClassColor));
        }
        parts.Add(($"  {Fmt(b.W)} × {Fmt(b.H)}", EditorTheme.TextDim));
        float w = 0;
        foreach (var (t, _) in parts)
            w += ImGui.CalcTextSize(t).X;
        float h = ImGui.GetTextLineHeight();
        var pad = new Vector2(6, 3);
        var size = new Vector2(w, h) + pad * 2;
        var o = r.Min;
        float top = o.Y + b.Y - b.MT * b.Sy;
        var p = new Vector2(o.X + b.X, top - size.Y - 4);
        if (p.Y < r.Y)
            p.Y = o.Y + b.Y + b.H + b.MB * b.Sy + 4;
        if (p.Y + size.Y > r.Y + r.H)
            p.Y = MathF.Max(r.Y, o.Y + b.Y + 2);
        p.X = Math.Clamp(p.X, r.X + 2, MathF.Max(r.X + 2, r.X + r.W - size.X - 2));
        dl.AddRectFilled(p, p + size, EditorTheme.U32(new Vector4(0.09f, 0.10f, 0.12f, 0.94f)), 3);
        dl.AddRect(p, p + size, EditorTheme.U32(new Vector4(0.30f, 0.33f, 0.38f, 1f)), 3);
        float x = p.X + pad.X;
        foreach (var (t, c) in parts)
        {
            dl.AddText(new Vector2(x, p.Y + pad.Y), EditorTheme.U32(c), t);
            x += ImGui.CalcTextSize(t).X;
        }
    }

    internal static string Fmt(float v)
    {
        if (!float.IsFinite(v))
            return "?";
        var r = MathF.Round(v, 2);
        return r == MathF.Round(r) ? ((int)r).ToString(System.Globalization.CultureInfo.InvariantCulture) : r.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  pick in the viewport
    // ═════════════════════════════════════════════════════════════════════

    private sealed class PickTool(ElementsPanel p) : IViewportTool
    {
        private Vector2? _last;
        private double _at;
        public string Hint => "Click an element to inspect it  (Ctrl+click: the one below · Shift+click keeps picking)";

        public void Hover(Vector2? point)
        {
            if (point is not { } pt || ElementsDom.Doc is not { } doc)
            {
                p._pickHover = null;
                _last = null;
                return;
            }
            double now = ImGui.GetTime();
            if (_last is { } l && Vector2.DistanceSquared(l, pt) < 0.25f && now - _at < 0.2)
                return;
            _last = pt;
            _at = now;
            using var page = new PageScope(p.S);
            p._pickHover = ElementsDom.InspectHit(doc, pt.X, pt.Y);
        }

        public bool Click(Vector2 point, bool shift, bool ctrl)
        {
            using var page = new PageScope(p.S);
            if (ElementsDom.Doc is not { } doc)
                return false;
            Element? el = ElementsDom.InspectHit(doc, point.X, point.Y);
            if (ctrl)
            {
                // the painted boxes under the point, topmost first: the one after the current selection
                var stack = ElementsDom.HitsAt(doc, point.X, point.Y, 64).Where(h => h.Paints && h.Skipped == null).Select(h => h.El).Distinct().ToList();
                if (stack.Count > 0)
                    el = stack[(stack.IndexOf(p.Selected!) + 1) % stack.Count];
            }
            if (el != null)
            {
                p.Select(el);
                p.Focus();
            }
            return shift;
        }

        public void Ended()
        {
            p._pickHover = null;
            _last = null;
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  state across reloads (host store, keyed by project)
    // ═════════════════════════════════════════════════════════════════════

    private void SaveStateSoon() => _stateDirty = true;

    private void SaveState()
    {
        _stateDirty = false;
        _stateSavedAt = Now;
        try
        {
            var o = new JsonObject { ["tab"] = _tab, ["split"] = _treeFrac, ["showAll"] = _showAll };
            if (Selected is { _connected: true } sel)
                o["sel"] = SafeSelector(sel);
            else if (_selSelector != null)
                o["sel"] = _selSelector;
            var exp = new JsonArray();
            foreach (var e in _expanded)
            {
                if (!e._connected || e._local is "html" or "body")
                    continue;
                if (SafeSelector(e) is { } s)
                    exp.Add(s);
                if (exp.Count >= 120)
                    break;
            }
            o["exp"] = exp;
            Store[StoreKey] = o.ToJsonString();
        }
        catch (Exception e) { Console.Error.WriteLine($"[editor] elements state: {e.Message}"); }
    }

    /// <summary>The state kept across reloads (HTTP <c>state</c>); <paramref name="simulateReload"/> saves it, forgets the
    /// selection and expansion and restores them from the store as a fresh shell would (polling until they exist).</summary>
    internal JsonObject StateJson(bool simulateReload)
    {
        SaveState();
        if (simulateReload)
        {
            Selected = null;
            _selSelector = null;
            _expanded.Clear();
            _defaultsExpanded = false;
            _rows.Clear();
            _pendingUntil = -1;
            _pendingPoll = 0;
            LoadState();
        }
        Store.TryGetValue(StoreKey, out var json);
        return new JsonObject
        {
            ["key"] = StoreKey,
            ["host"] = S.Host?.Store != null,
            ["stored"] = json != null ? JsonNode.Parse(json) : null,
            ["pending"] = _pendingSel != null || _pendingExp != null
        };
    }

    private void LoadState()
    {
        try
        {
            if (!Store.TryGetValue(StoreKey, out var s) || JsonNode.Parse(s) is not JsonObject o)
                return;
            _tab = Math.Clamp(o["tab"]?.GetValue<int>() ?? 0, 0, 2);
            _treeFrac = Math.Clamp(o["split"]?.GetValue<float>() ?? _treeFrac, 0.12f, 0.88f);
            _showAll = o["showAll"]?.GetValue<bool>() ?? false;
            _pendingSel = o["sel"]?.GetValue<string>();
            if (o["exp"] is JsonArray a)
                _pendingExp = a.Select(x => x?.GetValue<string>()).OfType<string>().ToList();
            if (_pendingExp is { Count: 0 })
                _pendingExp = null;
        }
        catch { }
    }

    private void RestorePending(Document doc, bool last)
    {
        if (_pendingExp != null)
        {
            var left = new List<string>();
            foreach (var s in _pendingExp)
            {
                Element? e = null;
                try
                {
                    e = ElementsDom.Query(doc, s);
                }
                catch { }
                if (e != null)
                    _expanded.Add(e);
                else
                    left.Add(s);
            }
            _pendingExp = left.Count > 0 && !last ? left : null;
        }
        if (_pendingSel != null)
        {
            Element? e = null;
            try
            {
                e = ElementsDom.Query(doc, _pendingSel);
            }
            catch { _pendingSel = null; }
            if (e != null)
            {
                _pendingSel = null;
                Select(e);
                _stateDirty = false;
            }
            else if (last)
                _pendingSel = null;
        }
    }
}
