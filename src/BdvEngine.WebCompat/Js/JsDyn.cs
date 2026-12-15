using System.Reflection;

namespace BdvEngine.Js;

/// <summary>Marks a compiled TS rest parameter (a <c>JsArray&lt;T&gt;</c>): dynamic calls pack the remaining arguments
/// into it.</summary>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class JsRestAttribute : Attribute
{
}

/// <summary>
/// The dynamic fallback: JS operations on values whose static type tsnet could not map (TS <c>any</c> /
/// <c>unknown</c>, unions of unrelated primitives). Values are boxed C# objects: <c>double</c>, <c>string</c>,
/// <c>bool</c>, null (null and undefined), delegates, and objects implementing <see cref="IJsObject"/>.
/// Every use is listed in the compile report — it is the slow path.
/// </summary>
public static class JsDyn
{
    /// <summary><c>fn.toString()</c>: no source text in compiled code — a canonical string per function (its method and
    /// target), equal for the same function; an unset engine hook (null, three's empty default) is <c>"function () {}"</c>.</summary>
    public static string FnToString(object? f) => f is Delegate d
        ? $"function {d.Method.Name}() {{ [tsnet {d.Method.DeclaringType?.FullName}.{d.Method.Name}#{d.Method.MetadataToken:x}{(d.Target != null ? "@" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(d.Target).ToString("x") : "")}] }}"
        : "function () {}";

    /// <summary><c>x.constructor</c>: the runtime class of a value (a <see cref="System.Type"/>, for <see cref="Construct"/>).</summary>
    public static object? ConstructorOf(object? o) => o is null or JsNull ? null : o is JsProto jp ? jp.Constructor : o is IJsNestedInstance ni ? ni.__jsClass : o is IJsDuck dk ? ConstructorOf(dk.__o)
        : o is IJsView v ? ConstructorOf(v.Backing) : JsBuiltinCtor.Of(o) is { } bc ? bc : o.GetType();

    /// <summary><c>new (ctor as any)(…args)</c> / <c>new C(…)</c> where the class is a run-time value (a class used as a
    /// value is its <see cref="System.Type"/>; <see cref="ConstructorOf"/>): the public constructor whose parameters accept the
    /// arguments (numbers convert to int / float parameters, missing ones take their defaults, extra ones are ignored).</summary>
    public static object Construct(object? ctor, params object?[] args)
    {
        if (ctor is JsClassValue cv)
            return cv.Construct(args);
        if (ctor is not System.Type t)
            throw new JsError.TypeError((ctor == null ? "undefined" : ctor.GetType().Name) + " is not a constructor");
        if (t.IsAbstract)
            throw new JsError.TypeError($"Cannot construct an abstract class {ClassName(t)}");
        // a typed-array constructor value (`new C(n)` with C = Float32Array): JS's typed-array constructor forms
        if (typeof(BdvEngine.Three.TypedArray).IsAssignableFrom(t))
            return typeof(JsTyped).GetMethod(nameof(JsTyped.New))!.MakeGenericMethod(t).Invoke(null, new object?[] { args.Length > 0 ? args[0] : null, args.Length > 1 ? args[1] : null, args.Length > 2 ? args[2] : null })!;
        // exact arity first, then constructors with optional / [JsRest] parameters, then ones that ignore extra arguments
        foreach (var pass in new[] { 0, 1, 2 })
            foreach (var c in t.GetConstructors())
            {
                var ps = c.GetParameters();
                bool rest = ps.Length > 0 && ps[^1].GetCustomAttributes(typeof(JsRestAttribute), false).Length > 0;
                if (pass == 0 && ps.Length != args.Length)
                    continue;
                if (pass == 1 && !(ps.Length > args.Length || rest))
                    continue;
                if (pass == 2 && ps.Length >= args.Length)
                    continue;
                var conv = new object?[ps.Length];
                bool ok = true;
                for (int i = 0; i < ps.Length && ok; i++)
                {
                    var pt = ps[i].ParameterType;
                    if (rest && i == ps.Length - 1 && pass == 1)
                    {
                        var arr = (IJsArray)Activator.CreateInstance(pt)!;
                        var el = pt.IsGenericType ? pt.GetGenericArguments()[0] : typeof(object);
                        for (int k = i; k < args.Length; k++)
                            arr.AddBoxed(CoerceTo(el, args[k] is JsNull ? null : args[k]));
                        conv[i] = arr;
                        continue;
                    }
                    if (i >= args.Length)
                    {
                        if (ps[i].HasDefaultValue)
                            conv[i] = ps[i].DefaultValue;
                        else if (!pt.IsValueType || Nullable.GetUnderlyingType(pt) != null)
                            conv[i] = null;
                        else
                            ok = false;
                        continue;
                    }
                    var a = args[i] is JsNull ? null : args[i];
                    if (a == null)
                    {
                        ok = !pt.IsValueType || Nullable.GetUnderlyingType(pt) != null;
                        conv[i] = null;
                    }
                    else if (pt.IsInstanceOfType(a))
                        conv[i] = a;
                    else if (a is double d && pt == typeof(int))
                        conv[i] = (int)d;
                    else if (a is double d2 && pt == typeof(float))
                        conv[i] = (float)d2;
                    else if (a is double d3 && pt == typeof(long))
                        conv[i] = (long)d3;
                    else
                    {
                        try
                        {
                            conv[i] = CoerceTo(pt, a);
                        }
                        catch (JsError) { ok = false; }
                    }
                }
                if (ok)
                {
                    try
                    {
                        return c.Invoke(conv);
                    }
                    catch (System.Reflection.TargetInvocationException e) when (e.InnerException != null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw(); throw; }
                }
            }
        throw new JsError.TypeError($"tsnet: no constructor of {ClassName(t)} takes these {args.Length} argument(s)");
    }

