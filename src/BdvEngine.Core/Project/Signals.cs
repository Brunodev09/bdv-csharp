using System.Linq.Expressions;
using System.Reflection;

namespace BdvEngine;

/// <summary>How a connection behaves (Godot's <c>ConnectFlags</c>, same values).</summary>
[Flags]
public enum ConnectFlags
{
    None = 0,
    /// <summary>Call the handler at the end of the frame instead of during <c>Emit</c>.</summary>
    Deferred = 1,
    /// <summary>Saved with the scene (connections declared in a scene file carry it).</summary>
    Persist = 2,
    /// <summary>Disconnect after the first call.</summary>
    OneShot = 4,
}

/// <summary>Marks a C# <c>event</c> on a script as a signal (Godot C#'s <c>[Signal]</c>), so scene files can
/// connect to it and the editor lists it: <c>[Signal] public event Action&lt;int&gt;? HealthChanged;</c>.
/// <see cref="Signal{T}"/> fields are signals without any attribute.</summary>
[AttributeUsage(AttributeTargets.Event | AttributeTargets.Field | AttributeTargets.Property)]
public sealed class SignalAttribute : Attribute
{
}

/// <summary>One connection of a signal to a handler.</summary>
public sealed class SignalConnection
{
    internal SignalConnection(Delegate handler, ConnectFlags flags)
    {
        Handler = handler;
        Flags = flags;
    }

    /// <summary>The delegate called on emit (for file connections, an adapter that calls <see cref="MethodName"/>).</summary>
    public Delegate Handler
    {
        get;
    }
    public ConnectFlags Flags
    {
        get; internal set;
    }
    /// <summary>The object the handler runs on (a script, a node) — what a connection "goes to".</summary>
    public object? Target
    {
        get; internal set;
    }
    /// <summary>Method name for connections made by name (scene files, the editor); else the delegate's method.</summary>
    public string? MethodName
    {
        get; internal set;
    }
    /// <summary>The node the handler lives on, when known (file connections, handlers on scripts).</summary>
    public SimObject? TargetNode
    {
        get; internal set;
    }
    /// <summary>The scene root whose file declared this connection (saved back with that scene). Null for code connections.</summary>
    public SimObject? OwnerScene
    {
        get; internal set;
    }
    /// <summary>Extra arguments appended after the signal's own (Godot <c>binds</c>), for connections made by name.</summary>
    public object?[]? Binds
    {
        get; internal set;
    }

    public string Describe() => $"{(TargetNode?.GetPath() ?? Target?.GetType().Name ?? "?")}::{MethodName ?? Handler.Method.Name}";
}

/// <summary>
/// Base of <see cref="Signal"/> and <see cref="Signal{T}"/>: connection list, flags, introspection. Signals are
/// how a node tells others something happened without knowing who listens (Godot signals).
/// </summary>
public abstract class SignalBase
{
    private readonly List<SignalConnection> _connections = new();
    private int _emitting;

    protected SignalBase(string? name = null, object? owner = null)
    {
        Name = name ?? "signal";
        Owner = owner;
    }

    /// <summary>The signal's name (its field/property name; filled in by <see cref="ClassDB"/> for script fields).</summary>
    public string Name
    {
        get; internal set;
    }
    /// <summary>The object that declares it (a script or a node).</summary>
    public object? Owner
    {
        get; internal set;
    }
    /// <summary>The argument types handlers receive, in order.</summary>
    public abstract Type[] ParameterTypes
    {
        get;
    }
    /// <summary>The delegate type a handler must have (<c>Action</c>, <c>Action&lt;T&gt;</c>…).</summary>
    public abstract Type DelegateType
    {
        get;
    }

    public IReadOnlyList<SignalConnection> Connections => _connections;
    public int ConnectionCount => _connections.Count;

    /// <summary>Connect any delegate of <see cref="DelegateType"/> (tools, file connections).</summary>
    public SignalConnection ConnectDelegate(Delegate handler, ConnectFlags flags = ConnectFlags.None)
    {
        foreach (var c in _connections)
            if (c.Handler.Equals(handler))
            {
                c.Flags |= flags;
                return c;
            }
        var conn = new SignalConnection(handler, flags)
        {
            Target = handler.Target,
            TargetNode = (handler.Target as NodeScript)?.IsAttached == true ? ((NodeScript)handler.Target!).Node : handler.Target as SimObject,
        };
        _connections.Add(conn);
        return conn;
    }

