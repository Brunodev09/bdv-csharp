using BdvEngine.Dom.Css;
using BdvEngine.Dom.Layout;
using Event = BdvEngine.Three.Event;

namespace BdvEngine.Dom;

using Geometry = BdvEngine.Dom.Layout.Geometry;

/// <summary>
/// [dom-text] DOM <c>Range</c>: two boundary points in a tree, live (it follows the DOM mutations of the spec's "live range"
/// steps: removals, insertions, character data replaced). Geometry (<see cref="getClientRects"/>) and text come from the
/// layout like Chrome's.
/// </summary>
public sealed class Range
{
    internal Node _sc, _ec;
    internal int _so, _eo;
    /// <summary>The selection this range is the range of (its changes are selection changes).</summary>
    internal Selection? _owner;

    public const int START_TO_START = 0, START_TO_END = 1, END_TO_END = 2, END_TO_START = 3;

    public Range() : this(DOM.document) { }
    internal Range(Node at, int offset = 0)
    {
        _sc = _ec = at;
        _so = _eo = offset;
        LiveRanges.Add(this);
    }

    public Node startContainer => _sc;
    public int startOffset => _so;
    public Node endContainer => _ec;
    public int endOffset => _eo;
    public bool collapsed => ReferenceEquals(_sc, _ec) && _so == _eo;

    public Node commonAncestorContainer
    {
        get
        {
            var anc = new HashSet<Node>(ReferenceEqualityComparer.Instance);
            for (Node? p = _sc; p != null; p = p._parent)
                anc.Add(p);
            for (Node? p = _ec; p != null; p = p._parent)
            if (anc.Contains(p))
                return p;
            return _sc;
        }
    }

    private static Node Root(Node n)
    {
        while (n._parent != null)
            n = n._parent;
        return n;
    }

    private static void Check(Node node, int offset)
    {
        if (offset < 0 || offset > TextPositions.NodeLength(node))
            throw new DOMException($"Failed to execute on 'Range': The offset {offset} is larger than the node's length ({TextPositions.NodeLength(node)}).", "IndexSizeError");
    }

    /// <summary>Set the start (DOM "set the start or end"): an end before it, or in another tree, collapses the range there.</summary>
    public void setStart(Node node, int offset)
    {
        Check(node, offset);
        _sc = node;
        _so = offset;
        if (!ReferenceEquals(Root(_sc), Root(_ec)) || TextPositions.Compare(_sc, _so, _ec, _eo) > 0)
        {
            _ec = _sc;
            _eo = _so;
        }
        Changed();
    }

    public void setEnd(Node node, int offset)
    {
        Check(node, offset);
        _ec = node;
        _eo = offset;
        if (!ReferenceEquals(Root(_sc), Root(_ec)) || TextPositions.Compare(_sc, _so, _ec, _eo) > 0)
        {
            _sc = _ec;
            _so = _eo;
        }
        Changed();
    }

    private static (Node, int) Before(Node node) => node._parent is { } p ? (p, TextPositions.IndexOf(node)) : throw new DOMException("the given Node has no parent.", "InvalidNodeTypeError");
    public void setStartBefore(Node node)
    {
        var (p, i) = Before(node);
        setStart(p, i);
    }
    public void setStartAfter(Node node)
    {
        var (p, i) = Before(node);
        setStart(p, i + 1);
    }
    public void setEndBefore(Node node)
    {
        var (p, i) = Before(node);
        setEnd(p, i);
    }
    public void setEndAfter(Node node)
    {
        var (p, i) = Before(node);
        setEnd(p, i + 1);
    }

    public void collapse(bool toStart = false)
    {
        if (toStart)
        {
            _ec = _sc;
            _eo = _so;
        }
        else
        {
            _sc = _ec;
            _so = _eo;
        }
        Changed();
    }

    public void selectNode(Node node)
    {
        var (p, i) = Before(node);
        _sc = _ec = p;
        _so = i;
        _eo = i + 1;
        Changed();
    }

    public void selectNodeContents(Node node)
    {
        _sc = _ec = node;
        _so = 0;
        _eo = TextPositions.NodeLength(node);
        Changed();
    }

    /// <summary>Both boundary points at once (no intermediate collapse).</summary>
    internal void Set(Node sc, int so, Node ec, int eo, bool notify = true)
    {
        _sc = sc;
        _so = so;
        _ec = ec;
        _eo = eo;
        if (notify)
            Changed();
    }

    public int compareBoundaryPoints(int how, Range sourceRange)
    {
        if (!ReferenceEquals(Root(_sc), Root(sourceRange._sc)))
            throw new DOMException("The source range is in a different document.", "WrongDocumentError");
        return how switch
        {
            START_TO_START => TextPositions.Compare(_sc, _so, sourceRange._sc, sourceRange._so),
            START_TO_END => TextPositions.Compare(_ec, _eo, sourceRange._sc, sourceRange._so),
            END_TO_END => TextPositions.Compare(_ec, _eo, sourceRange._ec, sourceRange._eo),
            END_TO_START => TextPositions.Compare(_sc, _so, sourceRange._ec, sourceRange._eo),
            _ => throw new DOMException("The comparison method provided must be one of the four constants.", "NotSupportedError"),
        };
    }

    /// <summary>−1 / 0 / 1: the point (node, offset) before, inside or after the range.</summary>
    public int comparePoint(Node node, int offset)
    {
        if (!ReferenceEquals(Root(node), Root(_sc)))
            throw new DOMException("The node provided and the range are not in the same tree.", "WrongDocumentError");
        Check(node, offset);
        if (TextPositions.Compare(node, offset, _sc, _so) < 0)
            return -1;
        if (TextPositions.Compare(node, offset, _ec, _eo) > 0)
            return 1;
        return 0;
    }

    public bool isPointInRange(Node node, int offset)
    {
        if (!ReferenceEquals(Root(node), Root(_sc)))
            return false;
        Check(node, offset);
        return TextPositions.Compare(node, offset, _sc, _so) >= 0 && TextPositions.Compare(node, offset, _ec, _eo) <= 0;
    }

