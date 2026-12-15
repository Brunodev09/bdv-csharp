using System.Collections;

namespace BdvEngine.Dom;

/// <summary>DOM <c>Element</c>: tag, attributes, id / classes, the selector API, geometry and scrolling.</summary>
public class Element : Node
{
    internal readonly string _local;          // lower-case local name ("div", "svg", "path")
    internal readonly string _ns;
    private string? _tagName;                 // upper-case for HTML elements ("DIV"), as-is for SVG; made on first read ([dom-ui]: no string per element)
    internal readonly List<(string name, string value)> _attrs = new(2);
    internal string _id = "";
    internal string _className = "";
    internal string[] _classes = Array.Empty<string>();
    internal int _classVersion;

    /// <summary>Interaction state bits (<see cref="Css.UiState"/>: hover, active, focus …) kept by the input dispatcher.</summary>
    internal int _uiState;
    /// <summary>Style / layout state owned by the CSS engine (null until first styled).</summary>
    internal Css.ElementState? _st;
    /// <summary>Layout geometry owned by the layout engine.</summary>
    internal Layout.LayoutBox? _box;

    public const string HTML_NS = "http://www.w3.org/1999/xhtml", SVG_NS = "http://www.w3.org/2000/svg";

    internal Element(Document doc, string localName, string ns = HTML_NS) : base(doc)
    {
        _local = ns == HTML_NS ? localName.ToLowerInvariant() : localName;
        _ns = ns;
    }

    public override int nodeType => ELEMENT_NODE;
    public override string nodeName => _tagName ??= IsHtml ? _local.ToUpperInvariant() : _local;
    /// <summary>Upper-case tag for HTML elements (<c>"DIV"</c>, <c>"INPUT"</c>).</summary>
    public string tagName => _tagName ??= IsHtml ? _local.ToUpperInvariant() : _local;
    public string localName => _local;
    public string namespaceURI => _ns;
    public string? prefix => null;
    internal bool IsHtml => ReferenceEquals(_ns, HTML_NS) || _ns == HTML_NS;

    // ── id / class ───────────────────────────────────────────────────────────────

    public string id
    {
        get => _id; set => setAttribute("id", value ?? "");
    }

    public string className
    {
        get => _className; set => setAttribute("class", value ?? "");
    }

    /// <summary>Live class list: <c>classList.add/remove/toggle(c, force)/contains/replace</c>.</summary>
    public DOMTokenList classList => _classList ??= new DOMTokenList(this, "class");
    private DOMTokenList? _classList;

    public bool HasClass(string c)
    {
        var cs = _classes;
        for (int i = 0; i < cs.Length; i++)
        if (cs[i] == c)
            return true;
        return false;
    }

    // ── attributes ───────────────────────────────────────────────────────────────

    public string? getAttribute(string name)
    {
        name = NormalizeAttr(name);
        SyncAttrs();
        foreach (var (n, v) in _attrs)
        if (n == name)
            return v;
        return null;
    }

    public bool hasAttribute(string name) => getAttribute(name) != null;
    public bool hasAttributes()
    {
        SyncAttrs();
        return _attrs.Count > 0;
    }
    public List<string> getAttributeNames()
    {
        SyncAttrs();
        var l = new List<string>(_attrs.Count);
        foreach (var (n, _) in _attrs)
            l.Add(n);
        return l;
    }

    /// <summary>Attributes as (name, value) pairs in insertion order.</summary>
    public IReadOnlyList<(string name, string value)> attributes
    {
        get
        {
            SyncAttrs();
            return _attrs;
        }
    }

    /// <summary>[dom-text] Bring attributes that reflect other state up to date before they are read (the <c>style</c> attribute
    /// after CSSOM changes: <c>el.style.x = …</c> serialises lazily, like Chrome's attribute reflecting the declaration block).</summary>
    internal virtual void SyncAttrs()
    {
    }

