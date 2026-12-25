using Event = BdvEngine.Three.Event;

namespace BdvEngine.Dom;

/// <summary>DOM <c>Document</c>: element factory, <c>body</c> (the whole window), id index, selectors, focus, stylesheets.</summary>
public class Document : Node
{
    internal readonly Dictionary<string, List<Element>> _ids = new();
    internal Element? _active;
    private readonly HTMLHtmlElement _html;
    private readonly HTMLHeadElement _head;
    private readonly HTMLBodyElement _body;

    public Document() : base(null)
    {
        _doc = this;
        _connected = true;
        _html = new HTMLHtmlElement(this);
        _head = new HTMLHeadElement(this);
        _body = new HTMLBodyElement(this);
        appendChild(_html);
        _html.appendChild(_head);
        _html.appendChild(_body);
    }

    public override int nodeType => DOCUMENT_NODE;
    public override string nodeName => "#document";
    public override string? textContent
    {
        get => null; set
        {
        }
    }
    internal override Node CloneSelf(Document doc) => new Document();

    public HTMLHtmlElement documentElement => _html;
    public HTMLHeadElement head => _head;
    /// <summary>The <c>&lt;body&gt;</c>: covers the whole window (UA style: 8px margin, like Chrome).</summary>
    public HTMLBodyElement body => _body;
    public Element? scrollingElement => _html;
    public Window defaultView => DOM.window;
    public string readyState => "complete";
    public string visibilityState => hidden ? "hidden" : "visible";
    /// <summary>The window is minimised.</summary>
    public bool hidden { get; private set; }

    /// <summary>[underhock] The window was minimised or came back: <c>visibilitychange</c> on the document.</summary>
    internal void SetHidden(bool isHidden)
    {
        if (isHidden == hidden)
            return;
        hidden = isHidden;
        dispatchEvent(new DomEvent("visibilitychange") { bubbles = true, isTrusted = true });
    }
    public string title { get; set; } = "";
    public string cookie { get; set; } = "";
    public string URL => "about:blank";
    public string characterSet => "UTF-8";
    public string compatMode => "CSS1Compat";
    public bool hasFocus() => true;
    /// <summary>The focused element, or <c>body</c>.</summary>
    public Element? activeElement => _active != null && _active._connected ? _active : _body;
    /// <summary><c>document.fonts</c>: loading is synchronous here (<c>ready</c> is complete).</summary>
    public FontFaceSet fonts { get; } = new();
    /// <summary>The author stylesheets in document order (<c>&lt;style&gt;</c> elements).</summary>
    public List<Css.StyleSheet> styleSheets => Css.StyleEngine.SheetsOf(this);

    // ── factories ────────────────────────────────────────────────────────────────

    /// <summary><c>document.createElement('div')</c>: div, span, button, img, canvas, input, select, option, label, style,
    /// p, h1–h6, b, i, … (unknown tags are inline <c>HTMLUnknownElement</c>s).</summary>
    public HTMLElement createElement(string tagName, object? options = null) => (HTMLElement)CreateElementCore(tagName.ToLowerInvariant(), Element.HTML_NS);

    /// <summary>Typed: <c>document.createElement&lt;HTMLInputElement&gt;("input")</c>.</summary>
    public T createElement<T>(string tagName) where T : HTMLElement => (T)CreateElementCore(tagName.ToLowerInvariant(), Element.HTML_NS);

    public Element createElementNS(string? namespaceURI, string qualifiedName)
    {
        if (namespaceURI == Element.SVG_NS)
            return CreateElementCore(qualifiedName, Element.SVG_NS);
        return CreateElementCore(qualifiedName.ToLowerInvariant(), Element.HTML_NS);
    }

