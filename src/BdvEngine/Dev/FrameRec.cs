using BdvEngine.Rhi;
using BdvEngine.Rhi.WebGpu;
using BdvEngine.Rhi.WebGpu.Native;

namespace BdvEngine.Dev;

/// <summary>
/// [malleus-flicker] A frame recorder that does not touch the frame's timing. Every frame, the engine's back buffer is copied
/// (in the frame's own encoder, after the HUD) into one of a ring of reusable readbacks that are mapped once the GPU is done
/// with them — never waited for. Unlike <see cref="FrameCapture"/>, which waits for the GPU and so hides faults that only
/// appear while the CPU runs ahead of it, the frame's pacing is unchanged.
/// <para>Each arrived frame is reduced to a luminance thumbnail (192×108). Per frame <c>frames.csv</c> lists the mean change
/// from the previous frame, the share of thumbnail cells that changed by more than <see cref="CellJump"/> levels, the GC
/// counts and the game's marks (<see cref="Mark"/>). A frame unlike BOTH neighbours while they are alike (a flash), and a
/// frame where a large share of cells jumped at once (a pop), is written out as PNGs with its neighbours; sample frames
/// every 10 s show what was in view.</para>
/// Start: <c>BDV_FRAMEREC=dir[,seconds[,delay]]</c> (from the first frame) or <see cref="Start"/> (tests). WebGPU only.
/// </summary>
public static unsafe class FrameRec
{
    private static string? _dir;
    private static double _armAt = double.MaxValue, _endAt = double.MaxValue;
    private const int Slots = 10;
    private const int TW = 192, TH = 108;
    /// <summary>A thumbnail cell counts as changed past this many luminance levels (0..255).</summary>
    public static float CellJump = 14;
    /// <summary>A frame where more than this share of cells jumped is a pop (saved with two frames before, three after).</summary>
    public static float PopFrac = 0.005f;
    private static int _saveNext;
    private static bool _envPending;
    private static double _envSecs = 30, _envDelay = 45;

    static FrameRec()
    {
        var spec = Environment.GetEnvironmentVariable("BDV_FRAMEREC");
        if (string.IsNullOrWhiteSpace(spec))
            return;
        var p = spec.Split(',');
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        var ns = System.Globalization.NumberStyles.Float;
        if (p.Length > 1 && double.TryParse(p[1], ns, ci, out var s))
            _envSecs = s;
        if (p.Length > 2 && double.TryParse(p[2], ns, ci, out var d))
            _envDelay = d;
        _dir = p[0];
        _envPending = true;
    }

    private static double Now => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    /// <summary>Record every frame for <paramref name="seconds"/> from now into <paramref name="dir"/> (a new frames.csv).</summary>
    public static void Start(string dir, double seconds)
    {
        Directory.CreateDirectory(dir);
        _dir = dir;
        _envPending = false;
        _armAt = Now;
        _endAt = _armAt + seconds;
        _frame = _recorded = _dropped = _processed = _flashes = _pops = 0;
        _hist.Clear();
        PopFrames.Clear();
        _lastT = 0;
        _nextSample = 0;
        _saveNext = 0;
        _csv?.Dispose();
        _csv = null;
        _done = false;
        _marks = "";
        foreach (var s in _slots)
        if (s != null && s.State == St.Held)
            s.State = St.Free;
    }

    /// <summary>A recording is armed or running (frames still to arrive).</summary>
    public static bool Active => _dir != null && !_done && _armAt != double.MaxValue;

    private static bool _done = true;
    private static string _marks = "";
    /// <summary>Note something that happened this frame (lands in frames.csv on the frame being recorded).</summary>
    public static void Mark(string what)
    {
        if (!Active)
            return;   // free when nothing records (the game marks every pool rewrite)
        if (_marks.Length == 0)
            _marks = what;
        else if (!("+" + _marks + "+").Contains("+" + what + "+", StringComparison.Ordinal))
            _marks += "+" + what;
    }

    private enum St
    {
        Free, Recorded, Mapping, Held
    }
    private sealed class Slot
    {
        public GpuReadback? Rb; public St State; public long SubmitAt; public int Frame; public double T;
        public string Marks = ""; public int W, H, Padded; public int G0, G1, G2;
        public float[] Thumb = new float[TW * TH];
    }
    private static readonly Slot[] _slots = new Slot[Slots];
    private static int _frame, _recorded, _dropped, _processed, _flashes, _pops, _nextSample;
    /// <summary>Flashes / pops caught by the current (or last) recording.</summary>
    public static int Flashes => _flashes;
    public static int Pops => _pops;
    /// <summary>The recording's frame index now, and the frames each pop was caught at (tests: pops after a moment).</summary>
    public static int Frame => _frame;
    public static readonly List<int> PopFrames = new();
    private static readonly List<Slot> _hist = new();   // the last three processed frames, in order
    private static StreamWriter? _csv;
    private static double _lastT;

