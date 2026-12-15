namespace BdvEngine.Dom;

/// <summary>
/// The browser's <c>title="…"</c> tooltip (opt-in: <see cref="DOM.titleTooltips"/>). The pointer rests on an element whose
/// nearest titled ancestor-or-self has a non-empty title for <see cref="DOM.titleTooltipDelayMs"/> → a small box with that
/// text (newlines kept, long lines wrapped) appears under the cursor, kept on screen; it goes when the pointer leaves that
/// element, on a button press, a wheel turn or a key, and comes back only after the pointer moves to another titled element
/// (Chrome's rules; <c>title=""</c> on an inner element hides an outer title, as in the browser). Built like the select popup:
/// one fixed-position, <c>pointer-events: none</c> element under the root (class <c>bdv-title-tip</c>), never in the page's
/// hit testing.
/// </summary>
internal sealed class TitleTip
{
    private Element? _owner;        // the titled element the pointer is over
    private string _text = "";
    private double _since;          // DOM.Now when the pointer came to rest on _owner
    private float _restX, _restY;
    private bool _suppressed;       // a press / key / wheel closed it: not again until the owner changes
    private HTMLElement? _box;

    /// <summary>Per DOM frame, after the hover update.</summary>
    public void Update(Document doc, Element? hover, float x, float y, int buttons)
    {
        if (!DOM.titleTooltips || x < 0 || y < 0)
        {
            Reset();
            return;
        }
        var (owner, text) = Titled(hover);
        if (!ReferenceEquals(owner, _owner) || text != _text)
        {
            Hide();
            _owner = owner;
            _text = text;
            _since = DOM.Now;
            _restX = x;
            _restY = y;
            _suppressed = false;
            return;
        }
        if (owner == null || text.Length == 0 || _suppressed)
        {
            Hide();
            return;
        }
        if (buttons != 0)
        {
            Suppress();
            return;
        }
        if (_box == null)
        {
            // the pointer must come to rest: a move restarts the wait (it never moves an open tip, like Chrome)
            if (MathF.Abs(x - _restX) > 3 || MathF.Abs(y - _restY) > 3)
            {
                _restX = x;
                _restY = y;
                _since = DOM.Now;
                return;
            }
            if (DOM.Now - _since >= DOM.titleTooltipDelayMs)
                Show(doc, x, y);
        }
        else if (!_box._connected)
            _box = null;
    }

    /// <summary>A button press, a wheel turn or a key: close it until the pointer reaches another titled element.</summary>
    public void Suppress()
    {
        if (_owner != null)
            _suppressed = true;
        Hide();
    }

    public void Reset()
    {
        Hide();
        _owner = null;
        _text = "";
        _suppressed = false;
    }

    /// <summary>The element whose title applies at <paramref name="e"/>: the nearest ancestor-or-self with a title attribute
    /// (an SVG element's <c>&lt;title&gt;</c> child is not read). An empty title stops the search (no tooltip).</summary>
    internal static (Element? owner, string text) Titled(Element? e)
    {
        for (Node? n = e; n is Element el; n = n._parent)
        {
            if (el is HTMLHtmlElement)
                break;
            var t = el.getAttribute("title");
            if (t == null)
                continue;
            t = t.Trim();
            return t.Length == 0 ? (null, "") : (el, t);
        }
        return (null, "");
    }

    private void Show(Document doc, float x, float y)
    {
        var root = doc.documentElement;
        if (root == null)
            return;
        var box = (HTMLElement)doc.createElement("div");
        box.className = "bdv-title-tip";
        box.textContent = _text;
        box.style.cssText = "position:fixed;left:" + Fmt(x) + "px;top:" + Fmt(y + 20) + "px;z-index:2147483647;pointer-events:none;" +
                            "box-sizing:border-box;max-width:420px;white-space:pre-wrap;overflow-wrap:anywhere;" + DOM.titleTooltipStyle;
        root.appendChild(box);
        _box = box;
        // keep it on screen: left of the cursor at the right edge, above it at the bottom
        var r = box.getBoundingClientRect();
        float vw = DOM.ViewportWidth, vh = DOM.ViewportHeight;
        if (r.right > vw - 4)
            box.style.left = Fmt(Math.Max(4, vw - 4 - r.width)) + "px";
        if (r.bottom > vh - 4)
            box.style.top = Fmt(Math.Max(4, y - 6 - r.height)) + "px";
    }

    private void Hide()
    {
        if (_box == null)
            return;
        if (_box._connected)
            _box.remove();
        _box = null;
    }

    /// <summary>The open tooltip's text, or null (tests).</summary>
    internal string? Shown => _box != null && _box._connected ? _text : null;

    private static string Fmt(double v) => Math.Round(v, 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
}
