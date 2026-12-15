namespace BdvEngine.Js;

// In core (namespace kept): Canvas2D reads JS objects (roundRect radii, getContext options) that compiled TypeScript
// makes.

/// <summary>
/// An object whose own properties can be enumerated and read/written by name — every class tsnet generates
/// (TS classes, object-literal classes) implements it, plus <c>JsObject</c> (dynamic objects),
/// <c>JsArray&lt;T&gt;</c> and <c>JsRecord&lt;V&gt;</c>. It is what <c>console.log</c>, <c>JSON.stringify</c>,
/// <c>Object.keys</c>, spreads of unknown shapes and the dynamic (<c>any</c>) path use.
/// </summary>
public interface IJsObject
{
    /// <summary>The constructor name console.log prints (<c>Foo { … }</c>); null for plain objects.</summary>
    string? __className
    {
        get;
    }
    /// <summary>Own enumerable string keys in JS order.</summary>
    void __keys(List<string> into);
    bool __tryGet(string key, out object? value);
    /// <summary>False when the object has no such member and cannot grow one.</summary>
    bool __trySet(string key, object? value);
}