    /// <summary>DOM <c>intersectsNode</c>: the node's boundary (parent, index) .. (parent, index + 1) overlaps the range.</summary>
    public bool intersectsNode(Node node)
    {
        if (!ReferenceEquals(Root(node), Root(_sc)))
            return false;
        var parent = node._parent;
        if (parent == null)
            return true;
        int i = TextPositions.IndexOf(node);
        return TextPositions.Compare(parent, i, _ec, _eo) < 0 && TextPositions.Compare(parent, i + 1, _sc, _so) > 0;
    }

    public Range cloneRange()
    {
        var r = new Range(_sc, _so);
        r._ec = _ec;
        r._eo = _eo;
        return r;
    }
    public void detach()
    {
    }

    /// <summary>DOM <c>stringifier</c>: the data of the Text nodes in the range (no layout: hidden and collapsed text included).</summary>
    public override string ToString() => toString();
    public string toString()
    {
        if (ReferenceEquals(_sc, _ec) && _sc is Text t0)
            return t0._data.Substring(Math.Min(_so, t0._data.Length), Math.Max(0, Math.Min(_eo, t0._data.Length) - Math.Min(_so, t0._data.Length)));
        var sb = new System.Text.StringBuilder();
        foreach (var (n, enter) in TextPositions.WalkNodes(_sc, _so, _ec, _eo))
        {
            if (!enter || n is not Text t)
                continue;
            int a = ReferenceEquals(t, _sc) ? _so : 0, b = ReferenceEquals(t, _ec) ? _eo : t._data.Length;
            a = Math.Clamp(a, 0, t._data.Length);
            b = Math.Clamp(b, a, t._data.Length);
            sb.Append(t._data, a, b - a);
        }
        return sb.ToString();
    }

    public List<DOMRect> getClientRects() => TextPositions.ClientRects(_sc, _so, _ec, _eo);

    public DOMRect getBoundingClientRect()
    {
        var l = getClientRects();
        if (l.Count == 0)
            return new DOMRect();
        DOMRect? u = null;
        foreach (var r in l)
        {
            if (r.width == 0 && r.height == 0)
                continue;
            if (u == null)
            {
                u = new DOMRect(r.x, r.y, r.width, r.height);
                continue;
            }
            double x0 = Math.Min(u.x, r.x), y0 = Math.Min(u.y, r.y), x1 = Math.Max(u.x + u.width, r.x + r.width), y1 = Math.Max(u.y + u.height, r.y + r.height);
            u = new DOMRect(x0, y0, x1 - x0, y1 - y0);
        }
        return u ?? l[0];
    }

    /// <summary>A fragment with copies of the range's content (partially selected text nodes cut, partially selected elements
    /// shallow-cloned around their selected children).</summary>
    public DocumentFragment cloneContents() => CopyContents(remove: false);

    /// <summary>Move the range's content into a fragment (partially selected containers stay, split).</summary>
    public DocumentFragment extractContents()
    {
        var f = CopyContents(remove: true);
        return f;
    }

    public void deleteContents() => CopyContents(remove: true);

    private DocumentFragment CopyContents(bool remove)
    {
        var doc = _sc.OwnerDocOrSelf();
        var frag = doc.createDocumentFragment();
        if (collapsed)
            return frag;
        if (ReferenceEquals(_sc, _ec) && _sc is CharacterData cd)
        {
            var clone = (CharacterData)cd.cloneNode(false);
            clone.data = cd.substringData(_so, _eo - _so);
            frag.appendChild(clone);
            if (remove)
            {
                cd.deleteData(_so, _eo - _so);
            }
            return frag;
        }
        var common = commonAncestorContainer;
        Copy(common, frag, remove);
        if (remove)
        {
            // collapse to the start (the spec's new node / offset)
            var sc = _sc;
            int so = _so;
            if (!TextPositions.IsInclusiveAncestor(_sc, _ec))
            {
                Node n = _sc;
                while (n._parent != null && !TextPositions.IsInclusiveAncestor(n._parent, _ec))
                    n = n._parent;
                if (n._parent != null)
                {
                    sc = n._parent;
                    so = TextPositions.IndexOf(n) + 1;
                }
            }
            if (sc._connected || sc._parent != null || sc is Document)
                Set(sc, Math.Min(so, TextPositions.NodeLength(sc)), sc, Math.Min(so, TextPositions.NodeLength(sc)));
        }
        return frag;
    }

    /// <summary>Copy the part of <paramref name="node"/>'s children inside the range into <paramref name="into"/>.</summary>
    private void Copy(Node node, Node into, bool remove)
    {
        var kids = new List<Node>();
        for (var c = node._first; c != null; c = c._next)
            kids.Add(c);
        int i = 0;
        foreach (var c in kids)
        {
            int idx = i++;
            // the child's extent (node, idx) .. (node, idx + 1) against the range
            if (TextPositions.Compare(node, idx + 1, _sc, _so) <= 0)
                continue;   // before the start
            if (TextPositions.Compare(node, idx, _ec, _eo) >= 0)
                break;          // after the end
            bool containsStart = TextPositions.IsInclusiveAncestor(c, _sc), containsEnd = TextPositions.IsInclusiveAncestor(c, _ec);
            if (c is CharacterData cd && (containsStart || containsEnd))
            {
                int a = ReferenceEquals(c, _sc) ? _so : 0, b = ReferenceEquals(c, _ec) ? _eo : cd._data.Length;
                var cl = (CharacterData)cd.cloneNode(false);
                cl.data = cd.substringData(a, b - a);
                into.appendChild(cl);
                if (remove)
                    cd.deleteData(a, b - a);
                continue;
            }
            if (containsStart || containsEnd)
            {
                var shell = c.cloneNode(false);
                into.appendChild(shell);
                Copy(c, shell, remove);
                continue;
            }
            if (remove)
            {
                c.remove();
                into.appendChild(c);
            }
            else
                into.appendChild(c.cloneNode(true));
        }
    }

    /// <summary>Insert a node at the range's start (a text start container is split there).</summary>
    public void insertNode(Node node)
    {
        Node parent;
        Node? before;
        if (_sc is Text t)
        {
            var rest = t.splitText(_so);
            parent = t._parent!;
            before = rest;
        }
        else
        {
            parent = _sc;
            before = TextPositions.NodeLength(_sc) > _so ? ChildAtIndex(_sc, _so) : null;
        }
        parent.insertBefore(node, before);
    }

