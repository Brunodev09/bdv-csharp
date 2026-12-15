// [malleus-demons] BdvEngine.AI — the gaze lock (docs/native/ai.md): when does the player's view SETTLE on something? Not
// "it is in the frustum": near the middle of the view, unoccluded, and held a moment. Each target (the host's int id) fires
// once — the frame the look locks — until it has been out of the offers for ForgetSecs. Allocation-free.
using System.Numerics;

namespace BdvEngine.AI;

/// <summary>
/// Feed it every frame: <c>gaze.Begin(eye, forward, dt)</c>, then <c>if (gaze.Offer(id, centre, radius, los)) …</c> for every
/// candidate, then <c>gaze.End()</c>. A target locks when its centre lies within <see cref="MaxDeg"/> of the view's middle (plus
/// a share of its own angular size), the line of sight is clear (the host's test, called only once the angle passes), for
/// <see cref="HoldSecs"/> in a row (a glance across it does not count; a short look away, under <see cref="Grace"/>, does not
/// reset it). <see cref="Looked"/> reports a target looked at this frame (locked or not).
/// </summary>
public sealed class GazeLock
{
    public float MaxDeg = 9, HoldSecs = 0.3f, Grace = 0.15f, ForgetSecs = 4, SizeShare = 0.5f, MaxDist = 400;
    private int[] _id = new int[32]; private float[] _held = new float[32], _off = new float[32]; private double[] _seen = new double[32]; private bool[] _fired = new bool[32];
    private int _n;
    private Vector3 _eye, _fwd; private float _dt; private double _now;
    public int Locks
    {
        get; private set;
    }

    public void Begin(Vector3 eye, Vector3 forward, float dt, double now)
    {
        _eye = eye;
        float l = forward.Length();
        _fwd = l > 1e-6f ? forward / l : Vector3.UnitZ;
        _dt = dt;
        _now = now;
    }
    private int Slot(int id)
    {
        for (int i = 0; i < _n; i++)
        if (_id[i] == id)
            return i;
        if (_n == _id.Length)
        {
            Array.Resize(ref _id, _n * 2);
            Array.Resize(ref _held, _n * 2);
            Array.Resize(ref _off, _n * 2);
            Array.Resize(ref _seen, _n * 2);
            Array.Resize(ref _fired, _n * 2);
        }
        _id[_n] = id;
        _held[_n] = 0;
        _off[_n] = 0;
        _fired[_n] = false;
        _seen[_n] = _now;
        return _n++;
    }
    /// <summary>The angle (degrees) between the view's middle and the point.</summary>
    public float AngleTo(Vector3 p)
    {
        var d = p - _eye;
        float l = d.Length();
        if (l < 1e-4f)
            return 0;
        float c = Math.Clamp(Vector3.Dot(d / l, _fwd), -1, 1);
        return MathF.Acos(c) * 180 / MathF.PI;
    }
    /// <summary>Offer a target this frame → true the one frame its look locks (once per sighting).</summary>
    /// <param name="los">The host's line-of-sight test (eye, target) — called only when the angle passes; null = clear.</param>
    /// <param name="maxDeg">Its own angle limit (NaN: <see cref="MaxDeg"/>).</param>
    /// <param name="hold">Its own hold (NaN: <see cref="HoldSecs"/>): a thing that vanishes when looked at locks on that same look.</param>
    public bool Offer(int id, Vector3 centre, float radius, Func<Vector3, Vector3, bool>? los = null, float maxDeg = float.NaN, float hold = float.NaN)
    {
        int i = Slot(id);
        _seen[i] = _now;
        Looked = false;
        var d = centre - _eye;
        float dist = d.Length();
        float lim = (float.IsNaN(maxDeg) ? MaxDeg : maxDeg) + (dist > 1e-3f ? MathF.Atan(radius / dist) * 180 / MathF.PI * SizeShare : 0);
        bool look = dist <= MaxDist && AngleTo(centre) <= lim && (los == null || los(_eye, centre));
        if (look)
        {
            _held[i] += _dt;
            _off[i] = 0;
            Looked = true;
        }
        else
        {
            _off[i] += _dt;
            if (_off[i] > Grace)
                _held[i] = 0;
        }
        if (!_fired[i] && _held[i] >= (float.IsNaN(hold) ? HoldSecs : hold))
        {
            _fired[i] = true;
            Locks++;
            return true;
        }
        return false;
    }
    /// <summary>The last offered target was looked at this frame.</summary>
    public bool Looked
    {
        get; private set;
    }
    /// <summary>Has this target already locked (this sighting)?</summary>
    public bool Fired(int id)
    {
        for (int i = 0; i < _n; i++)
        if (_id[i] == id)
            return _fired[i];
        return false;
    }
    /// <summary>Mark a target as locked without a look of ours (the host saw the look happen elsewhere: a vanish-on-look).</summary>
    public bool Fire(int id)
    {
        int i = Slot(id);
        _seen[i] = _now;
        if (_fired[i])
            return false;
        _fired[i] = true;
        Locks++;
        return true;
    }
    /// <summary>End of the frame: targets not offered for <see cref="ForgetSecs"/> are forgotten (a new sighting may lock again).</summary>
    public void End()
    {
        for (int i = _n - 1; i >= 0; i--)
        {
            if (_now - _seen[i] <= ForgetSecs)
                continue;
            int last = _n - 1;
            _id[i] = _id[last];
            _held[i] = _held[last];
            _off[i] = _off[last];
            _seen[i] = _seen[last];
            _fired[i] = _fired[last];
            _n--;
        }
    }
    public int Tracked => _n;
    public void Clear()
    {
        _n = 0;
    }
}
