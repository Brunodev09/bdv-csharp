// [net] Replicated state on SimObjects: INetState (capture / apply quantized words), NetStateComponent (fields, one line per
// value), and the built-ins NetTransformState (position, rotation, velocity, interpolation buffer) and NetAnimState.
using System.Numerics;

namespace BdvEngine.Net;

/// <summary>
/// [net] A component (or behaviour) whose state is replicated. The state is a fixed list of quantized 32-bit words
/// (<see cref="Layout"/>); the replication layer captures it on the authority, diffs it against the baseline each client
/// acknowledged (per-word dirty bits, short deltas: <see cref="NetDelta"/>), and applies it on the others. A component never
/// writes delta code itself; <see cref="NetStateComponent"/> makes a state one line per field.
/// </summary>
public interface INetState
{
    NetLayout Layout
    {
        get;
    }
    /// <summary>Authority side (host, or the owning client): the current state into <paramref name="words"/>.</summary>
    void Capture(Span<uint> words);
    /// <summary>Remote side: a state the authority had at host time <paramref name="hostTime"/>. <paramref name="snap"/>: no
    /// smoothing (spawn, correction, teleport).</summary>
    void Apply(ReadOnlySpan<uint> words, double hostTime, bool snap);
}

/// <summary>[net] A state that is smoothed on remote peers: <see cref="Present"/> runs every frame with the render time
/// (host time − the interpolation delay).</summary>
public interface INetPresented : INetState
{
    void Present(double renderTime);
}

/// <summary>
/// [net] Base for game states built from <see cref="NetField"/>s:
/// <code>
/// public sealed class CandleNet : NetStateComponent
/// {
///     public readonly NetBool Lit = new();
///     public readonly NetFloat Wax = new(0, 1, 7, deltaBits: 4);
///     public CandleNet() => Fields(Lit, Wax);
///     protected override void OnApplied() => flame.Visible = Lit.Value;   // remote peers: react to a new state
/// }
/// </code>
/// The authority sets the fields' <c>Value</c> (or copies live values in <see cref="OnCapture"/>).
/// </summary>
public abstract class NetStateComponent : IComponent, INetState
{
    private NetField[] _fields = Array.Empty<NetField>();
    private NetLayout _layout = NetLayout.Empty;
    private SimObject _owner = null!;

    protected void Fields(params NetField[] fields)
    {
        _fields = fields;
        _layout = NetLayout.Of(fields);
    }
    public IReadOnlyList<NetField> FieldList => _fields;

    public virtual string Name => GetType().Name;
    public SimObject Owner => _owner;
    public NetLayout Layout => _layout;
    /// <summary>The host time of the last applied state (remote side).</summary>
    public double LastStateTime
    {
        get; private set;
    }

    public void Capture(Span<uint> words)
    {
        OnCapture();
        for (int i = 0; i < _fields.Length; i++)
            words[i] = _fields[i].Encode();
    }

    public void Apply(ReadOnlySpan<uint> words, double hostTime, bool snap)
    {
        for (int i = 0; i < _fields.Length; i++)
            _fields[i].Decode(words[i]);
        LastStateTime = hostTime;
        OnApplied();
    }

    /// <summary>Authority: copy live values into the fields (called before each capture).</summary>
    protected virtual void OnCapture()
    {
    }
    /// <summary>Remote: the fields hold a new state.</summary>
    protected virtual void OnApplied()
    {
    }

    public virtual void SetOwner(SimObject owner) => _owner = owner;
    public virtual void Load()
    {
    }
    public virtual void Unload()
    {
    }
    public virtual void Update(double deltaTime)
    {
    }
}

/// <summary>[net] A generic animation state: clip, normalized phase, speed and 8 flag bits (a few bytes).</summary>
public sealed class NetAnimState : NetStateComponent
{
    public readonly NetUInt Clip = new(8);
    public readonly NetFloat Phase = new(0, 1, 8, deltaBits: 5);
    public readonly NetFloat Speed = new(0, 4, 7);
    public readonly NetUInt Flags = new(8);
    public NetAnimState() => Fields(Clip, Phase, Speed, Flags);
    public override string Name => "NetAnimState";
}

