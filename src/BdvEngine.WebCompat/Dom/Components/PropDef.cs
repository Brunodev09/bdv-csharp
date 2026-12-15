using System.Globalization;
using Event = BdvEngine.Three.Event;

namespace BdvEngine.Dom.Components;

/// <summary>How a prop reaches the DOM (Preact's <c>setProperty</c> rules).</summary>
internal enum PropKind : byte
{
    /// <summary>Always an attribute: value → <c>setAttribute</c> (numbers JS-formatted, true → "true"); null / false → removed.</summary>
    Attr,
    /// <summary>An HTML DOM string property (Preact sets <c>dom[name]</c>): it reflects to the attribute; null → "".</summary>
    Str,
    /// <summary>An HTML DOM boolean property (disabled, hidden …): truthy → attribute present, falsy → removed.</summary>
    Bool,
    /// <summary>An enumerated boolean property (draggable, spellcheck): "true" / "false".</summary>
    Enum,
    /// <summary>value / checked / defaultValue / defaultChecked / contentEditable / innerHTML (handled by name).</summary>
    Special,
    Event,
}

/// <summary>One prop: its DOM name and how it is applied. Typed props are static (PropDefs); props set through the
/// indexer get one per name (cached).</summary>
internal sealed class PropDef
{
    public readonly string Name;
    public readonly PropKind Kind;
    /// <summary>HTML elements where the prop is a DOM property (Preact's <c>name in dom</c>); null = every HTML element.</summary>
    public readonly HashSet<string>? Tags;
    // events
    public readonly string? EventType;
    public readonly bool Capture;
    public readonly Action<Delegate, Event>? Call;
    public readonly Type? EventClass;

    private PropDef(string name, PropKind kind, HashSet<string>? tags, string? evType = null, bool capture = false, Action<Delegate, Event>? call = null, Type? evClass = null)
    {
        Name = name;
        Kind = kind;
        Tags = tags;
        EventType = evType;
        Capture = capture;
        Call = call;
        EventClass = evClass;
    }

    private static readonly Dictionary<string, PropDef> _byName = new(StringComparer.Ordinal);
    private static readonly object _lock = new();

    internal static PropDef Typed(string name, PropKind kind, string? tags)
    {
        var d = new PropDef(name, kind, tags == null ? null : new HashSet<string>(tags.Split(' '), StringComparer.Ordinal));
        lock (_lock)
            _byName.TryAdd(name, d);
        return d;
    }

    internal static PropDef Event<T>(string type, bool capture) where T : Event
    {
        var d = new PropDef(type, PropKind.Event, null, type, capture, CallTyped<T>, typeof(T));
        lock (_lock)
            _byName.TryAdd("on" + type + (capture ? "capture" : ""), d);
        return d;
    }

    private static void CallTyped<T>(Delegate d, Event e) where T : Event
    {
        if (e is T t)
            ((Action<T>)d)(t);
        else
            Scheduler.Warn($"'{e.type}' handler expects {typeof(T).Name} but got {e.GetType().Name}: skipped");
    }

    /// <summary>A handler of any shape set through the indexer (<c>["onfoo"] = …</c>): Action&lt;Event&gt;, Action, Action&lt;T&gt;.</summary>
    private static void CallAny(Delegate d, Event e)
    {
        switch (d)
        {
            case Action<Event> a:
                a(e);
                return;
            case Action a0:
                a0();
                return;
            default:
                var ps = d.Method.GetParameters();
                if (ps.Length == 0)
                    d.DynamicInvoke();
                else if (ps[0].ParameterType.IsInstanceOfType(e))
                    d.DynamicInvoke(e);
                return;
        }
    }

    // DOM event names Preact lowercases (`'on' + name.toLowerCase() in dom`)
    private static readonly HashSet<string> _domEvents = new(StringComparer.Ordinal)
    {
        "click", "dblclick", "auxclick", "contextmenu", "mousedown", "mouseup", "mousemove", "mouseenter", "mouseleave", "mouseover",
        "mouseout", "pointerdown", "pointerup", "pointermove", "pointerenter", "pointerleave", "pointerover", "pointerout",
        "pointercancel", "gotpointercapture", "lostpointercapture", "wheel", "keydown", "keyup", "keypress", "focus", "blur",
        "drag", "dragstart", "dragend", "dragenter", "dragleave", "dragover", "drop", "input", "beforeinput", "change", "submit",
        "reset", "invalid", "select", "scroll", "scrollend", "load", "error", "toggle", "copy", "cut", "paste", "animationstart",
        "animationend", "animationiteration", "transitionstart", "transitionend", "transitionrun", "transitioncancel",
        "touchstart", "touchend", "touchmove", "touchcancel", "resize", "abort", "play", "pause", "ended", "selectstart",
    };

