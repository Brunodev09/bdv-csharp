// [wyrdmark-ocean] The CPU half of the ocean: the same spectrum as the GPU, evaluated by FFT on a background thread, and
// thread-safe queries (height / normal / velocity) for buoyancy, swimming, AI and the dedicated server.
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine;

/// <summary>The water surface at one point (<see cref="OceanWaves.Sample(float, float, out OceanSample)"/>).</summary>
public struct OceanSample
{
    /// <summary>Absolute height of the surface above (x, z) (sea level + waves), m.</summary>
    public float Height;
    /// <summary>Unit surface normal.</summary>
    public Vector3 Normal;
    /// <summary>Velocity of the water at the surface there (orbital motion; y = vertical), m/s.</summary>
    public Vector3 Velocity;
    /// <summary>Displacement of the surface point found at (x, z) from its rest position (choppy x/z, height y).</summary>
    public Vector3 Displacement;
    /// <summary>Jacobian of the horizontal displacement (1 = flat, &lt; 0.3 = a crest about to break, ≤ 0 = folded).</summary>
    public float Jacobian;
    /// <summary>[wyrdmark-ocean] Vertical acceleration of the surface water there (m/s²; orbital motion: negative under crests).
    /// The pressure under the surface grows with depth as ρ·(g + this): what a floating body's lift feels (Froude–Krylov).
    /// 0 when <see cref="OceanWaves.ComputeAcceleration"/> is off.</summary>
    public float VerticalAcceleration;
}

/// <summary>
/// [wyrdmark-ocean] Waves on the CPU: the GPU's spectrum (<see cref="OceanSpectrum"/>) evaluated by FFT at
/// <see cref="CpuResolution"/>² per cascade (the CPU keeps every wave longer than ~0.9 m; what it leaves out is mm-scale
/// ripple), with the particle velocities, on a background thread; queries interpolate it (Catmull-Rom) and invert the
/// choppy displacement with Newton steps, so they land on the surface the GPU draws.
/// <para><b>Why CPU FFT, not GPU readback:</b> a dedicated server has no GPU, queries must be answerable at any time on any
/// thread, and a readback is 2–3 frames late. The CPU evaluation costs ~1 ms of ONE background thread per update; queries
/// extrapolate the latest snapshot with its velocities (error ≈ ½·a·Δt²: &lt; 1 mm at one frame's age).</para>
/// <para><b>Threads:</b> <see cref="Update(double)"/> / <see cref="Sea"/> edits from one thread (the game's); every query is
/// thread-safe and lock-free (snapshots are reference counted; a writer never touches one being read).</para>
/// <code>
/// var waves = new OceanWaves(seed: 7);
/// waves.Sea.CopyFrom(OceanSeaState.FromSeaState(0.75f, windAngle));
/// waves.Update(time);                                   // once per frame / tick (asynchronous)
/// float h = waves.HeightAt(x, z);                       // anywhere, any thread
/// waves.Sample(x, z, out var s);                        // height + normal + velocity + displacement + Jacobian
/// </code>
/// </summary>
public sealed class OceanWaves : IDisposable
{
    public readonly OceanSpectrum Spectrum;
    /// <summary>The sea state the game wants (edit freely from the update thread). Applied to the spectrum at most every
    /// <see cref="ApplyInterval"/> s of wave time, identically for the CPU and the GPU (<see cref="AppliedVersion"/>).</summary>
    public readonly OceanSeaState Sea = new();
    /// <summary>Height of the still water.</summary>
    public float SeaLevel;
    /// <summary>Depth / openness map (null = open ocean everywhere).</summary>
    public OceanShoreMap? Shore;
    public float ApplyInterval = 0.1f;
    /// <summary>Evaluate on the background thread (false: <see cref="Update(double)"/> evaluates synchronously).</summary>
    public bool Async = true;

    /// <summary>Grid per cascade on the CPU.</summary>
    public readonly int CpuResolution;
    /// <summary>The CPU keeps modes up to this fraction of its grid's Nyquist wavenumber (½: ≥ 4 samples per wave).</summary>
    public readonly float CpuBand;

    // the applied spectrum (what the GPU must draw this frame too)
    private readonly OceanSeaState _applied = new();
    private OceanSpectrum.Params _params;
    private readonly float[] _radAmp = new float[OceanSpectrum.RadialCount], _radS = new float[OceanSpectrum.RadialCount];
    private int _version;
    private double _appliedAt = double.NegativeInfinity;
    /// <summary>The state the spectrum uses now; its <see cref="AppliedVersion"/>; the derived parameters; the radial table.</summary>
    public OceanSeaState Applied => _applied;
    public int AppliedVersion => _version;
    public OceanSpectrum.Params AppliedParams => _params;
    public ReadOnlySpan<float> RadialAmplitude => _radAmp;
    public ReadOnlySpan<float> RadialSpread => _radS;
    /// <summary>Wave clock of the last <see cref="Update(double)"/> (s).</summary>
    public double Time
    {
        get; private set;
    }