    public void setAttribute(string name, object? value)
    {
        name = NormalizeAttr(name);
        if (name == "style")
            SyncAttrs();   // (Blink synchronises only the attribute being set: a lazily created style comes later)
        string v = value switch
        {
            null => "null",
            string s => s,
            bool b => b ? "true" : "false",
            double d => BdvEngine.Three.JsMath.NumberToString(d),
            float f => BdvEngine.Three.JsMath.NumberToString(f),
            IConvertible c => Convert.ToString(c, System.Globalization.CultureInfo.InvariantCulture) ?? "",
            _ => value.ToString() ?? "",
        };
        if (DOM.AttributeFilter != null && _connected)
            v = DOM.FilterAttr(this, name, v);   // [content filters]
        for (int i = 0; i < _attrs.Count; i++)
        {
            if (_attrs[i].name != name)
                continue;
            string old = _attrs[i].value;
            if (old == v)
            {
                if (name != "style")
                    return;
            }
            _attrs[i] = (name, v);
            AttributeChanged(name, old, v);
            return;
        }
        _attrs.Add((name, v));
        AttributeChanged(name, null, v);
    }

    public void removeAttribute(string name)
    {
        name = NormalizeAttr(name);
        if (name == "style")
            SyncAttrs();
        for (int i = 0; i < _attrs.Count; i++)
        {
            if (_attrs[i].name != name)
                continue;
            string old = _attrs[i].value;
            _attrs.RemoveAt(i);
            AttributeChanged(name, old, null);
            return;
        }
    }

    /// <summary>Add the attribute (empty value) when absent / <paramref name="force"/> is true, remove it otherwise.</summary>
    public bool toggleAttribute(string name, bool? force = null)
    {
        bool has = hasAttribute(name);
        bool on = force ?? !has;
        if (on && !has)
            setAttribute(name, "");
        else if (!on && has)
            removeAttribute(name);
        return on;
    }

    public string? getAttributeNS(string? ns, string name) => getAttribute(name);
    public void setAttributeNS(string? ns, string name, object? value) => setAttribute(name, value);
    public void removeAttributeNS(string? ns, string name) => removeAttribute(name);
    public bool hasAttributeNS(string? ns, string name) => hasAttribute(name);

    private string NormalizeAttr(string name) => IsHtml ? name.ToLowerInvariant() : name;

    /// <summary>Raw setter used by reflected properties (no string conversion).</summary>
    internal void SetAttrRaw(string name, string? value)
    {
        if (value == null)
            removeAttribute(name);
        else
            setAttribute(name, value);
    }

    private void AttributeChanged(string name, string? oldValue, string? newValue)
    {
        switch (name)
        {
            case "id":
                var oldId = _id;
                _id = newValue ?? "";
                if (_connected)
                    OwnerDocOrSelf().IdChanged(this, oldId, _id);
                break;
            case "class":
                _className = newValue ?? "";
                _classes = SplitTokens(_className);
                _classVersion++;
                break;
        }
        OnAttributeChanged(name, oldValue, newValue);
        DOM.OnAttributeChanged(this, name, oldValue, newValue);
    }

    internal virtual void OnAttributeChanged(string name, string? oldValue, string? newValue)
    {
    }

    private static readonly char[] TokenSeparators = { ' ', '\t', '\n', '\r', '\f' };

    internal static string[] SplitTokens(string s)
    {
        if (string.IsNullOrWhiteSpace(s))
            return Array.Empty<string>();
        if (s.AsSpan().IndexOfAny(TokenSeparators) < 0)
            return new[] { s };   // [dom-ui] one class: no split
        var parts = s.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return parts;
        // de-duplicate, keep order
        var seen = new List<string>(parts.Length);
        foreach (var p in parts)
        if (!seen.Contains(p))
            seen.Add(p);
        return seen.Count == parts.Length ? parts : seen.ToArray();
    }