    internal void AddConnection(SignalConnection c) => _connections.Add(c);

    public bool DisconnectDelegate(Delegate handler)
    {
        for (int i = 0; i < _connections.Count; i++)
            if (_connections[i].Handler.Equals(handler))
            {
                _connections.RemoveAt(i);
                return true;
            }
        return false;
    }

    public bool Disconnect(SignalConnection connection) => _connections.Remove(connection);

    /// <summary>Remove every connection whose handler runs on <paramref name="target"/>.</summary>
    public int DisconnectTarget(object target) => _connections.RemoveAll(c => ReferenceEquals(c.Target, target) || ReferenceEquals(c.TargetNode, target));

    public void DisconnectAll() => _connections.Clear();

    public bool IsConnected(Delegate handler) => _connections.Exists(c => c.Handler.Equals(handler));

    /// <summary>Emit with boxed arguments — what tools use (an editor "emit" button). Types must match.</summary>
    public void EmitBoxed(params object?[] args)
    {
        if (args.Length != ParameterTypes.Length)
            throw new ArgumentException($"signal '{Name}' takes {ParameterTypes.Length} argument(s), got {args.Length}");
        Raise(h => h.DynamicInvoke(args));
    }

    /// <summary>Call every live connection. Handlers on freed nodes are dropped (Godot auto-disconnects them);
    /// one-shot connections are removed before their call; deferred ones run at the end of the frame.</summary>
    protected void Raise(Action<Delegate> invoke)
    {
        if (_connections.Count == 0)
            return;
        // Snapshot: a handler may connect/disconnect (or free the emitter) while we iterate.
        var snapshot = _connections.Count == 1 ? new[] { _connections[0] } : _connections.ToArray();
        _emitting++;
        try
        {
            foreach (var c in snapshot)
            {
                if (c.TargetNode is { IsFreed: true })
                {
                    _connections.Remove(c);
                    continue;
                }
                if ((c.Flags & ConnectFlags.OneShot) != 0)
                    _connections.Remove(c);
                if ((c.Flags & ConnectFlags.Deferred) != 0)
                {
                    var h = c.Handler;
                    SceneTree.CallDeferredGlobal(() => invoke(h));
                }
                else
                    invoke(c.Handler);
            }
        }
        finally { _emitting--; }
    }

    public override string ToString() => $"signal {Name}({string.Join(", ", ParameterTypes.Select(t => t.Name))}) — {_connections.Count} connection(s)";
}

/// <summary>A signal without arguments: <c>public readonly Signal Died = new();</c> → <c>Died.Emit()</c>,
/// <c>Died.Connect(OnDied)</c>.</summary>
public sealed class Signal : SignalBase
{
    public Signal()
    {
    }
    public Signal(string name, object? owner = null) : base(name, owner) { }
    public override Type[] ParameterTypes => Type.EmptyTypes;
    public override Type DelegateType => typeof(Action);
    public SignalConnection Connect(Action handler, ConnectFlags flags = ConnectFlags.None) => ConnectDelegate(handler, flags);
    public bool Disconnect(Action handler) => DisconnectDelegate(handler);
    public void Emit() => Raise(static h => ((Action)h)());
}

/// <summary>A signal with one argument: <c>public readonly Signal&lt;int&gt; HealthChanged = new();</c>.</summary>
public sealed class Signal<T1> : SignalBase
{
    public Signal()
    {
    }
    public Signal(string name, object? owner = null) : base(name, owner) { }
    public override Type[] ParameterTypes => new[] { typeof(T1) };
    public override Type DelegateType => typeof(Action<T1>);
    public SignalConnection Connect(Action<T1> handler, ConnectFlags flags = ConnectFlags.None) => ConnectDelegate(handler, flags);
    public bool Disconnect(Action<T1> handler) => DisconnectDelegate(handler);
    public void Emit(T1 a) => Raise(h => ((Action<T1>)h)(a));
}

public sealed class Signal<T1, T2> : SignalBase
{
    public Signal()
    {
    }
    public Signal(string name, object? owner = null) : base(name, owner) { }
    public override Type[] ParameterTypes => new[] { typeof(T1), typeof(T2) };
    public override Type DelegateType => typeof(Action<T1, T2>);
    public SignalConnection Connect(Action<T1, T2> handler, ConnectFlags flags = ConnectFlags.None) => ConnectDelegate(handler, flags);
    public bool Disconnect(Action<T1, T2> handler) => DisconnectDelegate(handler);
    public void Emit(T1 a, T2 b) => Raise(h => ((Action<T1, T2>)h)(a, b));
}

