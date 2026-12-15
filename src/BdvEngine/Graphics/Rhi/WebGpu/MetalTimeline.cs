using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BdvEngine.Rhi.WebGpu;

/// <summary>
/// [wyrdmark-gpuprof] The GPU's own timeline on macOS: every Metal command buffer the process commits, with the host times
/// Metal records for it (<c>GPUStartTime</c> / <c>GPUEndTime</c>: when the GPU started and finished executing it). Pass
/// timestamps (MTLCounterSampleBuffer at stage boundaries) cannot say when the GPU was idle, whether frames overlap, or where
/// a depth-only pass ran (Metal samples none for those); the command buffers can — the ground truth that Instruments' Metal
/// System Trace shows (unavailable here: macOS 27's AMFI refuses Xcode 26.0's DTServiceHub).
///
/// <c>BDV_MTL_TIMELINE=1</c> swizzles <c>-[MTLCommandBuffer commit]</c> (the device's concrete command-buffer class) once:
/// each committed buffer is retained with the frame it belongs to, read when it has completed (<see cref="Poll"/>, main
/// thread) and released. Off by default; nothing is hooked when off. Diagnostics only (the bench's <c>gpuTimeline</c>).
/// </summary>
public static unsafe class MetalTimeline
{
    public static readonly bool Enabled = OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("BDV_MTL_TIMELINE") == "1";

    /// <summary>One completed command buffer: host times in seconds (CACurrentMediaTime's clock).</summary>
    public struct Cb
    {
        public int Frame, Label;
        public double Commit, KernelStart, KernelEnd, GpuStart, GpuEnd;
    }

    private const string ObjCLib = "/usr/lib/libobjc.A.dylib";
    [DllImport(ObjCLib)] private static extern nint objc_getClass(string name);
    [DllImport(ObjCLib)] private static extern nint sel_registerName(string name);
    [DllImport(ObjCLib)] private static extern nint object_getClass(nint obj);
    [DllImport(ObjCLib)] private static extern nint class_getInstanceMethod(nint cls, nint sel);
    [DllImport(ObjCLib)] private static extern nint method_getImplementation(nint m);
    [DllImport(ObjCLib)] private static extern nint method_setImplementation(nint m, nint imp);
    [DllImport(ObjCLib)] private static extern nint class_getName(nint cls);
    [DllImport(ObjCLib)] private static extern nint objc_retain(nint obj);
    [DllImport(ObjCLib)] private static extern void objc_release(nint obj);
    [DllImport("/System/Library/Frameworks/Metal.framework/Metal")] private static extern nint MTLCreateSystemDefaultDevice();
    [DllImport("/System/Library/Frameworks/QuartzCore.framework/QuartzCore")] private static extern double CACurrentMediaTime();

    private static delegate* unmanaged<nint, nint, nint> _send;
    private static delegate* unmanaged<nint, nint, double> _sendD;
    private static delegate* unmanaged<nint, nint, nuint> _sendU;
    private static delegate* unmanaged<nint, nint, void> _origCommit;
    private static delegate* unmanaged<nint, nint, ulong*, ulong*, void> _sendTs;
    private static nint _dev, _selSampleTs;
    private static nint _selStatus, _selGpuStart, _selGpuEnd, _selKStart, _selKEnd, _selLabel, _selUtf8;
    private static bool _installed, _failed;

    // committed, not yet completed (a ring; the commit hook may run on the submission thread)
    private struct Pending
    {
        public nint Obj; public int Frame; public double Commit;
    }
    private static readonly Pending[] _ring = new Pending[4096];
    private static int _head, _tail;   // [_tail, _head) live; guarded by _lock
    private static readonly object _lock = new();

    /// <summary>The frame the next commits belong to (the engine sets it at every frame start).</summary>
    public static volatile int Frame;
    /// <summary>Completed command buffers are kept while true (the bench's measuring window).</summary>
    public static bool Recording;
    public static readonly List<Cb> Records = new(16384);
    private static readonly List<string> _labels = new() { "(none)" };
    private static readonly Dictionary<ulong, int> _labelIds = new();
    public static IReadOnlyList<string> Labels => _labels;
    public static long Dropped;

    /// <summary>[wyrdmark-perf-render] Command buffers committed, the most in one frame (and which), the most committed and not
    /// yet seen completed at once (and when) — the pool high-water mark Metal sizes its command-buffer storage by.</summary>
    public static long Commits;
    public static int MaxPerFrame, MaxPerFrameAt, MaxPending, MaxPendingAt;
    private static int _cFrame = -1, _cInFrame;