    // ── children ─────────────────────────────────────────────────────────────────

    public HTMLCollection children => _children ??= new HTMLCollection(this);
    private HTMLCollection? _children;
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

    // ── selectors ────────────────────────────────────────────────────────────────

    public bool matches(string selectors) => Css.SelectorEngine.Matches(this, selectors);
    public bool webkitMatchesSelector(string selectors) => matches(selectors);
    /// <summary>Nearest inclusive ancestor matching <paramref name="selectors"/>.</summary>
    public Element? closest(string selectors)
    {
        var list = Css.SelectorEngine.Parse(selectors);
        for (Node? n = this; n != null; n = n._parent)
            if (n is Element e && Css.SelectorEngine.Matches(e, list))
                return e;
        return null;
    }
    public NodeList<Element> getElementsByClassName(string names)
    {
        var want = SplitTokens(names);
        var r = new NodeList<Element>();
        foreach (var n in DOM.Walk(this))
            if (n != this && n is Element e && want.All(e.HasClass))
                r.Add(e);
        return r;
    }
    public NodeList<Element> getElementsByTagName(string tag)
    {
        tag = tag.ToLowerInvariant();
        var r = new NodeList<Element>();
        foreach (var n in DOM.Walk(this))
            if (n != this && n is Element e && (tag == "*" || e._local.Equals(tag, StringComparison.OrdinalIgnoreCase)))
                r.Add(e);
        return r;
    }

    // ── markup ───────────────────────────────────────────────────────────────────

    /// <summary>Serialised children (get) / parse simple HTML into children (set).</summary>
    public string innerHTML
    {
        get => this is HTMLTemplateElement t ? HtmlSerializer.Inner(t.content) : HtmlSerializer.Inner(this);
        set
        {
            if (this is HTMLTemplateElement t)
            {
                while (t.content._first != null)
                    t.content.removeChild(t.content._first);
                HtmlParser.ParseInto(t.content, value ?? "");
                return;
            }
            RemoveAllChildren();
            HtmlParser.ParseInto(this, value ?? "");
        }
    }

    public string outerHTML
    {
        get => HtmlSerializer.Outer(this);
        set
        {
            var p = _parent;
            if (p == null)
                return;
            var frag = OwnerDocOrSelf().createDocumentFragment();
            HtmlParser.ParseInto(frag, value ?? "");
            p.insertBefore(frag, this);
            remove();
        }
    }

    /// <summary><c>beforebegin</c> | <c>afterbegin</c> | <c>beforeend</c> | <c>afterend</c>.</summary>
    public void insertAdjacentHTML(string position, string html)
    {
        var frag = OwnerDocOrSelf().createDocumentFragment();
        HtmlParser.ParseInto(frag, html);
        InsertAdjacent(position, frag);
    }
    public Element? insertAdjacentElement(string position, Element el)
    {
        InsertAdjacent(position, el);
        return el;
    }
    public void insertAdjacentText(string position, string text) => InsertAdjacent(position, OwnerDocOrSelf().createTextNode(text));

    private void InsertAdjacent(string position, Node n)
    {
        switch (position.ToLowerInvariant())
        {
            case "beforebegin":
                _parent?.insertBefore(n, this);
                break;
            case "afterbegin":
                insertBefore(n, _first);
                break;
            case "beforeend":
                appendChild(n);
                break;
            case "afterend":
                _parent?.insertBefore(n, _next);
                break;
            default:
                throw new DOMException($"'{position}' is not a valid position.", "SyntaxError");
        }
    }

    // ── geometry & scrolling (layout engine) ─────────────────────────────────────

    /// <summary>Border box in viewport coordinates (transforms applied, like Chrome). Flushes style + layout.</summary>
    public DOMRect getBoundingClientRect() => Layout.Geometry.BoundingClientRect(this);
    public List<DOMRect> getClientRects() => Layout.Geometry.ClientRects(this);

