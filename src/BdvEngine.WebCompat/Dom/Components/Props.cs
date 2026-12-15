namespace BdvEngine.Dom.Components;

/// <summary>
/// The attributes and event handlers of an element — JSX's <c>&lt;div class="x" onClick={…}&gt;</c> as an object
/// initializer: <c>Div(new() { Class = "x", OnClick = _ =&gt; …, ["data-hid"] = id }, children…)</c>.
/// <para>Typed members cover the HTML / SVG attributes and DOM events a web UI uses (<see cref="Class"/>,
/// <see cref="Style"/>, <c>Href</c>, <c>Value</c>, <c>Disabled</c>, <c>ViewBox</c>, <c>StrokeWidth</c>, <c>OnClick</c>,
/// <c>OnInput</c> …); the indexer sets anything else (<c>["aria-label"]</c>, <c>["data-x"]</c>, SVG attributes,
/// <c>["onmyevent"]</c>). Values follow Preact: null / false remove an attribute, numbers print like JS
/// <c>String(n)</c>, boolean DOM properties (disabled, hidden …) toggle the attribute, <c>Value</c> / <c>Checked</c> are
/// set as DOM properties after the children (controlled inputs).</para>
/// <para>Only the props you set are stored (a small list), so a Props costs a few words, not a field per attribute.</para>
/// </summary>
public sealed partial class Props
{
    internal string? _class;
    internal StyleMap? _style;
    internal object? _key;
    internal IRef? _ref;
    internal string? _html;
    internal Entry[]? _items;
    internal int _count;
    // [dom-fixes] where class / style were first assigned among the items (Preact sets props in JSX order, so the attribute
    // order of <a href class> is href, class): the number of items set before them; -1 = never assigned
    internal short _classAt = -1, _styleAt = -1;

    internal struct Entry
    {
        public PropDef Def; public object? Value;
    }

    public Props()
    {
    }

    /// <summary>A copy of <paramref name="other"/> to extend: <c>new(baseProps) { Class = "more" }</c> (JSX
    /// <c>{...p}</c>).</summary>
    public Props(Props? other)
    {
        if (other == null)
            return;
        _class = other._class;
        _style = other._style;
        _key = other._key;
        _ref = other._ref;
        _html = other._html;
        _classAt = other._classAt;
        _styleAt = other._styleAt;
        _styleFirst = other._styleFirst;
        if (other._count > 0)
        {
            _items = new Entry[other._count + 2];
            Array.Copy(other._items!, _items, other._count);
            _count = other._count;
        }
    }

    /// <summary><c>class</c> (space-separated class names).</summary>
    public string? Class
    {
        get => _class; set
        {
            MarkClass();
            _class = value;
        }
    }

    /// <summary>Inline style: a CSS string (<c>Style = "color: red"</c>, set as cssText) or a <see cref="StyleMap"/>
    /// (<c>Style = new() { Width = 80, Color = "#fff" }</c>: numbers become px except unitless properties, like Preact).</summary>
    public StyleMap? Style
    {
        get => _style; set
        {
            MarkStyle();
            _style = value;
        }
    }

    internal bool _styleFirst;   // style was assigned before class at the same position
    private void MarkClass()
    {
        if (_classAt < 0)
            _classAt = (short)_count;
    }
    private void MarkStyle()
    {
        if (_styleAt < 0)
        {
            _styleAt = (short)_count;
            _styleFirst = _classAt != _count;
        }
    }

    /// <summary>The reconciliation key (lists: keep each item's DOM and state when the list changes).</summary>
    public object? Key
    {
        get => _key; set => _key = value;
    }

    /// <summary>A ref filled with the element after it is mounted (<c>Ref = UseRef&lt;HTMLDivElement&gt;()</c>) and set back to
    /// null when it unmounts.</summary>
    public IRef? Ref
    {
        get => _ref; set => _ref = value;
    }

    /// <summary>Preact's <c>dangerouslySetInnerHTML={{ __html }}</c>: the element's content as markup (children are ignored).</summary>
    public string? InnerHtml
    {
        get => _html; set => _html = value;
    }

    /// <summary>Any attribute or event by name: <c>["data-slot"] = id</c>, <c>["aria-hidden"] = true</c>,
    /// <c>["stroke-width"] = 1.8</c>, <c>["onfocusout"] = (Action&lt;Event&gt;)(e =&gt; …)</c>. <c>class</c>, <c>style</c>,
    /// <c>key</c>, <c>ref</c> map to their typed members.</summary>
    public object? this[string name]
    {
        get => name switch
        {
            "class" or "className" => _class,
            "style" => _style,
            "key" => _key,
            "ref" => _ref,
            _ => Get(PropDef.ByName(name)),
        };
        set
        {
            switch (name)
            {
                case "class" or "className":
                    MarkClass();
                    _class = value as string ?? (value == null || value is false ? null : PropDef.Format(value));
                    return;
                case "style":
                    MarkStyle();
                    _style = value switch
                    {
                        null => null,
                        StyleMap m => m,
                        string s => s,
                        _ => throw new ArgumentException("style must be a string or a StyleMap")
                    };
                    return;
                case "key":
                    _key = value;
                    return;
                case "ref":
                    _ref = value as IRef ?? (value == null ? null : throw new ArgumentException("ref must be a Ref<T> (UseRef / CreateRef / RefFn)"));
                    return;
                case "dangerouslySetInnerHTML" or "innerHTML":
                    _html = value as string;
                    return;
                default:
                    Set(PropDef.ByName(name), value);
                    return;
            }
        }
    }

    // ── storage ──

    internal object? Get(PropDef d)
    {
        var a = _items;
        for (int i = 0; i < _count; i++)
        if (ReferenceEquals(a![i].Def, d))
            return a[i].Value;
        return null;
    }

    internal void Set(PropDef d, object? v)
    {
        var a = _items;
        for (int i = 0; i < _count; i++)
        {
            if (!ReferenceEquals(a![i].Def, d))
                continue;
            if (v == null)
            {
                Array.Copy(a, i + 1, a, i, _count - i - 1);
                a[--_count] = default;
                if (_classAt > i)
                    _classAt--;
                if (_styleAt > i)
                    _styleAt--;
            }
            else
                a[i].Value = v;
            return;
        }
        if (v == null)
            return;
        if (a == null)
            _items = a = new Entry[4];
        else if (_count == a.Length)
        {
            Array.Resize(ref _items, a.Length * 2);
            a = _items;
        }
        a![_count].Def = d;
        a[_count].Value = v;
        _count++;
    }

    internal void Set(PropDef d, bool? v) => Set(d, v is bool b ? (b ? Boxes.True : Boxes.False) : null);
    internal void Set(PropDef d, int? v) => Set(d, v is int i ? Boxes.Int(i) : null);
}

/// <summary>Cached boxes (no allocation for common prop values).</summary>
internal static class Boxes
{
    public static readonly object True = true, False = false;
    private static readonly object[] _ints = MakeInts();
    private static object[] MakeInts()
    {
        var a = new object[1025];
        for (int i = 0; i < a.Length; i++)
            a[i] = i - 1;
        return a;
    }
    public static object Int(int i) => i >= -1 && i < 1024 ? _ints[i + 1] : i;
}
