using System.Numerics;

namespace BdvEngine;

/// <summary>
/// [malleus-sound] A stereo impulse response prepared for <see cref="ReverbZone.SetImpulse(ImpulseResponse?)"/>: its partition
/// spectra for the three convolution stages. Immutable and shareable between zones (prepare it once on a worker thread and
/// keep it). Memory ≈ 16 bytes per frame of impulse (two channels of half spectra).
/// </summary>
public sealed class ImpulseResponse
{
    internal static readonly (int P, int Start, int End)[] STAGES = { (128, 0, 2048), (1024, 2048, 16384), (8192, 16384, int.MaxValue) };
    internal sealed class Stage
    {
        public int P, N, Bins, Offset, Count;
        public float[][] HlR = null!, HlI = null!, HrR = null!, HrI = null!;   // [partition][bin]
    }
    /// <summary>Length in frames.</summary>
    public readonly int Length;
    internal readonly Stage[] Stages;
    public long Bytes
    {
        get;
    }

    private ImpulseResponse(int length, Stage[] stages)
    {
        Length = length;
        Stages = stages;
        long b = 0;
        foreach (var s in stages)
            b += 16L * s.Count * s.Bins;
        Bytes = b;
    }

    /// <summary>Partition and transform an impulse (left, right; the mixer's sample rate).</summary>
    public static ImpulseResponse Prepare(float[] left, float[]? right = null)
    {
        right ??= left;
        int len = Math.Max(left.Length, right.Length);
        var stages = new List<Stage>();
        foreach (var (P, start, end0) in STAGES)
        {
            int end = Math.Min(end0, len);
            if (start >= end)
                break;
            int count = (end - start + P - 1) / P, N = 2 * P, bins = P + 1;
            var st = new Stage { P = P, N = N, Bins = bins, Offset = start, Count = count, HlR = new float[count][], HlI = new float[count][], HrR = new float[count][], HrI = new float[count][] };
            using var fft = new Fft(N);
            var ar = new float[N];
            var ai = new float[N];
            var zr = new float[N];
            var zi = new float[N];
            for (int m = 0; m < count; m++)
            {
                Array.Clear(ar);
                Array.Clear(ai);
                int o = start + m * P;
                for (int i = 0; i < P; i++)
                {
                    int k = o + i;
                    if (k < left.Length)
                        ar[i] = left[k];
                    if (k < right.Length)
                        ai[i] = right[k];
                }
                fft.Forward(ar, ai, zr, zi);
                st.HlR[m] = new float[bins];
                st.HlI[m] = new float[bins];
                st.HrR[m] = new float[bins];
                st.HrI[m] = new float[bins];
                ConvolutionEngine.Unpack(zr, zi, N, st.HlR[m], st.HlI[m], st.HrR[m], st.HrI[m]);
            }
            stages.Add(st);
        }
        return new ImpulseResponse(len, stages.ToArray());
    }
}

/// <summary>
/// [malleus-sound] Non-uniformly partitioned convolution behind a <see cref="ReverbZone"/> with an impulse response — what
/// Chrome's ConvolverNode does (ReverbConvolver), built as an engine's convolution reverb. Three uniformly partitioned
/// overlap-save stages:
/// <list type="bullet">
/// <item>head: 128-frame partitions over the first 2048 frames — zero latency, in the mixer's block;</item>
/// <item>body: 1024-frame partitions from 2048 to 16384 (computed when each 1024 frames of input are in, 1024 frames early);</item>
/// <item>tail: 8192-frame partitions from 16384 on, on the thread pool (an IThreadPoolWorkItem: nothing allocated) with a whole
/// stage (8192 frames) of slack; an offline mixer computes it in line, so renders stay deterministic.</item>
/// </list>
/// Real signals are kept as half spectra; one complex FFT of (xL + i·xR) gives both input spectra, one inverse FFT of
/// (YL + i·YR) both outputs. Gate: <c>tools/check_audio_mixer.cs</c> (equals direct convolution).
/// </summary>
internal sealed class ConvolutionEngine : IThreadPoolWorkItem
{
    private const int B = SpatialAudio.BlockFrames;

