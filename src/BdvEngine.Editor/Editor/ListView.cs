using System.Collections;
using System.Reflection;

namespace BdvEngine.Editor;

/// <summary>
/// A non-generic <see cref="IList"/> over any list, for the inspector and <see cref="MemberPath"/>: arrays and
/// <c>List&lt;T&gt;</c> are already <see cref="IList"/>; a list that only implements <see cref="IList{T}"/> (a TypeScript
/// script's <c>BdvEngine.Js.JsArray&lt;T&gt;</c>: <c>string[]</c> exports) is wrapped. Writes coerce to the element
/// type (<see cref="ExportJson.Coerce"/>), so a <c>double</c> lands in a <c>float</c> list.
/// </summary>
public sealed class ListView : IList
{
    private readonly object _list;
    private readonly PropertyInfo _item, _count, _readOnly;
    private readonly MethodInfo _add, _insert, _removeAt, _clear, _indexOf;

    private ListView(object list, Type iface)
    {
        _list = list;
        ElementType = iface.GetGenericArguments()[0];
        var coll = typeof(ICollection<>).MakeGenericType(ElementType);
        _item = iface.GetProperty("Item")!;
        _count = coll.GetProperty("Count")!;
        _readOnly = coll.GetProperty("IsReadOnly")!;
        _add = coll.GetMethod("Add")!;
        _clear = coll.GetMethod("Clear")!;
        _insert = iface.GetMethod("Insert")!;
        _removeAt = iface.GetMethod("RemoveAt")!;
        _indexOf = iface.GetMethod("IndexOf")!;
    }

    /// <summary>The value as an <see cref="IList"/> (itself, or wrapped), or null when it is no list.</summary>
    public static IList? Of(object? value)
    {
        if (value is IList l)
            return l;
        if (value == null || value is string)
            return null;
        var iface = GenericList(value.GetType());
        return iface == null ? null : new ListView(value, iface);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Type?> _ifaces = new();
    /// <summary>The type's <see cref="IList{T}"/> interface, or null (cached: the inspector asks every frame).</summary>
    private static Type? GenericList(Type t) => _ifaces.GetOrAdd(t, static t => t.IsValueType ? null
        : t.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IList<>)));

    /// <summary>The element type of a list (array element, generic argument, wrapped list's T; else object).</summary>
    public static Type ElementTypeOf(IList list)
    {
        if (list is ListView lv)
            return lv.ElementType;
        var t = list.GetType();
        if (t.IsArray)
            return t.GetElementType()!;
        return GenericList(t)?.GetGenericArguments()[0] ?? (t.IsGenericType ? t.GetGenericArguments()[0] : typeof(object));
    }

    /// <summary>The wrapped list.</summary>
    public object Inner => _list;
    public Type ElementType
    {
        get;
    }

    private object? Coerce(object? v) => ExportJson.Coerce(v, ElementType);

    public object? this[int index]
    {
        get => _item.GetValue(_list, new object[] { index });
        set => _item.SetValue(_list, Coerce(value), new object[] { index });
    }
    public int Count => (int)_count.GetValue(_list)!;
    public bool IsReadOnly => (bool)_readOnly.GetValue(_list)!;
    public bool IsFixedSize => false;
    public bool IsSynchronized => false;
    public object SyncRoot => _list;
    public int Add(object? value)
    {
        _add.Invoke(_list, new[] { Coerce(value) });
        return Count - 1;
    }
    public void Clear() => _clear.Invoke(_list, null);
    public bool Contains(object? value) => IndexOf(value) >= 0;
    public int IndexOf(object? value) => (int)_indexOf.Invoke(_list, new[] { Coerce(value) })!;
    public void Insert(int index, object? value) => _insert.Invoke(_list, new[] { index, Coerce(value) });
    public void Remove(object? value)
    {
        int i = IndexOf(value);
        if (i >= 0)
            RemoveAt(i);
    }
    public void RemoveAt(int index) => _removeAt.Invoke(_list, new object[] { index });
    public void CopyTo(Array array, int index)
    {
        for (int i = 0; i < Count; i++)
            array.SetValue(this[i], index + i);
    }
    public IEnumerator GetEnumerator() => ((IEnumerable)_list).GetEnumerator();
}
