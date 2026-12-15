// [wyrdmark-physics] Contact events: the engine's own Jolt contact listener (raw body pointers — no managed object per callback,
// nothing allocated while Jolt runs), events buffered from Jolt's worker threads, sorted (deterministic order whatever the
// threads did), then dispatched on the stepping thread. Sensors get per-body-pair enter / exit on top.
using System.Numerics;
using System.Runtime.InteropServices;
using JoltPhysicsSharp;

namespace BdvEngine.Physics3D;

public enum ContactPhase : byte
{
    Began, Ended
}

/// <summary>A contact that began or ended this step between two bodies, at least one of which reports contacts
/// (<see cref="RigidBodyDesc.ReportContacts"/>) or is a sensor. <see cref="A"/> has the lower id; <see cref="Normal"/> points from
/// A to B. <see cref="ImpactSpeed"/> is the approach speed along the normal when it began (m/s: impact sounds, fall damage).
/// Compound bodies report one contact per touching child (<see cref="SubShapeA"/> / <see cref="SubShapeB"/>).</summary>
public struct ContactEvent
{
    public BodyHandle A, B;
    public ContactPhase Phase;
    public bool Sensor;
    public Vector3 Point, Normal;
    public float ImpactSpeed, Penetration;
    public uint SubShapeA, SubShapeB;
    public ulong UserDataA, UserDataB;
    /// <summary>The body that is not <paramref name="self"/>.</summary>
    public readonly BodyHandle Other(BodyHandle self) => A.Raw == self.Raw ? B : A;
    public readonly bool Involves(BodyHandle b) => A.Raw == b.Raw || B.Raw == b.Raw;
}

public delegate void ContactHandler(PhysicsWorld3D world, in ContactEvent e);
public delegate void SensorHandler(PhysicsWorld3D world, BodyHandle sensor, BodyHandle other);

public sealed unsafe partial class PhysicsWorld3D
{
    private ContactEvent[] _cap = Array.Empty<ContactEvent>();
    private int _capCount, _capDropped;
    private ContactEvent[] _events = Array.Empty<ContactEvent>();
    private int _eventCount;
    private nint _listener;
    private readonly Dictionary<ulong, int> _sensorPairs = new();
    private readonly List<ulong> _pairScratch = new();

    /// <summary>This step's contact events (sorted: began before ended, then by body ids). Valid until the next step.</summary>
    public ReadOnlySpan<ContactEvent> Contacts => _events.AsSpan(0, _eventCount);
    /// <summary>Raised for every began / ended contact after each step (stepping thread).</summary>
    public event ContactHandler? ContactBegan, ContactEnded;
    /// <summary>A body entered / left a sensor (once per body pair, however many children of a compound touch).</summary>
    public event SensorHandler? SensorEntered, SensorExited;

    private static int s_procsSet;
    private static JoltNative.ContactListenerProcs* s_contactProcs;
    private static void SetGlobalProcs()
    {
        // joltc's listener procs are process-wide: every world's listener (and the binding's own, unused) calls these, which
        // find their world from the listener's user data. Set again after each PhysicsSystem: never trust an earlier setter.
        // joltc keeps the POINTER to the table (not a copy): it lives in native memory for the process's lifetime
        if (s_contactProcs == null)
            s_contactProcs = (JoltNative.ContactListenerProcs*)NativeMemory.AllocZeroed((nuint)sizeof(JoltNative.ContactListenerProcs));
        s_contactProcs->OnContactValidate = &OnValidate;
        s_contactProcs->OnContactAdded = &OnAdded;
        s_contactProcs->OnContactPersisted = &OnPersisted;
        s_contactProcs->OnContactRemoved = &OnRemoved;
        JoltNative.JPH_ContactListener_SetProcs(s_contactProcs);
        Interlocked.Exchange(ref s_procsSet, 1);
    }