    public double clientWidth => Layout.Geometry.ClientSize(this).w;
    public double clientHeight => Layout.Geometry.ClientSize(this).h;
    public double clientLeft => Layout.Geometry.ClientOffset(this).l;
    public double clientTop => Layout.Geometry.ClientOffset(this).t;
    public double scrollWidth => Layout.Geometry.ScrollSize(this).w;
    public double scrollHeight => Layout.Geometry.ScrollSize(this).h;

    internal float _scrollX, _scrollY;
    public double scrollTop
    {
        get => Layout.Geometry.GetScroll(this).y; set => Layout.Geometry.SetScroll(this, null, value);
    }
    public double scrollLeft
    {
        get => Layout.Geometry.GetScroll(this).x; set => Layout.Geometry.SetScroll(this, value, null);
    }
    public void scrollTo(double x, double y) => Layout.Geometry.SetScroll(this, x, y);
    public void scrollTo(object? options) => Layout.Geometry.SetScroll(this, NumOpt(options, "left"), NumOpt(options, "top"));
    public void scroll(double x, double y) => scrollTo(x, y);
    public void scrollBy(double dx, double dy)
    {
        var (x, y) = Layout.Geometry.GetScroll(this);
        Layout.Geometry.SetScroll(this, x + dx, y + dy);
    }
    public void scrollBy(object? options)
    {
        var (x, y) = Layout.Geometry.GetScroll(this);
        Layout.Geometry.SetScroll(this, x + (NumOpt(options, "left") ?? 0), y + (NumOpt(options, "top") ?? 0));
    }
    public void scrollIntoView(object? arg = null) => Layout.Geometry.ScrollIntoView(this, arg);
    public void scrollIntoViewIfNeeded(bool center = true) => Layout.Geometry.ScrollIntoView(this, center ? new { block = "center" } : null);

    private static double? NumOpt(object? o, string name) => EventInitReader.Get(o, name) is IConvertible c ? Convert.ToDouble(c, System.Globalization.CultureInfo.InvariantCulture) : null;

    // ── pointer capture ──────────────────────────────────────────────────────────

    // ── Web Animations ───────────────────────────────────────────────────────────

    /// <summary><c>el.animate(keyframes, options)</c>: a Web Animation that starts playing at once. <paramref name="keyframes"/>:
    /// an array of keyframe objects (<c>[{ opacity: 0 }, { opacity: 1, offset: 0.3 }]</c>, anonymous objects, tsnet literals,
    /// <see cref="Keyframe"/>s) or a property-indexed object (<c>{ opacity: [0, 1] }</c>); <paramref name="options"/>: a
    /// duration in ms or <see cref="KeyframeAnimationOptions"/> / an object with duration, easing, fill, delay, endDelay,
    /// iterations, iterationStart, direction, id.</summary>
    public Animation animate(object? keyframes, object? options = null)
    {
        var fx = new KeyframeEffect(this, keyframes, options);
        var a = new Animation(fx);
        if (options != null && options is not (double or int or float or long) && EventInitReader.Get(options, "id") is string id)
            a.id = id;
        a.play();
        return a;
    }
    /// <summary><c>el.animate(keyframes, durationMs)</c>.</summary>
    public Animation animate(object? keyframes, double duration) => animate(keyframes, (object)duration);
    /// <summary>The element's running / filling Web Animations (<c>{ subtree: true }</c> adds its descendants'), in
    /// composite order.</summary>
    public BdvEngine.Js.JsArray<Animation> getAnimations(object? options = null)
    {
        bool subtree = BdvEngine.Js.Js.Truthy(EventInitReader.Get(options, "subtree"));
        Css.StyleEngine.Update(OwnerDocOrSelf());   // [dom-fixes] (+ CSS transitions / animations, like Chrome)
        return new(Css.CssAnimationObjects.For(OwnerDocOrSelf(), this, subtree).Concat(Css.WebAnim.For(this, subtree)));
    }

