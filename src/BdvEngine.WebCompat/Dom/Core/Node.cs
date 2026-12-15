using System.Collections;
using Event = BdvEngine.Three.Event;

namespace BdvEngine.Dom;

/// <summary>Thrown for DOM errors (<c>HierarchyRequestError</c>, <c>NotFoundError</c>, <c>SyntaxError</c> …), like the
/// browser's <c>DOMException</c>: a JS Error (<c>name</c>, <c>message</c>, legacy <c>code</c>) that TS <c>catch (e)</c> sees
/// as is; <c>ToString()</c> / <c>Exception.Message</c> read "name: message".</summary>
public sealed class DOMException : BdvEngine.Js.JsError
{
    public DOMException(string message = "", string name = "Error") : base(message) { this.name = name; }
    public override string Message => name + ": " + message;
    /// <summary>The legacy numeric code of the error name (0 for names without one, like the browser).</summary>
    public int code => name switch
    {
        "IndexSizeError" => 1,
        "HierarchyRequestError" => 3,
        "WrongDocumentError" => 4,
        "InvalidCharacterError" => 5,
        "NoModificationAllowedError" => 7,
        "NotFoundError" => 8,
        "NotSupportedError" => 9,
        "InvalidStateError" => 11,
        "SyntaxError" => 12,
        "InvalidModificationError" => 13,
        "NamespaceError" => 14,
        "InvalidAccessError" => 15,
        "TypeMismatchError" => 17,
        "SecurityError" => 18,
        "NetworkError" => 19,
        "AbortError" => 20,
        "URLMismatchError" => 21,
        "QuotaExceededError" => 22,
        "TimeoutError" => 23,
        "InvalidNodeTypeError" => 24,
        "DataCloneError" => 25,
        _ => 0,
    };
}

/// <summary>DOM <c>Node</c>: the tree (parent, children, siblings), text content, and tree mutation.</summary>
public abstract class Node : EventTarget
{
    public const int ELEMENT_NODE = 1, ATTRIBUTE_NODE = 2, TEXT_NODE = 3, CDATA_SECTION_NODE = 4, PROCESSING_INSTRUCTION_NODE = 7,
        COMMENT_NODE = 8, DOCUMENT_NODE = 9, DOCUMENT_TYPE_NODE = 10, DOCUMENT_FRAGMENT_NODE = 11;

    internal Document? _doc;
    internal Node? _parent, _first, _last, _prev, _next;
    internal int _childCount;
    internal bool _connected;
    private Node[]? _kidArray;   // indexable snapshot of the children, rebuilt after a mutation

    protected Node(Document? doc)
    {
        _doc = doc;
    }

    public abstract int nodeType
    {
        get;
    }
    public abstract string nodeName
    {
        get;
    }
    public virtual string? nodeValue
    {
        get => null; set
        {
        }
    }

    public Document? ownerDocument => this is Document ? null : _doc;
    public Node? parentNode => _parent;
    public Element? parentElement => _parent as Element;
    public Node? firstChild => _first;
    public Node? lastChild => _last;
    public Node? nextSibling => _next;
    public Node? previousSibling => _prev;
    public bool isConnected => _connected;
    public bool hasChildNodes() => _first != null;

    /// <summary>Live list of the child nodes.</summary>
    public NodeList childNodes => _childNodes ??= new NodeList(this);
    private NodeList? _childNodes;

    internal Node[] KidArray
    {
        get
        {
            if (_kidArray != null)
                return _kidArray;
            var a = new Node[_childCount];
            int i = 0;
            for (var c = _first; c != null; c = c._next)
                a[i++] = c;
            return _kidArray = a;
        }
    }

    /// <summary>The root of the tree this node is in (the document when connected).</summary>
    public Node getRootNode(object? options = null)
    {
        Node n = this;
        while (n._parent != null)
            n = n._parent;
        return n;
    }

