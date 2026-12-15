using System.Runtime.CompilerServices;

namespace BdvEngine.Js;

/// <summary>
/// A prototype object (tsnet): <c>C.prototype</c>, <c>Object.prototype</c>, <c>Array.prototype</c>, what
/// <c>Object.getPrototypeOf</c> returns. Compiled classes have no prototype objects; these stand for them, one per class
/// (so <c>Object.getPrototypeOf(x) === C.prototype</c> holds), with <c>constructor</c>. Objects made by
/// <c>Object.create(proto)</c> / given one by <c>Object.setPrototypeOf</c> keep a link: reads they miss go to it.
/// </summary>
public sealed class JsProto : IJsObject
{
    /// <summary>The class (a <see cref="Type"/>, a <see cref="JsClassValue"/>) or built-in constructor it belongs to.</summary>
    public readonly object Constructor;
    private readonly string _name;
    private JsProto(object ctor, string name)
    {
        Constructor = ctor;
        _name = name;
    }

    private static readonly ConditionalWeakTable<object, JsProto> _of = new();
    /// <summary><c>C.prototype</c> of a class value (a compiled class's Type, a run-time class, a built-in constructor).</summary>
    public static JsProto Of(object ctor) => _of.GetValue(ctor, c => new JsProto(c, c switch
    {
        Type t => JsDyn.ClassName(t),
        JsClassValue cv => cv.name,
        _ => "Object",
    }));
    public static JsProto ObjectProto => Of(JsBuiltinCtor.Object);
    public static JsProto ArrayProto => Of(JsBuiltinCtor.Array);
    private static readonly object _function = new(), _string = new(), _number = new(), _boolean = new();
    public static readonly JsProto FunctionProto = new(_function, "Function"), StringProto = new(_string, "String"),
        NumberProto = new(_number, "Number"), BooleanProto = new(_boolean, "Boolean");

    public string? __className => _name == "Object" ? "[Object: null prototype]" : _name;
    public void __keys(List<string> into)
    {
    }
    public bool __tryGet(string key, out object? value)
    {
        if (key == "constructor")
        {
            value = Constructor;
            return true;
        }
        // the class's methods (unbound: called through call / apply on an instance)
        if (Constructor is Type t && t.GetMethods().FirstOrDefault(m => m.Name == key && !m.IsStatic && !m.IsSpecialName) is { } mi)
        {
            value = (Func<object?, object?[], object?>)((self, args) => JsDyn.CallMethod(self, key, args));
            return true;
        }
        value = null;
        return false;
    }
    public bool __trySet(string key, object? value) => false;
    public override string ToString() => _name + ".prototype";
}

public static class JsProtos
{
    private static readonly ConditionalWeakTable<object, StrongBox<object?>> _links = new();
    /// <summary>Set once an object has a prototype link: until then reads skip the lookup.</summary>
    public static volatile bool Used;

    /// <summary><c>Object.getPrototypeOf(o)</c>.</summary>
    public static object? GetPrototypeOf(object? o)
    {
        switch (o)
        {
            case null:
                throw new JsError.TypeError("Cannot convert undefined or null to object");
            case JsNull:
                throw new JsError.TypeError("Cannot convert undefined or null to object");
        }
        if (Used && _links.TryGetValue(o, out var box))
            return box.Value is null ? JsNull.Value : box.Value;
        switch (o)
        {
            case string:
                return JsProto.StringProto;
            case double or int or float:
                return JsProto.NumberProto;
            case bool:
                return JsProto.BooleanProto;
            case Delegate:
                return JsProto.FunctionProto;
            case Type t:
                // a class's prototype is its base class (static inheritance), else Function.prototype
                return t.BaseType is { } bt && bt != typeof(object) && typeof(IJsObject).IsAssignableFrom(bt) && !bt.Namespace!.StartsWith("BdvEngine") ? bt : JsProto.FunctionProto;
            case JsClassValue:
                return JsProto.FunctionProto;
            case IJsDuck:
                return JsProto.ObjectProto;
            case IJsNestedInstance ni:
                return JsProto.Of(ni.__jsClass);
            case IJsView v:
                return GetPrototypeOf(v.Backing);
            case JsProto jp:
                // the prototype chain of class prototypes: C.prototype → Base.prototype → … → Object.prototype → null
                if (ReferenceEquals(jp, JsProto.ObjectProto))
                    return JsNull.Value;
                return jp.Constructor is Type ct && ct.BaseType is { } cb && cb != typeof(object) && typeof(IJsObject).IsAssignableFrom(cb) && !cb.Namespace!.StartsWith("BdvEngine")
                    ? JsProto.Of(cb) : JsProto.ObjectProto;
        }
        var bc = JsBuiltinCtor.Of(o);
        return bc != null ? JsProto.Of(bc) : JsProto.Of(o.GetType());
    }

    /// <summary><c>Object.create(proto, props?)</c>.</summary>
    public static object Create(object? proto, object? props = null)
    {
        object r;
        if (proto is null)
            throw new JsError.TypeError("Object prototype may only be an Object or null: undefined");
        if (proto is JsProto p && p.Constructor is Type t && !t.IsAbstract && typeof(IJsObject).IsAssignableFrom(t))
            r = RuntimeHelpers.GetUninitializedObject(t);   // a clone without running the constructor
        else
        {
            r = new JsObject();
            if (!(proto is JsProto op && ReferenceEquals(op, JsProto.ObjectProto)))
                Link(r, proto is JsNull ? null : proto);
        }
        if (props != null && props is not JsNull)
            JsObj.DefineProperties(r, props);
        return r;
    }
    /// <summary><c>Object.setPrototypeOf(o, proto)</c>: a no-op when proto is already o's (its class's, a base class's —
    /// the `Object.setPrototypeOf(this, MyError.prototype)` idiom); otherwise reads o misses go to proto.</summary>
    public static T SetPrototypeOf<T>(T o, object? proto)
    {
        if (o is null)
            throw new JsError.TypeError("Object.setPrototypeOf called on null or undefined");
        if (proto is JsProto p && p.Constructor is Type t && t.IsInstanceOfType(o))
        {
            if (Used)
                _links.Remove(o);
            return o;
        }
        if (proto is JsProto p2 && ReferenceEquals(p2, GetPrototypeOf(o)))
            return o;
        Link(o, proto is JsNull ? null : proto);
        return o;
    }
    private static void Link(object o, object? proto)
    {
        _links.AddOrUpdate(o, new StrongBox<object?>(proto));
        Used = true;
    }

    /// <summary>A property an object inherits through its prototype link (Object.create / setPrototypeOf).</summary>
    public static bool TryInherited(object o, string key, out object? value)
    {
        value = null;
        if (!_links.TryGetValue(o, out var box) || box.Value is null)
            return false;
        var proto = box.Value;
        if (proto is IJsObject j && j.__tryGet(key, out value))
            return true;
        if (proto is not IJsObject)
        {
            value = JsDyn.Get(proto, key);
            return value != null;
        }
        if (JsExpando.TryGet(proto, key, out value))
            return true;
        return TryInherited(proto, key, out value);
    }
    /// <summary>An object made by <c>Object.create(null)</c> (no prototype at all).</summary>
    public static bool HasNullProto(object o) => Used && _links.TryGetValue(o, out var box) && box.Value is null;
    /// <summary>Does an object have a prototype link (whose keys `in` sees)?</summary>
    public static bool HasInherited(object o, string key) => Used && TryInherited(o, key, out _);
}