    /// <summary><c>el.requestPointerLock()</c>: hides and locks the engine's cursor (<see cref="InputManager.CursorLocked"/>);
    /// mouse events then go to this element with <c>movementX/Y</c> deltas (clientX/Y stay put); Escape releases it.
    /// <c>pointerlockchange</c> fires on the document; the task resolves once locked (rejects with WrongDocumentError for
    /// a detached element, after <c>pointerlockerror</c>). (No user-activation requirement, no <c>unadjustedMovement</c>.)</summary>
    public Task requestPointerLock(object? options = null)
    {
        var doc = OwnerDocOrSelf();
        if (!_connected)
        {
            DOM.Timers.Queue(() => doc.dispatchEvent(new DomEvent("pointerlockerror", new EventInit { bubbles = true })));
            return Task.FromException(new DOMException("Failed to execute 'requestPointerLock' on 'Element': The element is not in a document.", "WrongDocumentError"));
        }
        bool changed = doc._pointerLock != this;
        doc._pointerLock = this;
        InputManager.CursorLocked = true;
        DOM.EnsureHooked();
        if (changed)
            DOM.Timers.Queue(() => doc.dispatchEvent(new DomEvent("pointerlockchange", new EventInit { bubbles = true })));
        return Task.CompletedTask;
    }

    /// <summary><c>el.requestFullscreen()</c>: the engine window goes fullscreen and <c>document.fullscreenElement</c> is
    /// this element; <c>fullscreenchange</c> fires on it (bubbling). Rejects with TypeError for a detached element.</summary>
    public Task requestFullscreen(object? options = null)
    {
        var doc = OwnerDocOrSelf();
        if (!_connected)
        {
            DOM.Timers.Queue(() => dispatchEvent(new DomEvent("fullscreenerror", new EventInit { bubbles = true })));
            return Task.FromException(new DOMException("Failed to execute 'requestFullscreen' on 'Element': The element is not in a document.", "TypeError"));
        }
        bool changed = doc._fullscreen != this;
        doc._fullscreen = this;
        BdvEngine.Engine.RequestFullscreen(true);
        if (changed)
            DOM.Timers.Queue(() => dispatchEvent(new DomEvent("fullscreenchange", new EventInit { bubbles = true })));
        return Task.CompletedTask;
    }

    public void setPointerCapture(int pointerId) => DOM.Input.SetCapture(this);
    public void releasePointerCapture(int pointerId) => DOM.Input.ReleaseCapture(this);
    public bool hasPointerCapture(int pointerId) => DOM.Input.CaptureTarget == this;

    // ── hooks for the engine ─────────────────────────────────────────────────────

    internal virtual void OnConnectedChanged(bool connected)
    {
        if (_id.Length > 0)
        {
            var d = OwnerDocOrSelf();
            if (connected)
                d.IdChanged(this, "", _id);
            else
                d.IdChanged(this, _id, "");
        }
    }

    internal virtual void OnChildListChanged()
    {
    }

    internal override Node CloneSelf(Document doc)
    {
        var e = doc.CreateElementCore(_local, _ns);
        SyncAttrs();
        foreach (var (n, v) in _attrs)
            e.setAttribute(n, v);
        CopyStateTo(e);
        return e;
    }

    internal virtual void CopyStateTo(Element clone)
    {
    }

    public override string ToString()
    {
        var s = "<" + _local;
        if (_id.Length > 0)
            s += "#" + _id;
        foreach (var c in _classes)
            s += "." + c;
        return s + ">";
    }
}

/// <summary>DOM <c>DOMTokenList</c> (<c>classList</c>): live view of a space-separated attribute.</summary>
public sealed class DOMTokenList : IReadOnlyList<string>
{
    private readonly Element _el;
    private readonly string _attr;
    internal DOMTokenList(Element el, string attr)
    {
        _el = el;
        _attr = attr;
    }