    internal Element CreateElementCore(string tag, string ns)
    {
        if (ns == Element.SVG_NS)
            return tag switch
            {
                "svg" => new SVGSVGElement(this),
                "circle" => new SVGCircleElement(this),
                "ellipse" => new SVGEllipseElement(this),
                "rect" => new SVGRectElement(this),
                "path" => new SVGPathElement(this),
                "line" => new SVGLineElement(this),
                "polyline" => new SVGPolylineElement(this),
                "polygon" => new SVGPolygonElement(this),
                "g" => new SVGGElement(this),
                "text" => new SVGTextElement(this),
                "use" => new SVGUseElement(this),
                "defs" => new SVGDefsElement(this),
                _ => new SVGElement(this, tag),
            };
        switch (tag)
        {
            case "div":
                return new HTMLDivElement(this);
            case "span":
                return new HTMLSpanElement(this);
            case "button":
                return new HTMLButtonElement(this);
            case "img":
                return new HTMLImageElement(this);
            case "canvas":
                return new HTMLCanvasElement(this, new Canvas2D(300, 150));
            case "webview":
                return new HTMLWebViewElement(this);   // [web-view] a real web page (Core/WebViewElement.cs)
            case "input":
                return new HTMLInputElement(this);
            case "textarea":
                return new HTMLTextAreaElement(this);
            case "select":
                return new HTMLSelectElement(this);
            case "option":
                return new HTMLOptionElement(this);
            case "label":
                return new HTMLLabelElement(this);
            case "style":
                return new HTMLStyleElement(this);
            case "link":
                return new HTMLLinkElement(this);
            case "script":
                return new HTMLScriptElement(this);
            case "form":
                return new HTMLFormElement(this);
            case "fieldset":
                return new HTMLFieldSetElement(this);   // [dom-fixes]
            case "legend":
                return new HTMLLegendElement(this);
            case "output":
                return new HTMLOutputElement(this);
            case "p":
                return new HTMLParagraphElement(this);
            case "h1":
            case "h2":
            case "h3":
            case "h4":
            case "h5":
            case "h6":
                return new HTMLHeadingElement(this, tag);
            case "br":
                return new HTMLBRElement(this);
            case "hr":
                return new HTMLHRElement(this);
            case "ul":
                return new HTMLUListElement(this);
            case "ol":
                return new HTMLOListElement(this);
            case "li":
                return new HTMLLIElement(this);
            case "details":
                return new HTMLDetailsElement(this);   // [dom-text]
            case "pre":
                return new HTMLPreElement(this);
            case "a":
                return new HTMLAnchorElement(this);
            case "table":
                return new HTMLTableElement(this);
            case "body":
                return new HTMLBodyElement(this);
            case "head":
                return new HTMLHeadElement(this);
            case "html":
                return new HTMLHtmlElement(this);
            case "svg":
                return new SVGSVGElement(this);
            case "template":
                return new HTMLTemplateElement(this);
            default:
                return IsKnownHtmlTag(tag) ? new HTMLElement(this, tag) : new HTMLUnknownElement(this, tag);
        }
    }

    internal static bool IsKnownHtmlTag(string tag) => tag is "b" or "i" or "u" or "s" or "em" or "strong" or "small" or "code" or "kbd" or "sub" or "sup"
        or "mark" or "abbr" or "cite" or "q" or "var" or "samp" or "time" or "section" or "article" or "aside" or "header" or "footer" or "nav"
        or "main" or "figure" or "figcaption" or "details" or "summary" or "dialog" or "fieldset" or "legend" or "optgroup" or "blockquote"
        or "dl" or "dt" or "dd" or "address" or "center" or "font" or "tbody" or "thead" or "tfoot" or "tr" or "td" or "th" or "caption"
        or "colgroup" or "col" or "nobr" or "wbr" or "template" or "noscript" or "progress" or "meter" or "output" or "picture" or "source"
        or "video" or "audio" or "iframe" or "object" or "embed" or "map" or "area" or "datalist" or "ruby" or "rt" or "rp" or "bdi" or "bdo"
        or "ins" or "del" or "dfn" or "data" or "menu" or "search" or "hgroup";

    public Text createTextNode(string data) => new(this, data ?? "");
    public Comment createComment(string data) => new(this, data ?? "");
    public DocumentFragment createDocumentFragment() => new(this);
    /// <summary>Legacy <c>document.createEvent('Event')</c>: a CustomEvent to <c>initEvent</c>.</summary>
    public CustomEvent createEvent(string kind) => new("");

    /// <summary>The document timeline (Web Animations): <c>currentTime</c> is the DOM clock in ms.</summary>
    public DocumentTimeline timeline => DocumentTimeline.Default;
    /// <summary>Every running / filling Web Animation in the document, in composite order.</summary>
    /// <summary>[dom-fixes] CSS transitions, then CSS animations (CSSTransition / CSSAnimation objects), then Web Animations.</summary>
    public BdvEngine.Js.JsArray<Animation> getAnimations()
    {
        Css.StyleEngine.Update(this);
        return new(Css.CssAnimationObjects.For(this, null, true).Concat(Css.WebAnim.For(null, true)));
    }
    public Node importNode(Node node, bool deep = false) => node.cloneNode(deep);
    public Node adoptNode(Node node)
    {
        node.remove();
        return node;
    }

    // ── lookup ───────────────────────────────────────────────────────────────────