    /// <summary>The def for a prop name set through the indexer (Preact's rules: <c>on*</c> → event, <c>*Capture</c> → capture
    /// phase, known names → their typed def, anything else → attribute).</summary>
    internal static PropDef ByName(string name)
    {
        lock (_lock)
        {
            if (_byName.TryGetValue(name, out var d))
                return d;
            if (name.Length > 2 && name[0] == 'o' && name[1] == 'n')
            {
                // Preact: useCapture = name != (name = name.replace(/(PointerCapture)$|Capture$/i, '$1'))
                string n = name;
                bool capture = false;
                if (n.EndsWith("PointerCapture", StringComparison.OrdinalIgnoreCase))
                {
                }
                else if (n.EndsWith("Capture", StringComparison.OrdinalIgnoreCase))
                {
                    n = n[..^7];
                    capture = true;
                }
                string lower = n.ToLowerInvariant()[2..];
                string type = _domEvents.Contains(lower) || n == "onFocusOut" || n == "onFocusIn" ? lower : n[2..];
                d = new PropDef(type, PropKind.Event, null, type, capture, CallAny, typeof(Event));
            }
            else
                d = new PropDef(name, PropKind.Attr, null);
            _byName[name] = d;
            return d;
        }
    }

    /// <summary>Is this prop a DOM property of <paramref name="el"/> (HTML only)?</summary>
    internal bool IsDomProperty(Element el) => Kind is PropKind.Str or PropKind.Bool or PropKind.Enum && (Tags == null || Tags.Contains(el._local));

    // ── value formatting (JS String(v)) ──

    internal static string Format(object v) => v switch
    {
        string s => s,
        bool b => b ? "true" : "false",
        double d => BdvEngine.Three.JsNum.String(d),
        float f => BdvEngine.Three.JsNum.String(f),
        int i => i.ToString(CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        decimal m => BdvEngine.Three.JsNum.String((double)m),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "",
    };

    /// <summary>JS truthiness of a prop value.</summary>
    internal static bool Truthy(object? v) => v switch
    {
        null => false,
        bool b => b,
        string s => s.Length > 0,
        double d => d != 0 && !double.IsNaN(d),
        float f => f != 0 && !float.IsNaN(f),
        int i => i != 0,
        long l => l != 0,
        _ => true,
    };
}

/// <summary>A CSS property of <see cref="StyleMap"/>: its JS (camelCase) name, CSS name, and whether numbers stay unitless
/// (Preact's IS_NON_DIMENSIONAL on the camelCase name).</summary>
internal sealed class StyleKey
{
    public readonly string Camel, Css;
    public readonly bool NonDim, Custom;
    private StyleKey(string camel, string css, bool nonDim, bool custom)
    {
        Camel = camel;
        Css = css;
        NonDim = nonDim;
        Custom = custom;
    }

    private static readonly Dictionary<string, StyleKey> _byName = new(StringComparer.Ordinal);
    private static readonly object _lock = new();
    private static readonly System.Text.RegularExpressions.Regex NonDimRx =
        new("acit|ex(?:s|g|n|p|$)|rph|grid|ows|mnc|ntw|ine[ch]|zoo|^ord|itera", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    internal static StyleKey Of(string camel, string css, bool nonDim)
    {
        var k = new StyleKey(camel, css, nonDim, false);
        lock (_lock)
        {
            _byName.TryAdd(camel, k);
            _byName.TryAdd(css, k);
        }
        return k;
    }

    /// <summary>A key by name: a custom property (<c>--x</c>), a camelCase or a kebab-case CSS property.</summary>
    internal static StyleKey ByName(string name)
    {
        _ = StyleKeys.Width;   // make sure the typed keys are registered
        lock (_lock)
        {
            if (_byName.TryGetValue(name, out var k))
                return k;
            if (name.StartsWith('-') && name.Length > 1 && name[1] == '-')
                k = new StyleKey(name, name, true, true);
            else
            {
                // unknown camelCase / kebab-case name: convert to the CSS form
                string css = name.Contains('-') ? name : System.Text.RegularExpressions.Regex.Replace(name, "[A-Z]", m => "-" + char.ToLowerInvariant(m.Value[0]));
                if (css.StartsWith("webkit-") || css.StartsWith("moz-") || css.StartsWith("ms-"))
                    css = "-" + css;
                k = new StyleKey(name, css, NonDimRx.IsMatch(name), false);
            }
            _byName[name] = k;
            return k;
        }
    }
}

internal static partial class StyleKeys
{
}

internal static partial class PropDefs
{
    // specials kept as dedicated fields on Props: class, style, key, ref, innerHTML (no PropDef needed)
}