    // ParentNode's query members live on Node: code typing a root as lib.dom's ParentNode mixin (bound to Node) reaches
    // them (text and comment nodes have no descendants: nothing matches)
    public Element? querySelector(string selectors) => Css.SelectorEngine.QueryFirst(this, selectors);
    public T? querySelector<T>(string selectors) where T : Element => Css.SelectorEngine.QueryFirst(this, selectors) as T;
    public NodeList<Element> querySelectorAll(string selectors) => Css.SelectorEngine.QueryAll(this, selectors);
    public NodeList<T> querySelectorAll<T>(string selectors) where T : Element => new(Css.SelectorEngine.QueryAll(this, selectors).OfType<T>());

    public bool contains(Node? other)
    {
        for (var n = other; n != null; n = n._parent)
        if (n == this)
            return true;
        return false;
    }

    public virtual string? textContent
    {
        get
        {
            var sb = new System.Text.StringBuilder();
            AppendText(this, sb);
            return sb.ToString();
        }
        set
        {
            RemoveAllChildren();
            if (!string.IsNullOrEmpty(value))
                appendChild(OwnerDocOrSelf().createTextNode(value));
        }
    }

    private static void AppendText(Node n, System.Text.StringBuilder sb)
    {
        for (var c = n._first; c != null; c = c._next)
        {
            if (c is Text t)
                sb.Append(t._data);
            else if (c is Element)
                AppendText(c, sb);
        }
    }

    internal Document OwnerDocOrSelf() => this as Document ?? _doc ?? DOM.document;

    // ── mutation ─────────────────────────────────────────────────────────────────

    /// <summary>Append <paramref name="node"/> (moving it from its old parent). A DocumentFragment appends its children.</summary>
    public Node appendChild(Node node) => insertBefore(node, null);

    /// <summary>Anything that is not a node (<c>document.body.appendChild(renderer.domElement)</c> — the renderer draws to
    /// the screen itself) is accepted and ignored; a Canvas2D becomes its canvas element.</summary>
    public object appendChild(object element)
    {
        if (element is Node n)
            return insertBefore(n, null);
        if (element is Canvas2D c)
        {
            insertBefore(HTMLCanvasElement.For(c), null);
            return c;
        }
        return element;
    }

    public T appendChild<T>(T node) where T : Node
    {
        insertBefore(node, null);
        return node;
    }

    public Node insertBefore(Node node, Node? child)
    {
        if (node == null)
            throw new ArgumentNullException(nameof(node));
        if (child != null && child._parent != this)
            throw new DOMException("The node before which the new node is to be inserted is not a child of this node.", "NotFoundError");
        if (node is Document || node.contains(this))
            throw new DOMException("The new child element contains the parent.", "HierarchyRequestError");
        if (this is not (Element or Document or DocumentFragment))
            throw new DOMException("This node type does not support this method.", "HierarchyRequestError");
        if (node is DocumentFragment frag)
        {
            var moving = new List<Node>();
            for (var c = frag._first; c != null; c = c._next)
                moving.Add(c);
            foreach (var m in moving)
                frag.Detach(m);
            frag.Changed();
            foreach (var m in moving)
                InsertCore(m, child);
            return node;
        }
        if (child == node)
            child = node._next;
        if (node._parent != null)
            node._parent.RemoveChildCore(node);
        InsertCore(node, child);
        return node;
    }

    private void InsertCore(Node node, Node? before)
    {
        node._parent = this;
        if (before == null)
        {
            node._prev = _last;
            node._next = null;
            if (_last != null)
                _last._next = node;
            else
                _first = node;
            _last = node;
        }
        else
        {
            node._prev = before._prev;
            node._next = before;
            if (before._prev != null)
                before._prev._next = node;
            else
                _first = node;
            before._prev = node;
        }
        _childCount++;
        Changed();
        AdoptInto(node, OwnerDocOrSelf());
        if (_connected)
            SetConnected(node, true);
        DOM.OnInserted(this, node);
    }

    private static void AdoptInto(Node n, Document doc)
    {
        if (n._doc == doc)
            return;
        n._doc = doc;
        for (var c = n._first; c != null; c = c._next)
            AdoptInto(c, doc);
    }