    /// <summary>Engine, WebGPU frame end, before the frame's last submit: collect what arrived, record this frame.</summary>
    internal static void EndOfFrame(RhiGl rhi, GpuTexture bb)
    {
        if (_envPending)
        {
            _envPending = false;
            Start(_dir!, _envSecs);
            _armAt += _envDelay;
            _endAt += _envDelay;
        }
        if (_dir == null || _done)
            return;
        double now = Now;
        // what arrived (in frame order)
        while (true)
        {
            Slot? next = null;
            foreach (var s in _slots)
            if (s != null && s.State is St.Recorded or St.Mapping && (next == null || s.Frame < next.Frame))
                next = s;
            if (next == null)
                break;
            if (next.State == St.Recorded)
            {
                if (rhi.SubmitCount <= next.SubmitAt)
                    break;
                rhi.FinishPending();
                next.Rb!.BeginMap((ulong)(next.Padded * next.H));
                next.State = St.Mapping;
            }
            if (!next.Rb!.Poll())
                break;
            Process(next);
        }
        if (now >= _endAt)
        {
            if (_slots.All(s => s == null || s.State is St.Free or St.Held))
                Finish();
            _marks = "";
            return;
        }
        if (now < _armAt)
        {
            _marks = "";
            return;
        }
        // record this frame
        Slot? free = null;
        for (int i = 0; i < Slots; i++)
        {
            _slots[i] ??= new Slot();
            if (_slots[i].State == St.Free)
            {
                free = _slots[i];
                break;
            }
        }
        _frame++;
        if (free == null)
        {
            _dropped++;
            _marks = "";
            return;
        }
        int w = bb.Width, h = bb.Height, padded = (w * 4 + 255) & ~255;
        ulong need = (ulong)(padded * h);
        if (free.Rb == null || free.Rb.Capacity < need)
        {
            free.Rb?.Dispose();
            free.Rb = rhi.Device.CreateReadback(need, "framerec");
        }
        if (free.Rb == null)
        {
            _done = true;
            Console.WriteLine("[framerec] no readbacks on this device: off");
            return;
        }
        var enc = (WgpuCommandEncoder)rhi.ComputeEncoder();
        var src = new WGPUTexelCopyTextureInfo { Texture = ((WgpuTexture)bb).Handle, MipLevel = 0, Aspect = WGPUTextureAspect.All };
        var dst = new WGPUTexelCopyBufferInfo { Buffer = ((WgpuBuffer)free.Rb.Staging).Handle, Layout = new WGPUTexelCopyBufferLayout { Offset = 0, BytesPerRow = (uint)padded, RowsPerImage = (uint)h } };
        var ext = new WGPUExtent3D { Width = (uint)w, Height = (uint)h, DepthOrArrayLayers = 1 };
        Wgpu.CommandEncoderCopyTextureToBuffer(enc.Handle, &src, &dst, &ext);
        free.State = St.Recorded;
        free.SubmitAt = rhi.SubmitCount;
        free.Frame = _frame;
        free.T = now - _armAt;
        free.W = w;
        free.H = h;
        free.Padded = padded;
        free.Marks = _marks;
        _marks = "";
        free.G0 = GC.CollectionCount(0);
        free.G1 = GC.CollectionCount(1);
        free.G2 = GC.CollectionCount(2);
        _recorded++;
    }

