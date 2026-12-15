using System.Dynamic;
using System.Globalization;
using Event = BdvEngine.Three.Event;

namespace BdvEngine.Dom;

/// <summary>DOM <c>HTMLElement</c>: inline <c>style</c>, <c>dataset</c>, <c>title</c>, <c>hidden</c>, focus, offsets, <c>innerText</c>.</summary>
public class HTMLElement : Element
{
    internal HTMLElement(Document doc, string localName) : base(doc, localName) { }
    /// <summary>SVG elements derive from HTMLElement here (not in the DOM spec, where both are Elements with the same
    /// style / dataset / focus mixins): TS code routinely types an SVG element as HTMLElement (<c>tpl.content.firstElementChild
    /// as HTMLElement</c>) and a compiled cast must hold. <c>instanceof HTMLElement</c> stays false for them (tsnet).</summary>
    private protected HTMLElement(Document doc, string localName, string ns) : base(doc, localName, ns) { }

    internal Css.CSSStyleDeclaration? _style;
    /// <summary>Inline style (<c>style.display = 'none'</c>, <c>style.cssText = '…'</c>, <c>style.setProperty('--f', v)</c>).</summary>
    public Css.CSSStyleDeclaration style => _style ??= new Css.CSSStyleDeclaration(this);
    private bool _styleFromDecl;

    /// <summary><c>data-*</c> attributes: <c>el.dataset.foo</c> (dynamic) or <c>el.dataset["foo"]</c>.</summary>
    public dynamic dataset => _dataset ??= new DOMStringMap(this);
    private DOMStringMap? _dataset;