    private void InitContacts(int capacity)
    {
        _cap = new ContactEvent[Math.Max(64, capacity)];
        _events = new ContactEvent[_cap.Length];
        SetGlobalProcs();
        _listener = JoltNative.JPH_ContactListener_Create(Slot + 1);
        JoltNative.JPH_PhysicsSystem_SetContactListener(Sys, _listener);
        // the binding hangs its own body-activation listener on every system (managed callbacks each time a body sleeps or
        // wakes): nothing in the engine needs it
        JoltNative.JPH_PhysicsSystem_SetBodyActivationListener(Sys, 0);
    }
    private void DisposeContacts()
    {
        if (_listener != 0)
        {
            JoltNative.JPH_PhysicsSystem_SetContactListener(Sys, 0);
            JoltNative.JPH_ContactListener_Destroy(_listener);
            _listener = 0;
        }
    }

    private void BeginContactCapture()
    {
        _capCount = 0;
        _capDropped = 0;
    }

    private static PhysicsWorld3D? WorldOf(nint ctx)
    {
        int slot = (int)ctx - 1;
        var ws = s_worlds;
        return (uint)slot < (uint)ws.Length ? ws[slot] : null;
    }

    [UnmanagedCallersOnly]
    private static uint OnValidate(nint ctx, nint b1, nint b2, Vector3* baseOffset, CollideShapeResult* r) => 0;   // AcceptAllContactsForThisBodyPair

    [UnmanagedCallersOnly]
    private static void OnAdded(nint ctx, nint b1, nint b2, nint manifold, ContactSettings* settings)
    {
        var w = WorldOf(ctx);
        if (w == null)
            return;
        uint id1 = JoltNative.JPH_Body_GetID(b1), id2 = JoltNative.JPH_Body_GetID(b2);
        var rec = w.Rec;
        int i1 = (int)(id1 & 0x7FFFFF), i2 = (int)(id2 & 0x7FFFFF);
        BodyFlags f1 = i1 < rec.Length ? rec[i1].Flags : 0, f2 = i2 < rec.Length ? rec[i2].Flags : 0;
        if (((f1 | f2) & BodyFlags.CharacterProxy) != 0 && w.ProxyIgnores(i1, i2, f1, f2, id1, id2))
            settings->IsSensor = new Bool32(1);
        if (((f1 | f2) & (BodyFlags.ReportContacts | BodyFlags.Sensor)) == 0)
            return;
        int slot = Interlocked.Increment(ref w._capCount) - 1;
        if (slot >= w._cap.Length)
        {
            Interlocked.Increment(ref w._capDropped);
            return;
        }
        ref var e = ref w._cap[slot];
        Vector3 n, p;
        JoltNative.JPH_ContactManifold_GetWorldSpaceNormal(manifold, &n);
        uint np = JoltNative.JPH_ContactManifold_GetPointCount(manifold);
        if (np > 0)
            JoltNative.JPH_ContactManifold_GetWorldSpaceContactPointOn1(manifold, 0, &p);
        else
            p = default;
        Vector3 v1, v2;
        JoltNative.JPH_Body_GetPointVelocity(b1, &p, &v1);
        JoltNative.JPH_Body_GetPointVelocity(b2, &p, &v2);
        float speed = Vector3.Dot(v1 - v2, n);
        bool swap = id1 > id2;
        e.A = new BodyHandle(swap ? id2 : id1);
        e.B = new BodyHandle(swap ? id1 : id2);
        e.Phase = ContactPhase.Began;
        e.Sensor = ((f1 | f2) & BodyFlags.Sensor) != 0;
        e.Point = p;
        e.Normal = swap ? -n : n;
        e.ImpactSpeed = speed > 0 ? speed : 0;
        e.Penetration = JoltNative.JPH_ContactManifold_GetPenetrationDepth(manifold);
        uint ss1 = JoltNative.JPH_ContactManifold_GetSubShapeID1(manifold), ss2 = JoltNative.JPH_ContactManifold_GetSubShapeID2(manifold);
        e.SubShapeA = swap ? ss2 : ss1;
        e.SubShapeB = swap ? ss1 : ss2;
        e.UserDataA = 0;
        e.UserDataB = 0;
    }