    public void surroundContents(Node newParent)
    {
        var f = extractContents();
        while (newParent._first != null)
            newParent._first.remove();
        insertNode(newParent);
        newParent.appendChild(f);
        selectNode(newParent);
    }

    private static Node? ChildAtIndex(Node p, int i)
    {
        var c = p._first;
        for (int k = 0; c != null && k < i; k++)
            c = c._next;
        return c;
    }

    internal void Changed() => _owner?.RangeMutated(this);
}

/// <summary>
/// [dom-text] DOM <c>Selection</c> (<c>document.getSelection()</c> / <c>window.getSelection()</c>): an anchor and a focus over
/// at most one live range, as in Chrome. Changes schedule one <c>selectionchange</c> event at the document (coalesced until it
/// fires); the painter highlights the selected text with <c>::selection</c> styles (highlight inheritance, Chrome's default
/// colours) and <see cref="toString"/> is the rendered text (Chrome's TextIterator). A focused text field's selection reads
/// through it like Chrome (<c>toString()</c> = the field's selected text).
/// </summary>
public sealed class Selection
{
    private readonly Document _doc;
    internal Range? _range;
    private bool _backward;
    internal int Version;
    private bool _scheduled;

    internal Selection(Document doc)
    {
        _doc = doc;
    }

    public Node? anchorNode => _range == null ? null : _backward ? _range._ec : _range._sc;
    public int anchorOffset => _range == null ? 0 : _backward ? _range._eo : _range._so;
    public Node? focusNode => _range == null ? null : _backward ? _range._sc : _range._ec;
    public int focusOffset => _range == null ? 0 : _backward ? _range._so : _range._eo;
    public Node? baseNode => anchorNode;
    public int baseOffset => anchorOffset;
    public Node? extentNode => focusNode;
    public int extentOffset => focusOffset;
    public bool isCollapsed => _range == null || _range.collapsed;
    public int rangeCount => _range == null ? 0 : 1;
    public string type => _range == null ? "None" : _range.collapsed ? "Caret" : "Range";
    public string direction => _range == null || _range.collapsed || !_directional ? "none" : _backward ? "backward" : "forward";
    private bool _directional;

    public Range getRangeAt(int index)
    {
        if (index != 0 || _range == null)
            throw new DOMException($"Failed to execute 'getRangeAt' on 'Selection': {index} is not a valid index.", "IndexSizeError");
        return _range;
    }

    /// <summary>Make <paramref name="range"/> the selection's range (ignored while it has one, as Chrome does).</summary>
    public void addRange(Range range)
    {
        if (_range != null)
            return;
        if (!ReferenceEquals(RootOf(range._sc), _doc))
            return;
        Use(range, backward: false);
    }

    public void removeRange(Range range)
    {
        if (!ReferenceEquals(range, _range))
            throw new DOMException("Failed to execute 'removeRange' on 'Selection': The given range isn't in document.", "NotFoundError");
        Clear();
    }

    public void removeAllRanges()
    {
        if (_range != null)
            Clear();
    }
    public void empty() => removeAllRanges();

    public void collapse(Node? node, int offset = 0)
    {
        if (node == null)
        {
            removeAllRanges();
            return;
        }
        CheckPoint(node, offset);
        if (!ReferenceEquals(RootOf(node), _doc))
            return;
        Use(new Range(node, offset), backward: false);
    }
    public void setPosition(Node? node, int offset = 0) => collapse(node, offset);

    public void collapseToStart()
    {
        if (_range == null)
            throw new DOMException("Failed to execute 'collapseToStart' on 'Selection': there is no selection.", "InvalidStateError");
        Use(new Range(_range._sc, _range._so), false);
    }

    public void collapseToEnd()
    {
        if (_range == null)
            throw new DOMException("Failed to execute 'collapseToEnd' on 'Selection': there is no selection.", "InvalidStateError");
        Use(new Range(_range._ec, _range._eo), false);
    }

    /// <summary>Move the focus to (node, offset), the anchor staying (the range flips when the focus passes it).</summary>
    public void extend(Node node, int offset = 0)
    {
        if (_range == null)
            throw new DOMException("Failed to execute 'extend' on 'Selection': This Selection object doesn't have any Ranges.", "InvalidStateError");
        CheckPoint(node, offset);
        if (!ReferenceEquals(RootOf(node), _doc))
            return;
        SetAnchorFocus(anchorNode!, anchorOffset, node, offset);
    }

    public void setBaseAndExtent(Node anchorNode, int anchorOffset, Node focusNode, int focusOffset)
    {
        CheckPoint(anchorNode, anchorOffset);
        CheckPoint(focusNode, focusOffset);
        if (!ReferenceEquals(RootOf(anchorNode), _doc) || !ReferenceEquals(RootOf(focusNode), _doc))
            return;
        SetAnchorFocus(anchorNode, anchorOffset, focusNode, focusOffset);
    }

    public void selectAllChildren(Node node)
    {
        if (!ReferenceEquals(RootOf(node), _doc))
            return;
        SetAnchorFocus(node, 0, node, TextPositions.ChildCount(node));
    }

    public void deleteFromDocument()
    {
        if (_range != null && !_range.collapsed)
            _range.deleteContents();
    }

    public bool containsNode(Node node, bool allowPartialContainment = false)
    {
        if (_range == null || !ReferenceEquals(RootOf(node), _doc))
            return false;
        var p = node._parent;
        if (p == null)
            return false;
        int i = TextPositions.IndexOf(node);
        int len = TextPositions.NodeLength(node);
        if (allowPartialContainment)
            return _range.intersectsNode(node) && !(TextPositions.Compare(p, i + 1, _range._sc, _range._so) == 0 || TextPositions.Compare(p, i, _range._ec, _range._eo) == 0);
        return TextPositions.Compare(p, i, _range._sc, _range._so) >= 0 && TextPositions.Compare(p, i + 1, _range._ec, _range._eo) <= 0
            || (node is CharacterData && TextPositions.Compare(node, 0, _range._sc, _range._so) >= 0 && TextPositions.Compare(node, len, _range._ec, _range._eo) <= 0);
    }