    public string title
    {
        get => getAttribute("title") ?? ""; set => setAttribute("title", value);
    }
    public string lang
    {
        get => getAttribute("lang") ?? ""; set => setAttribute("lang", value);
    }
    public string dir
    {
        get => getAttribute("dir") ?? ""; set => setAttribute("dir", value);
    }
    public bool hidden
    {
        get => hasAttribute("hidden"); set => toggleAttribute("hidden", value);
    }
    public bool inert
    {
        get => hasAttribute("inert"); set => toggleAttribute("inert", value);
    }
    public bool draggable
    {
        get
        {
            var a = getAttribute("draggable");
            return a == "true" || (a == null && DefaultDraggable);
        }
        set => setAttribute("draggable", value ? "true" : "false");
    }
    internal virtual bool DefaultDraggable => false;
    public int tabIndex
    {
        get => int.TryParse(getAttribute("tabindex"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : DefaultTabIndex;
        set => setAttribute("tabindex", value.ToString(CultureInfo.InvariantCulture));
    }
    internal virtual int DefaultTabIndex => -1;
    public string contentEditable
    {
        get => getAttribute("contenteditable") is { } v ? (v == "" || v == "true" ? "true" : v == "false" ? "false" : "inherit") : "inherit";
        set
        {
            if (value == "inherit")
                removeAttribute("contenteditable");
            else
                setAttribute("contenteditable", value);
        }
    }
    public bool isContentEditable
    {
        get
        {
            for (Node? n = this; n is HTMLElement h; n = n._parent)
            {
                var v = h.getAttribute("contenteditable");
                if (v == null)
                    continue;
                return v != "false";
            }
            return false;
        }
    }
    public string accessKey
    {
        get => getAttribute("accesskey") ?? ""; set => setAttribute("accesskey", value);
    }
    public bool spellcheck
    {
        get => getAttribute("spellcheck") != "false"; set => setAttribute("spellcheck", value ? "true" : "false");
    }
    public bool autofocus
    {
        get => hasAttribute("autofocus"); set => toggleAttribute("autofocus", value);
    }
    public bool translate
    {
        get => getAttribute("translate") != "no"; set => setAttribute("translate", value ? "yes" : "no");
    }

    /// <summary>Rendered text (blocks separated by new lines, <c>display:none</c> skipped); setting replaces the
    /// children with text (new lines become <c>&lt;br&gt;</c>).</summary>
    public string innerText
    {
        get => Layout.Geometry.InnerText(this);
        set
        {
            RemoveAllChildren();
            var parts = (value ?? "").Replace("\r\n", "\n").Split('\n');
            var doc = OwnerDocOrSelf();
            for (int i = 0; i < parts.Length; i++)
            {
                if (i > 0)
                    appendChild(doc.createElement("br"));
                if (parts[i].Length > 0)
                    appendChild(doc.createTextNode(parts[i]));
            }
        }
    }
    public string outerText
    {
        get => innerText; set => outerHTML = System.Net.WebUtility.HtmlEncode(value);
    }

    // ── offsets ──────────────────────────────────────────────────────────────────

    public double offsetWidth => Layout.Geometry.OffsetSize(this).w;
    public double offsetHeight => Layout.Geometry.OffsetSize(this).h;
    public double offsetLeft => Layout.Geometry.OffsetPosition(this).x;
    public double offsetTop => Layout.Geometry.OffsetPosition(this).y;
    public Element? offsetParent => Layout.Geometry.OffsetParent(this);

    // ── focus / activation ───────────────────────────────────────────────────────

    /// <summary>Focus the element (if focusable): <c>document.activeElement</c>, <c>:focus</c>, focus/blur events,
    /// and — for text fields — keyboard capture.</summary>
    public void focus(object? options = null) => DOM.Input.Focus(this, fromPointer: false);
    public void blur()
    {
        if (OwnerDocOrSelf()._active == this)
            DOM.Input.Focus(null, fromPointer: false);
    }
    /// <summary>Synthesise a click (fires <c>click</c>, toggles checkboxes, opens selects …).</summary>
    public void click() => DOM.Input.SyntheticClick(this);

    internal virtual bool IsFocusable => hasAttribute("tabindex") || isContentEditable;
    internal virtual bool IsDisabled => false;

    // ── on<event> handler properties ─────────────────────────────────────────────

    public Delegate? onclick
    {
        get => GetHandler("click"); set => SetHandler("click", value);
    }
    public Delegate? ondblclick
    {
        get => GetHandler("dblclick"); set => SetHandler("dblclick", value);
    }
    public Delegate? oncontextmenu
    {
        get => GetHandler("contextmenu"); set => SetHandler("contextmenu", value);
    }
    public Delegate? onmousedown
    {
        get => GetHandler("mousedown"); set => SetHandler("mousedown", value);
    }
    public Delegate? onmouseup
    {
        get => GetHandler("mouseup"); set => SetHandler("mouseup", value);
    }
    public Delegate? onmousemove
    {
        get => GetHandler("mousemove"); set => SetHandler("mousemove", value);
    }
    public Delegate? onmouseenter
    {
        get => GetHandler("mouseenter"); set => SetHandler("mouseenter", value);
    }
    public Delegate? onmouseleave
    {
        get => GetHandler("mouseleave"); set => SetHandler("mouseleave", value);
    }
    public Delegate? onpointerdown
    {
        get => GetHandler("pointerdown"); set => SetHandler("pointerdown", value);
    }
    public Delegate? onpointerup
    {
        get => GetHandler("pointerup"); set => SetHandler("pointerup", value);
    }
    public Delegate? onpointermove
    {
        get => GetHandler("pointermove"); set => SetHandler("pointermove", value);
    }
    public Delegate? onpointerenter
    {
        get => GetHandler("pointerenter"); set => SetHandler("pointerenter", value);
    }
    public Delegate? onpointerleave
    {
        get => GetHandler("pointerleave"); set => SetHandler("pointerleave", value);
    }
    public Delegate? onpointerover
    {
        get => GetHandler("pointerover"); set => SetHandler("pointerover", value);
    }
    public Delegate? onpointerout
    {
        get => GetHandler("pointerout"); set => SetHandler("pointerout", value);
    }
    public Delegate? onpointercancel
    {
        get => GetHandler("pointercancel"); set => SetHandler("pointercancel", value);
    }
    public Delegate? onmouseover
    {
        get => GetHandler("mouseover"); set => SetHandler("mouseover", value);
    }
    public Delegate? onmouseout
    {
        get => GetHandler("mouseout"); set => SetHandler("mouseout", value);
    }
    public Delegate? onkeypress
    {
        get => GetHandler("keypress"); set => SetHandler("keypress", value);
    }
    public Delegate? onsubmit
    {
        get => GetHandler("submit"); set => SetHandler("submit", value);
    }
    public Delegate? onanimationend
    {
        get => GetHandler("animationend"); set => SetHandler("animationend", value);
    }
    public Delegate? ontransitionend
    {
        get => GetHandler("transitionend"); set => SetHandler("transitionend", value);
    }
    public Delegate? ondragend
    {
        get => GetHandler("dragend"); set => SetHandler("dragend", value);
    }
    public Delegate? ondragenter
    {
        get => GetHandler("dragenter"); set => SetHandler("dragenter", value);
    }
    public Delegate? ondragleave
    {
        get => GetHandler("dragleave"); set => SetHandler("dragleave", value);
    }
    public Delegate? onwheel
    {
        get => GetHandler("wheel"); set => SetHandler("wheel", value);
    }
    public Delegate? onkeydown
    {
        get => GetHandler("keydown"); set => SetHandler("keydown", value);
    }
    public Delegate? onkeyup
    {
        get => GetHandler("keyup"); set => SetHandler("keyup", value);
    }
    public Delegate? oninput
    {
        get => GetHandler("input"); set => SetHandler("input", value);
    }
    public Delegate? onchange
    {
        get => GetHandler("change"); set => SetHandler("change", value);
    }
    public Delegate? onfocus
    {
        get => GetHandler("focus"); set => SetHandler("focus", value);
    }
    public Delegate? onblur
    {
        get => GetHandler("blur"); set => SetHandler("blur", value);
    }
    public Delegate? onscroll
    {
        get => GetHandler("scroll"); set => SetHandler("scroll", value);
    }
    public Delegate? onload
    {
        get => GetHandler("load"); set => SetHandler("load", value);
    }
    public Delegate? onerror
    {
        get => GetHandler("error"); set => SetHandler("error", value);
    }
    public Delegate? ondragstart
    {
        get => GetHandler("dragstart"); set => SetHandler("dragstart", value);
    }
    public Delegate? ondragover
    {
        get => GetHandler("dragover"); set => SetHandler("dragover", value);
    }
    public Delegate? ondrop
    {
        get => GetHandler("drop"); set => SetHandler("drop", value);
    }

    // ── style attribute sync ─────────────────────────────────────────────────────

    internal override void OnAttributeChanged(string name, string? oldValue, string? newValue)
    {
        if (name == "style" && !_styleFromDecl)
        {
            _styleAttrDirty = false;
            style.ParseAttribute(newValue);
        }
    }

    /// <summary>Called by the declaration when script changed it: <c>getAttribute('style')</c> / <c>outerHTML</c> reflect its
    /// <c>cssText</c> from the next attribute read on ([dom-text] Chrome: the style attribute is the declaration block's
    /// serialisation; created at the end of the attribute list when the element had none).</summary>
    internal void StyleDeclChanged() => _styleAttrDirty = true;
    private bool _styleAttrDirty;

    internal override void SyncAttrs()
    {
        if (!_styleAttrDirty || _style == null)
            return;
        _styleAttrDirty = false;
        string v = _style.cssText;
        for (int i = 0; i < _attrs.Count; i++)
            if (_attrs[i].name == "style")
            {
                _attrs[i] = ("style", v);
                return;
            }
        _attrs.Add(("style", v));
    }

    internal override void CopyStateTo(Element clone)
    {
        if (_style != null && clone is HTMLElement h)
            h.style.cssText = _style.cssText;
    }
}

/// <summary><c>el.dataset</c>: <c>data-foo-bar</c> ↔ <c>dataset.fooBar</c>.</summary>
public sealed class DOMStringMap : DynamicObject
{
    private readonly Element _el;
    internal DOMStringMap(Element el)
    {
        _el = el;
    }

    public string? this[string key]
    {
        get => _el.getAttribute(ToAttr(key));
        set
        {
            if (value == null)
                _el.removeAttribute(ToAttr(key));
            else
                _el.setAttribute(ToAttr(key), value);
        }
    }

    public override bool TryGetMember(GetMemberBinder binder, out object? result)
    {
        result = this[binder.Name];
        return true;
    }
    public override bool TrySetMember(SetMemberBinder binder, object? value)
    {
        this[binder.Name] = value?.ToString();
        return true;
    }
    public override bool TryDeleteMember(DeleteMemberBinder binder)
    {
        this[binder.Name] = null;
        return true;
    }
    public override bool TryGetIndex(GetIndexBinder binder, object[] indexes, out object? result)
    {
        result = this[indexes[0]?.ToString() ?? ""];
        return true;
    }
    public override bool TrySetIndex(SetIndexBinder binder, object[] indexes, object? value)
    {
        this[indexes[0]?.ToString() ?? ""] = value?.ToString();
        return true;
    }
    public override IEnumerable<string> GetDynamicMemberNames()
    {
        foreach (var (n, _) in _el._attrs)
        if (n.StartsWith("data-"))
            yield return FromAttr(n);
    }
    public bool has(string key) => _el.hasAttribute(ToAttr(key));

    private static string ToAttr(string key)
    {
        var sb = new System.Text.StringBuilder("data-");
        foreach (var c in key)
        {
            if (char.IsUpper(c))
            {
                sb.Append('-');
                sb.Append(char.ToLowerInvariant(c));
            }
            else
                sb.Append(c);
        }
        return sb.ToString();
    }
    private static string FromAttr(string attr)
    {
        var s = attr[5..];
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '-' && i + 1 < s.Length && char.IsLower(s[i + 1]))
            {
                sb.Append(char.ToUpperInvariant(s[i + 1]));
                i++;
            }
            else
                sb.Append(s[i]);
        }
        return sb.ToString();
    }
}

