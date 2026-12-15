// [malleus-demons] BdvEngine.AI — the engine's general game-AI core (docs/native/ai.md, gate tools/check_ai.cs): a typed
// blackboard of facts that age, utility selection, an arbiter that owns pacing and exclusive channels, and a gaze lock that
// tells when the player's view settles on something. Written for MALLEUS's demons (REQUESTS #221); nothing here knows them.
using System.Numerics;

namespace BdvEngine.AI;

/// <summary>A typed blackboard key. Keys are global (one id per name and type), so many boards can share them; make them once
/// (<c>static readonly</c>) and read and write with them every frame without hashing a string.</summary>
public readonly struct BbKey<T>
{
    public readonly int Id; public readonly string Name;
    internal BbKey(int id, string name)
    {
        Id = id;
        Name = name;
    }
    public override string ToString() => Name;
}

/// <summary>Makes <see cref="BbKey{T}"/>s (thread-safe; the same name and type give the same key).</summary>
public static class BbKeys
{
    private static readonly Dictionary<(string, Type), int> _ids = new();
    private static readonly List<string> _names = new();
    public static BbKey<T> Of<T>(string name)
    {
        lock (_ids)
        {
            if (!_ids.TryGetValue((name, typeof(T)), out int id))
            {
                id = _names.Count;
                _ids[(name, typeof(T))] = id;
                _names.Add(name);
            }
            return new BbKey<T>(id, name);
        }
    }
    public static string NameOf(int id)
    {
        lock (_ids)
            return id >= 0 && id < _names.Count ? _names[id] : "?";
    }
    public static int Count
    {
        get
        {
            lock (_ids)
                return _names.Count;
        }
    }
}

/// <summary>One fact on a board: its value, when it was learned (the host's clock), how sure the holder was then (0..1), and
/// who told it (a small int the host gives its sources: sight, hearing, a crow …).</summary>
public struct Fact<T>
{
    public T Value; public double Time; public float Confidence; public int Source; public bool Has;
    /// <summary>How sure the holder is now: the confidence it had, halved every <paramref name="halfLife"/> seconds since.</summary>
    public readonly float Now(double now, double halfLife) => !Has ? 0 : halfLife <= 0 ? Confidence : (float)(Confidence * Math.Pow(0.5, Math.Max(0, now - Time) / halfLife));
    public readonly double Age(double now) => Has ? now - Time : double.PositiveInfinity;
}

/// <summary>
/// A blackboard: what one agent (or a group) knows, as typed facts that age. Reads and writes are array lookups (no allocation
/// once a key has been written on this board's type table); <see cref="Version"/> counts the writes, so a planner can tell
/// "something changed" without diffing. Facts carry their time and confidence: <see cref="Fact{T}.Now"/> fades them, so an old
/// sighting is a guess, and a fresh one is knowledge — an agent never "knows" more than it was told.
/// </summary>
public sealed class Blackboard
{
    private static int _boards;
    private readonly int _index;
    public string Name;
    /// <summary>Writes so far (any key).</summary>
    public int Version
    {
        get; private set;
    }

    public Blackboard(string name = "")
    {
        Name = name;
        _index = Interlocked.Increment(ref _boards) - 1;
    }

    private static class Store<T>
    {
        public static Fact<T>[]?[] Boards = new Fact<T>[]?[4];
    }
    private ref Fact<T> Slot<T>(BbKey<T> key, bool grow)
    {
        var boards = Store<T>.Boards;
        if (_index >= boards.Length)
        {
            if (!grow)
                return ref Unsafe.NullRef<Fact<T>>();
            lock (typeof(Store<T>))
            {
                if (_index >= Store<T>.Boards.Length)
                    Array.Resize(ref Store<T>.Boards, Math.Max(_index + 1, Store<T>.Boards.Length * 2));
                boards = Store<T>.Boards;
            }
        }
        var arr = boards[_index];
        if (arr == null || key.Id >= arr.Length)
        {
            if (!grow)
                return ref Unsafe.NullRef<Fact<T>>();
            var n = new Fact<T>[Math.Max(key.Id + 1, Math.Max(8, (arr?.Length ?? 0) * 2))];
            if (arr != null)
                Array.Copy(arr, n, arr.Length);
            boards[_index] = arr = n;
        }
        return ref arr[key.Id];
    }

