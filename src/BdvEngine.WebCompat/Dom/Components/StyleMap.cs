namespace BdvEngine.Dom.Components;

/// <summary>
/// An inline style — JSX's <c>style={{ width: 80, marginTop: 4, '--acc': c }}</c> as
/// <c>Style = new() { Width = 80, MarginTop = 4, ["--acc"] = c }</c>.
/// <para>Rules (Preact's): a number becomes <c>px</c> unless the property is unitless (opacity, zIndex, flex, lineHeight,
/// fontWeight, order, gridRow …); a custom property (<c>--x</c>) takes the value as is; null clears the property.
/// A plain string converts implicitly and is set as <c>cssText</c>: <c>Style = $"transform: rotate({deg}deg)"</c>.</para>
/// <para>Shared styles are ordinary objects: <c>static readonly StyleMap Card = new() { Padding = 16, Background = "#fff" };</c>
/// and <c>new(Card) { Height = 560 }</c> extends one (JSX <c>{ ...card, height: 560 }</c>). Re-rendering with the same
/// StyleMap object skips the style diff entirely.</para>
/// </summary>
public sealed partial class StyleMap
{
    internal string? _cssText;
    internal Entry[]? _items;
    internal int _count;
    internal struct Entry
    {
        public StyleKey Key; public object? Value;
    }

    public StyleMap()
    {
    }

    /// <summary>A copy of <paramref name="other"/> to extend: <c>new(win) { Height = 560 }</c>.</summary>
    public StyleMap(StyleMap? other)
    {
        if (other == null)
            return;
        _cssText = other._cssText;
        if (other._count > 0)
        {
            _items = new Entry[other._count + 4];
            Array.Copy(other._items!, _items, other._count);
            _count = other._count;
        }
    }

    /// <summary>A CSS string (set as <c>cssText</c>, like Preact's string style).</summary>
    public static implicit operator StyleMap?(string? cssText) => cssText == null ? null : new StyleMap { _cssText = cssText };

    /// <summary>True when this style is a CSS string (cssText) rather than properties.</summary>
    public bool IsCssText => _cssText != null;

    /// <summary>Any property by name: a custom property (<c>["--acc"] = "#ffb066"</c>), or a CSS property in camelCase or
    /// kebab-case (<c>["gridTemplateColumns"]</c>, <c>["-webkit-line-clamp"]</c>).</summary>
    public object? this[string name] { get => Get(StyleKey.ByName(name)); set => Set(StyleKey.ByName(name), value); }

    internal object? Get(StyleKey k)
    {
        for (int i = 0; i < _count; i++)
        if (ReferenceEquals(_items![i].Key, k))
            return _items[i].Value;
        return null;
    }

    internal void Set(StyleKey k, object? v)
    {
        if (_cssText != null)
            throw new InvalidOperationException("this StyleMap is a CSS string; set properties on a new StyleMap");
        var a = _items;
        for (int i = 0; i < _count; i++)
        {
            if (!ReferenceEquals(a![i].Key, k))
                continue;
            if (v == null)
            {
                Array.Copy(a, i + 1, a, i, _count - i - 1);
                a[--_count] = default;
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
        a![_count].Key = k;
        a[_count].Value = v;
        _count++;
    }

    /// <summary>The CSS text this style produces (debugging).</summary>
    public override string ToString()
    {
        if (_cssText != null)
            return _cssText;
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < _count; i++)
            sb.Append(_items![i].Key.Css).Append(": ").Append(CssValue(_items[i].Key, _items[i].Value)).Append("; ");
        return sb.ToString().TrimEnd();
    }

    /// <summary>The string Preact's setStyle gives the DOM for a value (null = clear).</summary>
    internal static string CssValue(StyleKey k, object? v)
    {
        if (v == null)
            return "";
        if (k.Custom)
            return PropDef.Format(v);
        if (!k.NonDim && v is double or float or int or long or short or decimal)
            return PropDef.Format(v) + "px";
        return PropDef.Format(v);
    }
}