// ── concrete HTML elements ──────────────────────────────────────────────────────────

public sealed class HTMLDivElement : HTMLElement
{
    internal HTMLDivElement(Document d) : base(d, "div") { }
}
public sealed class HTMLSpanElement : HTMLElement
{
    internal HTMLSpanElement(Document d) : base(d, "span") { }
}
public sealed class HTMLParagraphElement : HTMLElement
{
    internal HTMLParagraphElement(Document d) : base(d, "p") { }
}
public sealed class HTMLHeadingElement : HTMLElement
{
    internal HTMLHeadingElement(Document d, string tag) : base(d, tag) { }
}
public sealed class HTMLBRElement : HTMLElement
{
    internal HTMLBRElement(Document d) : base(d, "br") { }
}
public sealed class HTMLHRElement : HTMLElement
{
    internal HTMLHRElement(Document d) : base(d, "hr") { }
}
public sealed class HTMLUListElement : HTMLElement
{
    internal HTMLUListElement(Document d) : base(d, "ul") { }
}
public sealed class HTMLOListElement : HTMLElement
{
    internal HTMLOListElement(Document d) : base(d, "ol") { }
}
public sealed class HTMLLIElement : HTMLElement
{
    internal HTMLLIElement(Document d) : base(d, "li") { }
}
public sealed class HTMLPreElement : HTMLElement
{
    internal HTMLPreElement(Document d) : base(d, "pre") { }
}
public sealed class HTMLTableElement : HTMLElement
{
    internal HTMLTableElement(Document d) : base(d, "table") { }
}
public sealed class HTMLBodyElement : HTMLElement
{
    internal HTMLBodyElement(Document d) : base(d, "body") { }
}
public sealed class HTMLHeadElement : HTMLElement
{
    internal HTMLHeadElement(Document d) : base(d, "head") { }
}
public sealed class HTMLHtmlElement : HTMLElement
{
    internal HTMLHtmlElement(Document d) : base(d, "html") { }
}
public sealed class HTMLUnknownElement : HTMLElement
{
    internal HTMLUnknownElement(Document d, string tag) : base(d, tag) { }
}

