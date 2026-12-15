namespace BdvEngine.Js;

/// <summary>
/// Mixins (tsnet: <c>function F(Base) { return class extends Base { … } }</c>): the mixin's body is compiled once per
/// base class the program applies it to; running F picks the compiled class for the class it was given.
/// </summary>
public static class JsMixins
{
    /// <summary>The class compiled for <paramref name="baseClass"/>: <paramref name="pairs"/> are (base, compiled class).</summary>
    public static object Pick(object? baseClass, string mixin, params Type[] pairs)
    {
        for (int i = 0; i + 1 < pairs.Length; i += 2)
        if (Equals(pairs[i], baseClass))
            return pairs[i + 1];
        throw new JsError.TypeError($"tsnet: the mixin {mixin} is applied to {(baseClass is Type t ? JsDyn.ClassName(t) : Js.ToStr(baseClass))}, a class it was not compiled for (apply it to classes known at compile time)");
    }
}