    [UnmanagedCallersOnly]
    private static void OnPersisted(nint ctx, nint b1, nint b2, nint manifold, ContactSettings* settings)
    {
        var w = WorldOf(ctx);
        if (w == null)
            return;
        var rec = w.Rec;
        uint id1 = JoltNative.JPH_Body_GetID(b1), id2 = JoltNative.JPH_Body_GetID(b2);
        int i1 = (int)(id1 & 0x7FFFFF), i2 = (int)(id2 & 0x7FFFFF);
        BodyFlags f1 = i1 < rec.Length ? rec[i1].Flags : 0, f2 = i2 < rec.Length ? rec[i2].Flags : 0;
        if (((f1 | f2) & BodyFlags.CharacterProxy) != 0 && w.ProxyIgnores(i1, i2, f1, f2, id1, id2))
            settings->IsSensor = new Bool32(1);
    }

    [UnmanagedCallersOnly]
    private static void OnRemoved(nint ctx, SubShapeIDPair* pair)
    {
        var w = WorldOf(ctx);
        if (w == null)
            return;
        uint id1 = pair->Body1ID.ID, id2 = pair->Body2ID.ID;
        var rec = w.Rec;
        int i1 = (int)(id1 & 0x7FFFFF), i2 = (int)(id2 & 0x7FFFFF);
        BodyFlags f1 = i1 < rec.Length && rec[i1].Id == id1 ? rec[i1].Flags : 0, f2 = i2 < rec.Length && rec[i2].Id == id2 ? rec[i2].Flags : 0;
        if (((f1 | f2) & (BodyFlags.ReportContacts | BodyFlags.Sensor)) == 0)
            return;
        int slot = Interlocked.Increment(ref w._capCount) - 1;
        if (slot >= w._cap.Length)
        {
            Interlocked.Increment(ref w._capDropped);
            return;
        }
        ref var e = ref w._cap[slot];
        bool swap = id1 > id2;
        e = default;
        e.A = new BodyHandle(swap ? id2 : id1);
        e.B = new BodyHandle(swap ? id1 : id2);
        e.Phase = ContactPhase.Ended;
        e.Sensor = ((f1 | f2) & BodyFlags.Sensor) != 0;
        e.SubShapeA = swap ? pair->SubShapeID2 : pair->SubShapeID1;
        e.SubShapeB = swap ? pair->SubShapeID1 : pair->SubShapeID2;
    }

    // a total order over the events (every field breaks ties: the result never depends on the order the threads reported them)
    private static int Order(in ContactEvent x, in ContactEvent y)
    {
        int c = ((byte)x.Phase).CompareTo((byte)y.Phase);
        if (c != 0)
            return c;   // (an enum's CompareTo boxes both sides)
        c = x.A.Raw.CompareTo(y.A.Raw);
        if (c != 0)
            return c;
        c = x.B.Raw.CompareTo(y.B.Raw);
        if (c != 0)
            return c;
        c = x.SubShapeA.CompareTo(y.SubShapeA);
        if (c != 0)
            return c;
        c = x.SubShapeB.CompareTo(y.SubShapeB);
        if (c != 0)
            return c;
        c = BitConverter.SingleToInt32Bits(x.Point.X).CompareTo(BitConverter.SingleToInt32Bits(y.Point.X));
        if (c != 0)
            return c;
        c = BitConverter.SingleToInt32Bits(x.Point.Y).CompareTo(BitConverter.SingleToInt32Bits(y.Point.Y));
        if (c != 0)
            return c;
        c = BitConverter.SingleToInt32Bits(x.Point.Z).CompareTo(BitConverter.SingleToInt32Bits(y.Point.Z));
        if (c != 0)
            return c;
        return BitConverter.SingleToInt32Bits(x.ImpactSpeed).CompareTo(BitConverter.SingleToInt32Bits(y.ImpactSpeed));
    }
    /// <summary>In-place heap sort (allocation-free; the BCL's Span.Sort boxes a comparer and rents helpers).</summary>
    private static void SortEvents(Span<ContactEvent> a)
    {
        int n = a.Length;
        if (n < 2)
            return;
        if (n <= 16)
        {
            for (int i = 1; i < n; i++)
            {
                var v = a[i];
                int j = i - 1;
                while (j >= 0 && Order(in a[j], in v) > 0)
                {
                    a[j + 1] = a[j];
                    j--;
                }
                a[j + 1] = v;
            }
            return;
        }
        for (int i = n / 2 - 1; i >= 0; i--)
            Sift(a, i, n);
        for (int end = n - 1; end > 0; end--)
        {
            (a[0], a[end]) = (a[end], a[0]);
            Sift(a, 0, end);
        }
        static void Sift(Span<ContactEvent> a, int i, int n)
        {
            while (true)
            {
                int l = 2 * i + 1;
                if (l >= n)
                    return;
                int m = l + 1 < n && Order(in a[l + 1], in a[l]) > 0 ? l + 1 : l;
                if (Order(in a[m], in a[i]) <= 0)
                    return;
                (a[i], a[m]) = (a[m], a[i]);
                i = m;
            }
        }
    }