public sealed class HTMLAnchorElement : HTMLElement
{
    internal HTMLAnchorElement(Document d) : base(d, "a") { }
    public string href
    {
        get => getAttribute("href") ?? ""; set => setAttribute("href", value);
    }
    public string target
    {
        get => getAttribute("target") ?? ""; set => setAttribute("target", value);
    }
    internal override bool IsFocusable => hasAttribute("href") || base.IsFocusable;
    internal override bool DefaultDraggable => hasAttribute("href");
}

public sealed class HTMLLabelElement : HTMLElement
{
    internal HTMLLabelElement(Document d) : base(d, "label") { }
    public string htmlFor
    {
        get => getAttribute("for") ?? ""; set => setAttribute("for", value);
    }
    /// <summary>The labelled control (by <c>for</c> id, else the first descendant form control).</summary>
    public HTMLElement? control
    {
        get
        {
            var f = getAttribute("for");
            if (!string.IsNullOrEmpty(f))
                return OwnerDocOrSelf().getElementById(f) as HTMLElement;
            foreach (var n in DOM.Walk(this))
            if (n is HTMLInputElement or HTMLSelectElement or HTMLTextAreaElement or HTMLButtonElement)
                return (HTMLElement)n;
            return null;
        }
    }
}

/// <summary><c>&lt;style&gt;</c>: its text is an author stylesheet while connected.</summary>
public sealed class HTMLStyleElement : HTMLElement
{
    internal HTMLStyleElement(Document d) : base(d, "style") { }
    internal Css.StyleSheet? _sheet;
    internal int _sheetTextVersion = -1;
    /// <summary>The parsed sheet (<c>CSSStyleSheet</c>).</summary>
    public Css.StyleSheet? sheet => _connected ? Css.StyleEngine.SheetOf(this) : null;
    public string media
    {
        get => getAttribute("media") ?? ""; set => setAttribute("media", value);
    }
    public bool disabled
    {
        get => _disabled; set
        {
            if (_disabled != value)
            {
                _disabled = value;
                DOM.OnStyleSheetsChanged(OwnerDocOrSelf());
            }
        }
    }
    private bool _disabled;
    internal override void OnChildListChanged()
    {
        _sheetTextVersion = -1;
        if (_connected)
            DOM.OnStyleSheetsChanged(OwnerDocOrSelf());
    }
    internal override void OnConnectedChanged(bool connected)
    {
        base.OnConnectedChanged(connected);
        _sheetTextVersion = -1;
        DOM.OnStyleSheetsChanged(OwnerDocOrSelf());
    }
}

