namespace BdvEngine.Js;

/// <summary>
/// A class created at run time (tsnet: a class declared in a function body, or a class expression evaluated inside a
/// function — docs/TSNET.md "Classes"). Each evaluation of the declaration is a new class value: its own identity, its own
/// static members (fields and methods of the generated <c>N__Class</c>) and the environments of the locals its methods
/// capture. Instances of the compiled class <c>N</c> keep their class value (<see cref="IJsNestedInstance"/>).
/// </summary>
public abstract class JsClassValue
{
    /// <summary><c>C.name</c>.</summary>
    public abstract string name
    {
        get;
    }
    /// <summary><c>new C(…args)</c> where C is only known as a value.</summary>
    public abstract object Construct(object?[] args);
    /// <summary><c>x instanceof C</c>: an instance of this class value (or of a class extending it).</summary>
    public abstract bool IsInstance(object? o);
    public override string ToString() => $"class {name}";
}

/// <summary>An instance of a class created at run time: the class value it was made from (<c>x.constructor</c>).</summary>
public interface IJsNestedInstance
{
    JsClassValue __jsClass
    {
        get;
    }
}

/// <summary>An object that is not an instance of the class its TS type names (tsnet: an object literal used as a class
/// type — <c>const p: Point = { x: 1, y: 2 }</c>, <c>{ … } as unknown as C</c>): compiled as the class's <c>__Duck</c>
/// subclass so typed code reads its fields, but <c>instanceof</c> / <c>constructor</c> see the plain object it is.</summary>
public interface IJsDuck
{
    object __o
    {
        get;
    }
}

public static class JsDucks
{
    /// <summary>Fill a duck (<see cref="IJsDuck"/>) from the object it stands for: the object's members become the instance's
    /// fields. When the object has methods (which read and write their own <c>this</c>), its data properties become
    /// accessors of the duck's fields, so the duck and the object stay one object.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, IJsDuck> _ducks = new();
    private static volatile bool _any;
    /// <summary>The duck standing for an object (its methods' <c>this</c>, typed as the class), else null.</summary>
    public static IJsDuck? Of(object o) => _any && _ducks.TryGetValue(o, out var d) ? d : null;

    public static void Fill(IJsObject duck, object? o)
    {
        if (o is not IJsObject j)
            return;
        if (duck is IJsDuck dk)
        {
            _ducks.AddOrUpdate(o, dk);
            _any = true;
        }
        var ks = new List<string>();
        j.__keys(ks);
        bool methods = false;
        foreach (var k in ks)
            if (j.__tryGet(k, out var v))
            {
                if (v is Delegate)
                    methods = true;
                duck.__trySet(k, v);
            }
        if (!methods || o is not JsRecord<object?> rec)
            return;
        foreach (var k in ks)
        {
            if (!rec.__tryGet(k, out var v) || v is Delegate)
                continue;
            var key = k;
            rec.__defineAccessor(key, (Func<object?>)(() => duck.__tryGet(key, out var x) ? x : null), (Action<object?>)(x => duck.__trySet(key, x)));
        }
    }
}