    // ── snapshots ──
    private sealed class Snapshot
    {
        public double Time;
        public int Version;
        public readonly float[][] Grid;   // per cascade, x-major ((x·M + z)·8): dx, dy, dz, 0, vx, vy, vz, 0 — two Vector4 per texel
        public int Readers, Writing;
        public Snapshot(int m)
        {
            Grid = new float[OceanSpectrum.CascadeCount][];
            for (int c = 0; c < Grid.Length; c++)
                Grid[c] = new float[m * m * 8];
        }
    }
    private readonly List<Snapshot> _pool = new();
    private Snapshot? _current;

    // ── evaluator state (owned by the evaluating thread) ──
    private readonly OceanFft _fft;
    private readonly float[] _r1, _i1, _r2, _i2, _r3, _i3, _r4, _i4;
    private int _modesVersion = -1;
    // per cascade, per CPU mode: A = h0(k), B = conj(h0(−k)), m, k̂x, k̂z, ω
    private readonly float[][] _ar, _ai, _br, _bi, _kxn, _kzn, _w;
    private readonly int[][] _m;
    private readonly float[] _cs, _sn;   // e^{i 2π m τ} table
    private readonly float[] _radAmpE = new float[OceanSpectrum.RadialCount], _radSE = new float[OceanSpectrum.RadialCount];

    // ── background thread ──
    private Thread? _thread;
    private readonly SemaphoreSlim _go = new(0, 1);
    private readonly object _reqLock = new();
    private double _reqTime;
    private int _reqVersion;
    private OceanSpectrum.Params _reqParams;
    private bool _reqPending, _stop, _busy;
    private readonly ManualResetEventSlim _idle = new(true);

    /// <summary>Statistics: evaluations done, CPU ms of the last one (on its thread).</summary>
    public long Evaluations;
    public double LastEvalMs, LastFftMs;
    /// <summary>[wyrdmark-ocean] CPU time the last evaluation took on its thread (ms; NaN where unavailable) — its cost without the
    /// scheduler's share (<see cref="LastEvalMs"/> is wall time: preemption and efficiency cores included).</summary>
    public double LastEvalCpuMs = double.NaN;
    /// <summary>Evaluate at most every this many seconds of wave time (queries extrapolate the latest snapshot with its
    /// velocities: at 1/30 s the extra error is ≈ ½·a·Δt² ≈ 1 mm in a storm). 0 = every <see cref="Update(double)"/>.</summary>
    public double MinInterval = 1 / 30.0;
    /// <summary>If the newest snapshot is older than this (s of wave time) when <see cref="Update(double)"/> is called — the
    /// background thread starved, or frames advance the clock faster than real time (fixed-dt captures) — Update waits for the
    /// evaluation it requests, so queries never extrapolate far (the extrapolation is exact only over a few frames).</summary>
    public double MaxLag = 0.1;
    /// <summary>[wyrdmark-ocean] Also evaluate the water's vertical acceleration (<see cref="OceanSample.VerticalAcceleration"/>:
    /// buoyancy that follows the orbital motion; one more FFT per cascade on the wave thread). Default on.</summary>
    public bool ComputeAcceleration = true;
    /// <summary>[wyrdmark-ocean] Times <see cref="Update(double)"/> waited for the wave thread (its newest snapshot was more than
    /// <see cref="MaxLag"/> behind the clock: an overloaded machine, or a clock running faster than real time).</summary>
    public long SyncWaits;
    private double _lastRequest = double.NegativeInfinity;

    public OceanWaves(int seed = 1337, int cpuResolution = 128, float cpuBand = 0.5f, OceanSpectrum? spectrum = null)
    {
        Spectrum = spectrum ?? new OceanSpectrum(seed);
        CpuResolution = cpuResolution;
        CpuBand = cpuBand;
        int mm = cpuResolution * cpuResolution;
        _fft = new OceanFft(cpuResolution);
        _r1 = new float[mm];
        _i1 = new float[mm];
        _r2 = new float[mm];
        _i2 = new float[mm];
        _r3 = new float[mm];
        _i3 = new float[mm];
        _r4 = new float[mm];
        _i4 = new float[mm];
        int C = OceanSpectrum.CascadeCount;
        _ar = new float[C][];
        _ai = new float[C][];
        _br = new float[C][];
        _bi = new float[C][];
        _kxn = new float[C][];
        _kzn = new float[C][];
        _w = new float[C][];
        _m = new int[C][];
        for (int c = 0; c < C; c++)
        {
            _ar[c] = new float[mm];
            _ai[c] = new float[mm];
            _br[c] = new float[mm];
            _bi[c] = new float[mm];
            _kxn[c] = new float[mm];
            _kzn[c] = new float[mm];
            _w[c] = new float[mm];
            _m[c] = new int[mm];
        }
        int mmax = (int)(Math.Sqrt(OceanSpectrum.G * OceanSpectrum.KMax(C - 1) * 2) * OceanSpectrum.RepeatPeriod / (2 * Math.PI)) + 2;
        _cs = new float[mmax];
        _sn = new float[mmax];
        for (int i = 0; i < 4; i++)
            _pool.Add(new Snapshot(cpuResolution));
        Apply(force: true, time: 0);
    }

    // ───────────────────────────── update ─────────────────────────────