/// <summary><c>&lt;link&gt;</c>. [dom-text] <c>rel="stylesheet"</c>: while connected, the CSS file <c>href</c> names (through
/// <see cref="DOM.urlResolver"/>, else relative to the working directory) is an author stylesheet whose relative <c>url()</c>s
/// (<c>@font-face</c> sources) resolve against <c>href</c>, as in the browser.</summary>
public sealed class HTMLLinkElement : HTMLElement
{
    internal HTMLLinkElement(Document d) : base(d, "link") { }
    public string rel
    {
        get => getAttribute("rel") ?? ""; set => setAttribute("rel", value);
    }
    public string href
    {
        get => getAttribute("href") ?? ""; set => setAttribute("href", value);
    }
    public string media
    {
        get => getAttribute("media") ?? ""; set => setAttribute("media", value);
    }
    internal Css.StyleSheet? _sheet;
    internal string? _sheetFor;
    /// <summary>A host that inlined this sheet as a <c>&lt;style&gt;</c> (<c>BdvEngine.Web</c>) sets it: the link loads nothing.</summary>
    internal bool _inlinedByHost;
    internal bool IsStyleSheetLink => !_inlinedByHost && rel.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(r => r.Equals("stylesheet", StringComparison.OrdinalIgnoreCase));
    /// <summary>The loaded sheet (<c>CSSStyleSheet</c>), or null.</summary>
    public Css.StyleSheet? sheet => _connected && IsStyleSheetLink ? Css.StyleEngine.SheetOf(this) : null;
    public bool disabled
    {
        get => _disabled; set
        {
            if (_disabled != value)
            {
                _disabled = value;
                if (_connected)
                    DOM.OnStyleSheetsChanged(OwnerDocOrSelf());
            }
        }
    }
    private bool _disabled;
    internal override void OnConnectedChanged(bool connected)
    {
        base.OnConnectedChanged(connected);
        if (IsStyleSheetLink)
            DOM.OnStyleSheetsChanged(OwnerDocOrSelf());
    }
    internal override void OnAttributeChanged(string name, string? oldValue, string? newValue)
    {
        base.OnAttributeChanged(name, oldValue, newValue);
        if (name is "href" or "rel" or "media")
        {
            _sheet = null;
            if (_connected)
                DOM.OnStyleSheetsChanged(OwnerDocOrSelf());
        }
    }
}

public sealed class HTMLScriptElement : HTMLElement
{
    internal HTMLScriptElement(Document d) : base(d, "script") { }
}