    public Element? getElementById(string id)
    {
        if (string.IsNullOrEmpty(id) || !_ids.TryGetValue(id, out var l))
            return null;
        if (l.Count == 1)
            return l[0];
        // several: the first in tree order
        foreach (var n in DOM.Walk(this))
        if (n is Element e && e._id == id)
            return e;
        return null;
    }

    internal void IdChanged(Element e, string oldId, string newId)
    {
        if (oldId.Length > 0 && _ids.TryGetValue(oldId, out var l))
        {
            l.Remove(e);
            if (l.Count == 0)
                _ids.Remove(oldId);
        }
        if (newId.Length > 0 && e._connected)
        {
            if (!_ids.TryGetValue(newId, out var l2))
                _ids[newId] = l2 = new List<Element>(1);
            if (!l2.Contains(e))
                l2.Add(e);
        }
    }

    public NodeList<Element> getElementsByClassName(string names) => _html.getElementsByClassName(names).Prepend(_html, names);
    public NodeList<Element> getElementsByTagName(string tag)
    {
        var r = _html.getElementsByTagName(tag);
        if (tag == "*" || tag.Equals("html", StringComparison.OrdinalIgnoreCase))
            r.Insert(0, _html);
        return r;
    }
    public NodeList<Element> getElementsByName(string name) => new(querySelectorAll("[name=\"" + name.Replace("\"", "\\\"") + "\"]"));
    public HTMLCollection children => new(this);
    public Element? firstElementChild => _html;

    /// <summary>Topmost element under a viewport point (pointer-events / visibility / clipping honoured).</summary>
    public Element? elementFromPoint(double x, double y) => Paint.HitTester.ElementFromPoint(this, (float)x, (float)y);

    // ── [dom-text] selection, ranges, editing commands ──
    internal Selection? _selection;
    /// <summary>The document's selection (one object for the document's life, like Chrome's).</summary>
    public Selection getSelection() => _selection ??= new Selection(this);
    public Range createRange() => new Range(this, 0);
    /// <summary><c>caretPositionFromPoint(x, y)</c>: the caret position under a viewport point (null over nothing).</summary>
    public CaretPosition? caretPositionFromPoint(double x, double y)
        => Layout.TextPositions.PositionFromPoint(this, (float)x, (float)y) is { } p ? new CaretPosition(p.node, p.offset) : null;
    /// <summary>Chrome's <c>caretRangeFromPoint(x, y)</c>: a collapsed range at the caret position under the point.</summary>
    public Range? caretRangeFromPoint(double x, double y)
        => Layout.TextPositions.PositionFromPoint(this, (float)x, (float)y) is { } p ? new Range(p.node, p.offset) : null;
    /// <summary><c>execCommand</c>: <c>copy</c> / <c>cut</c> (the selection, or the focused field's, to the system clipboard after
    /// a cancelable <c>copy</c> event), <c>selectAll</c>; other commands return false.</summary>
    public bool execCommand(string commandId, bool showUI = false, string? value = null)
    {
        switch (commandId.ToLowerInvariant())
        {
            case "copy":
                return SelectionController.Copy(this);
            case "cut":
                return SelectionController.Copy(this, cut: true);
            case "selectall":
                if (_active is HTMLInputElement { IsTextLike: true } fi)
                {
                    fi.select();
                    return true;
                }
                if (_active is HTMLTextAreaElement ta)
                {
                    ta.select();
                    return true;
                }
                SelectionController.SelectAll(this);
                return true;
            default:
                return false;
        }
    }
    public bool queryCommandSupported(string commandId) => commandId.ToLowerInvariant() is "copy" or "cut" or "selectall";
    public bool queryCommandEnabled(string commandId) => queryCommandSupported(commandId);
    public Delegate? onselectionchange
    {
        get => GetHandler("selectionchange"); set => SetHandler("selectionchange", value);
    }
    public Delegate? onselectstart
    {
        get => GetHandler("selectstart"); set => SetHandler("selectstart", value);
    }
    public Delegate? oncopy
    {
        get => GetHandler("copy"); set => SetHandler("copy", value);
    }
    public List<Element> elementsFromPoint(double x, double y) => Paint.HitTester.ElementsFromPoint(this, (float)x, (float)y);

    public Delegate? onkeydown
    {
        get => GetHandler("keydown"); set => SetHandler("keydown", value);
    }
    public Delegate? onkeyup
    {
        get => GetHandler("keyup"); set => SetHandler("keyup", value);
    }
    public Delegate? onclick
    {
        get => GetHandler("click"); set => SetHandler("click", value);
    }
    public Delegate? onvisibilitychange
    {
        get => GetHandler("visibilitychange"); set => SetHandler("visibilitychange", value);
    }
    public Delegate? onpointerlockchange
    {
        get => GetHandler("pointerlockchange"); set => SetHandler("pointerlockchange", value);
    }
    public Delegate? onpointerlockerror
    {
        get => GetHandler("pointerlockerror"); set => SetHandler("pointerlockerror", value);
    }