public sealed class Signal<T1, T2, T3> : SignalBase
{
    public Signal()
    {
    }
    public Signal(string name, object? owner = null) : base(name, owner) { }
    public override Type[] ParameterTypes => new[] { typeof(T1), typeof(T2), typeof(T3) };
    public override Type DelegateType => typeof(Action<T1, T2, T3>);
    public SignalConnection Connect(Action<T1, T2, T3> handler, ConnectFlags flags = ConnectFlags.None) => ConnectDelegate(handler, flags);
    public bool Disconnect(Action<T1, T2, T3> handler) => DisconnectDelegate(handler);
    public void Emit(T1 a, T2 b, T3 c) => Raise(h => ((Action<T1, T2, T3>)h)(a, b, c));
}

/// <summary>A signal as declared on a type — what <see cref="ClassDB.SignalsOf"/> returns and the editor lists.</summary>
public sealed class SignalInfo
{
    public required string Name
    {
        get; init;
    }
    /// <summary>"field" (<see cref="Signal{T}"/> field/property) or "event" (<c>[Signal] event</c>).</summary>
    public required string Kind
    {
        get; init;
    }
    public required Type[] ParameterTypes
    {
        get; init;
    }
    public required Type DelegateType
    {
        get; init;
    }
    public required Type DeclaringType
    {
        get; init;
    }
    internal MemberInfo Member { get; init; } = null!;

    /// <summary>The live <see cref="SignalBase"/> on <paramref name="owner"/> (null for event signals).</summary>
    public SignalBase? Get(object owner)
    {
        var s = Member switch
        {
            FieldInfo f => f.GetValue(owner) as SignalBase,
            PropertyInfo p => p.GetValue(owner) as SignalBase,
            _ => null,
        };
        if (s != null)
        {
            s.Name = Name;
            s.Owner ??= owner;
        }
        return s;
    }

    /// <summary>Connect a delegate of <see cref="DelegateType"/> to this signal on <paramref name="owner"/>.</summary>
    public SignalConnection Connect(object owner, Delegate handler, ConnectFlags flags = ConnectFlags.None)
    {
        if (Get(owner) is { } sig)
            return sig.ConnectDelegate(handler, flags);
        var ev = (EventInfo)Member;
        if ((flags & (ConnectFlags.OneShot | ConnectFlags.Deferred)) != 0)
            Console.Error.WriteLine($"[signal] {DeclaringType.Name}.{Name}: event signals ignore OneShot/Deferred — use a Signal<T> field for those.");
        ev.AddEventHandler(owner, handler);
        return new SignalConnection(handler, flags) { Target = handler.Target };
    }

    /// <summary>Remove a connection made through <see cref="Connect"/>.</summary>
    public void Disconnect(object owner, SignalConnection connection)
    {
        if (Get(owner) is { } sig)
        {
            sig.Disconnect(connection);
            return;
        }
        ((EventInfo)Member).RemoveEventHandler(owner, connection.Handler);
    }