    /// <summary><c>x instanceof C</c> where C is a class value (a <see cref="System.Type"/>).</summary>
    public static bool InstanceOf(object? o, object? ctor)
    {
        if (ctor is JsClassValue cv)
            return cv.IsInstance(o);
        if (ctor is not System.Type t)
            throw new JsError.TypeError("Right-hand side of 'instanceof' is not callable");
        return o is not null and not JsNull and not IJsDuck && t.IsInstanceOfType(o);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, string> _classNames = new();
    /// <summary><c>C.name</c> of a class value: a compiled TS class's own name (its <c>__className</c>), else the C# name.</summary>
    public static string ClassName(Type t) => _classNames.GetOrAdd(t, static tt =>
    {
        if (typeof(IJsObject).IsAssignableFrom(tt) && !tt.IsAbstract && !tt.IsGenericTypeDefinition)
        {
            try
            {
                if (((IJsObject)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(tt)).__className is { } n)
                    return n;
            }
            catch { }
        }
        var name = tt.Name;
        int tick = name.IndexOf('`');
        if (tick >= 0)
            name = name[..tick];
        return System.Text.RegularExpressions.Regex.Replace(name, @"_\d+$", "");
    });

    private static bool CallStatic(Type t, string name, object?[] args, out object? result)
    {
        result = null;
        const BindingFlags F = BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy;
        foreach (var m in t.GetMethods(F).Where(m => m.Name == name && !m.IsGenericMethodDefinition).OrderBy(m => Math.Abs(m.GetParameters().Length - args.Length)))
        {
            var ps = m.GetParameters();
            // a static method with a hidden `this` class parameter (static this polymorphism): the class it is called on
            bool hidden = ps.Length > 0 && ps[0].IsDefined(typeof(JsThisClassAttribute), false);
            if (hidden)
                args = [t, .. args];
            var conv = new object?[ps.Length];
            bool ok = true;
            for (int i = 0; i < ps.Length && ok; i++)
            {
                if (hidden && i == 0)
                {
                    conv[0] = t;
                    continue;
                }
                if (i >= args.Length)
                {
                    if (ps[i].HasDefaultValue)
                        conv[i] = ps[i].DefaultValue;
                    else if (!ps[i].ParameterType.IsValueType || Nullable.GetUnderlyingType(ps[i].ParameterType) != null)
                        conv[i] = null;
                    else
                        ok = false;
                    continue;
                }
                try
                {
                    conv[i] = CoerceTo(ps[i].ParameterType, args[i] is JsNull ? null : args[i]);
                }
                catch (JsError) { ok = false; }
            }
            if (!ok)
                continue;
            try
            {
                result = Box(m.Invoke(null, conv));
            }
            catch (TargetInvocationException e) when (e.InnerException != null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw(); }
            return true;
        }
        return false;
    }

    /// <summary>A static member read through a class value (<c>C.name</c>, <c>C.count</c>), else not found.</summary>
    private static bool TryGetStatic(Type t, string key, out object? v)
    {
        v = null;
        if (key == "name")
        {
            v = ClassName(t);
            return true;
        }
        const BindingFlags F = BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy;
        if (t.GetField(key, F) is { } f)
        {
            // a static a subclass owns (assigned through it) before the one it inherits
            for (var c = t; c != null && c != f.DeclaringType; c = c.BaseType)
            if (JsStatics.TryGetOwn(c, key, out v))
                return true;
            v = Box(f.GetValue(null));
            return true;
        }
        if (t.GetProperty(key, F) is { } p && p.GetIndexParameters().Length == 0)
        {
            v = Box(p.GetValue(null));
            return true;
        }
        return false;
    }

    // ── conversions into static types ───────────────────────────────────────────────────────────

    /// <summary>An engine list (<c>List&lt;object&gt;</c> from a web API: <c>document.fonts.load()</c>'s faces) seen as a JS
    /// array type <paramref name="t"/> (<c>JsArray&lt;X&gt;</c>), else null. Not generic, so <see cref="Coerce{T}"/> stays small.</summary>
    private static object? ListAsJsArray(Type t, System.Collections.IEnumerable list)
    {
        if (list is IJsArray || !t.IsGenericType || t.GetGenericTypeDefinition() != typeof(JsArray<>))
            return null;
        var arr = (IJsArray)Activator.CreateInstance(t)!;
        foreach (var x in list)
            arr.AddBoxed(x);
        return arr;
    }
    /// <summary>A value seen as object type <typeparamref name="T"/> WITHOUT copying it — a type assertion or implicit
    /// conversion of an object that lives on elsewhere (`b.data as FData` of a record kept in the game state, an `any` bag
    /// asserted to a shape, `return d as T`): a dynamic object (a JS object / record of any values) is viewed live, its reads
    /// and writes going to the object itself, as JS's `x as T` is x. Anything else converts like <see cref="Coerce{T}"/>
    /// (which may copy a dynamic object into T's class: the compiler uses it for fresh objects — a JSON.parse result).</summary>
    public static T View<T>(object? v)
    {
        if (v is T t0)
            return t0;
        if (v is JsRecord<object?> r && JsMaterialize.TryView(typeof(T), r) is T tv)
            return tv;
        return Coerce<T>(v);
    }
    /// <summary>A dynamic value as static type <typeparamref name="T"/> (a TS type assertion / implicit any → T).</summary>
    public static T Coerce<T>(object? v)
    {
        if (v is T t0)
            return t0;   // already one (the common case of an assertion that holds): no conversion below changes it
        if (typeof(T) == typeof(double))
            return (T)(object)ToNumber(v);   // JS ToNumber: null → 0, undefined → NaN
        if (typeof(T) == typeof(object))
            return (T)v!;                     // dynamic → dynamic: keep JS null (JsNull)
        if (v is JsNull)
            v = null;
        if (v is T t)
            return t;
        // a structural view of an object asserted back to the object's own type (`(view as unknown as Hero)`): the object
        if (v is IJsView view && view.Backing is T bt0)
            return bt0;
        if (typeof(T) == typeof(double?))
            return v == null ? default! : (T)(object)(double?)ToNumber(v);
        if (typeof(T) == typeof(string))
            return v == null ? default! : (T)(object)Js.ToStr(v);
        if (typeof(T) == typeof(bool))
            return (T)(object)Js.Truthy(v);
        if (typeof(T) == typeof(int) && v is double di)
            return (T)(object)(int)di;   // a JS number for an engine int
        // a JS value for another engine number type (a graceful conversion gap: `param.value = '0.5'`): JS ToNumber
        if (typeof(T) == typeof(float) && v is not float)
            return (T)(object)(float)Js.ToNumber(v);
        if (typeof(T) == typeof(long) && v is not long)
            return (T)(object)(long)Js.ToNumber(v);
        if (typeof(T) == typeof(uint) && v is not uint)
            return (T)(object)(uint)Js.ToNumber(v);
        if (typeof(T) == typeof(int) && v is not int and not null)
            return (T)(object)(int)Js.ToNumber(v);
        if (typeof(T) == typeof(bool?))
            return v == null ? default! : (T)(object)(bool?)Js.Truthy(v);
        if (v == null)
            return default!;
        if (typeof(T) == typeof(object))
            return (T)v;
        if (v is Delegate dv && typeof(Delegate).IsAssignableFrom(typeof(T)))
            return (T)(object)AdaptDelegate(typeof(T), dv);
        // the global object (window) seen as a record: its own JS properties, live
        if (v is BdvEngine.Dom.Window && typeof(T).IsAssignableFrom(typeof(JsObject)))
            return (T)(object)JsGlobal.Props;
        // an object literal used as a class type: its `this`, seen as the class, is the class's duck over it
        if (v is IJsObject && JsDucks.Of(v) is T dk)
            return dk;
        if (v is IJsPromise ip && PromiseCast<T>.F != null)
            return PromiseCast<T>.F(ip);
        // a thenable seen as a promise (`thenable as unknown as PromiseLike<T>`, a then-callback returning one): adopted
        if (v is IJsObject && PromiseCast<T>.FromThenable != null && JsPromise<object?>.ThenOf(v) != null)
            return PromiseCast<T>.FromThenable(v);
        if (v is System.Collections.IEnumerable en && IterCast<T>.F != null)
            return IterCast<T>.F(en);
        if (v is System.Collections.IList list && ListAsJsArray(typeof(T), list) is { } la)
            return (T)la;
        // a typed array where an engine list of numbers is taken (`m.fromArray(f32 as any)`): its values
        if (v is BdvEngine.Three.TypedArray tav)
        {
            if (typeof(T).IsAssignableFrom(typeof(double[])))
                return (T)(object)tav.ToDoubleArray();
            if (typeof(T).IsAssignableFrom(typeof(float[])))
            {
                var fa = new float[tav.length];
                for (int j = 0; j < fa.Length; j++)
                    fa[j] = (float)tav[j];
                return (T)(object)fa;
            }
            if (typeof(T).IsAssignableFrom(typeof(JsArray<double>)))
                return (T)(object)JsTyped.ToArray(tav);
            // a typed array asserted to another typed-array type (`v.id as unknown as Float32Array`, an Int32Array read as
            // numbers): a copy with its values — reads see what JS reads; writes stay in the copy
            if (typeof(BdvEngine.Three.TypedArray).IsAssignableFrom(typeof(T)) && !typeof(T).IsAbstract)
                return (T)typeof(JsTyped).GetMethod(nameof(JsTyped.New))!.MakeGenericMethod(typeof(T)).Invoke(null, new object?[] { tav, null, null })!;
        }
        // an engine string-keyed dictionary seen as a JS record (`UniformsUtils.merge([…]) as any` in a uniforms option): a copy
        if (v is not IJsObject && typeof(T).IsGenericType && typeof(T).GetGenericTypeDefinition() == typeof(JsRecord<>) && StringPairs(v) is { } pairs)
        {
            var vt = typeof(T).GetGenericArguments()[0];
            var rec = Activator.CreateInstance(typeof(T))!;
            var setm = typeof(T).GetMethod("set", new[] { typeof(string), vt })!;
            foreach (var (sk, sv) in pairs)
                setm.Invoke(rec, new[] { sk, CoerceTo(vt, sv) });
            return (T)rec;
        }
        // a JS array where an engine List<U> is taken (`geometry.morphAttributes.position = [a, b]` through a dynamic path)
        if (v is IJsArray jl && typeof(T).IsGenericType && typeof(T).GetGenericTypeDefinition() == typeof(List<>))
        {
            var lt = typeof(T).GetGenericArguments()[0];
            var l = (System.Collections.IList)Activator.CreateInstance(typeof(T))!;
            for (int j = 0; j < jl.Count; j++)
                l.Add(CoerceTo(lt, jl.GetBoxed(j)));
            return (T)l;
        }
        // a JS array of another element type (`string[]` seen as `any[]`: JS has one Array type): a converted copy
        if (v is IJsArray ja && typeof(T).IsGenericType && typeof(T).GetGenericTypeDefinition() == typeof(JsArray<>))
        {
            // (an array that was itself such a copy of the wanted type, made where elements did not convert: the original —
            // a value stored through a mistyped container, `geos.set(id, parts as any)`, comes back as itself, like JS)
            if (_looseCopies.TryGetValue(ja, out var orig) && orig is T ot)
                return ot;
            var ca = (IJsArray)Activator.CreateInstance(typeof(T))!;
            var et = typeof(T).GetGenericArguments()[0];
            bool loose = false;
            for (int j = 0; j < ja.Count; j++)
            {
                var x = ja.GetBoxed(j);
                object? cx;
                try
                {
                    cx = CoerceTo(et, x);
                }
                catch (JsError) { cx = null; loose = true; }
                // (a value that is not one of the wanted element type — an object stored as `number[]` — keeps the
                // original reachable: converting this copy back returns it)
                if (!loose && x is not null and not JsNull && !(Nullable.GetUnderlyingType(et) ?? et).IsInstanceOfType(x) && !(x is double or int && (et == typeof(double) || et == typeof(double?) || et == typeof(int))))
                    loose = true;
                ca.AddBoxed(cx);
            }
            if (loose)
                _looseCopies.AddOrUpdate(ca, ja);
            // (an `any[]` seen as a typed array: the copy's pushes / reorderings reach the original — JS has one array)
            else if (ja.ElementType == typeof(object) && ca is IJsArrayMirror mi)
                mi.Mirror = ja;
            return (T)ca;
        }
        // a Map / Set of one instantiation seen as another (`v instanceof Map` on an unknown narrows to Map<any, any>; a
        // `new Map(entries)` revived into a typed field): JS has one Map type — a converted copy (keys / values coerced)
        if (CollCast<T>.F != null && CollCast<T>.F(v) is { } cc)
            return (T)cc;
        // a DOM collection (`el.children as any as HTMLElement[]`, a NodeList): an array of its items
        if (v is System.Collections.IEnumerable dl && v is not string && v is not IJsObject && (v is BdvEngine.Dom.HTMLCollection || v is BdvEngine.Dom.NodeList || v.GetType().Namespace == "BdvEngine.Dom") && ListAsJsArray(typeof(T), dl) is { } dla)
            return (T)dla;
        var m = JsMaterialize.TryMaterialize(typeof(T), v);
        if (m is T mt)
            return mt;
        // an engine bag (userData) seen as a TS shape: a view over it
        if (v is IDictionary<string, object?> bag && v is not IJsObject && JsMaterialize.TryMaterialize(typeof(T), new JsDictObject(bag)) is T bt)
            return bt;
        // an engine type with an implicit conversion from the value's type (a CSS colour string → CanvasStyle)
        if (ImplicitOp(typeof(T), v.GetType()) is { } op)
            return (T)op.Invoke(null, new[] { v })!;
        // a number / boolean where a web API takes a string union (`ctx.strokeStyle = 0xff0000`): WebIDL converts it to a
        // string (here an invalid colour, which the setter ignores, like Chrome)
        if ((v is double || v is bool) && ImplicitOp(typeof(T), typeof(string)) is { } sop)
            return (T)sop.Invoke(null, new object[] { Js.ToStr(v) })!;
        // a dynamic `{ value: x }` object given to three as a uniform (`(mat.uniforms as any).uFoo = { value: 1 }`): an
        // engine Uniform holding its value, the same one each time the object is passed (JsUniformOf)
        if (typeof(T) == typeof(BdvEngine.Three.Uniform) && v is IJsObject uo && uo.__tryGet("value", out var uv))
            return (T)(object)JsUniformOf.Get(uo, uv);
        // any other engine object seen as a TS interface (`texture.image as { data?: … }`): a view reading its members by name
        if (typeof(T).IsInterface && v is not IJsObject && v is not string && !v.GetType().IsPrimitive
            && JsMaterialize.TryMaterialize(typeof(T), new JsReflectObject(v)) is T rt)
            return rt;
        throw new JsError.TypeError($"tsnet: a {Describe(v)} value is not a {Pretty(typeof(T))} (dynamic cast)");
    }
    public static double ToNumber(object? v) => v is double d ? d : Js.ToNumber(v);
    /// <summary>The entries of an engine string-keyed dictionary (an IDictionary, or any IEnumerable of KeyValuePair&lt;string, X&gt;
    /// — three's Uniforms), or null.</summary>
    private static List<(string, object?)>? StringPairs(object v)
    {
        if (v is string || v is IJsArray)
            return null;
        if (v is System.Collections.IDictionary d)
        {
            var l = new List<(string, object?)>();
            foreach (System.Collections.DictionaryEntry de in d)
            if (de.Key is string k)
                l.Add((k, de.Value));
            return l;
        }
        var it = v.GetType().GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>)
            && i.GetGenericArguments()[0] is { IsGenericType: true } kv && kv.GetGenericTypeDefinition() == typeof(KeyValuePair<,>) && kv.GetGenericArguments()[0] == typeof(string));
        if (it == null)
            return null;
        var kvt = it.GetGenericArguments()[0];
        var kp = kvt.GetProperty("Key")!;
        var vp = kvt.GetProperty("Value")!;
        var r = new List<(string, object?)>();
        foreach (var e in (System.Collections.IEnumerable)v)
            r.Add(((string)kp.GetValue(e)!, vp.GetValue(e)));
        return r;
    }
    /// <summary>Copies of JS arrays converted to an element type their elements are not (see <see cref="Coerce{T}"/>) → the
    /// original array, which a later conversion back returns.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> _looseCopies = new();
    private static readonly Dictionary<(Type, Type), MethodInfo?> _implicit = new();
    private static MethodInfo? ImplicitOp(Type to, Type from)
    {
        lock (_implicit)
        {
            if (_implicit.TryGetValue((to, from), out var m))
                return m;
            m = to.GetMethods(BindingFlags.Public | BindingFlags.Static).Concat(from.GetMethods(BindingFlags.Public | BindingFlags.Static))
                .FirstOrDefault(x => x.Name == "op_Implicit" && x.ReturnType == to && x.GetParameters()[0].ParameterType.IsAssignableFrom(from));
            return _implicit[(to, from)] = m;
        }
    }
    /// <summary><c>x instanceof Object</c>: an object (not a primitive, not null/undefined).</summary>
    public static bool IsObjectValue(object? o) => o is not (null or string or double or bool or int or JsNull);

    /// <summary><see cref="Coerce{T}"/> to a <c>JsMap&lt;K, V&gt;</c> / <c>JsSet&lt;T&gt;</c> from another instantiation of the
    /// same collection (null when <typeparamref name="T"/> is neither or the value is not one): a new collection with the
    /// entries coerced, in order. One converter per (source, target) type, made once.</summary>
    private static class CollCast<T>
    {
        public static readonly Func<object, object?>? F = Make();
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Func<object, object>> _by = new();
        private static Func<object, object?>? Make()
        {
            if (!typeof(T).IsGenericType)
                return null;
            var g = typeof(T).GetGenericTypeDefinition();
            if (g != typeof(BdvEngine.Three.JsMap<,>) && g != typeof(BdvEngine.Three.JsSet<>))
                return null;
            return v => v.GetType() is { IsGenericType: true } st && st.GetGenericTypeDefinition() == g ? _by.GetOrAdd(st, Conv)(v) : null;
        }
        private static Func<object, object> Conv(Type st)
        {
            var name = typeof(T).GetGenericTypeDefinition() == typeof(BdvEngine.Three.JsMap<,>) ? nameof(MapAs) : nameof(SetAs);
            var m = typeof(JsDyn).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod([.. st.GetGenericArguments(), .. typeof(T).GetGenericArguments()]);
            return m.CreateDelegate<Func<object, object>>();
        }
    }
    private static object MapAs<K1, V1, K2, V2>(object src) where K1 : notnull where K2 : notnull
    {
        var r = new BdvEngine.Three.JsMap<K2, V2>();
        foreach (var kv in ((BdvEngine.Three.JsMap<K1, V1>)src).Live())
            r.set(Coerce<K2>(kv.Key), Coerce<V2>(kv.Value));
        return r;
    }
    private static object SetAs<T1, T2>(object src) where T1 : notnull where T2 : notnull
    {
        var r = new BdvEngine.Three.JsSet<T2>();
        foreach (var x in ((BdvEngine.Three.JsSet<T1>)src).Live())
            r.add(Coerce<T2>(x));
        return r;
    }

    /// <summary>An iterator seen with another element type (generic generators return JsIterator&lt;object&gt;-ish
    /// element types for tuples of type parameters): a live view converting each element.</summary>
    private static class IterCast<T>
    {
        public static readonly Func<System.Collections.IEnumerable, T>? F = Make();
        private static Func<System.Collections.IEnumerable, T>? Make()
        {
            if (!typeof(T).IsGenericType || typeof(T).GetGenericTypeDefinition() != typeof(JsIterator<>))
                return null;
            var m = typeof(JsDyn).GetMethod(nameof(IterView), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.MakeGenericMethod(typeof(T).GetGenericArguments()[0]);
            return e => (T)m.Invoke(null, new object[] { e })!;
        }
    }
    private static JsIterator<U> IterView<U>(System.Collections.IEnumerable e) => new(IterViewSeq<U>(e));
    private static IEnumerable<U> IterViewSeq<U>(System.Collections.IEnumerable e)
    {
        foreach (var x in e)
            yield return Coerce<U>(x);
    }

    private static class PromiseCast<T>
    {
        public static readonly Func<IJsPromise, T>? F = Make();
        private static Func<IJsPromise, T>? Make()
        {
            if (!typeof(T).IsGenericType || typeof(T).GetGenericTypeDefinition() != typeof(JsPromise<>))
                return null;
            var m = typeof(IJsPromise).GetMethod(nameof(IJsPromise.As))!.MakeGenericMethod(typeof(T).GetGenericArguments()[0]);
            return p => (T)m.Invoke(p, null)!;
        }
        public static readonly Func<object, T>? FromThenable = MakeFrom();
        private static Func<object, T>? MakeFrom()
        {
            if (!typeof(T).IsGenericType || typeof(T).GetGenericTypeDefinition() != typeof(JsPromise<>))
                return null;
            var m = typeof(T).GetMethod("FromAny", BindingFlags.Public | BindingFlags.Static)!;
            return v => (T)m.Invoke(null, new[] { v })!;
        }
    }

    private static readonly Dictionary<Type, Func<Delegate, Delegate>> _adapters = new();
    /// <summary>A JS function value seen through another function type (JS calls ignore extra arguments and
    /// read missing ones as undefined): a delegate of type <paramref name="t"/> calling <paramref name="d"/> dynamically.</summary>
    public static Delegate AdaptDelegate(Type t, Delegate d)
    {
        Func<Delegate, Delegate>? f;
        lock (_adapters)
            _adapters.TryGetValue(t, out f);
        if (f == null)
        {
            var invoke = t.GetMethod("Invoke")!;
            var dp = System.Linq.Expressions.Expression.Parameter(typeof(Delegate), "d");
            var ps = invoke.GetParameters().Select(p => System.Linq.Expressions.Expression.Parameter(p.ParameterType, p.Name)).ToArray();
            var args = System.Linq.Expressions.Expression.NewArrayInit(typeof(object), ps.Select(p => System.Linq.Expressions.Expression.Convert(p, typeof(object))));
            System.Linq.Expressions.Expression body = System.Linq.Expressions.Expression.Call(typeof(JsDyn).GetMethod(nameof(CallAdapted), BindingFlags.NonPublic | BindingFlags.Static)!, dp, args);
            if (invoke.ReturnType != typeof(void))
                body = System.Linq.Expressions.Expression.Call(typeof(JsDyn).GetMethod(nameof(Coerce))!.MakeGenericMethod(invoke.ReturnType), body);
            var inner = System.Linq.Expressions.Expression.Lambda(t, body, ps);
            f = System.Linq.Expressions.Expression.Lambda<Func<Delegate, Delegate>>(inner, dp).Compile();
            lock (_adapters)
                _adapters[t] = f;
        }
        return f(d);
    }
    /// <summary>Read <c>o[key]</c> as <typeparamref name="T"/>; when the stored value has another runtime shape (an
    /// untyped <c>[]</c> / <c>{}</c> created in dynamic code) it is converted once and written back, so every later
    /// access sees the same typed instance.</summary>
    public static T GetAs<T>(object? o, string key)
    {
        var v = Get(o, key);
        if (v is T t)
            return t;
        if (v is null || v is JsNull)
            return default!;
        var c = Coerce<T>(v);
        // a plain dynamic object / array is replaced by its typed form once; typed objects are viewed (no write-back)
        if ((v is JsObject || v is IJsArray) && c is not IJsView && o is IJsObject j)
            j.__trySet(key, c);   // a view shares v's state: keep v
        return c;
    }
    public static string Describe(object? v) => v == null ? "undefined" : v is IJsObject j && j.__className is { } cn ? cn : Pretty(v.GetType());
    public static string Pretty(Type t)
    {
        if (!t.IsGenericType)
            return t.Name;
        var n = t.Name;
        int q = n.IndexOf('`');
        if (q > 0)
            n = n[..q];
        return n + "<" + string.Join(", ", t.GetGenericArguments().Select(Pretty)) + ">";
    }

    // ── property access ─────────────────────────────────────────────────────────────────────────

    /// <summary><c>o.key</c> / <c>o[key]</c> on a dynamic value.</summary>
    /// <summary><c>o.key</c> on a dynamic value with a per-site inline cache for record bags (see <see cref="JsRecord{V}.GetIC"/>).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static object? GetIC(object? o, string key, ref int slot) => o is JsRecord<object?> rec
        ? (rec.GetIC(key, ref slot) is { } v ? v : JsProtos.Used && !rec.has(key) && JsProtos.TryInherited(rec, key, out var iv) ? iv : null)
        : Get(o, key);
    public static object? Get(object? o, string key)
    {
        // the common dynamic receiver (a `Record<string, any>` bag / an any-typed literal): no interface dispatch
        if (o is JsRecord<object?> rec)
            return rec.__tryGet(key, out var rv) ? rv : JsProtos.Used && JsProtos.TryInherited(o, key, out var pv) ? pv : null;
        switch (o)
        {
            case null:
                throw new JsError.TypeError($"Cannot read properties of undefined (reading '{key}')");
            case JsNull:
                throw new JsError.TypeError($"Cannot read properties of null (reading '{key}')");
            case IJsPromise ip when PromiseFn(ip, key) is { } pf:
                return pf;
            case Type ct when TryGetStatic(ct, key, out var sv):
                return sv;
            // (a property JS code added to a class instance lives beside it: JsExpando)
            case IJsObject j:
                return j.__tryGet(key, out var v) ? v : JsExpando.TryGet(o, key, out var xv) ? xv : JsProtos.Used && JsProtos.TryInherited(o, key, out var iv) ? iv
                // (a TS class extending an engine class: the members it inherits from the engine — `mat.uniforms`)
                : EngineDerived(o.GetType()) && HasReflectMember(o.GetType(), key) ? ReflectGet(o, key) : null;
            case IJsNumArray na when key == "length":
                return na.length;
            case System.Collections.IList il0 when key == "length" && o is not IJsObject:
                return (double)il0.Count;
            case System.Collections.IList il1 when o is not IJsObject && JsRecordKeys.TryArrayIndex(key, out var li):
                return Get(o, (double)li);
            case BdvEngine.Three.TypedArray ta:
                switch (key)
                {
                    case "buffer":
                        return BdvEngine.Three.TypedArray.BufferOf(ta);
                    case "byteOffset":
                        return BdvEngine.Three.TypedArray.ByteOffsetOf(ta);
                    case "byteLength":
                        return (double)ta.length * ta.BYTES_PER_ELEMENT;
                    case "BYTES_PER_ELEMENT":
                        return (double)ta.BYTES_PER_ELEMENT;
                }
                if (JsRecordKeys.TryArrayIndex(key, out var ti))
                    return Get(o, (double)ti);
                break;
            case string s:
                if (key == "length")
                    return (double)s.Length;
                if (JsRecordKeys.TryArrayIndex(key, out var i))
                    return i < s.Length ? s[i].ToString() : null;
                return null;
            case Delegate d when key == "length":
                return (double)d.Method.GetParameters().Length;
            case Delegate when key == "name":
                return "";
        }
        return ReflectGet(o, key);
    }
    /// <summary>A promise's <c>then</c> / <c>catch</c> / <c>finally</c> as JS function values (a promise held in an <c>any</c>:
    /// <c>typeof p.then === 'function'</c>, <c>p.then(cb)</c>), with JS semantics on boxed values.</summary>
    internal static Delegate? PromiseFn(IJsPromise p, string key) => key switch
    {
        "then" => (Func<object?, object?, object?>)((f, r) => DynThen(p, f, r)),
        "catch" => (Func<object?, object?>)(r => DynThen(p, null, r)),
        "finally" => (Func<object?, object?>)(f => DynFinally(p, f)),
        _ => null,
    };
    private static JsPromise<object?> DynThen(IJsPromise p, object? onFulfilled, object? onRejected)
    {
        var r = new JsPromise<object?>();
        p.ThenUntyped(v => DynReact(r, onFulfilled, v, false), e => DynReact(r, onRejected, e, true));
        return r;
    }
    private static void DynReact(JsPromise<object?> r, object? cb, object? v, bool rejected)
    {
        if (cb is not Delegate d)
        {
            if (rejected)
                r.Reject(v);
            else
                r.ResolveAny(v);
            return;
        }
        object? x;
        try
        {
            x = Call(d, v);
        }
        catch (Exception e) { r.Reject(JsError.ToJsValue(e)); return; }
        r.ResolveAny(x);
    }
    private static JsPromise<object?> DynFinally(IJsPromise p, object? onFinally)
    {
        if (onFinally is not Delegate d)
            return DynThen(p, null, null);
        // thenFinally / catchFinally: run the callback, wait for what it returns (PromiseResolve), then pass the outcome on
        IJsPromise After(object? x)
        {
            if (x is IJsPromise xp)
                return xp;
            var q = new JsPromise<object?>();
            q.ResolveAny(x);
            return q;
        }
        return DynThen(p,
            (Func<object?, object?>)(v => DynThen(After(Call(d)), (Func<object?, object?>)(_ => v), null)),
            (Func<object?, object?>)(e => DynThen(After(Call(d)), (Func<object?, object?>)(_ => throw JsError.FromThrown(e)), null)));
    }
    public static object? Get(object? o, double index)
    {
        if (o is IJsArray a)
        {
            int i = (int)index;
            return i == index && i >= 0 && i < a.Count ? a.GetBoxed(i) : null;
        }
        if (o is string s)
        {
            int i = (int)index;
            return i == index && i >= 0 && i < s.Length ? s[i].ToString() : null;
        }
        if (o is IJsNumArray na)
        {
            double v = na[index];
            return double.IsNaN(v) && !(index >= 0 && index < na.length) ? null : v;
        }
        // an engine list / .NET array an engine method returned (`for (const [i, j, k] of triangulateShape(…))`: int[] faces)
        if (o is System.Collections.IList il and not IJsObject)
        {
            int i = (int)index;
            return i == index && i >= 0 && i < il.Count ? Box(il[i]) : null;
        }
        return Get(o, JsNumber.ToString(index));
    }
    public static object? Get(object? o, object? key) => key is double d ? Get(o, d) : Get(o, key is JsSymbol sy ? sy.Key : Js.ToStr(key));
    /// <summary><c>o?.key</c>.</summary>
    public static object? GetOpt(object? o, string key) => o == null ? null : Get(o, key);

    public static object? Set(object? o, string key, object? value)
    {
        switch (o)
        {
            case null:
                throw new JsError.TypeError($"Cannot set properties of undefined (setting '{key}')");
            case IJsObject j:
                if (JsPropAttrs.Used)
                    JsPropAttrs.CheckWrite(o, key);
                // a class instance without that member: JS adds an own property (kept beside the object) — unless its class
                // inherits the member from an engine class
                if (!j.__trySet(key, value))
                {
                    if (EngineDerived(o.GetType()) && HasReflectMember(o.GetType(), key))
                        ReflectSet(o, key, value);
                    else
                        JsExpando.Set(o, key, value);
                }
                return value;
        }
        ReflectSet(o, key, value);
        return value;
    }
    public static object? Set(object? o, double index, object? value)
    {
        if (o is BdvEngine.Three.TypedArray ta)
        {
            ((IJsNumArray)ta)[index] = Js.ToNumber(value);
            return value;
        }
        if (o is IJsArray a)
        {
            int i = (int)index;
            if (i == index && i >= 0)
            {
                while (a.Count < i)
                    a.AddBoxed(null);
                if (i == a.Count)
                    a.AddBoxed(value);
                else
                    a.SetBoxed(i, value);
                return value;
            }
        }
        return Set(o, JsNumber.ToString(index), value);
    }
    public static object? Set(object? o, object? key, object? value) => key is double d ? Set(o, d, value) : Set(o, key is JsSymbol sy ? sy.Key : Js.ToStr(key), value);

    /// <summary>JS <c>key in o</c>.</summary>
    public static bool Has(object? o, string key)
    {
        if (o is IJsDuck dk && dk.__o is IJsObject)
            o = dk.__o;   // an object literal used as a class type: the literal's keys
        if (o is IJsView view && view.Backing is JsProxy vp)
            o = vp;   // a typed view of a proxy: its `has` trap
        if (o is JsProxy px)
            return px.Has(key);
        if (o is IJsObject j)
        {
            var keys = new List<string>();
            JsKeys.Own(j, keys);
            if (keys.Contains(key))
                return true;
            if (JsProtos.HasInherited(o, key))
                return true;   // through a prototype link (Object.create / setPrototypeOf)
            if (o is IJsAbsent ab && ab.__gone(key))
                return false;
            // not an own key: a method / accessor (prototype member) still answers `in`; an absent optional field does not
            return j.__tryGet(key, out var v) && v != null;
        }
        if (o == null)
            throw new JsError.TypeError($"Cannot use 'in' operator to search for '{key}' in undefined");
        if (o is IDictionary<string, object?> bag)
            return bag.ContainsKey(key);
        // a class value: its statics (inherited ones too, like JS's constructor prototype chain), name / length / prototype
        if (o is Type ct)
            return key is "name" or "length" or "prototype" || ct.GetMember(key, BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy).Length > 0;
        // the global object: what scripts added to it, and the web API constructors (`'AudioContext' in window`)
        if (o is BdvEngine.Dom.Window)
            return JsExpando.TryGet(o, key, out _);
        return false;
    }
    public static bool Has(object? o, object? key) => Has(o, key is double d ? JsNumber.ToString(d) : key is JsSymbol sy ? sy.Key : Js.ToStr(key));


    public static bool Delete(object? o, string key)
    {
        if (JsPropAttrs.Used && o != null)
            JsPropAttrs.Forget(o, key);
        if (o is IJsView view && view.Backing is JsProxy vp)
            o = vp;
        if (o is JsProxy px)
            return px.Delete(key);
        if (o is JsRecord<object?> r)
            return r.delete(key);
        if (o is IJsAbsent ab)
            return ab.__delete(key);   // a generated object-literal class
        if (o is IJsObject j)
        {
            // a declared member reads undefined afterwards; a property added beside a class instance is removed
            if (!j.__trySet(key, null) && JsExpando.TryGet(o, key, out _))
                JsExpando.BagOf(o).delete(key);
            return true;
        }
        if (o is IDictionary<string, object?> bag)
        {
            bag.Remove(key);
            return true;
        }
        // a property JS code added to an engine object (the global object's included)
        if (o != null && JsExpando.TryGet(o, key, out _))
            JsExpando.BagOf(o).delete(key);
        return true;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, bool> _engineDerived = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Type, string), bool> _reflectMember = new();
    /// <summary>A compiled TS class deriving from an engine class (its base chain reaches the BdvEngine assembly).</summary>
    private static bool EngineDerived(Type t) => _engineDerived.GetOrAdd(t, static t =>
    {
        var own = typeof(JsDyn).Assembly;
        if (t.Assembly == own)
            return false;
        for (var b = t.BaseType; b != null && b != typeof(object); b = b.BaseType)
        if (b.Assembly == own)
            return true;
        return false;
    });
    private static bool HasReflectMember(Type t, string key) => _reflectMember.GetOrAdd((t, key), static k =>
        k.Item1.GetField(k.Item2, BindingFlags.Public | BindingFlags.Instance) != null || k.Item1.GetProperty(k.Item2, BindingFlags.Public | BindingFlags.Instance) is { } p && p.GetIndexParameters().Length == 0);
    private static object? ReflectGet(object o, string key)
    {
        // engine bags: ExpandoObject (three's userData), string-keyed dictionaries, a string indexer (dataset)
        if (o is IDictionary<string, object?> bag)
            return bag.TryGetValue(key, out var bv) ? bv : null;
        var t = o.GetType();
        var f = t.GetField(key, BindingFlags.Public | BindingFlags.Instance);
        if (f != null)
            return Box(f.GetValue(o));
        var p = t.GetProperty(key, BindingFlags.Public | BindingFlags.Instance);
        if (p != null && p.GetIndexParameters().Length == 0)
            return Box(p.GetValue(o));
        // (not a JS Map's entries: `m.owner` is a property of the Map object, not the entry 'owner')
        var ix = IsJsCollection(t) ? null : t.GetProperty("Item", BindingFlags.Public | BindingFlags.Instance, null, null, new[] { typeof(string) }, null);
        if (ix != null)
        {
            try
            {
                return Box(ix.GetValue(o, new object[] { key }));
            }
            catch (TargetInvocationException) { return null; }
        }
        // a property JS code added to an engine object (`(geo as any).__cache = …`)
        return JsExpando.TryGet(o, key, out var ev) ? ev : null;
    }
    private static void ReflectSet(object o, string key, object? value)
    {
        if (o is Type st)
        {
            // `C.x = v` through a class value: C's own static field, or (declared on a base class) C's own property
            var sf = st.GetField(key, BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
            if (sf != null && sf.DeclaringType == st)
            {
                sf.SetValue(null, CoerceTo(sf.FieldType, value));
                return;
            }
            if (sf != null)
            {
                JsStatics.Set(st, key, CoerceTo(sf.FieldType, value));
                return;
            }
        }
        if (o is IDictionary<string, object?> bag)
        {
            bag[key] = value;
            return;
        }
        var t = o.GetType();
        var f = t.GetField(key, BindingFlags.Public | BindingFlags.Instance);
        if (f != null)
        {
            f.SetValue(o, CoerceTo(f.FieldType, value));
            return;
        }
        var p = t.GetProperty(key, BindingFlags.Public | BindingFlags.Instance);
        if (p != null && p.CanWrite)
        {
            p.SetValue(o, CoerceTo(p.PropertyType, value));
            return;
        }
        var ix = IsJsCollection(t) ? null : t.GetProperty("Item", BindingFlags.Public | BindingFlags.Instance, null, null, new[] { typeof(string) }, null);
        if (ix != null && ix.CanWrite)
        {
            ix.SetValue(o, CoerceTo(ix.PropertyType, value), new object[] { key });
            return;
        }
        // (strict mode, as ES modules are: V8's message)
        if (o is string || o is double || o is bool)
            throw new JsError.TypeError($"Cannot create property '{key}' on {(o is string ? "string" : o is double ? "number" : "boolean")} '{Js.ToStr(o)}'");
        // (a function is an object: properties set on it live beside the delegate, like any expando)
        // JS objects accept new properties: kept per object beside the engine object
        JsExpando.Set(o, key, value);
    }
    private static bool IsJsCollection(Type t) => t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(BdvEngine.Three.JsMap<,>) || t.GetGenericTypeDefinition() == typeof(BdvEngine.Three.JsSet<>));
    private static readonly MethodInfo CoerceM = typeof(JsDyn).GetMethod(nameof(Coerce))!;
    /// <summary>[perf] <see cref="Coerce{T}"/> per target type, compiled once (reflection + an argument array per call made
    /// every dynamic call allocate).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Func<object?, object?>> _coercers = new();
    public static object? CoerceTo(Type t, object? v) => _coercers.GetOrAdd(t, static tt =>
    {
        var p = System.Linq.Expressions.Expression.Parameter(typeof(object));
        var body = System.Linq.Expressions.Expression.Convert(System.Linq.Expressions.Expression.Call(CoerceM.MakeGenericMethod(tt), p), typeof(object));
        return System.Linq.Expressions.Expression.Lambda<Func<object?, object?>>(body, p).Compile();
    })(v);

    /// <summary>[perf] One compiled invoker per delegate type: each argument coerced to its parameter type (missing ones from
    /// null), the delegate invoked directly — what <see cref="Call"/> did through reflection and DynamicInvoke.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, DelegateKind> _invokers = new();
    /// <summary>Per delegate type: its compiled invoker, and — when its last parameter is a JS array — the array type and
    /// element type a rest function of this type packs into.</summary>
    private sealed class DelegateKind(Func<Delegate, object?[], object?> invoke, int arity, Type? restArr, Type? restEl, Type[] paramTypes)
    {
        public readonly Func<Delegate, object?[], object?> Invoke = invoke;
        public readonly int Arity = arity;
        public readonly Type? RestArr = restArr, RestEl = restEl;
        public readonly Type[] ParamTypes = paramTypes;
        /// <summary>The parameters typed as a concrete <c>JsArray&lt;U&gt;</c> (copy-in / copy-out in <see cref="Call"/>), or null.</summary>
        public readonly int[]? ArrParams = ArrIdx(paramTypes);
        private static int[]? ArrIdx(Type[] ps)
        {
            var l = new List<int>();
            for (int i = 0; i < ps.Length; i++)
            if (ps[i].IsGenericType && ps[i].GetGenericTypeDefinition() == typeof(JsArray<>))
                l.Add(i);
            return l.Count > 0 ? l.ToArray() : null;
        }
    }
    private static DelegateKind KindOf(Type dt)
    {
        var ps = dt.GetMethod("Invoke")!.GetParameters();
        Type? arr = null, el = null;
        if (ps.Length > 0)
        {
            var pt = ps[^1].ParameterType;
            if (typeof(IJsArray).IsAssignableFrom(pt) && pt.IsGenericType && !pt.IsInterface && !pt.IsAbstract)
            {
                arr = pt;
                el = pt.GetGenericArguments()[0];
            }
        }
        return new DelegateKind(BuildInvoker(dt), ps.Length, arr, el, ps.Select(p => p.ParameterType).ToArray());
    }
    private static readonly MethodInfo ArgM = typeof(JsDyn).GetMethod(nameof(Arg), BindingFlags.NonPublic | BindingFlags.Static)!;
    private static T Arg<T>(object?[] args, int i) => Coerce<T>(i < args.Length ? args[i] : null);
    private static Func<Delegate, object?[], object?> BuildInvoker(Type dt)
    {
        var invoke = dt.GetMethod("Invoke")!;
        var ps = invoke.GetParameters();
        var dP = System.Linq.Expressions.Expression.Parameter(typeof(Delegate));
        var aP = System.Linq.Expressions.Expression.Parameter(typeof(object?[]));
        var callArgs = new System.Linq.Expressions.Expression[ps.Length];
        for (int i = 0; i < ps.Length; i++)
            callArgs[i] = System.Linq.Expressions.Expression.Call(ArgM.MakeGenericMethod(ps[i].ParameterType), aP, System.Linq.Expressions.Expression.Constant(i));
        System.Linq.Expressions.Expression call = System.Linq.Expressions.Expression.Invoke(System.Linq.Expressions.Expression.Convert(dP, dt), callArgs);
        System.Linq.Expressions.Expression body = invoke.ReturnType == typeof(void)
            ? System.Linq.Expressions.Expression.Block(call, System.Linq.Expressions.Expression.Constant(null, typeof(object)))
            : System.Linq.Expressions.Expression.Convert(call, typeof(object));
        return System.Linq.Expressions.Expression.Lambda<Func<Delegate, object?[], object?>>(body, dP, aP).Compile();
    }
    /// <summary>Normalise .NET numbers to double.</summary>
    public static object? Box(object? v) => v switch { int i => (double)i, float f => (double)f, long l => (double)l, uint u => (double)u, _ => v };

    // ── calls ───────────────────────────────────────────────────────────────────────────────────

    /// <summary><c>setTimeout(f, ms, a, b)</c>: f called later with the arguments given now.</summary>
    public static Action Bound(object? f, object?[] args) => () => Call(f, args);

    /// <summary>Call a dynamic function value: <c>f(a, b)</c> with <c>f: any</c>.</summary>
    public static object? Call(object? f, params object?[] args)
    {
        if (f is not Delegate d)
            throw new JsError.TypeError($"{Describe(f)} is not a function");
        JsStack.Check();   // runaway recursion through function values: RangeError, as in browsers
        // a function with a rest parameter (`(...xs) => …`, its last parameter marked [JsRest]): the remaining arguments
        // are packed into its array
        // (the delegate type's Invoke signature — hidden closure parameters are the delegate's business — compiled once per type)
        var k = _invokers.GetOrAdd(d.GetType(), KindOf);
        if (k.RestEl != null && IsRestMethod(d.Method))
            args = PackRest(args, k);
        if (k.ArrParams == null)
            return Box(k.Invoke(d, args));
        // a JS array of another element type for a JsArray<U> parameter (a generic function value whose T was erased —
        // `r.shuffle = arr => …` on a callable `Rng` — called with a string[]): JS passes the array itself, so the callee
        // works on a converted copy whose content is written back after the call (in-place shuffles / pushes reach the
        // caller's array), and a return of that copy is the caller's array again (`r.shuffle(a) === a`)
        (int i, IJsArray orig, IJsArray conv)[]? back = null;
        int nb = 0;
        foreach (var i in k.ArrParams)
        {
            if (i >= args.Length || args[i] is not IJsArray a || k.ParamTypes[i].IsInstanceOfType(a))
                continue;
            var conv = (IJsArray)Activator.CreateInstance(k.ParamTypes[i])!;
            for (int j = 0; j < a.Count; j++)
                conv.AddBoxed(a.GetBoxed(j));
            if (back == null)
            {
                back = new (int, IJsArray, IJsArray)[k.ArrParams.Length];
                args = (object?[])args.Clone();
            }
            back[nb++] = (i, a, conv);
            args[i] = conv;
        }
        var r = k.Invoke(d, args);
        for (int b = 0; b < nb; b++)
        {
            var (_, orig, conv) = back![b];
            int n = conv.Count;
            orig.SetCount(n);
            for (int j = 0; j < n; j++)
                orig.SetBoxed(j, conv.GetBoxed(j));
            if (ReferenceEquals(r, conv))
                r = orig;
        }
        return Box(r);
    }
    /// <summary>The call of a delegate adapted to another function type (<see cref="AdaptDelegate"/>): the arguments are the
    /// outer signature's. A rest function behind a signature of the same arity ending in an array gets that array as its
    /// rest array (rest → rest); otherwise the arguments are JS arguments (<see cref="Call"/>).</summary>
    private static object? CallAdapted(Delegate d, object?[] args)
    {
        var k = _invokers.GetOrAdd(d.GetType(), KindOf);
        if (args.Length > 0 && args[^1] is IJsArray && k.RestEl != null && k.Arity == args.Length && IsRestMethod(d.Method))
            return Box(k.Invoke(d, args));
        return Call(d, args);
    }
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<MethodInfo, bool> _restMethods = new();
    private static bool IsRestMethod(MethodInfo m) => _restMethods.GetOrAdd(m, static mm =>
    {
        var ps = mm.GetParameters();
        return ps.Length > 0 && ps[^1].IsDefined(typeof(JsRestAttribute), false);
    });
    private static object?[] PackRest(object?[] args, DelegateKind dk)
    {
        int nFixed = dk.Arity - 1;
        var packed = new object?[dk.Arity];
        for (int i = 0; i < nFixed && i < args.Length; i++)
            packed[i] = args[i];
        var arr = (IJsArray)Activator.CreateInstance(dk.RestArr!)!;
        var el = dk.RestEl!;
        for (int k = nFixed; k < args.Length; k++)
            arr.AddBoxed(CoerceTo(el, args[k] is JsNull && el.IsValueType ? null : args[k]));
        packed[^1] = arr;
        return packed;
    }
    /// <summary><c>o.name(args)</c> on a dynamic receiver: a function-valued member, or a built-in method.</summary>
    /// <summary>Does a dynamic value fit a parameter type as is (no conversion beyond JS numbers to C# numbers)?</summary>
    private static bool Fits(Type pt, object? v)
    {
        if (v == null || v is JsNull)
            return !pt.IsValueType || Nullable.GetUnderlyingType(pt) != null;
        var u = Nullable.GetUnderlyingType(pt) ?? pt;
        if (u.IsInstanceOfType(v))
            return true;
        if (v is double)
            return u == typeof(float) || u == typeof(int) || u == typeof(long) || u == typeof(uint);
        return false;
    }

    /// <summary><see cref="CallMethod"/> of a member the program adds to a library object (declared by an augmentation):
    /// a missing one throws V8's <c>TypeError: &lt;callee&gt; is not a function</c>.</summary>
    public static object? CallMethodAs(string callee, object? o, string name, params object?[] args)
    {
        var r = CallMethodCore(o, name, args, out bool missing);
        if (missing)
            throw new JsError.TypeError($"{callee} is not a function");
        return r;
    }
    /// <summary><c>o.name?.(…)</c> of such a member: undefined when the object has none.</summary>
    public static object? CallMethodOpt(object? o, string name, params object?[] args)
    {
        if (o is null or JsNull)
            throw new JsError.TypeError($"Cannot read properties of {(o is JsNull ? "null" : "undefined")} (reading '{name}')");
        if (Get(o, name) is null or JsNull)
            return null;
        return CallMethod(o, name, args);
    }
    public static object? CallMethod(object? o, string name, params object?[] args)
    {
        var r = CallMethodCore(o, name, args, out bool missing);
        if (missing)
            throw new JsError.TypeError($"tsnet: {Describe(o)}.{name} is not a function (dynamic call)");
        return r;
    }
    /// <summary><see cref="CallMethod"/> that reports a receiver without that method (<paramref name="missing"/>) instead
    /// of throwing — the graceful engine-gap calls (<see cref="JsGaps"/>) throw JS's own TypeError then.</summary>
    internal static object? CallMethodCore(object? o, string name, object?[] args, out bool missing)
    {
        missing = false;
        JsStack.Check();
        // Function.prototype.call / apply / bind on a function value: the receiver goes to functions reading a dynamic
        // `this` (JsThis); compiled methods have theirs bound
        if ((o is Delegate || o == null) && name == "toString" && args.Length == 0)
            return FnToString(o);
        if (o is Delegate fd)
            switch (name)
            {
                case "call":
                    return JsThis.Call(fd, args.Length > 0 ? args[0] : null, args.Length > 1 ? args[1..] : Array.Empty<object?>());
                case "apply":
                    {
                        var list = new List<object?>();
                        if (args.Length > 1 && args[1] is System.Collections.IEnumerable en and not string)
                        foreach (var x in en)
                            list.Add(x);
                        return JsThis.Call(fd, args.Length > 0 ? args[0] : null, list.ToArray());
                    }
                case "bind":
                    {
                        var self = args.Length > 0 ? args[0] : null;
                        var bound = args.Length > 1 ? args[1..] : Array.Empty<object?>();
                        return (Func<JsArray<object?>, object?>)(([JsRest] JsArray<object?> more) => JsThis.Call(fd, self, bound.Concat(more).ToArray()));
                    }
            }
        if (o is IJsPromise ip && PromiseFn(ip, name) is { } pfn)
            return Call(pfn, args);
        // a static method called through a class value (`C.make()` where C holds a class)
        if (o is Type st && CallStatic(st, name, args, out var sr))
            return sr;
        // a function-valued property called as a method: the object is its `this`
        if (o is IJsObject j && j.__tryGet(name, out var fv) && fv is Delegate)
            return JsThis.Call(fv, o, args);
        if (o == null)
            throw new JsError.TypeError($"Cannot read properties of undefined (reading '{name}')");
        // a function stored in an engine bag (userData.update) or added to an engine object by JS code
        if (o is IDictionary<string, object?> bag && bag.TryGetValue(name, out var bv) && bv is Delegate)
            return Call(bv, args);
        // (also on a JS object whose own members lack it: a property added to a promise / array by JS code, `p.cancel = …`)
        if (JsExpando.TryGet(o, name, out var ev) && ev is Delegate)
            return o is IJsObject ? JsThis.Call(ev, o, args) : Call(ev, args);
        // a method inherited through a prototype link (Object.create(proto) / setPrototypeOf)
        if (JsProtos.Used && o != null && !(o is IJsObject j2 && j2.__tryGet(name, out _)) && JsProtos.TryInherited(o, name, out var inh) && inh is Delegate)
            return Call(inh, args);
        // JS string / number methods (System.String / Double members are PascalCase: reflection would never match a JS name)
        if (o is string s)
            return CallStringMethod(s, name, args, out missing);
        if (o is double dn)
            return CallNumberMethod(dn, name, args, out missing);
        // built-in methods (arrays, maps …) through reflection: slow, but this is the fallback path
        var t = o.GetType();
        // three passes: first an overload every argument already fits (`color.set(0xff8800)` → set(double), not set(Color)),
        // then one whose callback parameters match the passed function's arity exactly, then any convertible one
        for (int pass0 = 0; pass0 < 3; pass0++)
            foreach (var m0 in t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                int pass = pass0 == 0 ? 0 : pass0 - 1;
                if (m0.Name != name)
                    continue;
                var m = m0;
                if (m.IsGenericMethodDefinition)
                {
                    if (m.GetGenericArguments().Length != 1)
                        continue;
                    // map<R> / reduce<A> … with object results; a constrained T (`add<T>(T e) where T : Entity`) takes the
                    // argument's own class when it fits the constraint
                    var gp = m.GetGenericArguments()[0];
                    var cons = gp.GetGenericParameterConstraints();
                    Type ta = typeof(object);
                    if (cons.Length > 0 || (gp.GenericParameterAttributes & GenericParameterAttributes.ReferenceTypeConstraint) != 0)
                    {
                        var mps = m.GetParameters();
                        int ai = Array.FindIndex(mps, p => p.ParameterType == gp);
                        var at = ai >= 0 && ai < args.Length && args[ai] != null ? args[ai]!.GetType() : null;
                        if (at != null && cons.All(c => c.IsAssignableFrom(at)))
                            ta = at;
                        else if (cons.Length == 1)
                            ta = cons[0];
                    }
                    try
                    {
                        m = m.MakeGenericMethod(ta);
                    }
                    catch (ArgumentException) { continue; }
                }
                var ps = m.GetParameters();
                // a `params T[]` last parameter (three's `add(...objects)`) takes the remaining arguments
                bool isParams = ps.Length > 0 && ps[^1].IsDefined(typeof(ParamArrayAttribute), false);
                // a compiled TS rest parameter (`add(...xs: number[])`): a JsArray<T> marked [JsRest]
                bool isRest = !isParams && ps.Length > 0 && ps[^1].IsDefined(typeof(JsRestAttribute), false);
                int nFixed = isParams || isRest ? ps.Length - 1 : ps.Length;
                if (!isParams && !isRest && ps.Length < args.Length)
                    continue;
                Type? restEl = isRest ? (ps[^1].ParameterType.IsGenericType ? ps[^1].ParameterType.GetGenericArguments()[0] : typeof(object)) : null;
                Type PT(int i) => i < nFixed ? ps[i].ParameterType : restEl ?? ps[^1].ParameterType.GetElementType()!;
                bool ok = true;
                for (int i = args.Length; i < nFixed; i++)
                if (!ps[i].HasDefaultValue)
                {
                    ok = false;
                    break;
                }
                for (int i = 0; ok && i < args.Length; i++)
                {
                    var pt = PT(i);
                    if (args[i] is Delegate d && typeof(Delegate).IsAssignableFrom(pt))
                    {
                        if (pass == 0 && pt.GetMethod("Invoke")!.GetParameters().Length != d.Method.GetParameters().Length - (d.Target != null && d.Method.IsStatic ? 1 : 0))
                            ok = false;
                    }
                    else if (typeof(Delegate).IsAssignableFrom(pt) && args[i] != null)
                        ok = false;
                    else if (pass0 == 0 && !Fits(pt, args[i]))
                        ok = false;
                }
                if (!ok)
                    continue;
                var real = new object?[ps.Length];
                for (int i = 0; i < nFixed; i++)
                    real[i] = i < args.Length ? CoerceTo(ps[i].ParameterType, args[i]) : ps[i].DefaultValue;
                if (isRest)
                {
                    var arr = (IJsArray)Activator.CreateInstance(ps[^1].ParameterType)!;
                    for (int i = nFixed; i < args.Length; i++)
                        arr.AddBoxed(CoerceTo(restEl!, args[i]));
                    real[^1] = arr;
                }
                if (isParams)
                {
                    var at = ps[^1].ParameterType;
                    if (args.Length == ps.Length && args[^1] != null && at.IsInstanceOfType(args[^1]))
                        real[^1] = args[^1];
                    else
                    {
                        var et = at.GetElementType()!;
                        var rest = Array.CreateInstance(et, Math.Max(0, args.Length - nFixed));
                        for (int i = nFixed; i < args.Length; i++)
                            rest.SetValue(CoerceTo(et, args[i]), i - nFixed);
                        real[^1] = rest;
                    }
                }
                return Box(m.Invoke(o, real));
            }
        missing = true;
        return null;
    }
    private static object? CallNumberMethod(double d, string name, object?[] args, out bool missing)
    {
        missing = false;
        foreach (var m in typeof(JsNumber).GetMethods(BindingFlags.Public | BindingFlags.Static))
        {
            if (m.Name != name || m.IsGenericMethodDefinition)
                continue;
            var ps = m.GetParameters();
            if (ps.Length < args.Length + 1 || ps[0].ParameterType != typeof(double))
                continue;
            bool ok = true;
            for (int i = args.Length + 1; i < ps.Length; i++)
            if (!ps[i].HasDefaultValue)
            {
                ok = false;
                break;
            }
            if (!ok)
                continue;
            var real = new object?[ps.Length];
            real[0] = d;
            for (int i = 1; i < ps.Length; i++)
                real[i] = i - 1 < args.Length ? CoerceTo(ps[i].ParameterType, args[i - 1]) : ps[i].DefaultValue;
            return Box(m.Invoke(null, real));
        }
        missing = true;
        return null;
    }
    private static object? CallStringMethod(string s, string name, object?[] args, out bool missing)
    {
        missing = false;
        foreach (var m in typeof(JsStr).GetMethods(BindingFlags.Public | BindingFlags.Static))
        {
            if (m.Name != name || m.IsGenericMethodDefinition)
                continue;
            var ps = m.GetParameters();
            if (ps.Length < args.Length + 1 || ps[0].ParameterType != typeof(string))
                continue;
            bool ok = true;
            for (int i = args.Length + 1; i < ps.Length; i++)
            if (!ps[i].HasDefaultValue)
            {
                ok = false;
                break;
            }
            if (!ok)
                continue;
            var real = new object?[ps.Length];
            real[0] = s;
            for (int i = 1; i < ps.Length; i++)
                real[i] = i - 1 < args.Length ? CoerceTo(ps[i].ParameterType, args[i - 1]) : ps[i].DefaultValue;
            return Box(m.Invoke(null, real));
        }
        missing = true;
        return null;
    }

    /// <summary><c>(o.k ??= init) as T</c>: initialise the slot when nullish, then read it as a T (converted once and
    /// written back when it holds another shape).</summary>
    public static T InitAs<T>(object? o, string key, Func<object?> init)
    {
        if (IsNullish(Get(o, key)))
            Set(o, key, init());
        return GetAs<T>(o, key);
    }
    public static T InitFalsyAs<T>(object? o, string key, Func<object?> init)
    {
        if (!Js.Truthy(Get(o, key)))
            Set(o, key, init());
        return GetAs<T>(o, key);
    }
    /// <summary><c>o.k ??= v</c> on a dynamic object: assigns (and returns) <paramref name="v"/>() only when o.k is nullish.</summary>
    public static object? InitNullish(object? o, object? key, Func<object?> v)
    {
        var cur = Get(o, key);
        if (!IsNullish(cur))
            return cur;
        var nv = v();
        Set(o, key, nv);
        return nv;
    }
    /// <summary><c>o.k ||= v</c> on a dynamic object.</summary>
    public static object? InitFalsy(object? o, object? key, Func<object?> v)
    {
        var cur = Get(o, key);
        if (Js.Truthy(cur))
            return cur;
        var nv = v();
        Set(o, key, nv);
        return nv;
    }
    /// <summary><c>x.constructor.name</c>.</summary>
    public static string ConstructorName(object? o) => o switch
    {
        null => throw new JsError.TypeError("Cannot read properties of undefined (reading 'constructor')"),
        double => "Number",
        string => "String",
        bool => "Boolean",
        Delegate => "Function",
        IJsArray => "Array",
        JsError e => e.name,
        JsDate => "Date",
        JsRegExp => "RegExp",
        IJsNestedInstance ni => ni.__jsClass.name,
        IJsDuck => "Object",
        IJsObject j => j.__className ?? "Object",
        _ => IsGeneric(o, typeof(BdvEngine.Three.JsMap<,>)) ? "Map" : IsGeneric(o, typeof(BdvEngine.Three.JsSet<>)) ? "Set" : o.GetType().Name,
    };
    /// <summary><c>Object.hasOwn(o, k)</c> / <c>Object.prototype.hasOwnProperty.call(o, k)</c>: an own key (a class value owns
    /// the static fields it declares itself).</summary>
    public static bool HasOwn(object? o, object? key)
    {
        var k = key is double d ? JsNumber.ToString(d) : key is JsSymbol sy ? sy.Key : Js.ToStr(key);
        if (o is IJsDuck dk && dk.__o is IJsObject)
            o = dk.__o;
        if (o is Type ct)
            return (ct.GetField(k, BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly) is { } f && !f.Name.StartsWith("__")) || JsStatics.TryGetOwn(ct, k, out _);
        if (o is IJsObject j)
        {
            var l = new List<string>();
            JsKeys.Own(j, l);
            return l.Contains(k) || JsPropAttrs.Defined(o, k);
        }
        if (o is IDictionary<string, object?> bag)
            return bag.ContainsKey(k);
        return false;
    }
    /// <summary>null / undefined in dynamic land.</summary>
    public static bool IsNullish(object? o) => o is null || o is JsNull;
    public static bool IsGeneric(object? o, Type def) => o != null && o.GetType().IsGenericType && o.GetType().GetGenericTypeDefinition() == def;
    /// <summary><c>o[k]++</c> / <c>++o[k]</c> on a dynamic object.</summary>
    public static double Update(object? o, object? key, double delta, bool prefix)
    {
        double old = Js.ToNumber(Get(o, key));
        Set(o, key, old + delta);
        return prefix ? old + delta : old;
    }

    // ── operators ───────────────────────────────────────────────────────────────────────────────

    /// <summary>JS binary <c>+</c>.</summary>
    public static object Add(object? a, object? b)
    {
        if (a is double x && b is double y)
            return x + y;
        if (a is IJsObject && JsSymbol.TryToPrimitive(a, "default", out var pa))
            a = pa;
        else if (a is IJsValueOf va)
            a = va.__valueOf();
        if (b is IJsObject && JsSymbol.TryToPrimitive(b, "default", out var pb))
            b = pb;
        else if (b is IJsValueOf vb)
            b = vb.__valueOf();
        if (a is string || b is string || IsObject(a) || IsObject(b))
            return string.Concat(Js.ToStr(Prim(a)), Js.ToStr(Prim(b)));
        return Js.ToNumber(a) + Js.ToNumber(b);
    }
    private static bool IsObject(object? o) => o is IJsObject || o is Delegate;
    private static object? Prim(object? o) => o is JsDate d ? d.toString() : o;
    public static double Sub(object? a, object? b) => Js.ToNumber(a) - Js.ToNumber(b);
    public static double Mul(object? a, object? b) => Js.ToNumber(a) * Js.ToNumber(b);
    public static double Div(object? a, object? b) => Js.ToNumber(a) / Js.ToNumber(b);
    public static double Mod(object? a, object? b) => Js.ToNumber(a) % Js.ToNumber(b);
    public static double Neg(object? a) => -Js.ToNumber(a);

    /// <summary>JS relational comparison (<c>&lt;</c>): strings compare by code units, everything else as numbers.</summary>
    public static bool Lt(object? a, object? b)
    {
        a = Js.ToPrimitive(a);
        b = Js.ToPrimitive(b);
        return a is string sa && b is string sb ? string.CompareOrdinal(sa, sb) < 0 : Js.ToNumber(a) < Js.ToNumber(b);
    }
    public static bool Gt(object? a, object? b) => Lt(b, a);
    public static bool Le(object? a, object? b)
    {
        a = Js.ToPrimitive(a);
        b = Js.ToPrimitive(b);
        return a is string sa && b is string sb ? string.CompareOrdinal(sa, sb) <= 0 : Js.ToNumber(a) <= Js.ToNumber(b);
    }
    public static bool Ge(object? a, object? b) => Le(b, a);

    /// <summary>Iterate a dynamic value (<c>for (const x of anyValue)</c>).</summary>
    /// <summary><c>[a, ...rest] = value</c> on a dynamic value: the elements from <paramref name="from"/> on.</summary>
    public static JsArray<object?> SliceFrom(object? o, int from) => new(Iterate(o).Skip(from));
    public static IEnumerable<object?> Iterate(object? o)
    {
        switch (o)
        {
            case null:
                throw new JsError.TypeError("undefined is not iterable");
            case string s:
                foreach (var x in JsStr.Iterate(s))
                    yield return x;
                break;
            case IJsArray a:
                for (int i = 0; i < a.Count; i++)
                    yield return a.GetBoxed(i);
                break;
            case IJsNumArray na:
                for (int i = 0; i < na.length; i++)
                    yield return na[i];
                break;
            case System.Collections.IEnumerable e:
                foreach (var x in e)
                    yield return Box(x is System.Runtime.CompilerServices.ITuple t ? JsArray<object?>.Of(t[0], t[1]) : x);
                break;
            default:
                throw new JsError.TypeError($"{Describe(o)} is not iterable");
        }
    }
}