    /// <summary>Hook <c>commit</c> (idempotent). False when unavailable (not macOS, no Metal, already failed).</summary>
    public static bool Install()
    {
        if (_installed)
            return true;
        if (!Enabled || _failed)
            return false;
        try
        {
            nint lib = NativeLibrary.Load(ObjCLib);
            nint send = NativeLibrary.GetExport(lib, "objc_msgSend");
            _send = (delegate* unmanaged<nint, nint, nint>)send;
            _sendD = (delegate* unmanaged<nint, nint, double>)send;
            _sendU = (delegate* unmanaged<nint, nint, nuint>)send;
            _sendTs = (delegate* unmanaged<nint, nint, ulong*, ulong*, void>)send;
            _selSampleTs = sel_registerName("sampleTimestamps:gpuTimestamp:");
            _selStatus = sel_registerName("status");
            _selGpuStart = sel_registerName("GPUStartTime");
            _selGpuEnd = sel_registerName("GPUEndTime");
            _selKStart = sel_registerName("kernelStartTime");
            _selKEnd = sel_registerName("kernelEndTime");
            _selLabel = sel_registerName("label");
            _selUtf8 = sel_registerName("UTF8String");
            // the concrete command-buffer class: a throwaway buffer from the system device (the device wgpu uses on a one-GPU Mac)
            nint dev = MTLCreateSystemDefaultDevice();
            if (dev == 0)
            {
                _failed = true;
                return false;
            }
            _dev = dev;
            nint queue = _send(dev, sel_registerName("newCommandQueue"));
            nint cb = _send(queue, sel_registerName("commandBufferWithUnretainedReferences"));
            nint cls = object_getClass(cb);
            nint m = class_getInstanceMethod(cls, sel_registerName("commit"));
            if (m == 0)
            {
                _failed = true;
                return false;
            }
            _origCommit = (delegate* unmanaged<nint, nint, void>)method_getImplementation(m);
            method_setImplementation(m, (nint)(delegate* unmanaged<nint, nint, void>)&CommitHook);
            objc_release(queue);
            _installed = true;
            Console.WriteLine($"[mtl-timeline] hooked -[{Marshal.PtrToStringUTF8(class_getName(cls))} commit]");
            return true;
        }
        catch (Exception e) { _failed = true; Console.WriteLine("[mtl-timeline] unavailable: " + e.Message); return false; }
    }

    [UnmanagedCallersOnly]
    private static void CommitHook(nint self, nint sel)
    {
        try
        {
            double now = CACurrentMediaTime();
            lock (_lock)
            {
                // [wyrdmark-perf-render] command buffers per frame / alive at once (Metal pools each one's storage at its peak)
                Commits++;
                int f = Frame;
                if (f != _cFrame)
                {
                    _cFrame = f;
                    _cInFrame = 0;
                }
                if (++_cInFrame > MaxPerFrame)
                {
                    MaxPerFrame = _cInFrame;
                    MaxPerFrameAt = f;
                }
                if (_head - _tail + 1 > MaxPending)
                {
                    MaxPending = _head - _tail + 1;
                    MaxPendingAt = f;
                }
                if (_head - _tail < _ring.Length)
                {
                    objc_retain(self);
                    _ring[_head % _ring.Length] = new Pending { Obj = self, Frame = Frame, Commit = now };
                    _head++;
                }
                else
                    Dropped++;
            }
        }
        catch { /* never throw into Metal */ }
        _origCommit(self, sel);
    }

    /// <summary>Read the command buffers that have completed (in commit order) into <see cref="Records"/> while
    /// <see cref="Recording"/>; release them. Main thread.</summary>
    public static void Poll()
    {
        if (!_installed)
            return;
        while (true)
        {
            Pending p;
            lock (_lock)
            {
                if (_tail == _head)
                    return;
                p = _ring[_tail % _ring.Length];
            }
            nuint st = _sendU(p.Obj, _selStatus);   // MTLCommandBufferStatus: 4 completed, 5 error
            if (st < 4)
                return;
            if (Recording && Records.Count < Records.Capacity)
                Records.Add(new Cb
                {
                    Frame = p.Frame,
                    Label = LabelOf(p.Obj),
                    Commit = p.Commit,
                    KernelStart = _sendD(p.Obj, _selKStart),
                    KernelEnd = _sendD(p.Obj, _selKEnd),
                    GpuStart = _sendD(p.Obj, _selGpuStart),
                    GpuEnd = _sendD(p.Obj, _selGpuEnd),
                });
            objc_release(p.Obj);
            lock (_lock)
                _tail++;
        }
    }

    /// <summary>Host time now (s), CACurrentMediaTime's clock (the command buffers' times).</summary>
    public static double Now() => CACurrentMediaTime();

    [DllImport("libc")] private static extern ulong mach_absolute_time();
    /// <summary>(CACurrentMediaTime s, mach ticks, Metal's sampleTimestamps cpu / gpu) — clock correlation for the dump.</summary>
    public static (double host, ulong mach, ulong cpu, ulong gpu) SampleClocks()
    {
        ulong c = 0, g = 0;
        if (_installed && _dev != 0)
            _sendTs(_dev, _selSampleTs, &c, &g);
        return (CACurrentMediaTime(), mach_absolute_time(), c, g);
    }

    /// <summary>CPU-side log of what the frame recorded (passes, copies, finishes), for the dump frames only.</summary>
    public static bool Logging;
    public static string? PassLabel;
    public struct Op
    {
        public int Frame; public char Kind; public string? Label, Pass; public bool Stamped; public double T;
    }
    public static readonly List<Op> Ops = new(4096);
    public static int LogOp(char kind, string? label, bool stamped)
    {
        if (Ops.Count < Ops.Capacity)
            Ops.Add(new Op { Frame = Frame, Kind = kind, Label = label, Pass = PassLabel, Stamped = stamped, T = CACurrentMediaTime() });
        return 0;
    }


    private static int LabelOf(nint cb)
    {
        nint s = _send(cb, _selLabel);
        if (s == 0)
            return 0;
        byte* u = (byte*)_send(s, _selUtf8);
        if (u == null)
            return 0;
        ulong h = 1469598103934665603UL;
        int n = 0;
        while (u[n] != 0 && n < 256)
        {
            h = (h ^ u[n]) * 1099511628211UL;
            n++;
        }
        if (_labelIds.TryGetValue(h, out int id))
            return id;
        id = _labels.Count;
        _labels.Add(Marshal.PtrToStringUTF8((nint)u, n));
        _labelIds[h] = id;
        return id;
    }
}
