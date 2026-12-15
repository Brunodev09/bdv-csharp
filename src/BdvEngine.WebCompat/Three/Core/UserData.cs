using System.Dynamic;

namespace BdvEngine.Three;

/// <summary>three's <c>copy()</c> of <c>userData</c>. C# code keeps an <see cref="ExpandoObject"/> (copied shallowly, so
/// object references survive as they always have here); a JS object a compiled TS program assigned (tsnet: an
/// <see cref="BdvEngine.Js.IJsObject"/>) is copied like three does, <c>JSON.parse(JSON.stringify(userData))</c>.</summary>
internal static class UserData
{
    public static object Clone(object? src)
    {
        switch (src)
        {
            case null:
                return new ExpandoObject();
            case IDictionary<string, object?> d:
                {
                    var ud = new ExpandoObject();
                    foreach (var kv in d)
                        ((IDictionary<string, object?>)ud)[kv.Key] = kv.Value;
                    return ud;
                }
            case BdvEngine.Js.IJsObject:
                return BdvEngine.Js.JsJson.parse(BdvEngine.Js.JsJson.stringify(src)) ?? new ExpandoObject();
            default:
                return src;
        }
    }
}