    /// <summary>The current connections on <paramref name="owner"/>. For event signals, read from the event's
    /// backing delegate (method + target; no flags).</summary>
    public IReadOnlyList<SignalConnection> Connections(object owner)
    {
        if (Get(owner) is { } sig)
            return sig.Connections;
        var field = DeclaringType.GetField(Name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (field?.GetValue(owner) is not Delegate d)
            return Array.Empty<SignalConnection>();
        return d.GetInvocationList().Select(h => new SignalConnection(h, ConnectFlags.None) { Target = h.Target }).ToList();
    }

    /// <summary>Emit with boxed arguments (tools).</summary>
    public void Emit(object owner, params object?[] args)
    {
        if (Get(owner) is { } sig)
        {
            sig.EmitBoxed(args);
            return;
        }
        var field = DeclaringType.GetField(Name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        (field?.GetValue(owner) as Delegate)?.DynamicInvoke(args);
    }
}

/// <summary>
/// Connect signals by NAME — what scene files (<c>"connections"</c>) and the editor do. From code, prefer the
/// typed <c>player.HealthChanged.Connect(OnHealth)</c>.
/// </summary>
public static class Signals
{
    // 2026-11-17 (BdvEngine.Core): the signal reflection — ClassDB.SignalsOf (BdvEngine) forwards here.
    private static readonly Dictionary<Type, SignalInfo[]> _declared = new();

    /// <summary>The signals <paramref name="t"/> declares: <see cref="SignalBase"/> fields/properties and
    /// <c>[Signal] event</c>s (inherited included), in declaration order.</summary>
    public static IReadOnlyList<SignalInfo> Declared(Type t)
    {
        lock (_declared)
        {
            if (_declared.TryGetValue(t, out var cached))
                return cached;
            var list = new List<SignalInfo>();
            var chain = new List<Type>();
            for (var ty = t; ty != null && ty != typeof(object); ty = ty.BaseType)
                chain.Insert(0, ty);
            foreach (var ty in chain)
            {
                foreach (var m in ty.GetMembers(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                             .OrderBy(m => m.MetadataToken))
                {
                    Type? mt = m switch
                    {
                        FieldInfo f => f.FieldType,
                        PropertyInfo p when p.GetIndexParameters().Length == 0 => p.PropertyType,
                        _ => null
                    };
                    if (mt != null && typeof(SignalBase).IsAssignableFrom(mt))
                    {
                        if (m is FieldInfo fi && !fi.IsPublic && !fi.IsDefined(typeof(SignalAttribute)))
                            continue;   // private backing fields
                        if (m is PropertyInfo pi && pi.GetMethod?.IsPublic != true)
                            continue;
                        var (pars, del) = SignalShape(mt);
                        list.Add(new SignalInfo { Name = m.Name, Kind = "field", ParameterTypes = pars, DelegateType = del, DeclaringType = t, Member = m });
                    }
                    else if (m is EventInfo ev && ev.IsDefined(typeof(SignalAttribute)) && ev.EventHandlerType != null)
                    {
                        var inv = ev.EventHandlerType.GetMethod("Invoke")!;
                        list.Add(new SignalInfo
                        {
                            Name = ev.Name,
                            Kind = "event",
                            DeclaringType = t,
                            Member = ev,
                            DelegateType = ev.EventHandlerType,
                            ParameterTypes = inv.GetParameters().Select(p => p.ParameterType).ToArray(),
                        });
                    }
                }
            }
            var arr = list.ToArray();
            _declared[t] = arr;
            return arr;
        }
    }

    private static (Type[] Params, Type Delegate) SignalShape(Type signalType)
    {
        if (!signalType.IsGenericType)
            return (Type.EmptyTypes, typeof(Action));
        var args = signalType.GetGenericArguments();
        var del = args.Length switch
        {
            1 => typeof(Action<>).MakeGenericType(args),
            2 => typeof(Action<,>).MakeGenericType(args),
            3 => typeof(Action<,,>).MakeGenericType(args),
            _ => typeof(Delegate),
        };
        return (args, del);
    }


    /// <summary>Find a signal on a node: its scripts first (in order), then the node's built-in signals
    /// (<c>TreeEntered</c>, <c>TreeExiting</c>, <c>TreeExited</c>, <c>Ready</c>, <c>ChildEnteredTree</c>,
    /// <c>ChildExitingTree</c>). Returns the declaring object and the signal info.</summary>
    public static (object Owner, SignalInfo Info)? Find(SimObject node, string signal)
    {
        foreach (var s in node.Scripts)
            foreach (var si in Declared(s.GetType()))
                if (si.Name == signal)
                    return (s, si);
        foreach (var si in Declared(typeof(SimObject)))
            if (si.Name == signal || (signal == "Ready" && si.Name == "ReadySignal"))
                return (node, si);
        return null;
    }

    /// <summary>Every signal available on a node (scripts' then built-ins) with its owner — the editor's list.</summary>
    public static IEnumerable<(object Owner, SignalInfo Info)> On(SimObject node)
    {
        foreach (var s in node.Scripts)
            foreach (var si in Declared(s.GetType()))
                yield return (s, si);
        foreach (var si in Declared(typeof(SimObject)))
            yield return (node, si);
    }

    /// <summary>Find a method callable by name on a node: its scripts first, then the node itself
    /// (e.g. <c>QueueFree</c>). The method may take the signal's arguments, a prefix of them, or none.</summary>
    public static (object Target, MethodInfo Method)? FindMethod(SimObject node, string method, Type[] signalArgs, int bindCount = 0)
    {
        foreach (var s in node.Scripts)
            if (PickMethod(s.GetType(), method, signalArgs, bindCount) is { } m)
                return (s, m);
        if (PickMethod(typeof(SimObject), method, signalArgs, bindCount) is { } nm)
            return (node, nm);
        return null;
    }

    /// <summary>Methods on <paramref name="node"/> (its scripts, then the node) a signal of <paramref name="signal"/>'s
    /// shape can call — the editor's "pick a method" list.</summary>
    public static IEnumerable<(object Target, MethodInfo Method)> CompatibleMethods(SimObject node, SignalInfo signal)
    {
        IEnumerable<(object, MethodInfo)> Of(object target, Type t, bool declaredOnlyPublic)
        {
            var flags = BindingFlags.Instance | BindingFlags.Public | (declaredOnlyPublic ? BindingFlags.DeclaredOnly : BindingFlags.NonPublic);
            foreach (var m in t.GetMethods(flags))
            {
                if (m.IsSpecialName || m.IsGenericMethodDefinition || m.DeclaringType == typeof(object) || m.DeclaringType == typeof(NodeScript))
                    continue;
                var ps = m.GetParameters();
                if (ps.Length > signal.ParameterTypes.Length)
                    continue;
                bool ok = true;
                for (int i = 0; i < ps.Length && ok; i++)
                    ok = Accepts(ps[i].ParameterType, signal.ParameterTypes[i]);
                if (ok)
                    yield return (target, m);
            }
        }
        foreach (var s in node.Scripts)
        foreach (var x in Of(s, s.GetType(), false))
            yield return x;
        foreach (var x in Of(node, typeof(SimObject), true))
            yield return x;
    }

    private static MethodInfo? PickMethod(Type t, string name, Type[] signalArgs, int bindCount)
    {
        MethodInfo? best = null;
        bool bestExact = false;
        for (var type = t; type != null && type != typeof(object); type = type.BaseType)
            foreach (var m in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (m.Name != name || m.IsGenericMethodDefinition)
                    continue;
                var ps = m.GetParameters();
                int fromSignal = ps.Length - bindCount;
                if (fromSignal < 0 || fromSignal > signalArgs.Length)
                    continue;
                bool ok = true, exact = true;
                for (int i = 0; i < fromSignal && ok; i++)
                {
                    ok = Accepts(ps[i].ParameterType, signalArgs[i]);
                    exact &= ps[i].ParameterType.IsAssignableFrom(signalArgs[i]);
                }
                if (!ok)
                    continue;
                // prefer the fullest match, then exact parameter types over converted numbers
                if (best == null || ps.Length > best.GetParameters().Length || (ps.Length == best.GetParameters().Length && exact && !bestExact))
                {
                    best = m;
                    bestExact = exact;
                }
            }
        return best;
    }

    /// <summary>Can a handler parameter of type <paramref name="param"/> take a signal argument of type <paramref name="arg"/>?
    /// Assignable types, and any number (or enum) for a number parameter — a TypeScript script's handler takes JS numbers
    /// (double) for a C# <c>Signal&lt;int&gt;</c>, a C# handler may take int for a TS script's <c>Signal&lt;number&gt;</c>
    /// (converted like a C# cast).</summary>
    internal static bool Accepts(Type param, Type arg)
    {
        if (param.IsAssignableFrom(arg))
            return true;
        static bool Num(Type t)
        {
            var u = Nullable.GetUnderlyingType(t) ?? t;
            return u.IsEnum || (u.IsPrimitive && u != typeof(bool) && u != typeof(char) && u != typeof(IntPtr) && u != typeof(UIntPtr));
        }
        return Num(param) && Num(arg);
    }

    /// <summary>Connect <paramref name="from"/>'s signal to a method on <paramref name="to"/>, by name. Throws with
    /// what IS available when either side doesn't resolve.</summary>
    public static SignalConnection Connect(SimObject from, string signal, SimObject to, string method,
                                           ConnectFlags flags = ConnectFlags.None, object?[]? binds = null)
    {
        var src = Find(from, signal) ?? throw new InvalidOperationException(
            $"no signal '{signal}' on {from.GetPath()} (available: {string.Join(", ", On(from).Select(x => x.Info.Name))})");
        var (owner, info) = src;
        int bindCount = binds?.Length ?? 0;
        var tgt = FindMethod(to, method, info.ParameterTypes, bindCount) ?? throw new InvalidOperationException(
            $"no method '{method}' on {to.GetPath()} taking ({string.Join(", ", info.ParameterTypes.Select(t => t.Name))}) or a prefix of them" +
            $"{(bindCount > 0 ? $" + {bindCount} bound arg(s)" : "")} (scripts: {string.Join(", ", to.Scripts.Select(s => s.GetType().Name).DefaultIfEmpty("none"))})");
        var handler = BuildAdapter(info.DelegateType, info.ParameterTypes, tgt.Target, tgt.Method, binds);
        var conn = info.Connect(owner, handler, flags);
        conn.Target = tgt.Target;
        conn.TargetNode = to;
        conn.MethodName = method;
        conn.Binds = binds;
        return conn;
    }

    /// <summary>Remove a by-name connection (the editor's "disconnect"). Returns false when not connected.</summary>
    public static bool Disconnect(SimObject from, string signal, SimObject to, string method)
    {
        if (Find(from, signal) is not { } src)
            return false;
        var (owner, info) = src;
        foreach (var c in info.Connections(owner).ToList())
            if (ReferenceEquals(c.TargetNode, to) && c.MethodName == method)
            {
                info.Disconnect(owner, c);
                return true;
            }
        return false;
    }

    /// <summary>Every connection leaving <paramref name="node"/> (all its signals), with the signal name.
    /// <paramref name="allocate"/> false skips the node's built-in signals nobody has touched yet.</summary>
    public static IEnumerable<(string Signal, SignalConnection Connection)> ConnectionsFrom(SimObject node, bool allocate = true)
    {
        foreach (var s in node.Scripts)
            foreach (var info in Declared(s.GetType()))
                foreach (var c in info.Connections(s))
                    yield return (info.Name, c);
        if (allocate)
        {
            foreach (var info in Declared(typeof(SimObject)))
                foreach (var c in info.Connections(node))
                    yield return (info.Name, c);
        }
        else
            foreach (var (name, sig) in node.AllocatedBuiltinSignals())
                foreach (var c in sig.Connections)
                    yield return (name, c);
    }

    /// <summary>A signal argument converted to a handler's parameter type (enums through their underlying type: an enum
    /// signal into a TypeScript number parameter).</summary>
    private static Expression ConvertArg(Expression e, Type to)
    {
        if (e.Type == to)
            return e;
        var from = Nullable.GetUnderlyingType(e.Type) ?? e.Type;
        var tu = Nullable.GetUnderlyingType(to) ?? to;
        if (from.IsEnum && !tu.IsEnum && tu.IsPrimitive)
            return Expression.Convert(Expression.Convert(e, Enum.GetUnderlyingType(from)), to);
        if (tu.IsEnum && !from.IsEnum && from.IsPrimitive)
            return Expression.Convert(Expression.Convert(e, Enum.GetUnderlyingType(tu)), to);
        return Expression.Convert(e, to);
    }

    /// <summary>A delegate of <paramref name="delegateType"/> that calls <paramref name="method"/> on
    /// <paramref name="target"/> with the first parameters it accepts, plus <paramref name="binds"/>.</summary>
    internal static Delegate BuildAdapter(Type delegateType, Type[] signalArgs, object target, MethodInfo method, object?[]? binds)
    {
        var ps = method.GetParameters();
        int bindCount = binds?.Length ?? 0;
        if (bindCount == 0 && ps.Length == signalArgs.Length && method.ReturnType == typeof(void)
            && ps.Select(p => p.ParameterType).SequenceEqual(signalArgs))
            return Delegate.CreateDelegate(delegateType, target, method);
        var lambdaParams = signalArgs.Select((t, i) => Expression.Parameter(t, "a" + i)).ToArray();
        var callArgs = new List<Expression>();
        for (int i = 0; i < ps.Length - bindCount; i++)
            callArgs.Add(ConvertArg(lambdaParams[i], ps[i].ParameterType));
        for (int i = 0; i < bindCount; i++)
            callArgs.Add(Expression.Convert(Expression.Constant(binds![i], typeof(object)), ps[ps.Length - bindCount + i].ParameterType));
        Expression call = Expression.Call(Expression.Constant(target), method, callArgs);
        if (method.ReturnType != typeof(void))
            call = Expression.Block(typeof(void), call);
        return Expression.Lambda(delegateType, call, lambdaParams).Compile();
    }
}