    /// <summary>Advance the wave clock to <paramref name="time"/> (s; any origin, e.g. the host's clock) and request an
    /// evaluation (asynchronous unless <see cref="Async"/> is off). Applies <see cref="Sea"/> changes. Call once per frame / tick.</summary>
    public void Update(double time)
    {
        Time = time;
        Apply(false, time);
        if (Math.Abs(time - _lastRequest) < MinInterval)
            return;
        _lastRequest = time;
        if (!Async)
        {
            Evaluate(time);
            return;
        }
        lock (_reqLock)
        {
            _reqTime = time;
            _reqVersion = _version;
            _reqParams = _params;
            _reqPending = true;
        }
        EnsureThread();
        if (_go.CurrentCount == 0)
        {
            try
            {
                _go.Release();
            }
            catch (SemaphoreFullException) { }
        }
        var cur = Volatile.Read(ref _current);
        if (cur == null || Math.Abs(time - cur.Time) > MaxLag)
        {
            SyncWaits++;
            Sync();
        }
    }

    /// <summary>Evaluate synchronously on the calling thread (tests, a server tick that wants it now). Not concurrently with
    /// itself or with an asynchronous evaluation (it waits for one in flight).</summary>
    public void Evaluate(double time)
    {
        Time = time;
        Apply(false, time);
        _idle.Wait();
        EvaluateNow(time, _version, _params);
    }

    /// <summary>Wait until no evaluation is in flight (tests).</summary>
    public void Sync()
    {
        while (true)
        {
            _idle.Wait();
            lock (_reqLock)
            if (!_reqPending && !_busy)
                return;
            Thread.Sleep(0);
        }
    }

    private void Apply(bool force, double time)
    {
        if (!force && (!Sea.SpectrumDiffers(_applied) || Math.Abs(time - _appliedAt) < ApplyInterval))
            return;
        _applied.CopyFrom(Sea);
        _appliedAt = time;
        _params = OceanSpectrum.Derive(_applied);
        OceanSpectrum.BuildRadialTable(_params, _radAmp, _radS);
        _version++;
    }