/// <summary>
/// [net] The SimObject's transform: position (quantized per axis: 18 bits over ±1 024 m by default = 7.8 mm steps, short
/// deltas of 10 bits), rotation (smallest-three in 32 bits, or yaw only in 12 bits, or none) and optional velocity (±32 m/s,
/// 12 bits per axis). On remote peers the received states go into an interpolation buffer; <see cref="Present"/> renders
/// <c>InterpolationDelay</c> behind the host's time, extrapolates (velocity, else the last two samples) for up to
/// <c>MaxExtrapolation</c> when the next state is late, and snaps when a new state is more than <see cref="SnapDistance"/> from
/// where the object was heading (a teleport). The owning peer (authority) applies corrections directly.
/// </summary>
public sealed class NetTransformState : IComponent, INetPresented
{
    public enum RotationMode : byte
    {
        Full, Yaw, None
    }

    private SimObject _owner = null!;
    private readonly NetLayout _layout;
    private readonly Vector3 _min, _max;
    private readonly int _pBits, _vBits = 12;
    private readonly float _maxSpeed;
    public RotationMode Rotation
    {
        get;
    }
    public bool HasVelocity
    {
        get;
    }
    /// <summary>Velocity sent with the state: set it, or leave <see cref="DeriveVelocity"/> on (position change per capture).</summary>
    public Vector3 Velocity;
    public bool DeriveVelocity = true;
    /// <summary>A new state this far (m) from where the object was heading snaps instead of blending.</summary>
    public float SnapDistance = 4f;
    /// <summary>Longest extrapolation past the newest state, seconds (set by the replication layer).</summary>
    public double MaxExtrapolation = 0.25;
    /// <summary>The peer that owns this state applies corrections directly (set by the replication layer).</summary>
    internal bool AuthorityHere;

    private struct Sample
    {
        public double T; public Vector3 P; public Quaternion Q; public Vector3 V;
    }
    private readonly Sample[] _buf = new Sample[16];
    private int _count;
    private Vector3 _lastCapPos; private double _lastCapTime = double.NaN;

    public NetTransformState(float range = 1024, int positionBits = 18, RotationMode rotation = RotationMode.Full, bool velocity = false, float maxSpeed = 32)
        : this(new Vector3(-range), new Vector3(range), positionBits, rotation, velocity, maxSpeed) { }

    public NetTransformState(Vector3 min, Vector3 max, int positionBits = 18, RotationMode rotation = RotationMode.Full, bool velocity = false, float maxSpeed = 32)
    {
        _min = min;
        _max = max;
        _pBits = positionBits;
        Rotation = rotation;
        HasVelocity = velocity;
        _maxSpeed = maxSpeed;
        var b = new List<byte> { (byte)_pBits, (byte)_pBits, (byte)_pBits };
        var d = new List<byte> { 10, 10, 10 };
        if (rotation == RotationMode.Full)
        {
            b.Add(32);
            d.Add(0);
        }
        else if (rotation == RotationMode.Yaw)
        {
            b.Add(12);
            d.Add(0);
        }
        if (velocity)
        {
            b.AddRange(new byte[] { (byte)_vBits, (byte)_vBits, (byte)_vBits });
            d.AddRange(new byte[] { 8, 8, 8 });
        }
        _layout = new NetLayout(b.ToArray(), d.ToArray());
    }

    public string Name => "NetTransformState";
    public SimObject Owner => _owner;
    public NetLayout Layout => _layout;
    /// <summary>Largest position error per axis from quantization (half a step).</summary>
    public float PositionError => MathF.Max(NetQuant.MaxError(_min.X, _max.X, _pBits), MathF.Max(NetQuant.MaxError(_min.Y, _max.Y, _pBits), NetQuant.MaxError(_min.Z, _max.Z, _pBits)));
    /// <summary>The last Present ran past the newest state (extrapolated or held).</summary>
    public bool Extrapolating
    {
        get; private set;
    }
    /// <summary>The newest received state's position (remote side).</summary>
    public Vector3 NewestPosition => _count > 0 ? _buf[_count - 1].P : _owner?.Transform.Position ?? default;
    public double NewestTime => _count > 0 ? _buf[_count - 1].T : double.NaN;
    public int Buffered => _count;

    private static Quaternion OrientationOf(Transform t)
    {
        if (t.UseOrientation)
            return t.Orientation;
        if (t.Rotation == Vector3.Zero)
            return Quaternion.Identity;
        var m = Matrix4x4.CreateRotationX(t.Rotation.X) * Matrix4x4.CreateRotationY(t.Rotation.Y) * Matrix4x4.CreateRotationZ(t.Rotation.Z);
        return Quaternion.CreateFromRotationMatrix(m);
    }