    private static void SetConnected(Node n, bool on)
    {
        n._connected = on;
        if (n is Element e)
            e.OnConnectedChanged(on);
        for (var c = n._first; c != null; c = c._next)
            SetConnected(c, on);
    }

    public Node removeChild(Node child)
    {
        if (child == null || child._parent != this)
            throw new DOMException("The node to be removed is not a child of this node.", "NotFoundError");
        RemoveChildCore(child);
        return child;
    }

    public T removeChild<T>(T child) where T : Node
    {
        removeChild((Node)child);
        return child;
    }

    internal void RemoveChildCore(Node child)
    {
        bool wasConnected = child._connected;
        DOM.OnRemoving(this, child);
        Detach(child);
        Changed();
        if (wasConnected)
            SetConnected(child, false);
        DOM.OnRemoved(this, child, wasConnected);
    }

    private void Detach(Node child)
    {
        if (child._prev != null)
            child._prev._next = child._next;
        else
            _first = child._next;
        if (child._next != null)
            child._next._prev = child._prev;
        else
            _last = child._prev;
        child._prev = child._next = null;
        child._parent = null;
        _childCount--;
    }

    internal void Changed()
    {
        _kidArray = null;
        if (this is Element e)
            e.OnChildListChanged();
    }

    public Node replaceChild(Node node, Node child)
    {
        if (child == null || child._parent != this)
            throw new DOMException("The node to be replaced is not a child of this node.", "NotFoundError");
        if (node == child)
            return child;
        var next = child._next;
        if (next == node)
            next = node._next;
        RemoveChildCore(child);
        insertBefore(node, next);
        return child;
    }

    internal void RemoveAllChildren()
    {
        while (_last != null)
            RemoveChildCore(_last);
    }

    // ── ChildNode / ParentNode mixins (shared by Element, CharacterData, DocumentFragment, Document) ──

    /// <summary>Remove this node from its parent (no-op when detached).</summary>
    public void remove()
    {
        _parent?.RemoveChildCore(this);
    }

    public void before(params object?[] nodes)
    {
        var p = _parent;
        if (p == null)
            return;
        var frag = ToNode(nodes);
        if (frag != null)
            p.insertBefore(frag, this);
    }

    public void after(params object?[] nodes)
    {
        var p = _parent;
        if (p == null)
            return;
        var next = _next;
        while (next != null && Array.IndexOf(nodes, next) >= 0)
            next = next._next;
        var frag = ToNode(nodes);
        if (frag != null)
            p.insertBefore(frag, next);
    }

    public void replaceWith(params object?[] nodes)
    {
        var p = _parent;
        if (p == null)
            return;
        var next = _next;
        while (next != null && Array.IndexOf(nodes, next) >= 0)
            next = next._next;
        var frag = ToNode(nodes);
        if (_parent == p)
            p.RemoveChildCore(this);
        if (frag != null)
            p.insertBefore(frag, next);
    }

    /// <summary>Append nodes or strings (strings become text nodes); <c>null</c>/<c>false</c> entries are skipped like
    /// the Delvehold helpers do.</summary>
    public void append(params object?[] nodes)
    {
        var frag = ToNode(nodes);
        if (frag != null)
            insertBefore(frag, null);
    }

    public void prepend(params object?[] nodes)
    {
        var frag = ToNode(nodes);
        if (frag != null)
            insertBefore(frag, _first);
    }

    public void replaceChildren(params object?[] nodes)
    {
        var frag = ToNode(nodes);
        RemoveAllChildren();
        if (frag != null)
            insertBefore(frag, null);
    }

    /// <summary>Convert a mixed list (Node, string, number, Canvas2D) to one node / fragment.</summary>
    internal Node? ToNode(object?[] items)
    {
        if (items == null || items.Length == 0)
            return null;
        var doc = OwnerDocOrSelf();
        if (items.Length == 1)
            return Coerce(items[0], doc);
        var frag = doc.createDocumentFragment();
        foreach (var it in items)
        {
            var n = Coerce(it, doc);
            if (n != null)
                frag.appendChild(n);
        }
        return frag;
    }