    /// <summary><c>modify(alter, direction, granularity)</c>: "move" / "extend" by "character" / "word" in a text node
    /// ("forward" / "right", "backward" / "left").</summary>
    public void modify(string alter = "move", string direction = "forward", string granularity = "character")
    {
        if (_range == null || focusNode is not Text t)
            return;
        bool fwd = direction is "forward" or "right";
        int o = focusOffset;
        int to = granularity == "word" ? TextPositions.WordBoundary(t._data, o, fwd) : Math.Clamp(o + (fwd ? 1 : -1), 0, t._data.Length);
        if (alter == "extend")
            SetAnchorFocus(anchorNode!, anchorOffset, t, to);
        else
            Use(new Range(t, to), false);
    }

    /// <summary>Chrome: the rendered text of the range (TextIterator — collapsed white space, block newlines, unselectable
    /// text skipped); a focused text field's selected text while it holds the selection.</summary>
    public override string ToString() => toString();
    public string toString()
    {
        if (_range == null || _range.collapsed)
        {
            if (_doc._active is { _connected: true } a && FieldText(a) is { } ft)
                return ft;
            return "";
        }
        return TextPositions.PlainText(_range._sc, _range._so, _range._ec, _range._eo);
    }

    private static string? FieldText(Element e)
    {
        if (e is HTMLInputElement i && i.IsTextLike && i.selectionStart is int a && i.selectionEnd is int b && b > a)
            return i.value.Substring(a, b - a);
        if (e is HTMLTextAreaElement ta && ta.selectionEnd > ta.selectionStart)
            return ta.value.Substring(ta.selectionStart, ta.selectionEnd - ta.selectionStart);
        return null;
    }

    // ── internals ──

    private static Node RootOf(Node n)
    {
        while (n._parent != null)
            n = n._parent;
        return n;
    }

    private static void CheckPoint(Node node, int offset)
    {
        if (offset < 0 || offset > TextPositions.NodeLength(node))
            throw new DOMException($"The offset {offset} is larger than the node's length ({TextPositions.NodeLength(node)}).", "IndexSizeError");
    }

    /// <summary>Anchor and focus in any order: the range spans them, the direction remembers which is the focus.</summary>
    internal void SetAnchorFocus(Node an, int ao, Node fn, int fo)
    {
        bool back = TextPositions.Compare(fn, fo, an, ao) < 0;
        var (sc, so, ec, eo) = back ? (fn, fo, an, ao) : (an, ao, fn, fo);
        // unchanged (the pointer moved within one caret position): no selectionchange, like Chrome
        if (_range != null && _directional && _backward == back && ReferenceEquals(_range._sc, sc) && _range._so == so && ReferenceEquals(_range._ec, ec) && _range._eo == eo)
            return;
        var r = _range ?? new Range(an, ao);
        if (_range == null)
        {
            r._owner = this;
            _range = r;
        }
        r.Set(sc, so, ec, eo, notify: false);
        _backward = back;
        _directional = true;
        Touch();
    }

    private void Use(Range r, bool backward)
    {
        if (_range != null && !ReferenceEquals(_range, r))
            _range._owner = null;
        _range = r;
        r._owner = this;
        _backward = backward;
        _directional = false;
        Touch();
    }

    private void Clear()
    {
        if (_range != null)
            _range._owner = null;
        _range = null;
        _backward = false;
        Touch();
    }

    /// <summary>The range was changed through its own API (or a DOM mutation): the selection follows it.</summary>
    internal void RangeMutated(Range r)
    {
        if (!ReferenceEquals(r, _range))
            return;
        _backward = false;
        _directional = false;
        Touch();
    }
    internal void RangeMutatedByDom(Range r)
    {
        if (ReferenceEquals(r, _range))
            Touch();
    }

    private void Touch()
    {
        Version++;
        SelectionPaint.Changed(_doc);
        Schedule();
    }

    /// <summary>Schedule one <c>selectionchange</c> at the document (none while one is pending: the spec's coalescing flag).</summary>
    private void Schedule()
    {
        if (_scheduled)
            return;
        _scheduled = true;
        DOM.Timers.Add(() =>
        {
            _scheduled = false;
            _doc.dispatchEvent(new DomEvent("selectionchange", new EventInit { bubbles = false, cancelable = false }) { isTrusted = true });
        }, 0, repeat: false);
    }

    /// <summary>A text field's own selection changed (it schedules the document's selectionchange too in Chrome).</summary>
    internal void FieldChanged() => Schedule();
}

/// <summary>[dom-text] Every live range (held weakly) — the DOM mutation steps of the spec move their boundary points.</summary>
internal static class LiveRanges
{
    private static readonly List<WeakReference<Range>> _all = new();
    private static int _adds;

    private static int _count;   // [dom-ui] _all.Count, readable without the lock (every DOM mutation checks it)

    internal static void Add(Range r)
    {
        lock (_all)
        {
            _all.Add(new WeakReference<Range>(r));
            if (++_adds % 256 == 0)
                _all.RemoveAll(w => !w.TryGetTarget(out _));
            Volatile.Write(ref _count, _all.Count);
        }
    }

    internal static bool Any => Volatile.Read(ref _count) > 0;

    private static void Each(Action<Range> f)
    {
        List<Range> live;
        lock (_all)
        {
            if (_all.Count == 0)
                return;
            live = new List<Range>(_all.Count);
            for (int i = _all.Count - 1; i >= 0; i--)
            {
                if (_all[i].TryGetTarget(out var r))
                    live.Add(r);
                else
                    _all.RemoveAt(i);
            }
            Volatile.Write(ref _count, _all.Count);
        }
        foreach (var r in live)
            f(r);
    }

    /// <summary>DOM "removing steps": boundary points inside the removed node move to (parent, index); offsets after it shift.</summary>
    internal static void Removing(Node parent, Node child)
    {
        if (Volatile.Read(ref _count) != 0)
            RemovingCore(parent, child);   // [dom-ui] the fast path allocates nothing (no closure, no lock)
    }