    private static float YawOf(Quaternion q)
    {
        var f = Vector3.Transform(Vector3.UnitZ, q);
        return MathF.Atan2(f.X, f.Z);
    }

    /// <summary>Captures the given values into words (the transform's own capture, and tools: validation, tests).</summary>
    public void Encode(Span<uint> w, Vector3 p, Quaternion q, Vector3 v)
    {
        w[0] = NetQuant.Quantize(p.X, _min.X, _max.X, _pBits);
        w[1] = NetQuant.Quantize(p.Y, _min.Y, _max.Y, _pBits);
        w[2] = NetQuant.Quantize(p.Z, _min.Z, _max.Z, _pBits);
        int i = 3;
        if (Rotation == RotationMode.Full)
            w[i++] = (uint)NetQuant.PackQuaternion(q, 10);
        else if (Rotation == RotationMode.Yaw)
            w[i++] = NetQuant.Quantize(YawOf(q), -MathF.PI, MathF.PI, 12);
        if (HasVelocity)
        {
            // signed quantization: a stopped object's velocity decodes as exactly zero (no drift while extrapolating)
            w[i++] = NetQuant.QuantizeSigned(v.X, _maxSpeed, _vBits);
            w[i++] = NetQuant.QuantizeSigned(v.Y, _maxSpeed, _vBits);
            w[i] = NetQuant.QuantizeSigned(v.Z, _maxSpeed, _vBits);
        }
    }