    private void DispatchContacts()
    {
        int n = Math.Min(_capCount, _cap.Length);
        Stats.ContactEventsDropped = _capDropped;
        if (_capDropped > 0)
        {
            // grow for the next step (this one's extra events are counted, not silently lost)
            int size = _cap.Length * 2;
            while (size < _capCount)
                size *= 2;
            var nc = new ContactEvent[size];
            Array.Copy(_cap, nc, _cap.Length);
            _cap = nc;
        }
        if (_events.Length < _cap.Length)
            _events = new ContactEvent[_cap.Length];
        Array.Copy(_cap, _events, n);
        _eventCount = n;
        Stats.ContactEvents = n;
        if (n == 0)
            return;
        SortEvents(_events.AsSpan(0, n));
        var rec = Rec;
        for (int i = 0; i < n; i++)
        {
            ref var e = ref _events[i];
            int ia = e.A.Index, ib = e.B.Index;
            if (ia < rec.Length && rec[ia].Id == e.A.Raw)
                e.UserDataA = rec[ia].UserData;
            if (ib < rec.Length && rec[ib].Id == e.B.Raw)
                e.UserDataB = rec[ib].UserData;
        }
        for (int i = 0; i < n; i++)
        {
            ref readonly var e = ref _events[i];
            if (e.Sensor)
                TrackSensorPair(in e);
            if (e.Phase == ContactPhase.Began)
                ContactBegan?.Invoke(this, in e);
            else
                ContactEnded?.Invoke(this, in e);
        }
    }

    private static ulong PairKey(BodyHandle a, BodyHandle b) => ((ulong)a.Raw << 32) | b.Raw;

    private void TrackSensorPair(in ContactEvent e)
    {
        ulong k = PairKey(e.A, e.B);
        bool aSensor = e.A.Index < Rec.Length && (Rec[e.A.Index].Flags & BodyFlags.Sensor) != 0 && Rec[e.A.Index].Id == e.A.Raw;
        var sensor = aSensor ? e.A : e.B;
        var other = aSensor ? e.B : e.A;
        _sensorPairs.TryGetValue(k, out int c);
        if (e.Phase == ContactPhase.Began)
        {
            _sensorPairs[k] = c + 1;
            if (c == 0)
                SensorEntered?.Invoke(this, sensor, other);
        }
        else if (c > 0)
        {
            if (c == 1)
            {
                _sensorPairs.Remove(k);
                SensorExited?.Invoke(this, sensor, other);
            }
            else
                _sensorPairs[k] = c - 1;
        }
    }

    /// <summary>A body is going away: end its sensor overlaps now (Jolt reports its removed contacts next step, by id only).</summary>
    private void EndContactsOf(BodyHandle h)
    {
        if (_sensorPairs.Count == 0)
            return;
        _pairScratch.Clear();
        foreach (var k in _sensorPairs.Keys)
        if ((uint)(k >> 32) == h.Raw || (uint)k == h.Raw)
            _pairScratch.Add(k);
        foreach (var k in _pairScratch)
        {
            _sensorPairs.Remove(k);
            var a = new BodyHandle((uint)(k >> 32));
            var b = new BodyHandle((uint)k);
            bool aSensor = (Rec[a.Index].Flags & BodyFlags.Sensor) != 0 && Rec[a.Index].Id == a.Raw;
            SensorExited?.Invoke(this, aSensor ? a : b, aSensor ? b : a);
        }
    }

    /// <summary>How many bodies are inside a sensor now (enter / exit bookkeeping).</summary>
    public int SensorCount(BodyHandle sensor)
    {
        int n = 0;
        foreach (var k in _sensorPairs.Keys)
        if ((uint)(k >> 32) == sensor.Raw || (uint)k == sensor.Raw)
            n++;
        return n;
    }
}