    private static void RemovingCore(Node parent, Node child)
    {
        int index = -1;
        Each(r =>
        {
            bool ch = false;
            if (TextPositions.IsInclusiveAncestor(child, r._sc))
            {
                if (index < 0)
                    index = TextPositions.IndexOf(child);
                r._sc = parent;
                r._so = index;
                ch = true;
            }
            if (TextPositions.IsInclusiveAncestor(child, r._ec))
            {
                if (index < 0)
                    index = TextPositions.IndexOf(child);
                r._ec = parent;
                r._eo = index;
                ch = true;
            }
            if (ReferenceEquals(r._sc, parent) || ReferenceEquals(r._ec, parent))
            {
                if (index < 0)
                    index = TextPositions.IndexOf(child);
                if (ReferenceEquals(r._sc, parent) && r._so > index)
                {
                    r._so--;
                    ch = true;
                }
                if (ReferenceEquals(r._ec, parent) && r._eo > index)
                {
                    r._eo--;
                    ch = true;
                }
            }
            if (ch)
                r._owner?.RangeMutatedByDom(r);
        });
    }

    /// <summary>DOM "insert" steps: offsets after the inserted node shift.</summary>
    internal static void Inserted(Node parent, Node child)
    {
        if (Volatile.Read(ref _count) != 0)
            InsertedCore(parent, child);   // [dom-ui] the fast path allocates nothing (no closure, no lock)
    }

    private static void InsertedCore(Node parent, Node child)
    {
        int index = -1;
        Each(r =>
        {
            if (!ReferenceEquals(r._sc, parent) && !ReferenceEquals(r._ec, parent))
                return;
            if (index < 0)
                index = TextPositions.IndexOf(child);
            bool ch = false;
            if (ReferenceEquals(r._sc, parent) && r._so > index)
            {
                r._so++;
                ch = true;
            }
            if (ReferenceEquals(r._ec, parent) && r._eo > index)
            {
                r._eo++;
                ch = true;
            }
            if (ch)
                r._owner?.RangeMutatedByDom(r);
        });
    }

    /// <summary>DOM normalize steps: boundary points in a merged text node (or at its index in the parent) move into the node
    /// it was appended to.</summary>
    internal static void Merged(Text into, Text merged, int offset)
    {
        if (Volatile.Read(ref _count) != 0)
            MergedCore(into, merged, offset);   // [dom-ui] the fast path allocates nothing (no closure, no lock)
    }

    private static void MergedCore(Text into, Text merged, int offset)
    {
        var parent = merged._parent;
        int index = parent == null ? -1 : TextPositions.IndexOf(merged);
        Each(r =>
        {
            bool ch = false;
            if (ReferenceEquals(r._sc, merged))
            {
                r._sc = into;
                r._so += offset;
                ch = true;
            }
            if (ReferenceEquals(r._ec, merged))
            {
                r._ec = into;
                r._eo += offset;
                ch = true;
            }
            if (parent != null && ReferenceEquals(r._sc, parent) && r._so == index)
            {
                r._sc = into;
                r._so = offset;
                ch = true;
            }
            if (parent != null && ReferenceEquals(r._ec, parent) && r._eo == index)
            {
                r._ec = into;
                r._eo = offset;
                ch = true;
            }
            if (ch)
                r._owner?.RangeMutatedByDom(r);
        });
    }

    /// <summary>DOM splitText steps: boundary points in the node after the offset move to the new node.</summary>
    internal static void SplitText(Text node, Text rest, int offset)
    {
        if (Volatile.Read(ref _count) != 0)
            SplitTextCore(node, rest, offset);   // [dom-ui] the fast path allocates nothing (no closure, no lock)
    }

    private static void SplitTextCore(Text node, Text rest, int offset)
    {
        Each(r =>
        {
            bool ch = false;
            if (ReferenceEquals(r._sc, node) && r._so > offset)
            {
                r._sc = rest;
                r._so -= offset;
                ch = true;
            }
            if (ReferenceEquals(r._ec, node) && r._eo > offset)
            {
                r._ec = rest;
                r._eo -= offset;
                ch = true;
            }
            if (ch)
                r._owner?.RangeMutatedByDom(r);
        });
    }

    /// <summary>DOM "replace data" (offset, count, new length) of a character data node.</summary>
    internal static void ReplaceData(CharacterData node, int offset, int count, int added)
    {
        if (Volatile.Read(ref _count) != 0)
            ReplaceDataCore(node, offset, count, added);   // [dom-ui] the fast path allocates nothing (no closure, no lock)
    }

    private static void ReplaceDataCore(CharacterData node, int offset, int count, int added)
    {
        Each(r =>
        {
            bool ch = false;
            if (ReferenceEquals(r._sc, node))
            {
                if (r._so > offset && r._so <= offset + count)
                {
                    r._so = offset;
                    ch = true;
                }
                else if (r._so > offset + count)
                {
                    r._so += added - count;
                    ch = true;
                }
            }
            if (ReferenceEquals(r._ec, node))
            {
                if (r._eo > offset && r._eo <= offset + count)
                {
                    r._eo = offset;
                    ch = true;
                }
                else if (r._eo > offset + count)
                {
                    r._eo += added - count;
                    ch = true;
                }
            }
            if (ch)
                r._owner?.RangeMutatedByDom(r);
        });
    }
}

/// <summary>
/// [dom-text] What the painter needs of the document selection: the selected part of each text node (DOM offsets), recomputed
/// once per selection change; boxes whose highlight changes are repainted. Also the <c>::selection</c> style of a box under
/// highlight inheritance (Chrome).
/// </summary>
internal static class SelectionPaint
{
    private static readonly Dictionary<Text, (int s, int e)> _sel = new(ReferenceEqualityComparer.Instance);
    private static int _version = -1;
    private static Document? _doc;
    internal static Node? EndNode; internal static int EndOffset;

    /// <summary>The selection of <paramref name="doc"/> changed: repaint the text it covered and covers now.</summary>
    internal static void Changed(Document doc)
    {
        foreach (var t in _sel.Keys)
            Invalidate(t);
        _sel.Clear();
        _version = -1;
        _doc = doc;
        var sel = doc._selection;
        if (sel?._range is { } r && !r.collapsed)
        {
            Compute(r);
            foreach (var t in _sel.Keys)
                Invalidate(t);
        }
        else
            EndNode = null;
    }

    private static void Invalidate(Text t)
    {
        if (t.LayoutCache is Layout.LayoutBox b)
            Paint.Painter.Invalidate(b);
    }