    private static void Process(Slot s)
    {
        var d = s.Rb!.Data;
        for (int y = 0; y < TH; y++)
            for (int x = 0; x < TW; x++)
            {
                float sum = 0;
                for (int k = 0; k < 4; k++)
                {
                    int px = x * s.W / TW + (k & 1) * (s.W / TW / 2), py = y * s.H / TH + (k >> 1) * (s.H / TH / 2);
                    int o = py * s.Padded + px * 4;
                    sum += 0.2126f * d[o] + 0.7152f * d[o + 1] + 0.0722f * d[o + 2];
                }
                s.Thumb[y * TW + x] = sum * 0.25f;
            }
        s.State = St.Held;
        _processed++;
        Slot? prev = _hist.Count > 0 ? _hist[^1] : null;
        bool consecutive = prev != null && prev.Frame == s.Frame - 1;
        var (meanP, fracP) = prev != null ? Diff(s.Thumb, prev.Thumb) : (0f, 0f);
        _hist.Add(s);
        if (_csv == null)
        {
            _csv = new StreamWriter(Path.Combine(_dir!, "frames.csv"));
            _csv.WriteLine("frame,t,dt_ms,mean_prev,frac_prev,gc0,gc1,gc2,marks");
        }
        _csv.WriteLine($"{s.Frame},{s.T:F4},{(s.T - _lastT) * 1000:F1},{meanP:F3},{fracP:F4},{s.G0},{s.G1},{s.G2},{s.Marks}");
        _lastT = s.T;
        if (_processed - 1 >= _nextSample)
        {
            _nextSample += 600;
            Write(s, Path.Combine(_dir!, $"sample_f{s.Frame:00000}.png"));
        }
        if (_saveNext > 0)
        {
            _saveNext--;
            Write(s, Path.Combine(_dir!, $"pop{_pops:00}_f{s.Frame:00000}.png"));
        }
        else if (consecutive && fracP > PopFrac && _pops < 25)
        {
            _pops++;
            PopFrames.Add(s.Frame);
            Console.WriteLine($"[framerec] pop at frame {s.Frame} (t {s.T:F3} s): {fracP * 100:F2}% of the picture jumped (mean {meanP:F2}) marks [{prev!.Marks}|{s.Marks}]");
            if (_hist.Count >= 3)
                Write(_hist[^3], Path.Combine(_dir!, $"pop{_pops:00}_f{_hist[^3].Frame:00000}.png"));
            Write(prev, Path.Combine(_dir!, $"pop{_pops:00}_f{prev.Frame:00000}.png"));
            Write(s, Path.Combine(_dir!, $"pop{_pops:00}_f{s.Frame:00000}.png"));
            _saveNext = 3;
        }
        if (_hist.Count >= 3)
        {
            var a = _hist[^3];
            var b = _hist[^2];
            var c = _hist[^1];
            if (b.Frame == a.Frame + 1 && c.Frame == b.Frame + 1)
            {
                var (_, fab) = Diff(a.Thumb, b.Thumb);
                var (_, fbc) = Diff(b.Thumb, c.Thumb);
                var (_, fac) = Diff(a.Thumb, c.Thumb);
                float m = Math.Min(fab, fbc);
                if (m > 0.008f && m > 3 * fac && _flashes < 30)
                {
                    _flashes++;
                    Console.WriteLine($"[framerec] flash at frame {b.Frame} (t {b.T:F3} s): {m * 100:F2}% of the picture unlike both neighbours (they differ on {fac * 100:F2}%) marks [{a.Marks}|{b.Marks}|{c.Marks}]");
                    foreach (var (sl, tag) in new[] { (a, "a"), (b, "b"), (c, "c") })
                        Write(sl, Path.Combine(_dir!, $"flash{_flashes:00}_f{b.Frame:00000}_{tag}.png"));
                }
            }
            _hist[0].State = St.Free;   // no longer a neighbour
            _hist.RemoveAt(0);
        }
    }

    /// <summary>Mean absolute luminance change and the share of cells past <see cref="CellJump"/>.</summary>
    private static (float Mean, float Frac) Diff(float[] p, float[] q)
    {
        double s = 0;
        int n = 0;
        for (int i = 0; i < p.Length; i++)
        {
            float a = Math.Abs(p[i] - q[i]);
            s += a;
            if (a > CellJump)
                n++;
        }
        return ((float)(s / p.Length), n / (float)p.Length);
    }

    /// <summary>Half-size PNG of a held frame (rows bottom-up, as the back buffer).</summary>
    private static void Write(Slot s, string path)
    {
        var d = s.Rb!.Data;
        int w = s.W / 2, h = s.H / 2;
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = (y * 2) * s.Padded + (x * 2) * 4, q = (y * w + x) * 4;
                rgba[q] = d[o];
                rgba[q + 1] = d[o + 1];
                rgba[q + 2] = d[o + 2];
                rgba[q + 3] = 255;
            }
        FrameCapture.WritePng(path, rgba, w, h, true);
    }

    private static void Finish()
    {
        _done = true;
        _armAt = _endAt = double.MaxValue;
        _csv?.Flush();
        _csv?.Dispose();
        _csv = null;
        Console.WriteLine($"[framerec] done: {_frame} frames, {_recorded} recorded, {_dropped} dropped (no free slot), {_processed} arrived, {_flashes} flashes, {_pops} pops → {_dir}");
        foreach (var s in _slots)
        if (s != null && s.State == St.Held)
            s.State = St.Free;
        _hist.Clear();
    }
}