    /// <summary>Per-engine runtime state for one filter (allocated off the mixer thread).</summary>
    internal sealed class State
    {
        public readonly ImpulseResponse Ir;
        public readonly St[] Stages;
        public State(ImpulseResponse ir)
        {
            Ir = ir;
            Stages = new St[ir.Stages.Length];
            for (int s = 0; s < Stages.Length; s++)
            {
                var f = ir.Stages[s];
                var st = Stages[s] = new St { F = f };
                st.InL = new float[f.N];
                st.InR = new float[f.N];
                st.JobL = new float[f.N];
                st.JobR = new float[f.N];
                st.XlR = new float[f.Count][];
                st.XlI = new float[f.Count][];
                st.XrR = new float[f.Count][];
                st.XrI = new float[f.Count][];
                for (int m = 0; m < f.Count; m++)
                {
                    st.XlR[m] = new float[f.Bins];
                    st.XlI[m] = new float[f.Bins];
                    st.XrR[m] = new float[f.Bins];
                    st.XrI[m] = new float[f.Bins];
                }
                st.OutL = new float[f.P];
                st.OutR = new float[f.P];
                st.Fft = new Fft(f.N);
                st.Zr = new float[f.N];
                st.Zi = new float[f.N];
                st.Wr = new float[f.Bins];
                st.Wi = new float[f.Bins];
                st.Vr = new float[f.Bins];
                st.Vi = new float[f.Bins];
                st.Yr = new float[f.N];
                st.Yi = new float[f.N];
            }
        }
    }
    internal sealed class St
    {
        public ImpulseResponse.Stage F = null!;
        public float[] InL = null!, InR = null!, JobL = null!, JobR = null!;   // overlap-save window [previous P | this P]
        public int Fill, Head;
        public long Blocks;
        public float[][] XlR = null!, XlI = null!, XrR = null!, XrI = null!;   // frequency-domain delay line of input spectra
        public float[] OutL = null!, OutR = null!;
        public long OutAt;
        public Fft Fft = null!;
        public float[] Zr = null!, Zi = null!, Wr = null!, Wi = null!, Vr = null!, Vi = null!, Yr = null!, Yi = null!;
    }

    private State? _cur;
    private volatile State? _pending;
    private const int RingSize = 1 << 16, RingMask = RingSize - 1;
    private readonly float[] _ringL = new float[RingSize], _ringR = new float[RingSize];
    private long _now;
    private readonly ManualResetEventSlim _done = new(true);
    private St? _job;
    private long _jobStart, _jobDue;

    public int TailFrames => (_cur ?? _pending)?.Ir.Length ?? 0;
    public void SetPending(ImpulseResponse ir) => _pending = new State(ir);

    /// <summary>Mixer thread, before the block: pick up a new filter (the old state and tail dropped).</summary>
    public void Swap()
    {
        var p = _pending;
        if (p == null)
            return;
        _pending = null;
        if (_job != null)
        {
            _done.Wait();
            _job = null;
        }
        _cur = p;
        Array.Clear(_ringL);
        Array.Clear(_ringR);
    }

    /// <summary>One block: input (L, R) in, output × gain (ramped g0 → g1) added into outL / outR.</summary>
    public void Process(float[] inL, float[] inR, float[] outL, float[] outR, float g0, float g1, bool inline)
    {
        var cur = _cur;
        if (cur == null)
            return;
        long now = _now;
        foreach (var st in cur.Stages)
        {
            int P = st.F.P;
            Array.Copy(inL, 0, st.InL, P + st.Fill, B);
            Array.Copy(inR, 0, st.InR, P + st.Fill, B);
            st.Fill += B;
            if (st.Fill < P)
                continue;
            long blockStart = now + B - P;   // where this P-block of input began
            if (P == 8192 && !inline)
            {
                if (_job != null)
                {
                    _done.Wait();
                    Integrate(_job);
                    _job = null;
                }
                Array.Copy(st.InL, st.JobL, st.F.N);
                Array.Copy(st.InR, st.JobR, st.F.N);
                _job = st;
                _jobStart = blockStart;
                _jobDue = blockStart + st.F.Offset;
                _done.Reset();
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
            }
            else
            {
                Compute(st, st.InL, st.InR, blockStart);
                Integrate(st);
            }
            Array.Copy(st.InL, P, st.InL, 0, P);
            Array.Copy(st.InR, P, st.InR, 0, P);
            st.Fill = 0;
        }
        if (_job != null && _jobDue < now + B)
        {
            _done.Wait();
            Integrate(_job);
            _job = null;
        }
        float dg = (g1 - g0) / B;
        for (int i = 0; i < B; i++)
        {
            int r = (int)((now + i) & RingMask);
            float g = g0 + dg * (i + 1);
            outL[i] += _ringL[r] * g;
            outR[i] += _ringR[r] * g;
            _ringL[r] = 0;
            _ringR[r] = 0;
        }
        _now = now + B;
    }