    private static void Compute(Range r)
    {
        _sel.Clear();
        foreach (var (n, enter) in TextPositions.WalkNodes(r._sc, r._so, r._ec, r._eo))
            if (enter && n is Text t)
                _sel[t] = (ReferenceEquals(t, r._sc) ? r._so : 0, ReferenceEquals(t, r._ec) ? r._eo : t._data.Length);
        EndNode = r._ec;
        EndOffset = r._eo;
        _version = r._owner?.Version ?? 0;
    }

    /// <summary>The selected DOM offsets of a text node (paint time), or false.</summary>
    internal static bool Of(Text t, out int s, out int e)
    {
        s = e = 0;
        if (_sel.Count == 0)
            return false;
        var sel = _doc?._selection;
        if (sel?._range is { } r && sel.Version != _version && !r.collapsed)
            Compute(r);
        if (!_sel.TryGetValue(t, out var v))
            return false;
        s = Math.Min(v.s, t._data.Length);
        e = Math.Min(v.e, t._data.Length);
        return true;
    }

    /// <summary>Chrome's default selection background: the macOS highlight colour (179, 215, 255) made translucent by Blink's
    /// <c>Color::BlendWithWhite</c> (the smallest alpha from 60 % that reproduces it over white).</summary>
    internal static readonly CColor DefaultBackground = new(128, 188, 255, 153 / 255f);

    /// <summary>The highlight of a text box's content: background and text colour (null text colour = the text's own) and the
    /// selected text's shadows (null = the text's own) — highlight inheritance: the nearest element with ::selection rules
    /// decides; its unset background is transparent, its unset colour / shadow inherit from the parent highlight, else the
    /// originating text's.</summary>
    internal static (CColor bg, CColor? color, Shadow[]? shadow) StyleOf(LayoutBox tb)
    {
        Element? e = tb.Element ?? tb.TextNode?._parent as Element ?? tb.PseudoOwner;
        for (; e != null; e = e._parent as Element)
        {
            if (e._st?.Pseudo is not { } ps || !ps.TryGetValue("selection", out var hs))
                continue;
            var set = SetProps(e);
            CColor bg = set.bg ? hs.BackgroundColor : CColor.Transparent;
            CColor? col = null;
            Shadow[]? sh = null;
            if (set.color)
                col = hs.Color;
            if (set.shadow)
                sh = hs.TextShadow;
            if ((!set.color || !set.shadow) && e._parent is Element pe)
            {
                // inherited properties: the parent highlight's
                var (_, pc, psh) = ParentHighlight(pe);
                if (!set.color)
                    col = pc;
                if (!set.shadow)
                    sh = psh;
            }
            return (bg, col, sh);
        }
        return (DefaultBackground, null, null);
    }

    private static (CColor bg, CColor? color, Shadow[]? shadow) ParentHighlight(Element e)
    {
        for (Element? a = e; a != null; a = a._parent as Element)
            if (a._st?.Pseudo is { } ps && ps.TryGetValue("selection", out var hs))
            {
                var set = SetProps(a);
                CColor? col = set.color ? hs.Color : null;
                Shadow[]? sh = set.shadow ? hs.TextShadow : null;
                if ((!set.color || !set.shadow) && a._parent is Element pe)
                {
                    var (_, pc, psh) = ParentHighlight(pe);
                    col ??= pc;
                    if (!set.shadow)
                        sh = psh;
                }
                return (hs.BackgroundColor, col, sh);
            }
        return (DefaultBackground, null, null);
    }

    /// <summary>Which highlight properties the element's ::selection rules set.</summary>
    private static (bool bg, bool color, bool shadow) SetProps(Element e)
    {
        bool bg = false, col = false, sh = false;
        var pm = e._st?.PseudoMatched;
        if (pm == null)
            return (false, false, false);
        foreach (var m in pm)
        {
            if (m.Pseudo != "selection")
                continue;
            foreach (var d in m.Rule.Decls)
            {
                if (d.Id == P.BackgroundColor)
                    bg = true;
                else if (d.Id == P.Color)
                    col = true;
                else if (d.Id == P.TextShadow)
                    sh = true;
            }
        }
        return (bg, col, sh);
    }
}

/// <summary>
/// [dom-text] The browser's selection gestures on page content (Chrome's SelectionController, macOS editing behaviour), driven by
/// <see cref="InputDispatcher"/>: mouse down collapses the selection at the caret position under the pointer (shift extends it,
/// a second click selects the word — on a boundary the segment after it —, a third the paragraph up to the next one), dragging
/// moves the focus (by words after a double click), <c>user-select: all</c> selects its element whole, <c>user-select: none</c>
/// content and links / buttons do not start a selection; a right click outside the selection selects the word under it.
/// <c>selectstart</c> (cancelable) is fired at the target before a new selection starts.
/// </summary>
internal static class SelectionController
{
    private static bool _dragging;
    private static int _granularity;   // 0 character, 1 word, 2 paragraph
    private static Node? _anchorNode; private static int _anchorOffset;           // where the drag's selection is anchored
    private static Node? _wordStartNode; private static int _wordStart; private static Node? _wordEndNode; private static int _wordEnd;

    internal static bool Dragging => _dragging;

    /// <summary>Can a selection start at <paramref name="target"/> (Blink Node::CanStartSelection: user-select not none, not a
    /// link, not a draggable element, not a form control)?</summary>
    internal static bool CanStartSelection(Element target)
    {
        for (Node? n = target; n is Element e; n = n._parent)
        {
            if (e is HTMLAnchorElement a && a.hasAttribute("href"))
                return false;
            if (e is HTMLButtonElement or HTMLSelectElement || e is HTMLInputElement { IsTextLike: false })
                return false;
            var b = Geometry.RenderedBox(e);
            if (b == null)
                continue;
            var us = b.Style.UserSelect;
            if (us == UserSelect.None)
                return false;
            if (us is UserSelect.Text or UserSelect.All && e.getAttribute("draggable") != "true")
                return true;
        }
        return true;
    }

    private static Element? UserSelectAllAncestor(Element target)
    {
        Element? found = null;
        for (Node? n = target; n is Element e; n = n._parent)
            if (Geometry.RenderedBox(e)?.Style.UserSelect == UserSelect.All)
                found = e;
        return found;
    }