/// <summary>An engine object seen as a JS object (its public members by name, via <see cref="JsDyn.Get(object?, string)"/> /
/// <see cref="JsDyn.Set"/>): what a TS interface view of an engine value reads through when only its runtime type is known.</summary>
public sealed class JsReflectObject : IJsObject
{
    public readonly object Target;
    public JsReflectObject(object target) => Target = target;
    public string? __className => Target.GetType().Name;
    public void __keys(List<string> into)
    {
        foreach (var m in Target.GetType().GetMembers(BindingFlags.Public | BindingFlags.Instance))
            if (m is FieldInfo || (m is PropertyInfo p && p.GetIndexParameters().Length == 0))
                into.Add(m.Name);
    }
    public bool __tryGet(string key, out object? value)
    {
        try
        {
            value = JsDyn.Get(Target, key);
            return value != null;
        }
        catch { value = null; return false; }
    }
    public bool __trySet(string key, object? value)
    {
        JsDyn.Set(Target, key, value);
        return true;
    }
}


/// <summary>The engine Uniform standing for a dynamic <c>{ value }</c> object (one per object; the value is copied when the
/// Uniform is made — later writes to the object's own `value` do not reach it).</summary>
internal static class JsUniformOf
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, BdvEngine.Three.Uniform> _t = new();
    public static BdvEngine.Three.Uniform Get(object o, object? value) => _t.GetValue(o, _ => new BdvEngine.Three.Uniform(value is JsNull ? null : value));
}
