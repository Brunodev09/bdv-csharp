using System.Collections;

namespace BdvEngine.WebAudio.Internal;

/// <summary>
/// The members of a WebAudio option dictionary passed as a plain object: a C# anonymous object
/// (<c>new { latencyHint = "interactive" }</c>), a dictionary, or a TypeScript object literal compiled by tsnet
/// (<c>{ latencyHint: 'interactive' }</c> → a <c>JsObject</c>, an enumerable of key/value pairs with an indexer, which
/// plain property reflection can't read). Indexers are skipped; null values are left out, like absent members.
/// </summary>
internal static class OptionMembers
{
    public static IEnumerable<(string Name, object Value)> Of(object o)
    {
        switch (o)
        {
            case IEnumerable<KeyValuePair<string, object?>> pairs:
                foreach (var kv in pairs)
                if (kv.Value != null)
                    yield return (kv.Key, kv.Value);
                yield break;
            case IDictionary dict:
                foreach (DictionaryEntry e in dict)
                if (e.Key is string k && e.Value != null)
                    yield return (k, e.Value);
                yield break;
        }
        foreach (var p in o.GetType().GetProperties())
        {
            if (p.GetIndexParameters().Length > 0 || !p.CanRead)
                continue;
            var v = p.GetValue(o);
            if (v != null)
                yield return (p.Name, v);
        }
        foreach (var f in o.GetType().GetFields())
        {
            var v = f.GetValue(o);
            if (v != null)
                yield return (f.Name, v);
        }
    }
}