    /// <summary>Mouse down (default action): returns true when a selection drag started.</summary>
    internal static bool MouseDown(Document doc, Element target, float x, float y, int detail, bool shift, int button)
    {
        var sel = doc.getSelection();
        if (button == 2)
        {
            // macOS: a right click outside the selection selects the word under it
            if (!CanStartSelection(target))
                return false;
            var p2 = TextPositions.PositionFromPoint(doc, x, y, target);
            if (p2 is not { } q2)
                return false;
            if (sel._range is { collapsed: false } cur && cur.isPointInRange(q2.node, q2.offset))
                return false;
            if (q2.node is Text t2 && !Fire(target))
                return false;
            if (q2.node is Text tt)
                SelectWord(sel, tt, q2.offset);
            return false;
        }
        if (button != 0 || !CanStartSelection(target))
            return false;
        var all = UserSelectAllAncestor(target);
        var pos = TextPositions.PositionFromPoint(doc, x, y, target);
        if (pos is not { } p)
            return false;
        if (!Fire(target))
            return false;
        if (all != null)
        {
            var (fs, fo, ls, lo) = ContentEdges(all);
            sel.SetAnchorFocus(fs, fo, ls, lo);
            _granularity = 0;
            _dragging = false;
            return false;
        }
        _granularity = detail >= 3 ? 2 : detail == 2 ? 1 : 0;
        if (_granularity == 1 && p.node is Text t)
        {
            SelectWord(sel, t, p.offset);
            _anchorNode = sel.anchorNode;
            _anchorOffset = sel.anchorOffset;
            _wordStartNode = sel._range!._sc;
            _wordStart = sel._range._so;
            _wordEndNode = sel._range._ec;
            _wordEnd = sel._range._eo;
        }
        else if (_granularity == 2)
        {
            SelectParagraph(sel, p.node, p.offset);
            _anchorNode = sel.anchorNode;
            _anchorOffset = sel.anchorOffset;
            _wordStartNode = sel._range!._sc;
            _wordStart = sel._range._so;
            _wordEndNode = sel._range._ec;
            _wordEnd = sel._range._eo;
        }
        else if (shift && sel._range != null)
        {
            sel.SetAnchorFocus(sel.anchorNode!, sel.anchorOffset, p.node, p.offset);
            _anchorNode = sel.anchorNode;
            _anchorOffset = sel.anchorOffset;
        }
        else
        {
            sel.SetAnchorFocus(p.node, p.offset, p.node, p.offset);
            _anchorNode = p.node;
            _anchorOffset = p.offset;
        }
        _dragging = true;
        return true;
    }

    private static bool Fire(Element target) =>
        target.dispatchEvent(new DomEvent("selectstart", new EventInit { bubbles = true, cancelable = true }) { isTrusted = true });

    /// <summary>The pointer moved with the button down: the focus follows it (by words / paragraphs after a multi-click). Over
    /// unselectable content the focus clamps to the end of the selectable content the drag started in.</summary>
    internal static void MouseDrag(Document doc, Element? hit, float x, float y)
    {
        if (!_dragging || _anchorNode == null)
            return;
        var sel = doc.getSelection();
        var pos = TextPositions.PositionFromPoint(doc, x, y, hit);
        if (pos is not { } p)
            return;
        if (hit != null && !CanStartSelection(hit) && !IsLinkOrControl(hit))
        {
            // dragged onto user-select: none content: the nearest selectable position before / after it
            if (ClampToSelectable(p.node, p.offset, _anchorNode!, _anchorOffset) is { } c)
                p = c;
            else
                return;
        }
        if (_granularity == 0)
        {
            sel.SetAnchorFocus(_anchorNode, _anchorOffset, p.node, p.offset);
            return;
        }
        // word / paragraph granularity: the selection grows by whole units from the unit first selected
        bool forward = TextPositions.Compare(p.node, p.offset, _wordStartNode!, _wordStart) >= 0;
        if (forward)
        {
            var (fn, fo) = _granularity == 1 ? WordEdge(p.node, p.offset, end: true) : ParagraphEnd(p.node, p.offset);
            if (TextPositions.Compare(fn, fo, _wordEndNode!, _wordEnd) < 0)
            {
                fn = _wordEndNode!;
                fo = _wordEnd;
            }
            sel.SetAnchorFocus(_wordStartNode!, _wordStart, fn, fo);
        }
        else
        {
            var (fn, fo) = _granularity == 1 ? WordEdge(p.node, p.offset, end: false) : ParagraphStart(p.node, p.offset);
            sel.SetAnchorFocus(_wordEndNode!, _wordEnd, fn, fo);
        }
    }

    private static bool IsLinkOrControl(Element e)
    {
        for (Node? n = e; n is Element x; n = n._parent)
            if (x is HTMLAnchorElement { } a && a.hasAttribute("href") || x is HTMLButtonElement or HTMLSelectElement)
                return true;
        return false;
    }

    internal static void MouseUp()
    {
        _dragging = false;
    }

    /// <summary>A position inside unselectable content → the end of the selectable text before it (dragging forward) or the
    /// start of the one after it (backward), within the selectable region the drag started in.</summary>
    private static (Node, int)? ClampToSelectable(Node n, int o, Node anchor, int ao)
    {
        bool forward = TextPositions.Compare(n, o, anchor, ao) >= 0;
        // walk text nodes between the anchor and the point, keeping the last selectable one
        var sc = forward ? anchor : n;
        var so = forward ? ao : o;
        var ec = forward ? n : anchor;
        var eo = forward ? o : ao;
        Text? best = null;
        foreach (var (node, enter) in TextPositions.WalkNodes(sc, so, ec, eo))
        {
            if (!enter || node is not Text t)
                continue;
            var tb = TextPositions.BoxOf(t);
            if (tb == null || !TextPositions.Selectable(tb))
                continue;
            if (forward)
                best = t;
            else
            {
                best = t;
                break;
            }
        }
        if (best == null)
            return null;
        if (forward)
            return ReferenceEquals(best, ec) ? (best, Math.Min(eo, best._data.Length)) : (best, best._data.Length);
        return ReferenceEquals(best, sc) ? (best, so) : (best, 0);
    }

    // ── units ──