/// <summary>Generic SVG element (<c>document.createElementNS(SVG_NS, 'path')</c>): attributes only; an
/// <c>&lt;svg&gt;</c> subtree is rasterised as a replaced image when painted.</summary>
public class SVGElement : HTMLElement
{
    internal SVGElement(Document d, string localName) : base(d, localName, SVG_NS) { }
    internal int _svgVersion;
    internal override void OnAttributeChanged(string name, string? oldValue, string? newValue)
    {
        base.OnAttributeChanged(name, oldValue, newValue);   // (the style attribute)
        TouchSvg(this is SVGSVGElement && name is "width" or "height" or "viewBox");
    }
    internal override void OnChildListChanged() => TouchSvg(false);
    internal void TouchSvg(bool sizeChanged)
    {
        SVGElement? root = null;
        for (Node? n = this; n is SVGElement s; n = n._parent)
        {
            s._svgVersion++;
            if (s is SVGSVGElement)
                root = s;
        }
        if (root != null)
            DOM.OnReplacedContentChanged(root, sizeChanged);
    }
    /// <summary>The geometry bounds in the element's own user space (no stroke), like SVGGraphicsElement.getBBox().</summary>
    public DOMRect getBBox()
    {
        var (x, y, w, h) = Paint.SvgRaster.BBox(this);
        return new DOMRect(x, y, w, h);
    }
}

public sealed class SVGSVGElement : SVGElement
{
    internal SVGSVGElement(Document d) : base(d, "svg") { }

    // ── SMIL time container (seconds): starts when the element is first rendered; pauseAnimations / setCurrentTime ──
    internal double _smilBegin = double.NaN, _smilPausedAt = double.NaN, _smilShown = double.NaN;
    internal double SmilTime
    {
        get
        {
            if (!double.IsNaN(_smilPausedAt))
                return _smilPausedAt;
            if (double.IsNaN(_smilBegin))
                _smilBegin = DOM.Now;
            return Math.Max(0, (DOM.Now - _smilBegin) / 1000);
        }
    }
    public void pauseAnimations()
    {
        if (double.IsNaN(_smilPausedAt))
            _smilPausedAt = SmilTime;
    }
    public void unpauseAnimations()
    {
        if (double.IsNaN(_smilPausedAt))
            return;
        _smilBegin = DOM.Now - _smilPausedAt * 1000;
        _smilPausedAt = double.NaN;
        DOM.OnReplacedContentChanged(this, false);
    }
    public bool animationsPaused() => !double.IsNaN(_smilPausedAt);
    public double getCurrentTime() => SmilTime;
    public void setCurrentTime(double seconds)
    {
        if (!double.IsFinite(seconds))
            return;
        seconds = Math.Max(0, seconds);
        if (!double.IsNaN(_smilPausedAt))
            _smilPausedAt = seconds;
        else
            _smilBegin = DOM.Now - seconds * 1000;
        DOM.OnReplacedContentChanged(this, false);
    }
}

/// <summary>[dom-text] <c>&lt;details&gt;</c>: <c>open</c> reflects the attribute; a click on its first <c>&lt;summary&gt;</c> toggles it
/// (InputDispatcher); every change of <c>open</c> fires one <c>toggle</c> event (a task, coalesced like Chrome's). The content other
/// than the summary is hidden while closed (UA sheet).</summary>
public sealed class HTMLDetailsElement : HTMLElement
{
    internal HTMLDetailsElement(Document d) : base(d, "details") { }
    public bool open
    {
        get => hasAttribute("open"); set
        {
            if (value)
                setAttribute("open", "");
            else
                removeAttribute("open");
        }
    }
    public string name
    {
        get => getAttribute("name") ?? ""; set => setAttribute("name", value);
    }
    public Delegate? ontoggle
    {
        get => GetHandler("toggle"); set => SetHandler("toggle", value);
    }
    private bool _togglePending;
    internal override void OnAttributeChanged(string name, string? oldValue, string? newValue)
    {
        base.OnAttributeChanged(name, oldValue, newValue);
        if (name != "open" || (oldValue == null) == (newValue == null) || _togglePending)
            return;
        _togglePending = true;
        DOM.Timers.Add(() => { _togglePending = false; dispatchEvent(new DomEvent("toggle") { isTrusted = true }); }, 0, repeat: false);
    }
}
