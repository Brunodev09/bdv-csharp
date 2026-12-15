using System.Reflection;

namespace BdvEngine.Three;

/// <summary>
/// three's parameter objects (<c>new MeshStandardMaterial({ color, roughness })</c>, <c>new WebGLRenderTarget(w, h,
/// { type })</c>, <c>new WebGLRenderer({ canvas, alpha })</c>, ShaderMaterial <c>uniforms</c> / <c>defines</c>) in every
/// spelling C# and tsnet produce: anonymous objects (properties), dictionaries / ExpandoObject, tsnet object literals and
/// <c>JsObject</c> (<see cref="BdvEngine.Js.IJsObject"/>, own keys in JS order), plain classes (public properties and fields).
/// </summary>
internal static class OptionBag
{
    private static readonly Dictionary<Type, MemberInfo[]> _members = new();

    public static IEnumerable<KeyValuePair<string, object?>> Pairs(object? bag)
    {
        switch (bag)
        {
            case null:
                yield break;
            case IDictionary<string, object?> d:
                foreach (var kv in d)
                    yield return kv;
                yield break;
            case BdvEngine.Js.IJsObject jo:
                {
                    var keys = new List<string>();
                    jo.__keys(keys);
                    foreach (var k in keys)
                    {
                        jo.__tryGet(k, out var v);
                        yield return new(k, v);
                    }
                    yield break;
                }
        }
        foreach (var m in Members(bag.GetType()))
            yield return new(m.Name, m is PropertyInfo p ? p.GetValue(bag) : ((FieldInfo)m).GetValue(bag));
    }

    public static bool TryGet(object? bag, string name, out object? value)
    {
        value = null;
        switch (bag)
        {
            case null:
                return false;
            case IDictionary<string, object?> d:
                return d.TryGetValue(name, out value);
            case BdvEngine.Js.IJsObject jo:
                return jo.__tryGet(name, out value);
        }
        foreach (var m in Members(bag.GetType()))
            if (m.Name == name)
            {
                value = m is PropertyInfo p ? p.GetValue(bag) : ((FieldInfo)m).GetValue(bag);
                return true;
            }
        return false;
    }

    public static object? Get(object? bag, string name) => TryGet(bag, name, out var v) ? v : null;

    /// <summary>A uniform written as <c>{ value: x }</c> (an anonymous object or a one-key JS object).</summary>
    public static bool IsValueBox(object? v, out object? value)
    {
        value = null;
        if (v == null || v is Uniform)
            return false;
        if (v.GetType().Name.Contains("AnonymousType"))
        {
            var p = v.GetType().GetProperty("value");
            if (p != null)
            {
                value = p.GetValue(v);
                return true;
            }
            return false;
        }
        if (v is BdvEngine.Js.IJsObject jo && jo.__tryGet("value", out value))
        {
            var keys = new List<string>();
            jo.__keys(keys);
            return keys.Count == 1;
        }
        return false;
    }

    private static MemberInfo[] Members(Type t)
    {
        lock (_members)
        {
            if (_members.TryGetValue(t, out var ms))
                return ms;
            var list = new List<MemberInfo>();
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            if (p.CanRead && p.GetIndexParameters().Length == 0)
                list.Add(p);
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Instance))
                list.Add(f);
            return _members[t] = list.ToArray();
        }
    }
}
