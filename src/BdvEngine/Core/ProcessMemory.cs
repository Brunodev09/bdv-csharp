using System.Runtime.InteropServices;

namespace BdvEngine;

/// <summary>
/// [malleus-perf] This process's memory as the OS accounts it — what a fair native-vs-browser memory comparison needs
/// (docs/native/perf.md):
/// <list type="bullet">
/// <item><see cref="PhysFootprint"/>: macOS <c>phys_footprint</c>, the number Activity Monitor's "Memory" column and the
/// <c>footprint</c> tool show. On Apple silicon it includes the GPU allocations the process owns (Metal buffers, textures,
/// IOSurfaces: unified memory), so it is the whole cost of the game — the counterpart of summing <c>footprint</c> over
/// Chrome's browser, GPU and renderer processes.</item>
/// <item><see cref="PhysFootprintPeak"/>: the kernel ledger's lifetime peak of the same number (loading peaks included).</item>
/// <item><see cref="ResidentPeak"/>: peak resident set (RSS); <see cref="Resident"/>: current RSS.</item>
/// <item><see cref="MetalAllocated"/>: <c>MTLDevice.currentAllocatedSize</c> of the system default device — every Metal
/// resource the process holds (wgpu's included: one MTLDevice object per GPU per process).</item>
/// </list>
/// All are 0 where unavailable (other OSes). Each call is one system call (a few µs): sample, don't poll per draw.
/// </summary>
public static class ProcessMemory
{
    /// <summary>Current phys_footprint in bytes.</summary>
    public static long PhysFootprint => VmInfo(out var v) ? v.PhysFootprint : 0;
    /// <summary>Lifetime peak phys_footprint in bytes (the kernel's ledger).</summary>
    public static long PhysFootprintPeak => VmInfo(out var v) ? v.PhysFootprintPeak : 0;
    /// <summary>Current resident set in bytes.</summary>
    public static long Resident => VmInfo(out var v) ? v.Resident : 0;
    /// <summary>Peak resident set in bytes.</summary>
    public static long ResidentPeak => VmInfo(out var v) ? v.ResidentPeak : 0;

    /// <summary>Bytes of every Metal resource this process holds (<c>MTLDevice.currentAllocatedSize</c>); 0 off macOS or
    /// before Metal is loaded.</summary>
    public static long MetalAllocated
    {
        get
        {
            if (!OperatingSystem.IsMacOS())
                return 0;
            try
            {
                if (_mtl == 0)
                    _mtl = MTLCreateSystemDefaultDevice();
                if (_mtl == 0)
                    return 0;
                if (_selAlloc == 0)
                    _selAlloc = sel_registerName("currentAllocatedSize");
                return (long)MsgSendU64(_mtl, _selAlloc);
            }
            catch { return 0; }
        }
    }

    private static nint _mtl, _selAlloc;

    /// <summary>[malleus-perf2] What the app is doing now (a loading label), shown in the memory trace's lines.</summary>
    public static volatile string Phase = "";
    private static Thread? _trace;

    /// <summary>[malleus-perf2] <c>BDV_MEM_TRACE=ms</c> (or a call): a background thread prints the footprint, the managed heap
    /// (live and committed), Metal's allocated size and <see cref="Phase"/> every <paramref name="intervalMs"/> ms, one
    /// <c>[memtrace]</c> line each — where a loading peak comes from. Stops at process exit.</summary>
    public static void StartTrace(int intervalMs)
    {
        if (_trace != null || intervalMs <= 0)
            return;
        var t0 = System.Diagnostics.Stopwatch.StartNew();
        long peak = 0, wb0 = 0, wn0 = 0;
        _trace = new Thread(() =>
        {
            while (true)
            {
                long f = PhysFootprint;
                var gi = GC.GetGCMemoryInfo();
                bool np = f > peak;
                if (np)
                    peak = f;
                long wb = Interlocked.Read(ref Rhi.WebGpu.WgpuDevice.WrittenBytes), wn = Interlocked.Read(ref Rhi.WebGpu.WgpuDevice.Writes);
                Console.WriteLine($"[memtrace] {t0.Elapsed.TotalSeconds,6:0.00} s foot {f / 1048576,5} MB{(np ? "*" : " ")} heap {GC.GetTotalMemory(false) / 1048576,5} committed {gi.TotalCommittedBytes / 1048576,5} metal {MetalAllocated / 1048576,5} gc {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} writes +{(wb - wb0) / 1048576} MB/{wn - wn0}{(Rhi.WebGpu.GpuTally.On ? $" tally {Rhi.WebGpu.GpuTally.Total.Bytes / 1048576} MB/{Rhi.WebGpu.GpuTally.Total.Count}" : "")} {Phase}");
                wb0 = wb;
                wn0 = wn;
                Thread.Sleep(intervalMs);
            }
        })
        {
            IsBackground = true,
            Name = "bdv-memtrace"
        };
        _trace.Start();
    }

    /// <summary>Called by the engine at start: <c>BDV_MEM_TRACE=ms</c> starts the trace.</summary>
    public static void TraceFromEnvironment()
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("BDV_MEM_TRACE"), out var ms))
            StartTrace(ms);
    }

    private readonly struct Vm
    {
        public readonly long Resident, ResidentPeak, PhysFootprint, PhysFootprintPeak;
        public Vm(long r, long rp, long pf, long pfp)
        {
            Resident = r;
            ResidentPeak = rp;
            PhysFootprint = pf;
            PhysFootprintPeak = pfp;
        }
    }

    // task_vm_info_data_t (64-bit): resident_size @16, resident_size_peak @24, phys_footprint @144 (rev1),
    // ledger_phys_footprint_peak @168 (rev3). TASK_VM_INFO = 22; the count is in natural_t (4-byte) units.
    private static unsafe bool VmInfo(out Vm v)
    {
        v = default;
        if (!OperatingSystem.IsMacOS())
            return false;
        try
        {
            const int Words = 96;
            int* buf = stackalloc int[Words];
            new Span<int>(buf, Words).Clear();
            uint count = Words;
            if (task_info(mach_task_self(), 22, buf, ref count) != 0)
                return false;
            byte* b = (byte*)buf;
            long r = *(long*)(b + 16), rp = *(long*)(b + 24);
            long pf = count * 4 >= 152 ? *(long*)(b + 144) : 0;
            long pfp = count * 4 >= 176 ? *(long*)(b + 168) : pf;
            v = new Vm(r, rp, pf, pfp);
            return true;
        }
        catch { return false; }
    }

    [DllImport("libc")] private static extern uint mach_task_self();
    [DllImport("libc")] private static extern unsafe int task_info(uint task, int flavor, int* info, ref uint count);
    [DllImport("/System/Library/Frameworks/Metal.framework/Metal")] private static extern nint MTLCreateSystemDefaultDevice();
    [DllImport("/usr/lib/libobjc.A.dylib")] private static extern nint sel_registerName(string name);
    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")] private static extern ulong MsgSendU64(nint receiver, nint selector);
}