    /// <summary>Decodes words (this state's slice) into position / rotation / velocity.</summary>
    public void Decode(ReadOnlySpan<uint> w, out Vector3 p, out Quaternion q, out Vector3 v)
    {
        p = new Vector3(NetQuant.Dequantize(w[0], _min.X, _max.X, _pBits), NetQuant.Dequantize(w[1], _min.Y, _max.Y, _pBits), NetQuant.Dequantize(w[2], _min.Z, _max.Z, _pBits));
        int i = 3;
        q = Quaternion.Identity;
        if (Rotation == RotationMode.Full)
            q = NetQuant.UnpackQuaternion(w[i++], 10);
        else if (Rotation == RotationMode.Yaw)
            q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, NetQuant.Dequantize(w[i++], -MathF.PI, MathF.PI, 12));
        v = Vector3.Zero;
        if (HasVelocity)
            v = new Vector3(NetQuant.DequantizeSigned(w[i], _maxSpeed, _vBits), NetQuant.DequantizeSigned(w[i + 1], _maxSpeed, _vBits), NetQuant.DequantizeSigned(w[i + 2], _maxSpeed, _vBits));
    }

    /// <summary>Only the position of a word slice (validation hooks, the interest grid).</summary>
    public Vector3 DecodePosition(ReadOnlySpan<uint> w)
        => new(NetQuant.Dequantize(w[0], _min.X, _max.X, _pBits), NetQuant.Dequantize(w[1], _min.Y, _max.Y, _pBits), NetQuant.Dequantize(w[2], _min.Z, _max.Z, _pBits));

    /// <summary>Capture at a known time (the replication layer passes the host time, so velocity derivation is exact).</summary>
    internal void CaptureAt(Span<uint> words, double time)
    {
        var t = _owner.Transform;
        var p = t.Position;
        if (HasVelocity && DeriveVelocity)
        {
            if (!double.IsNaN(_lastCapTime) && time > _lastCapTime)
                Velocity = (p - _lastCapPos) / (float)(time - _lastCapTime);
            _lastCapPos = p;
            _lastCapTime = time;
        }
        Encode(words, p, OrientationOf(t), Velocity);
    }

    /// <summary>Encodes the transform as it is, with <see cref="Velocity"/> as set (the replication layer captures through
    /// <see cref="CaptureAt"/>, which also derives the velocity).</summary>
    public void Capture(Span<uint> words)
    {
        var t = _owner.Transform;
        Encode(words, t.Position, OrientationOf(t), Velocity);
    }

    public void Apply(ReadOnlySpan<uint> words, double hostTime, bool snap)
    {
        Decode(words, out var p, out var q, out var v);
        if (AuthorityHere)
        {
            // the authority's own object: a correction (or the spawn state) — set it
            var t = _owner.Transform;
            t.Position = p;
            if (Rotation != RotationMode.None)
            {
                t.Orientation = q;
                t.UseOrientation = true;
            }
            if (HasVelocity)
                Velocity = v;
            _lastCapPos = p;
            _lastCapTime = double.NaN;
            return;
        }
        var s = new Sample { T = hostTime, P = p, Q = q, V = v };
        // [wyrdmark-netzones] a state that arrives while the object was drawn extrapolated (late states, a hand-over gap) would pull
        // it back onto the interpolated track in one frame: that correction becomes a decaying visual offset instead
        bool smoothFix = !snap && Extrapolating && _count > 0 && !double.IsNaN(_lastRender) && Repl != null;
        if (!snap && _count > 0)
        {
            ref var n = ref _buf[_count - 1];
            if (hostTime <= n.T)
            {
                if (hostTime == n.T)
                    return;
                InsertOlder(s);   // a late state (out-of-order part): keep the buffer sorted
                return;
            }
            float gap = (float)Math.Min(hostTime - n.T, MaxExtrapolation * 4);
            var vel = Extrapolate(_count - 1);
            var heading = n.P + vel * gap;
            // [wyrdmark-netzones] a course change during a long gap (a far object updated at a few Hz, a hand-over) is not a teleport:
            // allow for turning at the object's speed; what is left beyond SnapDistance snaps, the rest blends (visual offset)
            // (never less than a nominal speed: an object seen standing, or just spawned with no velocity known, that catches up
            // after a long gap is not a teleport — real teleports go farther)
            float speed = MathF.Max(_count >= 2 ? vel.Length() : 0f, UnknownSpeed);
            float allow = SnapDistance + 2f * speed * gap;
            if (Vector3.DistanceSquared(heading, p) > allow * allow)
            {
                snap = true;
                Snaps++;
                LastSnap = $"off {Vector3.Distance(heading, p):F2} m from heading (allow {allow:F2}), gap {gap * 1000:F0} ms, v {vel.Length():F2} m/s, from newest {Vector3.Distance(n.P, p):F2} m, buffered {_count}";
            }
        }
        if (snap)
        {
            _count = 0;
            Extrapolating = false;
            _estVel = default;
        }
        else
        {
            if (smoothFix)
                MarkVisual();
            if (_count > 0)
                _gapPeak = Math.Max(_gapPeak, Math.Min(hostTime - _buf[_count - 1].T, 1.0));   // [wyrdmark-netzones]
        }
        if (_count == _buf.Length)
        {
            Array.Copy(_buf, 1, _buf, 0, _buf.Length - 1);
            _count--;
        }
        _buf[_count++] = s;
        if (snap)
        {
            Present(hostTime);
            return;
        }
        if (smoothFix)
        {
            Present(_lastRender);
            if (ResolveVisual())
                Repl!.AddSmoothing(this);
        }
    }
    private double _lastRender = double.NaN;
    /// <summary>The replication that owns this state (set by it), for the smoothing list.</summary>
    internal NetReplication? Repl;

    private void InsertOlder(in Sample s)
    {
        int i = _count - 1;
        while (i > 0 && _buf[i - 1].T > s.T)
            i--;
        if (i > 0 && _buf[i - 1].T == s.T)
            return;
        if (_count == _buf.Length)
        {
            if (i == 0)
                return;
            Array.Copy(_buf, 1, _buf, 0, i - 1);
            i--;
            _count--;
        }
        Array.Copy(_buf, i, _buf, i + 1, _count - i);
        _buf[i] = s;
        _count++;
    }

    private Vector3 Extrapolate(int i)
    {
        if (HasVelocity)
            return _buf[i].V;
        if (i < 1)
            return Vector3.Zero;
        // [wyrdmark-netzones] over at least 80 ms of samples: two states that arrive close together in time (a relayed state
        // and a late one, a hand-over's release and the next state) no longer make a velocity spike that throws the object ahead
        int j = i - 1;
        while (j > 0 && _buf[i].T - _buf[j].T < 0.08)
            j--;
        double dt = _buf[i].T - _buf[j].T;
        if (dt >= 0.04)
        {
            var v = (_buf[i].P - _buf[j].P) / (float)dt;
            float sp = v.Length();
            if (sp > _maxSpeed)
                v *= _maxSpeed / sp;
            _estVel = v;
        }
        return _estVel;   // (samples closer than 40 ms keep the last estimate)
    }
    private Vector3 _estVel;

    public void Present(double renderTime)
    {
        if (_count == 0 || AuthorityHere)
            return;
        // [wyrdmark-netzones] this object's own delay: the shared one (BaseDelay) plus whatever its update rate needs
        if (!double.IsNaN(_lastRender) && renderTime > _lastRender)
        {
            double dtf = Math.Min(renderTime - _lastRender, 0.25);
            _gapPeak *= Math.Exp(-dtf / GapMemory);
            double target = Math.Clamp(_gapPeak + DelayMargin - BaseDelay, 0, MaxExtraDelay);
            ExtraDelay += Math.Clamp(target - ExtraDelay, -DelaySlew * dtf, DelaySlew * dtf);
        }
        _lastRender = renderTime;
        renderTime -= ExtraDelay;
        PresentedTime = renderTime;
        Vector3 p;
        Quaternion q;
        int last = _count - 1;
        if (renderTime >= _buf[last].T)
        {
            double dt = Math.Min(renderTime - _buf[last].T, MaxExtrapolation);
            p = _buf[last].P + Extrapolate(last) * (float)dt;
            q = _buf[last].Q;
            Extrapolating = renderTime - _buf[last].T > 1e-4;
        }
        else if (renderTime <= _buf[0].T)
        {
            p = _buf[0].P;
            q = _buf[0].Q;
            Extrapolating = false;
        }
        else
        {
            int i = last;
            while (i > 0 && _buf[i - 1].T > renderTime)
                i--;
            ref var a = ref _buf[i - 1];
            ref var b = ref _buf[i];
            float u = (float)((renderTime - a.T) / (b.T - a.T));
            p = Vector3.Lerp(a.P, b.P, u);
            q = Quaternion.Slerp(a.Q, b.Q, u);
            Extrapolating = false;
            // samples wholly behind the render time are no longer needed (keep the pair in use)
            if (i > 1)
            {
                Array.Copy(_buf, i - 1, _buf, 0, _count - (i - 1));
                _count -= i - 1;
            }
        }
        var t = _owner.Transform;
        t.Position = p;
        if (Rotation != RotationMode.None)
        {
            t.Orientation = q;
            t.UseOrientation = true;
        }
    }

    /// <summary>Forgets the buffered states (the next one snaps).</summary>
    public void ClearBuffer()
    {
        _count = 0;
        Extrapolating = false;
        _estVel = default;
    }

    // ── [wyrdmark-netzones] per-object interpolation delay, scaled to the rate its states arrive at ──
    /// <summary>The shared interpolation delay (set by the replication: <c>InterpolationDelay</c>).</summary>
    public double BaseDelay = 0.1;
    /// <summary>The delay this object is drawn with beyond <see cref="BaseDelay"/> now: a far object sent at a few Hz (rate LOD,
    /// a slow owner, a lossy link) is drawn far enough in the past to always have a state on each side of its render time, so it
    /// interpolates instead of extrapolating and snapping. Follows the recent largest gap between its states (+
    /// <see cref="DelayMargin"/>), changes at most <see cref="DelaySlew"/> (25 %) of real time — never a jump.</summary>
    public double ExtraDelay
    {
        get; private set;
    }
    public double DelayMargin = 0.04, DelaySlew = 0.25, MaxExtraDelay, GapMemory = 3.0;   // (MaxExtraDelay 0 = off: NetReplication.AdaptiveInterpolation)
    /// <summary>The host time this object was last drawn at (render time − its extra delay): what a lag-compensated claim
    /// against it sends.</summary>
    public double PresentedTime { get; private set; } = double.NaN;
    private double _gapPeak;
    /// <summary>States that snapped (a teleport, or a state too far from where the object was heading) and the last one, as text.</summary>
    public int Snaps
    {
        get; private set;
    }
    /// <summary>The least speed (m/s) the snap test allows for (a standing object, or one with a single state, that moves on
    /// after a long gap); beyond it a state snaps.</summary>
    public float UnknownSpeed = 6f;
    public string? LastSnap
    {
        get; private set;
    }

    // ── [wyrdmark-netzones] visual smoothing across authority changes ──
    /// <summary>[wyrdmark-netzones] Where the object is DRAWN relative to its simulated transform: an authority hand-over moves the
    /// transform onto the new authority's state (the newest one, while the old peer showed it interpolated in the past, or the
    /// other way round); the difference becomes this offset and decays to zero over <see cref="SmoothingTime"/>, so the object
    /// never pops. Views draw <see cref="VisualPosition"/> / <see cref="VisualRotation"/> (or set <see cref="Visual"/>).</summary>
    public Vector3 VisualOffset;
    public Quaternion VisualRotationOffset = Quaternion.Identity;
    /// <summary>Seconds for the offset to fall to 5 %.</summary>
    public double SmoothingTime = 0.3;
    /// <summary>The visual never corrects faster than this (m/s) on top of the object's own motion: a long hand-over gap slides
    /// in instead of snapping.</summary>
    public float SmoothingMaxSpeed = 6f;
    /// <summary>Optional child node that carries the offset (its local position / rotation are set every frame while smoothing):
    /// put the meshes under it and the hand-over is invisible without any view code.</summary>
    public SimObject? Visual;
    public Vector3 VisualPosition => (_owner?.Transform.Position ?? default) + VisualOffset;
    public Quaternion VisualRotation => VisualRotationOffset * (_owner != null ? OrientationOf(_owner.Transform) : Quaternion.Identity);
    /// <summary>A visual offset is decaying now.</summary>
    public bool Smoothing => VisualOffset.LengthSquared() > 1e-8f || MathF.Abs(VisualRotationOffset.W) < 0.9999995f;
    private Vector3 _visP; private Quaternion _visQ; private bool _visMarked;

    /// <summary>[wyrdmark-netzones] Game code that moves the object discontinuously (a catch-up, a teleport it wants smoothed): call
    /// before, then <see cref="EndVisualJump"/> after — the jump is drawn as a decaying offset.</summary>
    public void BeginVisualJump() => MarkVisual();
    /// <summary>Returns true while the offset decays (the replication layer decays it when the object is replicated).</summary>
    public bool EndVisualJump()
    {
        bool on = ResolveVisual();
        if (on)
            _owner?.GetComponent<NetIdentity>()?.Replication?.AddSmoothing(this);
        return on;
    }

    /// <summary>Before a discontinuity (an authority change): remembers where the object is drawn.</summary>
    internal void MarkVisual()
    {
        if (_owner == null)
            return;
        _visP = VisualPosition;
        _visQ = VisualRotation;
        _visMarked = true;
    }

    /// <summary>After it: the jump becomes the visual offset (none beyond <see cref="SnapDistance"/> × 4: a real teleport).</summary>
    internal bool ResolveVisual()
    {
        if (!_visMarked || _owner == null)
            return false;
        _visMarked = false;
        var t = _owner.Transform;
        var off = _visP - t.Position;
        if (off.LengthSquared() > SnapDistance * SnapDistance * 16)
        {
            VisualOffset = default;
            VisualRotationOffset = Quaternion.Identity;
            return false;
        }
        VisualOffset = off;
        if (Rotation != RotationMode.None)
            VisualRotationOffset = Quaternion.Normalize(_visQ * Quaternion.Inverse(OrientationOf(t)));
        ApplyVisual();
        return Smoothing;
    }

    /// <summary>Decays the offset (the replication layer calls it every frame while <see cref="Smoothing"/>).</summary>
    internal bool Smooth(double dt)
    {
        float k = (float)Math.Exp(-dt * 3.0 / Math.Max(1e-3, SmoothingTime));
        float len = VisualOffset.Length(), cut = len * (1 - k), cap = SmoothingMaxSpeed * (float)dt;
        if (cut > cap && len > 1e-6f)
            k = 1 - cap / len;
        VisualOffset *= k;
        VisualRotationOffset = Quaternion.Slerp(Quaternion.Identity, VisualRotationOffset, k);
        bool on = VisualOffset.LengthSquared() > 1e-8f || MathF.Abs(VisualRotationOffset.W) < 0.9999995f;
        if (!on)
        {
            VisualOffset = default;
            VisualRotationOffset = Quaternion.Identity;
        }
        ApplyVisual();
        return on;
    }

    private void ApplyVisual()
    {
        if (Visual == null || _owner == null)
            return;
        var inv = Quaternion.Inverse(OrientationOf(_owner.Transform));
        var vt = Visual.Transform;
        vt.Position = Vector3.Transform(VisualOffset, inv);
        vt.Orientation = Quaternion.Normalize(inv * VisualRotationOffset * OrientationOf(_owner.Transform));
        vt.UseOrientation = true;
    }

    public void SetOwner(SimObject owner) => _owner = owner;
    public void Load()
    {
    }
    public void Unload()
    {
    }
    public void Update(double deltaTime)
    {
    }
}