    // ── pointer lock ─────────────────────────────────────────────────────────────

    internal Element? _pointerLock;
    /// <summary>The element that holds the pointer lock (<c>el.requestPointerLock()</c>), or null.</summary>
    public Element? pointerLockElement => _pointerLock != null && _pointerLock._connected ? _pointerLock : null;

    /// <summary>Release the pointer lock (the cursor comes back; <c>pointerlockchange</c> fires on the document).</summary>
    public void exitPointerLock()
    {
        if (_pointerLock == null)
            return;
        _pointerLock = null;
        InputManager.CursorLocked = false;
        DOM.Timers.Queue(() => dispatchEvent(new DomEvent("pointerlockchange", new EventInit { bubbles = true })));
    }

    /// <summary>The engine let go of the cursor (the editor's F1, a lost window focus): release the DOM's lock too.</summary>
    internal void SyncPointerLock()
    {
        if (_pointerLock != null && (!InputManager.CursorLocked || !_pointerLock._connected))
        {
            _pointerLock = null;
            if (InputManager.CursorLocked)
                InputManager.CursorLocked = false;
            DOM.Timers.Queue(() => dispatchEvent(new DomEvent("pointerlockchange", new EventInit { bubbles = true })));
        }
    }

    // ── fullscreen ───────────────────────────────────────────────────────────────

    internal Element? _fullscreen;
    /// <summary>The element shown fullscreen (<c>el.requestFullscreen()</c>), or null. The engine window goes fullscreen
    /// (<see cref="BdvEngine.Engine.RequestFullscreen"/>); the page keeps its layout (the window's size drives it).</summary>
    public Element? fullscreenElement => _fullscreen != null && _fullscreen._connected ? _fullscreen : null;
    /// <summary><c>document.fullscreenEnabled</c>.</summary>
    public bool fullscreenEnabled => true;
    public Delegate? onfullscreenchange
    {
        get => GetHandler("fullscreenchange"); set => SetHandler("fullscreenchange", value);
    }
    public Delegate? onfullscreenerror
    {
        get => GetHandler("fullscreenerror"); set => SetHandler("fullscreenerror", value);
    }

    /// <summary><c>document.exitFullscreen()</c>: the window leaves fullscreen; <c>fullscreenchange</c> fires on the
    /// element that was fullscreen (bubbling to the document).</summary>
    public Task exitFullscreen()
    {
        var el = _fullscreen;
        if (el == null)
            return Task.FromException(new DOMException("Failed to execute 'exitFullscreen' on 'Document': Document not active", "TypeError"));
        _fullscreen = null;
        BdvEngine.Engine.RequestFullscreen(false);
        DOM.Timers.Queue(() => (el._connected ? (Node)el : this).dispatchEvent(new DomEvent("fullscreenchange", new EventInit { bubbles = true })));
        return Task.CompletedTask;
    }

    // ── helpers for ported code ──────────────────────────────────────────────────

    /// <summary>Run style + layout now (what reading <c>offsetWidth</c> does in a browser).</summary>
    public void flushLayout() => Layout.LayoutEngine.Flush(this);

    /// <summary>Draw the document (call it from <c>OnHud</c> in a plain engine Game; ThreeApp apps are hooked automatically).</summary>
    public void render() => DOM.Render(this);
}

internal static class NodeListExt
{
    internal static NodeList<Element> Prepend(this NodeList<Element> l, Element root, string names)
    {
        var want = Element.SplitTokens(names);
        if (want.All(root.HasClass))
            l.Insert(0, root);
        return l;
    }
}

/// <summary><c>document.fonts</c> (fonts resolve synchronously from the installed faces).</summary>
/// <summary>[dom-text] <c>document.caretPositionFromPoint()</c>'s result.</summary>
public sealed class CaretPosition
{
    public Node offsetNode
    {
        get;
    }
    public int offset
    {
        get;
    }
    internal CaretPosition(Node n, int o)
    {
        offsetNode = n;
        offset = o;
    }
    public DOMRect? getClientRect()
    {
        var r = new Range(offsetNode, offset);
        return r.getBoundingClientRect();
    }
}

public sealed class FontFaceSet
{
    public Task<FontFaceSet> ready => Task.FromResult(this);
    public string status => "loaded";
    public Task<List<object>> load(string font, string? text = null) => Task.FromResult(new List<object>());
    public bool check(string font, string? text = null) => true;
}