    private void EnsureThread()
    {
        if (_thread != null)
            return;
        _thread = new Thread(Loop) { IsBackground = true, Name = "bdv-ocean-waves", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    private void Loop()
    {
        // [wyrdmark-ocean] the queries' snapshot is on the frame's path (Update waits for it when it falls MaxLag behind): keep the
        // thread on performance cores under machine-wide load (macOS ranks threads by QoS, not Thread.Priority)
        ThreadQos.Set(QosClass.UserInteractive);
        while (true)
        {
            _go.Wait();
            if (_stop)
                return;
            double t;
            int v;
            OceanSpectrum.Params p;
            lock (_reqLock)
            {
                if (!_reqPending)
                    continue;
                t = _reqTime;
                v = _reqVersion;
                p = _reqParams;
                _reqPending = false;
                _busy = true;
                _idle.Reset();
            }
            try
            {
                EvaluateNow(t, v, p);
            }
            catch (Exception e) { Console.Error.WriteLine("[ocean] wave evaluation failed: " + e.Message); }
            finally { lock (_reqLock) _busy = false; _idle.Set(); }
        }
    }

    // ───────────────────────────── evaluation ─────────────────────────────

    private void EvaluateNow(double time, int version, in OceanSpectrum.Params p)
    {
        long t0 = Stopwatch.GetTimestamp();
        double c0 = ThreadCpu.Ms();
        if (_modesVersion != version)
            BuildModes(p, version);
        var snap = TakeFree();
        int M = CpuResolution, mm = M * M;
        // e^{i 2π m τ} for every frequency index (τ = time / period, fractional): exact every 32 steps, rotations between
        double tau = time / OceanSpectrum.RepeatPeriod;
        tau -= Math.Floor(tau);
        for (int m0 = 0; m0 < _cs.Length; m0 += 32)
        {
            double a0 = 2 * Math.PI * ((m0 * tau) % 1.0), d = 2 * Math.PI * tau;
            double c = Math.Cos(a0), s = Math.Sin(a0), dc = Math.Cos(d), ds = Math.Sin(d);
            int end = Math.Min(_cs.Length, m0 + 32);
            for (int m = m0; m < end; m++)
            {
                _cs[m] = (float)c;
                _sn[m] = (float)s;
                double nc = c * dc - s * ds;
                s = s * dc + c * ds;
                c = nc;
            }
        }
        long fftTicks = 0;
        bool acc = ComputeAcceleration;
        for (int cc = 0; cc < OceanSpectrum.CascadeCount; cc++)
        {
            float lam = (float)p.Chop;
            float[] ar = _ar[cc], ai = _ai[cc], br = _br[cc], bi = _bi[cc], kxn = _kxn[cc], kzn = _kzn[cc], ww = _w[cc];
            int[] mi = _m[cc];
            for (int i = 0; i < mm; i++)
            {
                float c = _cs[mi[i]], s = _sn[mi[i]];
                // p = A e^{−iφ}, q = B e^{+iφ}
                float pr = ar[i] * c + ai[i] * s, pi = ai[i] * c - ar[i] * s;
                float qr = br[i] * c - bi[i] * s, qi = bi[i] * c + br[i] * s;
                float hr = pr + qr, hi = pi + qi;                         // h̃
                float w = ww[i];
                float vr = w * (pi - qi), vi = w * (qr - pr);             // ∂h̃/∂t
                float kx = kxn[i] * lam, kz = kzn[i] * lam;
                // F1 = DY + i·DX = (1 − λk̂x) h̃
                _r1[i] = hr - kx * hr;
                _i1[i] = hi - kx * hi;
                // F2 = DZ + i·VY, DZ = iλk̂z h̃
                _r2[i] = -kz * hi - vi;
                _i2[i] = kz * hr + vr;
                // F3 = VX + i·VZ, VX = iλk̂x v, VZ = iλk̂z v
                _r3[i] = -kx * vi - kz * vr;
                _i3[i] = kx * vr - kz * vi;
                // F4 = AY: ∂²h̃/∂t² = −ω² h̃ (both halves of a mode turn at ±ω) — [wyrdmark-ocean] the water's vertical acceleration
                if (acc)
                {
                    _r4[i] = -w * w * hr;
                    _i4[i] = -w * w * hi;
                }
            }
            long f0 = Stopwatch.GetTimestamp();
            _fft.Inverse2DTransposed(_r1, _i1);
            _fft.Inverse2DTransposed(_r2, _i2);
            _fft.Inverse2DTransposed(_r3, _i3);
            if (acc)
                _fft.Inverse2DTransposed(_r4, _i4);
            fftTicks += Stopwatch.GetTimestamp() - f0;
            var g = snap.Grid[cc];
            // the transforms left their results transposed (x·M + z): the snapshot keeps that x-major order (sequential copy)
            for (int i = 0, o = 0; i < mm; i++, o += 8)
            {
                g[o] = _i1[i];
                g[o + 1] = _r1[i];
                g[o + 2] = _r2[i];
                g[o + 3] = acc ? _r4[i] : 0;   // (.w: AY — extrapolation adds v.w·dt = 0)
                g[o + 4] = _r3[i];
                g[o + 5] = _i2[i];
                g[o + 6] = _i3[i];
                g[o + 7] = 0;
            }
        }
        snap.Time = time;
        snap.Version = version;
        Volatile.Write(ref snap.Writing, 0);
        Volatile.Write(ref _current, snap);
        Evaluations++;
        LastEvalMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        LastEvalCpuMs = ThreadCpu.Available ? ThreadCpu.Ms() - c0 : double.NaN;   // (NaN: no per-thread clock here)
        LastFftMs = fftTicks * 1000.0 / Stopwatch.Frequency;
    }

    /// <summary>A snapshot that is neither current nor being read, marked as being written.</summary>
    private Snapshot TakeFree()
    {
        var cur = Volatile.Read(ref _current);
        lock (_pool)
        {
            foreach (var s in _pool)
            {
                if (ReferenceEquals(s, cur))
                    continue;
                Volatile.Write(ref s.Writing, 1);
                Interlocked.MemoryBarrier();
                if (Volatile.Read(ref s.Readers) == 0)
                    return s;
                Volatile.Write(ref s.Writing, 0);
            }
            var n = new Snapshot(CpuResolution) { Writing = 1 };
            _pool.Add(n);
            return n;
        }
    }

    private Snapshot? Acquire()
    {
        for (int spin = 0; spin < 64; spin++)
        {
            var s = Volatile.Read(ref _current);
            if (s == null)
                return null;
            Interlocked.Increment(ref s.Readers);
            if (Volatile.Read(ref s.Writing) == 0)
                return s;
            Interlocked.Decrement(ref s.Readers);
        }
        return null;
    }
    private static void Release(Snapshot s) => Interlocked.Decrement(ref s.Readers);

    /// <summary>The CPU modes of every cascade from the radial table (per applied sea-state version).</summary>
    private void BuildModes(in OceanSpectrum.Params p, int version)
    {
        OceanSpectrum.BuildRadialTable(p, _radAmpE, _radSE);
        int M = CpuResolution, N = OceanSpectrum.N;
        for (int c = 0; c < OceanSpectrum.CascadeCount; c++)
        {
            double L = OceanSpectrum.Sizes[c], dk = 2 * Math.PI / L;
            double kmin = OceanSpectrum.KMin[c], kmax = OceanSpectrum.CpuKMax(c, M, CpuBand);
            for (int jz = 0; jz < M; jz++)
                for (int jx = 0; jx < M; jx++)
                {
                    int i = jz * M + jx;
                    int sx = OceanSpectrum.Signed(jx, M), sz = OceanSpectrum.Signed(jz, M);
                    double kx = sx * dk, kz = sz * dk, k = Math.Sqrt(kx * kx + kz * kz);
                    if (k <= 0 || k < kmin || k >= kmax)
                    {
                        _ar[c][i] = _ai[c][i] = _br[c][i] = _bi[c][i] = 0;
                        _kxn[c][i] = _kzn[c][i] = 0;
                        _w[c][i] = 0;
                        _m[c][i] = 0;
                        continue;
                    }
                    int ix = (sx + N) % N, iz = (sz + N) % N, nx = (-sx + N) % N, nz = (-sz + N) % N;
                    var a = ModeAmplitude(p, _radAmpE, _radSE, c, ix, iz, kx, kz, k, dk);
                    var b = ModeAmplitude(p, _radAmpE, _radSE, c, nx, nz, -kx, -kz, k, dk);
                    _ar[c][i] = (float)a.X;
                    _ai[c][i] = (float)a.Y;
                    _br[c][i] = (float)b.X;
                    _bi[c][i] = -(float)b.Y;        // conj(h0(−k))
                    _kxn[c][i] = (float)(kx / k);
                    _kzn[c][i] = (float)(kz / k);
                    int m = Spectrum.M(c, ix, iz);
                    _m[c][i] = m;
                    _w[c][i] = (float)(2 * Math.PI * m / OceanSpectrum.RepeatPeriod);
                }
        }
        _modesVersion = version;
    }

    private Vector2d ModeAmplitude(in OceanSpectrum.Params p, float[] amp, float[] spread, int c, int ix, int iz, double kx, double kz, double k, double dk)
    {
        OceanSpectrum.Radial(amp, spread, k, out double ra, out double rs);
        double cosT = (kx * p.WindCos + kz * p.WindSin) / k;
        double c2 = Math.Max(0, 0.5 * (1 + cosT));
        double a = ra * dk * (c2 > 0 ? Math.Pow(c2, 0.5 * rs) : 0);
        var xi = Spectrum.Xi(c, ix, iz);
        return new Vector2d(xi.X * a, xi.Y * a);
    }

    private readonly record struct Vector2d(double X, double Y);

    // ───────────────────────────── queries ─────────────────────────────

    /// <summary>Surface height at world (x, z) now (<see cref="Time"/>). Thread-safe.</summary>
    public float HeightAt(float x, float z)
    {
        Sample(x, z, Time, out var s, velocity: false);
        return s.Height;
    }
    public float HeightAt(float x, float z, double time)
    {
        Sample(x, z, time, out var s, velocity: false);
        return s.Height;
    }
    /// <summary>Unit surface normal at world (x, z) now. Thread-safe.</summary>
    public Vector3 NormalAt(float x, float z)
    {
        Sample(x, z, Time, out var s, velocity: false);
        return s.Normal;
    }
    /// <summary>Water velocity at the surface above (x, z) now (orbital motion, m/s). Thread-safe.</summary>
    public Vector3 VelocityAt(float x, float z)
    {
        Sample(x, z, Time, out var s);
        return s.Velocity;
    }
    public void Sample(float x, float z, out OceanSample s) => Sample(x, z, Time, out s);

    /// <summary>Everything about the surface above (x, z) at wave time <paramref name="time"/> (within a few frames of
    /// <see cref="Time"/>: the snapshot is extrapolated with its velocities). Thread-safe, lock-free, allocation-free.</summary>
    public void Sample(float x, float z, double time, out OceanSample s, bool velocity = true)
    {
        var snap = Acquire();
        if (snap == null)
        {
            s = new OceanSample { Height = SeaLevel, Normal = Vector3.UnitY, Jacobian = 1 };
            return;
        }
        try
        {
            SampleIn(snap, x, z, time, out s, velocity);
        }
        finally { Release(snap); }
    }

    /// <summary>Many points at once (one snapshot for all: consistent, and cheaper). Thread-safe.</summary>
    public void SampleMany(ReadOnlySpan<Vector2> xz, Span<OceanSample> results, double? time = null)
    {
        var snap = Acquire();
        double t = time ?? Time;
        if (snap == null)
        {
            for (int i = 0; i < xz.Length; i++)
                results[i] = new OceanSample { Height = SeaLevel, Normal = Vector3.UnitY, Jacobian = 1 };
            return;
        }
        try
        {
            for (int i = 0; i < xz.Length; i++)
                SampleIn(snap, xz[i].X, xz[i].Y, t, out results[i], true);
        }
        finally { Release(snap); }
    }

    /// <summary>[wyrdmark-ocean] Many 3D points at once (their x, z; one snapshot for all) — what a physics world's water
    /// adapter passes (<see cref="Physics3D.IWaterSurface.SampleMany"/>). Thread-safe, allocation-free.</summary>
    public void SampleMany(ReadOnlySpan<Vector3> points, Span<OceanSample> results, double? time = null)
    {
        var snap = Acquire();
        double t = time ?? Time;
        if (snap == null)
        {
            for (int i = 0; i < points.Length; i++)
                results[i] = new OceanSample { Height = SeaLevel, Normal = Vector3.UnitY, Jacobian = 1 };
            return;
        }
        try
        {
            for (int i = 0; i < points.Length; i++)
                SampleIn(snap, points[i].X, points[i].Z, t, out results[i], true);
        }
        finally { Release(snap); }
    }

    /// <summary>Displacement of the surface point whose REST position is (px, pz) (no inversion) at <paramref name="time"/>:
    /// what the GPU vertex shader adds to a grid vertex there (gates, debugging). Thread-safe.</summary>
    public Vector3 DisplacementAtRest(float px, float pz, double time)
    {
        var snap = Acquire();
        if (snap == null)
            return Vector3.Zero;
        try
        {
            Field f = default;
            Eval(snap, px, pz, (float)Math.Clamp(time - snap.Time, -0.5, 0.5), ref f, derivatives: false, velocity: false);
            return new Vector3(f.Dx, f.Dy, f.Dz);
        }
        finally { Release(snap); }
    }

    /// <summary>Time of the snapshot queries read now (NaN before the first evaluation).</summary>
    public double SnapshotTime => Volatile.Read(ref _current)?.Time ?? double.NaN;

    private void SampleIn(Snapshot snap, float x, float z, double time, out OceanSample s, bool velocity)
    {
        float dt = (float)Math.Clamp(time - snap.Time, -0.5, 0.5);
        // Newton on p + D(p) = (x, z) with a backtracking line search (Solve). Near a folding crest the surface has several
        // sheets above one point and the residual has local minima: if the direct solve stalls, follow the root by
        // continuation (the horizontal displacement scaled ⅓ → ⅔ → 1: the map is near-identity at small scale), then try a
        // few starts around (x, z) and keep the best. Usually 2–3 evaluations; the fallbacks run for ~1 % of storm points.
        float px = x, pz = z;
        Field f = default;
        float r2 = Solve(snap, x, z, dt, 1f, ref px, ref pz, ref f, velocity);
        if (r2 > 1e-4f)
        {
            float qx = x, qz = z;
            Field g = default;
            Solve(snap, x, z, dt, 1f / 3f, ref qx, ref qz, ref g, velocity);
            Solve(snap, x, z, dt, 2f / 3f, ref qx, ref qz, ref g, velocity);
            float q2 = Solve(snap, x, z, dt, 1f, ref qx, ref qz, ref g, velocity);
            if (q2 < r2)
            {
                r2 = q2;
                px = qx;
                pz = qz;
                f = g;
            }
            for (int k = 0; k < 8 && r2 > 1e-4f; k++)
            {
                float ang = k * MathF.PI / 4f, rad = 1.5f + 0.75f * (k & 1);
                qx = x + MathF.Cos(ang) * rad;
                qz = z + MathF.Sin(ang) * rad;
                q2 = Solve(snap, x, z, dt, 1f, ref qx, ref qz, ref g, velocity);
                if (q2 < r2)
                {
                    r2 = q2;
                    px = qx;
                    pz = qz;
                    f = g;
                }
            }
        }
        bool converged = true;   // f holds the evaluation at the best point
        if (!converged)
            Eval(snap, px, pz, dt, ref f, derivatives: true, velocity: velocity);
        s.Height = SeaLevel + f.Dy;
        s.Displacement = new Vector3(f.Dx, f.Dy, f.Dz);
        var tx = new Vector3(1 + f.DxX, f.DyX, f.DzX);
        var tz = new Vector3(f.DxZ, f.DyZ, 1 + f.DzZ);
        var n = Vector3.Cross(tz, tx);
        float nl = n.Length();
        s.Normal = nl > 1e-6f ? n / nl : Vector3.UnitY;
        s.Velocity = new Vector3(f.Vx, f.Vy, f.Vz);
        s.VerticalAcceleration = f.Ay;
        s.Jacobian = (1 + f.DxX) * (1 + f.DzZ) - f.DxZ * f.DzX;
    }

    /// <summary>Damped Newton for p + k·Dxz(p) = (x, z) from (px, pz); returns the squared residual of the FULL map (k = 1) at the
    /// final point, with <paramref name="f"/> evaluated there.</summary>
    private float Solve(Snapshot snap, float x, float z, float dt, float k, ref float px, ref float pz, ref Field f, bool velocity)
    {
        Eval(snap, px, pz, dt, ref f, derivatives: true, velocity: velocity);
        float rx = px + k * f.Dx - x, rz = pz + k * f.Dz - z, r2 = rx * rx + rz * rz;
        for (int it = 0; it < 14 && r2 >= 1e-6f; it++)
        {
            float a = 1 + k * f.DxX, b = k * f.DxZ, c = k * f.DzX, d = 1 + k * f.DzZ;
            float det = a * d - b * c;
            float sx, sz;
            if (MathF.Abs(det) > 0.02f)
            {
                sx = (d * rx - b * rz) / det;
                sz = (a * rz - c * rx) / det;
            }
            else
            {
                sx = rx * 0.5f;
                sz = rz * 0.5f;
            }
            float step = 1f, nx = px, nz = pz, nr2 = r2, qx = rx, qz = rz;
            Field nf = f;
            for (int ls = 0; ls < 6; ls++)
            {
                nx = px - sx * step;
                nz = pz - sz * step;
                Eval(snap, nx, nz, dt, ref nf, derivatives: true, velocity: velocity);
                qx = nx + k * nf.Dx - x;
                qz = nz + k * nf.Dz - z;
                nr2 = qx * qx + qz * qz;
                if (nr2 < r2)
                    break;
                step *= 0.5f;
            }
            if (nr2 >= r2)
                break;
            px = nx;
            pz = nz;
            f = nf;
            r2 = nr2;
            rx = qx;
            rz = qz;
        }
        if (k == 1f)
            return r2;
        float fx = px + f.Dx - x, fz = pz + f.Dz - z;
        return fx * fx + fz * fz;
    }

    /// <summary>[gate] Cascades the queries sum (bit c = cascade c; default all).</summary>
    public int DebugCascadeMask = 7;

    private struct Field
    {
        public float Dx, Dy, Dz, Vx, Vy, Vz, Ay;
        public float DxX, DxZ, DyX, DyZ, DzX, DzZ;
    }

    /// <summary>Displacement (+ its gradient, + velocity) of rest point (px, pz), extrapolated by dt: the sum of the cascades,
    /// each damped by the shore map. Catmull-Rom on the periodic CPU grids; each texel is two Vector4s (displacement,
    /// velocity), so a tap is a few SIMD multiply-adds.</summary>
    private void Eval(Snapshot snap, float px, float pz, float dt, ref Field f, bool derivatives, bool velocity)
    {
        f = default;
        float depth = 1000f, open = 1f;
        Shore?.Sample(px, pz, out depth, out open);
        int M = CpuResolution, mask = M - 1;
        Vector4 sum = default, sdu = default, sdv = default, svel = default;
        for (int c = 0; c < OceanSpectrum.CascadeCount; c++)
        {
            if ((DebugCascadeMask & (1 << c)) == 0)
                continue;
            float att = OceanShoreMap.Attenuation(c, depth, open);
            if (att <= 0f)
                continue;
            float scale = M / OceanSpectrum.Sizes[c];
            float u = px * scale, v = pz * scale;
            float fu = MathF.Floor(u), fv = MathF.Floor(v);
            int iu = (int)fu, iv = (int)fv;
            Weights4(u - fu, out var wx, out var dx);
            Weights4(v - fv, out var wz, out var dz);
            var g = System.Runtime.InteropServices.MemoryMarshal.Cast<float, Vector4>(snap.Grid[c].AsSpan());
            Vector4 val = default, du = default, dv = default, vel = default;
            // x-major grid: texel (x, z) at x·M + z
            int c0 = ((iu - 1) & mask) * M, c1 = (iu & mask) * M, c2 = ((iu + 1) & mask) * M, c3 = ((iu + 2) & mask) * M;
            for (int j = 0; j < 4; j++)
            {
                int row = (iv - 1 + j) & mask;
                float wzj = j == 0 ? wz.X : j == 1 ? wz.Y : j == 2 ? wz.Z : wz.W;
                float dzj = j == 0 ? dz.X : j == 1 ? dz.Y : j == 2 ? dz.Z : dz.W;
                // the row's four taps along x
                int o0 = (row + c0) * 2, o1 = (row + c1) * 2, o2 = (row + c2) * 2, o3 = (row + c3) * 2;
                Vector4 v0 = g[o0 + 1], v1 = g[o1 + 1], v2 = g[o2 + 1], v3 = g[o3 + 1];
                Vector4 d0 = g[o0] + v0 * dt, d1 = g[o1] + v1 * dt, d2 = g[o2] + v2 * dt, d3 = g[o3] + v3 * dt;
                Vector4 rowV = d0 * wx.X + d1 * wx.Y + d2 * wx.Z + d3 * wx.W;
                val += rowV * wzj;
                if (derivatives)
                {
                    du += (d0 * dx.X + d1 * dx.Y + d2 * dx.Z + d3 * dx.W) * wzj;
                    dv += rowV * dzj;
                }
                if (velocity)
                    vel += (v0 * wx.X + v1 * wx.Y + v2 * wx.Z + v3 * wx.W) * wzj;
            }
            sum += val * att;
            if (derivatives)
            {
                float k = scale * att;
                sdu += du * k;
                sdv += dv * k;
            }
            if (velocity)
                svel += vel * att;
        }
        f.Dx = sum.X;
        f.Dy = sum.Y;
        f.Dz = sum.Z;
        f.Ay = sum.W;
        // [wyrdmark-ocean] the vertical extrapolation to second order with the acceleration (height ½·a·dt², velocity a·dt)
        f.Dy += 0.5f * f.Ay * dt * dt;
        f.DxX = sdu.X;
        f.DyX = sdu.Y;
        f.DzX = sdu.Z;
        f.DxZ = sdv.X;
        f.DyZ = sdv.Y;
        f.DzZ = sdv.Z;
        f.Vx = svel.X;
        f.Vy = svel.Y + f.Ay * dt;
        f.Vz = svel.Z;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Weights4(float t, out Vector4 w, out Vector4 d)
    {
        float t2 = t * t, t3 = t2 * t;
        w = new Vector4(-0.5f * t3 + t2 - 0.5f * t, 1.5f * t3 - 2.5f * t2 + 1f, -1.5f * t3 + 2f * t2 + 0.5f * t, 0.5f * t3 - 0.5f * t2);
        d = new Vector4(-1.5f * t2 + 2f * t - 0.5f, 4.5f * t2 - 5f * t, -4.5f * t2 + 4f * t + 0.5f, 1.5f * t2 - t);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Weights(float t, Span<float> w, Span<float> d)
    {
        float t2 = t * t, t3 = t2 * t;
        w[0] = -0.5f * t3 + t2 - 0.5f * t;
        w[1] = 1.5f * t3 - 2.5f * t2 + 1f;
        w[2] = -1.5f * t3 + 2f * t2 + 0.5f * t;
        w[3] = 0.5f * t3 - 0.5f * t2;
        d[0] = -1.5f * t2 + 2f * t - 0.5f;
        d[1] = 4.5f * t2 - 5f * t;
        d[2] = -4.5f * t2 + 4f * t + 0.5f;
        d[3] = 1.5f * t2 - t;
    }

    /// <summary>[wyrdmark-ocean] For a renderer without compute (GL): cascade <paramref name="c"/> of the latest snapshot as
    /// RGBA float texels — <paramref name="disp"/> = (Dx, Dy, Dz, Jacobian), <paramref name="deriv"/> = (∂h/∂x, ∂h/∂z,
    /// ∂Dx/∂x, ∂Dz/∂z) by central differences on the periodic grid. False before the first evaluation.</summary>
    internal bool CopyRenderGrid(int c, float[] disp, float[] deriv, double time, float[] scratch)
    {
        var snap = Acquire();
        if (snap == null)
            return false;
        try
        {
            int M = CpuResolution, mask = M - 1;
            float inv2h = M / (2f * OceanSpectrum.Sizes[c]);
            // the snapshot extrapolated to the frame's time with its velocities (the GPU path is exact every frame; this keeps
            // the CPU-fed surface smooth between the CPU's evaluations)
            float dt = (float)Math.Clamp(time - snap.Time, -0.25, 0.25);
            var src = snap.Grid[c];
            var g = scratch;
            for (int i = 0; i < M * M; i++)
            {
                int o = i * 8;
                g[o] = src[o] + src[o + 4] * dt;
                g[o + 1] = src[o + 1] + src[o + 5] * dt;
                g[o + 2] = src[o + 2] + src[o + 6] * dt;
            }
            for (int z = 0; z < M; z++)
                for (int x = 0; x < M; x++)
                {
                    int o = (x * M + z) * 8, i = (z * M + x) * 4;   // grid x-major, textures row-major
                    int xe = (((x + 1) & mask) * M + z) * 8, xw = (((x - 1) & mask) * M + z) * 8;
                    int zn = (x * M + ((z + 1) & mask)) * 8, zs = (x * M + ((z - 1) & mask)) * 8;
                    float dxx = (g[xe] - g[xw]) * inv2h, dzz = (g[zn + 2] - g[zs + 2]) * inv2h, dxz = (g[zn] - g[zs]) * inv2h;
                    disp[i] = g[o];
                    disp[i + 1] = g[o + 1];
                    disp[i + 2] = g[o + 2];
                    disp[i + 3] = (1 + dxx) * (1 + dzz) - dxz * dxz;
                    deriv[i] = (g[xe + 1] - g[xw + 1]) * inv2h;
                    deriv[i + 1] = (g[zn + 1] - g[zs + 1]) * inv2h;
                    deriv[i + 2] = dxx;
                    deriv[i + 3] = dzz;
                }
            return true;
        }
        finally { Release(snap); }
    }

    /// <summary>Exact field of the CPU's modes at rest point (px, pz) by direct summation (tests: checks the FFT and the
    /// interpolation). Slow: O(modes).</summary>
    public Vector3 DirectDisplacement(double px, double pz, double time)
    {
        if (_modesVersion != _version)
        {
            _idle.Wait();
            BuildModes(_params, _version);
        }
        double tau = time / OceanSpectrum.RepeatPeriod;
        tau -= Math.Floor(tau);
        int M = CpuResolution;
        double dx = 0, dy = 0, dz = 0;
        float depth = 1000f, open = 1f;
        Shore?.Sample((float)px, (float)pz, out depth, out open);
        for (int c = 0; c < OceanSpectrum.CascadeCount; c++)
        {
            double att = OceanShoreMap.Attenuation(c, depth, open);
            if (att <= 0)
                continue;
            double dk = 2 * Math.PI / OceanSpectrum.Sizes[c];
            for (int jz = 0; jz < M; jz++)
                for (int jx = 0; jx < M; jx++)
                {
                    int i = jz * M + jx;
                    if (_ar[c][i] == 0 && _ai[c][i] == 0 && _br[c][i] == 0 && _bi[c][i] == 0)
                        continue;
                    double phi = 2 * Math.PI * ((_m[c][i] * tau) % 1.0);
                    double co = Math.Cos(phi), si = Math.Sin(phi);
                    double pr = _ar[c][i] * co + _ai[c][i] * si, pi = _ai[c][i] * co - _ar[c][i] * si;
                    double qr = _br[c][i] * co - _bi[c][i] * si, qi = _bi[c][i] * co + _br[c][i] * si;
                    double hr = pr + qr, hi = pi + qi;
                    double kx = OceanSpectrum.Signed(jx, M) * dk, kz = OceanSpectrum.Signed(jz, M) * dk;
                    double e = kx * px + kz * pz, ec = Math.Cos(e), es = Math.Sin(e);
                    // Re(h̃ e^{ik·x}), Re(iλk̂ h̃ e^{ik·x}) = −λk̂ Im(h̃ e^{ik·x})
                    double re = hr * ec - hi * es, im = hr * es + hi * ec;
                    dy += re * att;
                    dx += -_params.Chop * _kxn[c][i] * im * att;
                    dz += -_params.Chop * _kzn[c][i] * im * att;
                }
        }
        return new Vector3((float)dx, (float)dy, (float)dz);
    }

    public void Dispose()
    {
        _stop = true;
        try
        {
            _go.Release();
        }
        catch (SemaphoreFullException) { }
        _thread?.Join(500);
    }
}