    internal static Node? Coerce(object? item, Document doc) => item switch
    {
        null => null,
        false => null,
        Node n => n,
        string s => doc.createTextNode(s),
        Canvas2D c => HTMLCanvasElement.For(c),
        double d => doc.createTextNode(BdvEngine.Three.JsMath.NumberToString(d)),
        float f => doc.createTextNode(BdvEngine.Three.JsMath.NumberToString(f)),
        IConvertible c => doc.createTextNode(Convert.ToString(c, System.Globalization.CultureInfo.InvariantCulture) ?? ""),
        _ => doc.createTextNode(item.ToString() ?? ""),
    };

    /// <summary>A canvas used where a node is expected (<c>el.appendChild(canvas)</c>) becomes its DOM element.</summary>
    public static implicit operator Node(Canvas2D canvas) => HTMLCanvasElement.For(canvas);

    // ── cloning ──────────────────────────────────────────────────────────────────

    public Node cloneNode(bool deep = false)
    {
        var copy = CloneSelf(OwnerDocOrSelf());
        if (deep)
            for (var c = _first; c != null; c = c._next)
                copy.appendChild(c.cloneNode(true));
        return copy;
    }

    internal abstract Node CloneSelf(Document doc);

    public bool isSameNode(Node? other) => ReferenceEquals(this, other);

    public bool isEqualNode(Node? other)
    {
        if (other == null || other.nodeType != nodeType || other.nodeName != nodeName || other.nodeValue != nodeValue || other._childCount != _childCount)
            return false;
        if (this is Element a && other is Element b)
        {
            a.SyncAttrs();
            b.SyncAttrs();
            if (a._attrs.Count != b._attrs.Count)
                return false;
            foreach (var (n, v) in a._attrs)
            if (b.getAttribute(n) != v)
                return false;
        }
        for (Node? x = _first, y = other._first; x != null; x = x._next, y = y!._next)
            if (!x.isEqualNode(y))
                return false;
        return true;
    }

    public int compareDocumentPosition(Node other)
    {
        const int DISCONNECTED = 1, PRECEDING = 2, FOLLOWING = 4, CONTAINS = 8, CONTAINED_BY = 16;
        if (other == this)
            return 0;
        if (other.contains(this))
            return CONTAINS | PRECEDING;
        if (contains(other))
            return CONTAINED_BY | FOLLOWING;
        if (getRootNode() != other.getRootNode())
            return DISCONNECTED | FOLLOWING;
        // walk document order
        var root = getRootNode();
        foreach (var n in DOM.Walk(root))
        {
            if (n == this)
                return FOLLOWING;
            if (n == other)
                return PRECEDING;
        }
        return DISCONNECTED;
    }

    public void normalize()
    {
        for (var c = _first; c != null;)
        {
            var next = c._next;
            if (c is Text t)
            {
                if (t._data.Length == 0)
                {
                    RemoveChildCore(t);
                    c = next;
                    continue;
                }
                while (next is Text t2)
                {
                    int len = t._data.Length;
                    t.appendData(t2._data);
                    LiveRanges.Merged(t, t2, len);   // [dom-text] the normalize steps for live ranges
                    var nn = next._next;
                    RemoveChildCore(t2);
                    next = nn;
                }
            }
            else
                c.normalize();
            c = next;
        }
    }

    internal override EventTarget? GetParentForEvent(Event e)
    {
        if (_parent != null)
            return _parent;
        return this is Document d ? d.defaultView : null;
    }

    public override string ToString() => nodeName;
}

/// <summary>Text and comment nodes.</summary>
public abstract class CharacterData : Node
{
    internal string _data;
    protected CharacterData(Document? doc, string data) : base(doc) { _data = data ?? ""; }

