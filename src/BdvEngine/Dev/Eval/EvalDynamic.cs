using System.Dynamic;
using System.Reflection;

namespace BdvEngine.Dev;

/// <summary>The console's fallback for values whose type C# cannot name (closures, anonymous types): a <c>dynamic</c> view that
/// binds members by reflection — private ones included, case-insensitively when the exact name is not there — and says what
/// exists when a name does not. Results are wrapped again, so <c>dbg.thing.inner.Value</c> works all the way down.</summary>
public sealed class EvalDynamic : DynamicObject
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;
    public object? Target
    {
        get;
    }
    private EvalDynamic(object? target) => Target = target;

    /// <summary>A plain value (primitive, string, nameable type) as is; anything else as a reflection-backed dynamic.</summary>
    public static object? Wrap(object? value)
    {
        if (value == null || value is EvalDynamic)
            return value;
        var t = value.GetType();
        if (t.IsPrimitive || t.IsEnum || value is string or decimal)
            return value;
        return EvalTypeNames.Nameable(t) != null ? value : new EvalDynamic(value);
    }

    private Type T => Target?.GetType() ?? typeof(object);

    private MemberInfo? Find(string name, MemberTypes kinds)
    {
        var ms = T.GetMember(name, kinds, All);
        if (ms.Length == 0)
            ms = T.GetMember(name, kinds, All | BindingFlags.IgnoreCase);
        return ms.FirstOrDefault();
    }

    private Exception Missing(string name)
    {
        var names = T.GetMembers(All).Where(m => m is FieldInfo or PropertyInfo or MethodInfo { IsSpecialName: false } && !m.Name.Contains('<'))
            .Select(m => m.Name).Distinct().OrderBy(n => n).Take(40);
        return new MissingMemberException($"{EvalTypeNames.Display(T)} has no member '{name}'. It has: {string.Join(", ", names)}");
    }

    public override bool TryGetMember(GetMemberBinder binder, out object? result)
    {
        switch (Find(binder.Name, MemberTypes.Field | MemberTypes.Property))
        {
            case FieldInfo f:
                result = Wrap(f.GetValue(f.IsStatic ? null : Target));
                return true;
            case PropertyInfo p:
                result = Wrap(p.GetValue(p.GetMethod?.IsStatic == true ? null : Target));
                return true;
        }
        throw Missing(binder.Name);
    }

    public override bool TrySetMember(SetMemberBinder binder, object? value)
    {
        value = value is EvalDynamic d ? d.Target : value;
        switch (Find(binder.Name, MemberTypes.Field | MemberTypes.Property))
        {
            case FieldInfo f:
                f.SetValue(f.IsStatic ? null : Target, Convert(value, f.FieldType));
                return true;
            case PropertyInfo p:
                p.SetValue(Target, Convert(value, p.PropertyType));
                return true;
        }
        throw Missing(binder.Name);
    }

    public override bool TryInvokeMember(InvokeMemberBinder binder, object?[]? args, out object? result)
    {
        args = (args ?? Array.Empty<object?>()).Select(a => a is EvalDynamic d ? d.Target : a).ToArray();
        var cands = T.GetMethods(All).Where(m => m.Name == binder.Name).ToList();
        if (cands.Count == 0)
            cands = T.GetMethods(All).Where(m => m.Name.Equals(binder.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (cands.Count == 0)
        {
            // a delegate-typed field or property: call it
            if (Find(binder.Name, MemberTypes.Field | MemberTypes.Property) is { } fp
                && (fp is FieldInfo f ? f.GetValue(Target) : ((PropertyInfo)fp).GetValue(Target)) is Delegate del)
            {
                result = Wrap(del.DynamicInvoke(args));
                return true;
            }
            throw Missing(binder.Name);
        }
        foreach (var m in cands.OrderBy(m => m.GetParameters().Length != args.Length))
        {
            var ps = m.GetParameters();
            if (ps.Length < args.Length || ps.Skip(args.Length).Any(p => !p.HasDefaultValue))
                continue;
            var call = new object?[ps.Length];
            bool ok = true;
            for (int i = 0; i < ps.Length && ok; i++)
            {
                if (i >= args.Length)
                {
                    call[i] = ps[i].DefaultValue;
                    continue;
                }
                try
                {
                    call[i] = Convert(args[i], ps[i].ParameterType);
                }
                catch { ok = false; }
            }
            if (!ok)
                continue;
            try
            {
                result = Wrap(m.Invoke(m.IsStatic ? null : Target, call));
            }
            catch (TargetInvocationException e) when (e.InnerException != null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw(); throw; }
            return true;
        }
        throw new MissingMethodException($"no overload of {EvalTypeNames.Display(T)}.{binder.Name} takes ({string.Join(", ", args.Select(a => a?.GetType().Name ?? "null"))}); " +
            $"there are: {string.Join("; ", cands.Select(c => c.Name + "(" + string.Join(", ", c.GetParameters().Select(p => EvalTypeNames.Display(p.ParameterType) + " " + p.Name)) + ")"))}");
    }

    public override bool TryInvoke(InvokeBinder binder, object?[]? args, out object? result)
    {
        if (Target is Delegate d)
        {
            result = Wrap(d.DynamicInvoke((args ?? Array.Empty<object?>()).Select(a => a is EvalDynamic e ? e.Target : a).ToArray()));
            return true;
        }
        return base.TryInvoke(binder, args, out result);
    }

    public override bool TryConvert(ConvertBinder binder, out object? result)
    {
        if (Target == null || binder.Type.IsInstanceOfType(Target))
        {
            result = Target;
            return true;
        }
        result = System.Convert.ChangeType(Target, binder.Type, System.Globalization.CultureInfo.InvariantCulture);
        return true;
    }

    public override bool TryGetIndex(GetIndexBinder binder, object[] indexes, out object? result)
    {
        if (Target is System.Collections.IList l && indexes.Length == 1 && indexes[0] is int i)
        {
            result = Wrap(l[i]);
            return true;
        }
        if (Target is System.Collections.IDictionary dict && indexes.Length == 1)
        {
            result = Wrap(dict[indexes[0]]);
            return true;
        }
        var p = T.GetProperties(All).FirstOrDefault(p => p.GetIndexParameters().Length == indexes.Length);
        if (p != null)
        {
            result = Wrap(p.GetValue(Target, indexes));
            return true;
        }
        return base.TryGetIndex(binder, indexes, out result);
    }

    public override IEnumerable<string> GetDynamicMemberNames() => T.GetMembers(All).Where(m => m is FieldInfo or PropertyInfo).Select(m => m.Name);

    public override string ToString() => Target?.ToString() ?? "null";

    private static object? Convert(object? v, Type to)
    {
        if (v == null || to.IsInstanceOfType(v))
            return v;
        if (to.IsEnum)
            return v is string s ? Enum.Parse(to, s, true) : Enum.ToObject(to, v);
        return System.Convert.ChangeType(v, Nullable.GetUnderlyingType(to) ?? to, System.Globalization.CultureInfo.InvariantCulture);
    }
}