    private string[] Tokens => _attr == "class" ? _el._classes : Element.SplitTokens(_el.getAttribute(_attr) ?? "");
    private void Set(IEnumerable<string> tokens) => _el.setAttribute(_attr, string.Join(' ', tokens));

    public int length => Tokens.Length;
    public int Count => length;
    public string this[int i] => Tokens[i];
    public string? item(int i)
    {
        var t = Tokens;
        return i >= 0 && i < t.Length ? t[i] : null;
    }
    public string value
    {
        get => _el.getAttribute(_attr) ?? ""; set => _el.setAttribute(_attr, value);
    }
    public bool contains(string token) => _attr == "class" ? _el.HasClass(token) : Array.IndexOf(Tokens, token) >= 0;

    public void add(params string[] tokens)
    {
        var cur = Tokens;
        List<string>? list = null;
        foreach (var t in tokens)
        {
            Validate(t);
            if (Array.IndexOf(cur, t) >= 0 || (list != null && list.Contains(t)))
                continue;
            list ??= new List<string>(cur);
            list.Add(t);
        }
        if (list != null)
            Set(list);
        else if (_el.getAttribute(_attr) == null && tokens.Length > 0)
            Set(cur);
    }

    public void remove(params string[] tokens)
    {
        var cur = Tokens;
        bool any = false;
        foreach (var t in tokens)
        {
            Validate(t);
            if (Array.IndexOf(cur, t) >= 0)
                any = true;
        }
        if (!any)
            return;
        Set(cur.Where(c => Array.IndexOf(tokens, c) < 0));
    }

    /// <summary>Toggle; with <paramref name="force"/> add (true) or remove (false). Returns whether the token is now present.</summary>
    public bool toggle(string token, bool? force = null)
    {
        Validate(token);
        bool has = contains(token);
        bool want = force ?? !has;
        if (want && !has)
            add(token);
        else if (!want && has)
            remove(token);
        return want;
    }

    public bool replace(string oldToken, string newToken)
    {
        var cur = Tokens;
        int i = Array.IndexOf(cur, oldToken);
        if (i < 0)
            return false;
        var l = new List<string>(cur);
        if (l.Contains(newToken))
            l.RemoveAt(i);
        else
            l[i] = newToken;
        Set(l);
        return true;
    }

    public bool supports(string token) => true;
    public void forEach(Action<string> fn)
    {
        foreach (var t in Tokens)
            fn(t);
    }
    public void forEach(Action<string, int> fn)
    {
        var t = Tokens;
        for (int i = 0; i < t.Length; i++)
            fn(t[i], i);
    }
    public IEnumerator<string> GetEnumerator() => ((IEnumerable<string>)Tokens).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public override string ToString() => value;

    private static void Validate(string t)
    {
        if (string.IsNullOrEmpty(t))
            throw new DOMException("The token provided must not be empty.", "SyntaxError");
        foreach (var ch in t)
        if (char.IsWhiteSpace(ch))
            throw new DOMException($"The token provided ('{t}') contains HTML space characters.", "InvalidCharacterError");
    }
}

/// <summary>DOM <c>DOMRect</c> (<c>getBoundingClientRect()</c>).</summary>
public sealed class DOMRect
{
    public double x, y, width, height;
    public DOMRect()
    {
    }
    public DOMRect(double x, double y, double width, double height)
    {
        this.x = x;
        this.y = y;
        this.width = width;
        this.height = height;
    }
    public double left => Math.Min(x, x + width);
    public double right => Math.Max(x, x + width);
    public double top => Math.Min(y, y + height);
    public double bottom => Math.Max(y, y + height);
    public override string ToString() => FormattableString.Invariant($"DOMRect({x}, {y}, {width}, {height})");
    public object toJSON() => new { x, y, width, height, top, right, bottom, left };
}