    public string data
    {
        get => _data;
        set
        {
            value ??= "";
            if (DOM.TextFilter != null && _connected && this is Text tx)
                value = DOM.FilterText(tx, value);   // [content filters]
            if (value == _data)
                return;
            LiveRanges.ReplaceData(this, 0, _data.Length, value.Length);
            _data = value;
            OnDataChanged();
        }
    }
    public int length => _data.Length;
    public override string? nodeValue
    {
        get => _data; set => data = value ?? "";
    }
    public override string? textContent
    {
        get => _data; set => data = value ?? "";
    }
    // [dom-text] the precise "replace data" steps for live ranges (the data setter replaces everything)
    public void appendData(string s) => ReplaceDataCore(_data.Length, 0, s);
    public void insertData(int offset, string s) => ReplaceDataCore(Math.Clamp(offset, 0, _data.Length), 0, s);
    public void deleteData(int offset, int count)
    {
        offset = Math.Clamp(offset, 0, _data.Length);
        ReplaceDataCore(offset, Math.Clamp(count, 0, _data.Length - offset), "");
    }
    public void replaceData(int offset, int count, string s)
    {
        offset = Math.Clamp(offset, 0, _data.Length);
        ReplaceDataCore(offset, Math.Clamp(count, 0, _data.Length - offset), s ?? "");
    }
    private void ReplaceDataCore(int offset, int count, string s)
    {
        if (count == 0 && s.Length == 0)
            return;
        LiveRanges.ReplaceData(this, offset, count, s.Length);
        _data = _data.Remove(offset, count).Insert(offset, s);
        OnDataChanged();
    }
    public string substringData(int offset, int count)
    {
        offset = Math.Clamp(offset, 0, _data.Length);
        return _data.Substring(offset, Math.Clamp(count, 0, _data.Length - offset));
    }
    public Element? previousElementSibling
    {
        get
        {
            for (var n = _prev; n != null; n = n._prev)
            if (n is Element e)
                return e;
            return null;
        }
    }
    public Element? nextElementSibling
    {
        get
        {
            for (var n = _next; n != null; n = n._next)
            if (n is Element e)
                return e;
            return null;
        }
    }

    internal virtual void OnDataChanged()
    {
    }
}

/// <summary>DOM <c>Text</c> node.</summary>
public sealed class Text : CharacterData
{
    /// <summary>Layout cache of this text (shaped runs); owned by the layout engine.</summary>
    internal object? LayoutCache;
    internal int Version;

    public Text(string data = "") : base(DOM.document, data) { }
    internal Text(Document doc, string data) : base(doc, data) { }

    public override int nodeType => TEXT_NODE;
    public override string nodeName => "#text";
    public string wholeText
    {
        get
        {
            var first = (Node)this;
            while (first._prev is Text)
                first = first._prev;
            var sb = new System.Text.StringBuilder();
            for (Node? n = first; n is Text t; n = n._next)
                sb.Append(t._data);
            return sb.ToString();
        }
    }

    public Text splitText(int offset)
    {
        offset = Math.Clamp(offset, 0, _data.Length);
        var rest = new Text(OwnerDocOrSelf(), _data[offset..]);
        _parent?.insertBefore(rest, _next);
        LiveRanges.SplitText(this, rest, offset);   // [dom-text] boundary points after the split move into the new node
        deleteData(offset, _data.Length - offset);
        return rest;
    }

    internal override void OnDataChanged()
    {
        Version++;
        DOM.OnTextChanged(this);
    }
    internal override Node CloneSelf(Document doc) => new Text(doc, _data);
}

public sealed class Comment : CharacterData
{
    public Comment(string data = "") : base(DOM.document, data) { }
    internal Comment(Document doc, string data) : base(doc, data) { }
    public override int nodeType => COMMENT_NODE;
    public override string nodeName => "#comment";
    internal override Node CloneSelf(Document doc) => new Comment(doc, _data);
}

/// <summary>DOM <c>DocumentFragment</c>: a parentless container whose children move when it is inserted.</summary>
public sealed class DocumentFragment : Node
{
    public DocumentFragment() : base(DOM.document) { }
    internal DocumentFragment(Document doc) : base(doc) { }
    /// <summary>The template this fragment is the <c>content</c> of (parsing / serialisation route through it).</summary>
    internal HTMLTemplateElement? _templateHost;
    public override int nodeType => DOCUMENT_FRAGMENT_NODE;
    public override string nodeName => "#document-fragment";
    internal override Node CloneSelf(Document doc) => new DocumentFragment(doc);