    void IThreadPoolWorkItem.Execute()
    {
        try
        {
            var st = _job;
            if (st != null)
                Compute(st, st.JobL, st.JobR, _jobStart);
        }
        finally { _done.Set(); }
    }

    /// <summary>Overlap-save of one stage for the P-block that began at <paramref name="blockStart"/>: Y = Σ X(j−m)·H(m).</summary>
    private static void Compute(St st, float[] winL, float[] winR, long blockStart)
    {
        var f = st.F;
        int N = f.N, bins = f.Bins, P = f.P;
        st.Fft.Forward(winL, winR, st.Zr, st.Zi);
        int head = st.Head = (st.Head + 1) % f.Count;
        Unpack(st.Zr, st.Zi, N, st.XlR[head], st.XlI[head], st.XrR[head], st.XrI[head]);
        st.Blocks++;
        Array.Clear(st.Wr);
        Array.Clear(st.Wi);
        Array.Clear(st.Vr);
        Array.Clear(st.Vi);
        int parts = (int)Math.Min(f.Count, st.Blocks);
        for (int m = 0; m < parts; m++)
        {
            int slot = (head - m + f.Count) % f.Count;
            Cmac(st.XlR[slot], st.XlI[slot], f.HlR[m], f.HlI[m], st.Wr, st.Wi, bins);
            Cmac(st.XrR[slot], st.XrI[slot], f.HrR[m], f.HrI[m], st.Vr, st.Vi, bins);
        }
        // Y = YL + i·YR over the full spectrum (k > N/2 from each half's conjugate symmetry); inverse → yL + i·yR
        var zr = st.Zr;
        var zi = st.Zi;
        var ylr = st.Wr;
        var yli = st.Wi;
        var yrr = st.Vr;
        var yri = st.Vi;
        for (int k = 0; k < bins; k++)
        {
            zr[k] = ylr[k] - yri[k];
            zi[k] = yli[k] + yrr[k];
        }
        for (int k = bins; k < N; k++)
        {
            int m = N - k;
            zr[k] = ylr[m] + yri[m];
            zi[k] = -yli[m] + yrr[m];
        }
        st.Fft.Inverse(zr, zi, st.Yr, st.Yi);
        Array.Copy(st.Yr, P, st.OutL, 0, P);
        Array.Copy(st.Yi, P, st.OutR, 0, P);
        st.OutAt = blockStart + f.Offset;
    }

    private void Integrate(St st)
    {
        long at = st.OutAt;
        int P = st.F.P;
        for (int i = 0; i < P; i++)
        {
            int r = (int)((at + i) & RingMask);
            _ringL[r] += st.OutL[i];
            _ringR[r] += st.OutR[i];
        }
    }

    /// <summary>The half spectra of two real signals packed as one complex FFT Z = FFT(a + i·b).</summary>
    internal static void Unpack(float[] zr, float[] zi, int n, float[] ar, float[] ai, float[] br, float[] bi)
    {
        int bins = n / 2 + 1;
        for (int k = 0; k < bins; k++)
        {
            int m = (n - k) & (n - 1);
            ar[k] = 0.5f * (zr[k] + zr[m]);
            ai[k] = 0.5f * (zi[k] - zi[m]);
            br[k] = 0.5f * (zi[k] + zi[m]);
            bi[k] = -0.5f * (zr[k] - zr[m]);
        }
    }

    /// <summary>acc += a · b (complex, split arrays), SIMD.</summary>
    private static void Cmac(float[] ar, float[] ai, float[] br, float[] bi, float[] accR, float[] accI, int n)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            int vw = Vector<float>.Count;
            for (; i + vw <= n; i += vw)
            {
                var a = new Vector<float>(ar, i);
                var b = new Vector<float>(ai, i);
                var c = new Vector<float>(br, i);
                var d = new Vector<float>(bi, i);
                (new Vector<float>(accR, i) + a * c - b * d).CopyTo(accR, i);
                (new Vector<float>(accI, i) + a * d + b * c).CopyTo(accI, i);
            }
        }
        for (; i < n; i++)
        {
            float a = ar[i], b = ai[i], c = br[i], d = bi[i];
            accR[i] += a * c - b * d;
            accI[i] += a * d + b * c;
        }
    }
}