    /// <summary>Write a fact (now = the host's clock, in seconds of whatever clock it keeps consistently).</summary>
    public void Set<T>(BbKey<T> key, T value, double now, float confidence = 1, int source = 0)
    {
        ref var f = ref Slot(key, true);
        f.Value = value;
        f.Time = now;
        f.Confidence = Math.Clamp(confidence, 0, 1);
        f.Source = source;
        f.Has = true;
        Version++;
    }
    /// <summary>Write only if the new fact is at least as sure, now, as the old one is (a rumour does not overwrite a sighting).</summary>
    public bool Offer<T>(BbKey<T> key, T value, double now, float confidence, double halfLife, int source = 0)
    {
        ref var f = ref Slot(key, true);
        if (f.Has && f.Now(now, halfLife) > confidence)
            return false;
        f.Value = value;
        f.Time = now;
        f.Confidence = Math.Clamp(confidence, 0, 1);
        f.Source = source;
        f.Has = true;
        Version++;
        return true;
    }
    /// <summary>The fact (Has = false when never written).</summary>
    public Fact<T> Get<T>(BbKey<T> key)
    {
        ref var f = ref Slot(key, false);
        return Unsafe.IsNullRef(ref f) ? default : f;
    }
    public bool TryGet<T>(BbKey<T> key, out T value)
    {
        ref var f = ref Slot(key, false);
        if (Unsafe.IsNullRef(ref f) || !f.Has)
        {
            value = default!;
            return false;
        }
        value = f.Value;
        return true;
    }
    public T GetOr<T>(BbKey<T> key, T fallback) => TryGet(key, out var v) ? v : fallback;
    public bool Has<T>(BbKey<T> key)
    {
        ref var f = ref Slot(key, false);
        return !Unsafe.IsNullRef(ref f) && f.Has;
    }
    public void Forget<T>(BbKey<T> key)
    {
        ref var f = ref Slot(key, false);
        if (!Unsafe.IsNullRef(ref f) && f.Has)
        {
            f = default;
            Version++;
        }
    }
    /// <summary>How sure it is of the fact now (0 when unknown).</summary>
    public float Sure<T>(BbKey<T> key, double now, double halfLife)
    {
        ref var f = ref Slot(key, false);
        return Unsafe.IsNullRef(ref f) ? 0 : f.Now(now, halfLife);
    }
    public double Age<T>(BbKey<T> key, double now)
    {
        ref var f = ref Slot(key, false);
        return Unsafe.IsNullRef(ref f) ? double.PositiveInfinity : f.Age(now);
    }

    /// <summary>Add to a numeric fact (a count, a grudge, a habit's weight), keeping its confidence; returns the new value.</summary>
    public double Add(BbKey<double> key, double delta, double now, int source = 0)
    {
        ref var f = ref Slot(key, true);
        f.Value = (f.Has ? f.Value : 0) + delta;
        f.Time = now;
        if (!f.Has)
            f.Confidence = 1;
        f.Source = source;
        f.Has = true;
        Version++;
        return f.Value;
    }
}

/// <summary>A belief about where something is: the last place it was known to be, how sure (fading), and how fast it moves —
/// so the uncertainty grows with time (radius = speed × age). The answer to "where do I think he is?", not "where is he?".</summary>
public static class Belief
{
    /// <summary>How far it may have gone since it was known there (m): its speed × the age of the fact, capped.</summary>
    public static float Radius(in Fact<Vector3> f, double now, float speed, float cap = 1e6f) => !f.Has ? cap : MathF.Min(cap, (float)Math.Max(0, now - f.Time) * speed);
}

internal static class Unsafe
{
    public static ref T NullRef<T>() => ref System.Runtime.CompilerServices.Unsafe.NullRef<T>();
    public static bool IsNullRef<T>(ref T r) => System.Runtime.CompilerServices.Unsafe.IsNullRef(ref r);
}