    public HTMLCollection children => new(this);
    public Element? firstElementChild
    {
        get
        {
            for (var n = _first; n != null; n = n._next)
            if (n is Element e)
                return e;
            return null;
        }
    }
    public Element? lastElementChild
    {
        get
        {
            for (var n = _last; n != null; n = n._prev)
            if (n is Element e)
                return e;
            return null;
        }
    }
    public int childElementCount
    {
        get
        {
            int k = 0;
            for (var n = _first; n != null; n = n._next)
            if (n is Element)
                k++;
            return k;
        }
    }
    public Element? getElementById(string id)
    {
        foreach (var n in DOM.Walk(this))
        if (n is Element e && e.id == id)
            return e;
        return null;
    }
}

/// <summary>DOM <c>NodeList</c> (<c>childNodes</c> is live; <c>querySelectorAll</c> returns a static
/// <see cref="NodeList{T}"/>). Indexable, enumerable, <c>length</c>, <c>item(i)</c>, <c>forEach</c>.</summary>
public sealed class NodeList : IReadOnlyList<Node>
{
    private readonly Node _owner;
    internal NodeList(Node owner)
    {
        _owner = owner;
    }
    public int length => _owner._childCount;
    public int Count => length;
    public Node this[int i] => _owner.KidArray[i];
    public Node? item(int i) => i >= 0 && i < length ? _owner.KidArray[i] : null;
    public void forEach(Action<Node> fn)
    {
        foreach (var n in _owner.KidArray)
            fn(n);
    }
    public void forEach(Action<Node, int> fn)
    {
        var a = _owner.KidArray;
        for (int i = 0; i < a.Length; i++)
            fn(a[i], i);
    }
    public IEnumerator<Node> GetEnumerator() => ((IEnumerable<Node>)_owner.KidArray).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>A static node list (<c>querySelectorAll</c>): a <c>List&lt;T&gt;</c> with the DOM members.</summary>
public sealed class NodeList<T> : List<T> where T : Node
{
    public NodeList()
    {
    }
    public NodeList(IEnumerable<T> items) : base(items) { }
    public int length => Count;
    public T? item(int i) => i >= 0 && i < Count ? this[i] : null;
    public void forEach(Action<T, int> fn)
    {
        for (int i = 0; i < Count; i++)
            fn(this[i], i);
    }
}

/// <summary>DOM <c>HTMLCollection</c> (<c>el.children</c>): live element children.</summary>
public sealed class HTMLCollection : IReadOnlyList<Element>
{
    private readonly Node _owner;
    internal HTMLCollection(Node owner)
    {
        _owner = owner;
    }
    private Element[] Items
    {
        get
        {
            var l = new List<Element>(_owner._childCount);
            for (var n = _owner._first; n != null; n = n._next)
            if (n is Element e)
                l.Add(e);
            return l.ToArray();
        }
    }
    public int length
    {
        get
        {
            int k = 0;
            for (var n = _owner._first; n != null; n = n._next)
            if (n is Element)
                k++;
            return k;
        }
    }
    public int Count => length;
    public Element this[int i]
    {
        get
        {
            int k = 0;
            for (var n = _owner._first; n != null; n = n._next)
            if (n is Element e && k++ == i)
                return e;
            throw new ArgumentOutOfRangeException(nameof(i));
        }
    }
    public Element? item(int i)
    {
        int k = 0;
        for (var n = _owner._first; n != null; n = n._next)
        if (n is Element e && k++ == i)
            return e;
        return null;
    }
    public Element? namedItem(string name)
    {
        for (var n = _owner._first; n != null; n = n._next)
        if (n is Element e && (e.id == name || e.getAttribute("name") == name))
            return e;
        return null;
    }
    public IEnumerator<Element> GetEnumerator() => ((IEnumerable<Element>)Items).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