    internal static void SelectWord(Selection sel, Text t, int offset)
    {
        var (s, e) = TextPositions.WordAt(t._data, offset);
        sel.SetAnchorFocus(t, s, t, e);
    }

    private static (Node, int) WordEdge(Node n, int o, bool end)
    {
        if (n is not Text t)
            return (n, o);
        var (s, e) = TextPositions.WordAt(t._data, o);
        return end ? (t, e) : (t, s);
    }

    /// <summary>Triple click: from the start of the paragraph (the block's first text) to the start of the next block (Chrome:
    /// the paragraph separator is selected), or the paragraph's end when nothing follows.</summary>
    internal static void SelectParagraph(Selection sel, Node n, int o)
    {
        var (sn, so) = ParagraphStart(n, o);
        var (en, eo) = ParagraphEnd(n, o);
        sel.SetAnchorFocus(sn, so, en, eo);
    }

    private static Element? BlockElement(Node n)
    {
        var b = TextPositions.BlockOf(n);
        while (b != null && b.Element == null)
            b = b.Parent;
        return b?.Element;
    }

    private static (Node, int) ParagraphStart(Node n, int o)
    {
        var blk = BlockElement(n);
        if (blk == null)
            return (n, o);
        foreach (var d in DOM.Walk(blk))
        if (d is Text t && TextPositions.BoxOf(t) != null)
            return (t, FirstRendered(t));
        return (blk, 0);
    }

    private static (Node, int) ParagraphEnd(Node n, int o)
    {
        var blk = BlockElement(n);
        if (blk == null)
            return (n, o);
        // the next block-level element after this one, in tree order
        for (Node? x = Next(blk, skipChildren: true); x != null; x = Next(x, skipChildren: false))
            if (x is Element ne && Geometry.RenderedBox(ne) is { } nb && !nb.InlineLevel && !nb.OutOfFlow && HasRenderedText(ne))
                return (ne, 0);
        Text? last = null;
        foreach (var d in DOM.Walk(blk))
        if (d is Text t && TextPositions.BoxOf(t) != null)
            last = t;
        return last != null ? (last, last._data.Length) : (blk, TextPositions.ChildCount(blk));
    }

    private static bool HasRenderedText(Element e)
    {
        foreach (var d in DOM.Walk(e))
        if (d is Text t && TextPositions.BoxOf(t) != null)
            return true;
        return false;
    }

    private static Node? Next(Node n, bool skipChildren)
    {
        if (!skipChildren && n._first != null)
            return n._first;
        for (Node? p = n; p != null; p = p._parent)
        if (p._next != null)
            return p._next;
        return null;
    }

    private static int FirstRendered(Text t)
    {
        var tb = TextPositions.BoxOf(t);
        var m = tb == null ? null : TextPositions.MapOf(tb);
        if (m == null)
            return 0;
        return TextPositions.ToDom(m, tb!.Fragments![0].Start);
    }

    /// <summary>The first and last text positions inside an element (user-select: all, select all).</summary>
    internal static (Node, int, Node, int) ContentEdges(Element e)
    {
        Text? first = null, last = null;
        foreach (var d in DOM.Walk(e))
        if (d is Text t && TextPositions.BoxOf(t) != null)
        {
            first ??= t;
            last = t;
        }
        if (first == null)
            return (e, 0, e, TextPositions.ChildCount(e));
        return (first, 0, last!, last!._data.Length);
    }

    /// <summary>Cmd+A outside a text field: everything selectable in the body (its first to its last rendered text).</summary>
    internal static void SelectAll(Document doc)
    {
        var sel = doc.getSelection();
        Text? first = null, last = null;
        foreach (var d in DOM.Walk(doc.body))
            if (d is Text t && TextPositions.BoxOf(t) is { } tb && TextPositions.Selectable(tb))
            {
                first ??= t;
                last = t;
            }
        if (first == null)
            return;
        sel.SetAnchorFocus(first, 0, last!, last!._data.Length);
    }

    // ── clipboard ──

    /// <summary>The copy command (Cmd+C, <c>document.execCommand('copy')</c>): a <c>copy</c> event at the focused element (or the
    /// selection's start element, or the body); unless cancelled, the selected text (a focused field's selection, else the
    /// document selection) goes to the system clipboard; with <c>clipboardData.setData</c> + <c>preventDefault()</c> the event's
    /// data goes instead. Returns whether anything was copied.</summary>
    internal static bool Copy(Document doc, bool cut = false)
    {
        var sel = doc.getSelection();
        var active = doc._active is { _connected: true } a ? a : null;
        Element target = active ?? (sel.anchorNode is Text tx ? tx._parent as Element : sel.anchorNode as Element) ?? doc.body;
        var dt = new DataTransfer();
        var ev = new ClipboardEvent(cut ? "cut" : "copy", new EventInit { bubbles = true, cancelable = true, composed = true }) { clipboardData = dt, isTrusted = true };
        bool ok = target.dispatchEvent(ev);
        if (!ok)
        {
            var txt = dt.getData("text/plain");
            if (dt.types.Count > 0)
            {
                Gui.Clipboard.SetText(txt);
                return true;
            }
            return false;
        }
        string text = active != null && (active is HTMLInputElement { IsTextLike: true } || active is HTMLTextAreaElement)
            ? (FieldSelectedText(active) ?? "") : sel.toString();
        if (text.Length == 0)
            return false;
        Gui.Clipboard.SetText(text);
        return true;
    }

    private static string? FieldSelectedText(Element e)
    {
        if (e is HTMLInputElement i && i.selectionStart is int a && i.selectionEnd is int b && b > a)
            return i.value.Substring(a, b - a);
        if (e is HTMLTextAreaElement ta && ta.selectionEnd > ta.selectionStart)
            return ta.value.Substring(ta.selectionStart, ta.selectionEnd - ta.selectionStart);
        return null;
    }
}

/// <summary>DOM <c>ClipboardEvent</c> (<c>copy</c> / <c>cut</c> / <c>paste</c>): <c>clipboardData</c> carries the formats.</summary>
public class ClipboardEvent : DomEvent
{
    public DataTransfer? clipboardData;
    public ClipboardEvent(string type) : base(type) { }
    public ClipboardEvent(string type, object? init) : base(type, init) { }
}
