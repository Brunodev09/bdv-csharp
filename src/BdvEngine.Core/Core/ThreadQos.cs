using System.Runtime.InteropServices;

namespace BdvEngine;

/// <summary>[malleus-perf] macOS quality-of-service classes (sys/qos.h), highest first.</summary>
public enum QosClass : uint
{
    /// <summary>Work the user is watching every frame: the main (render) thread, the GPU submission thread.</summary>
    UserInteractive = 0x21,
    /// <summary>Work the user is waiting for: loading (world generation, bakes the load gate waits on).</summary>
    UserInitiated = 0x19,
    Default = 0x15,
    /// <summary>Long-running work nobody waits on: streaming prefetch, caches written to disk.</summary>
    Utility = 0x11,
    Background = 0x09,
    Unspecified = 0x00,
}

/// <summary>
/// [malleus-perf] Thread priorities that hold under machine-wide contention (docs/native/perf.md, "Loading under load").
/// <para>.NET's <see cref="Thread.Priority"/> does nothing on macOS: the scheduler ranks threads by QoS class. A process
/// started from a terminal runs every thread at the default class, so with the machine busy (other builds, browsers,
/// games) the main thread gets the same share as any background job: frames stretch, and every short sleep (the GPU
/// fence wait polls with 1 ms sleeps) is coalesced to ~10 ms. The engine therefore runs its main thread and its GPU
/// submission thread at <see cref="QosClass.UserInteractive"/> (what a foreground app's UI thread gets, and what Chrome
/// gives its renderer's main and compositor threads), and loading work at <see cref="QosClass.UserInitiated"/>.</para>
/// <para><c>BDV_QOS=0</c> turns it off (A/B). No effect off macOS.</para>
/// </summary>
public static class ThreadQos
{
    /// <summary>False under <c>BDV_QOS=0</c> or off macOS.</summary>
    public static readonly bool Enabled = OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("BDV_QOS") != "0";

    /// <summary>Set the calling thread's class; false when unavailable.</summary>
    public static bool Set(QosClass qos)
    {
        if (!Enabled)
            return false;
        try
        {
            return pthread_set_qos_class_self_np((uint)qos, 0) == 0;
        }
        catch { return false; }
    }

    /// <summary>The calling thread's class (<see cref="QosClass.Unspecified"/> when unknown).</summary>
    public static QosClass Current
    {
        get
        {
            if (!OperatingSystem.IsMacOS())
                return QosClass.Unspecified;
            try
            {
                return pthread_get_qos_class_np(pthread_self(), out uint q, out _) == 0 ? (QosClass)q : QosClass.Unspecified;
            }
            catch { return QosClass.Unspecified; }
        }
    }

    /// <summary>Run the rest of a scope at <paramref name="qos"/> and restore the thread's class at Dispose (a pool thread
    /// goes back to the class it had): <c>using (ThreadQos.Scope(QosClass.UserInitiated)) Generate();</c>.</summary>
    public static Restore Scope(QosClass qos)
    {
        if (!Enabled)
            return default;
        var prev = Current;
        return Set(qos) ? new Restore(prev) : default;
    }

    /// <summary>Restores the class captured by <see cref="Scope"/>.</summary>
    public readonly struct Restore : IDisposable
    {
        private readonly QosClass _prev;
        private readonly bool _set;
        internal Restore(QosClass prev)
        {
            _prev = prev;
            _set = true;
        }
        public void Dispose()
        {
            if (_set)
                Set(_prev == QosClass.Unspecified ? QosClass.Default : _prev);
        }
    }

    /// <summary>Queue <paramref name="work"/> on the thread pool at <paramref name="qos"/> (restored after): loading jobs.</summary>
    public static Task Run(Action work, QosClass qos = QosClass.UserInitiated)
        => Task.Run(() => { using (Scope(qos)) work(); });

    /// <inheritdoc cref="Run(Action, QosClass)"/>
    public static Task<T> Run<T>(Func<T> work, QosClass qos = QosClass.UserInitiated)
        => Task.Run(() => { using (Scope(qos)) return work(); });

    /// <summary>Put the .NET thread pool's worker threads at <paramref name="qos"/>: <see cref="Environment.ProcessorCount"/> work
    /// items each set their thread's class, held on a barrier so they land on distinct threads (the pool's minimum is raised
    /// to that count first, so they exist at once). Work queued on the pool from then on (Task.Run, Parallel.For, the
    /// stream layers' Prepare) runs at that class. Threads the pool adds later start at the default class. Call from the
    /// main thread at the start of loading; returns how many threads were set.</summary>
    public static int SetPool(QosClass qos)
    {
        if (!Enabled)
            return 0;
        int n = Math.Max(1, Environment.ProcessorCount);
        ThreadPool.GetMinThreads(out int w, out int io);
        if (w < n)
            ThreadPool.SetMinThreads(n, io);
        int set = 0;
        using var barrier = new Barrier(n);
        var tasks = new Task[n];
        for (int i = 0; i < n; i++)
            tasks[i] = Task.Factory.StartNew(() => { if (Set(qos)) Interlocked.Increment(ref set); barrier.SignalAndWait(2000); }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
        Task.WaitAll(tasks, 4000);
        return set;
    }

    // ── [wyrdmark-nav] threads that CAN have a class ──
    // pthread_set_qos_class_self_np returns EPERM on every thread .NET creates (new Thread, the thread pool): coreclr starts them
    // with an explicit scheduling attribute, and macOS refuses QoS on such threads — Set() above then fails silently and the
    // thread keeps the default class. A thread created natively with its class in the pthread attributes keeps it, and may
    // change it later (probed 2026-11-27: native thread UserInitiated → Utility → UserInitiated, rc 0; a .NET thread: EPERM).

    /// <summary>Start a background thread at <paramref name="qos"/> whose class really applies on macOS (and can be changed later
    /// with <see cref="Set"/> from inside it): a native pthread created with the class in its attributes, running
    /// <paramref name="body"/> as managed code. False when unavailable (not macOS, BDV_QOS=0, a collectible load context that
    /// cannot hand out an unmanaged entry point, pthread_create failing): start a <see cref="Thread"/> instead.</summary>
    public static bool StartNative(string name, QosClass qos, Action body, int stackBytes = 1536 * 1024)
    {
        if (!Enabled)
            return false;
        try
        {
            return StartNativeCore(name, qos, body, stackBytes);
        }
        catch { return false; }
    }

    private sealed class NativeStart(string name, Action body)
    {
        public readonly string Name = name; public readonly Action Body = body;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static unsafe bool StartNativeCore(string name, QosClass qos, Action body, int stackBytes)
    {
        delegate* unmanaged<nint, nint> entry = &NativeEntry;   // throws in a collectible context: caught by the caller
        var handle = GCHandle.Alloc(new NativeStart(name, body));
        nint attr = Marshal.AllocHGlobal(256);   // pthread_attr_t (64 bytes on Darwin): room to spare
        try
        {
            if (pthread_attr_init(attr) != 0)
            {
                handle.Free();
                return false;
            }
            pthread_attr_set_qos_class_np(attr, (uint)qos, 0);
            pthread_attr_setdetachstate(attr, 2 /* PTHREAD_CREATE_DETACHED */);
            pthread_attr_setstacksize(attr, (nuint)Math.Max(256 * 1024, stackBytes));   // .NET's default secondary stack (1.5 MB), not pthread's 512 KB
            nint tid;
            int rc = pthread_create(&tid, attr, entry, GCHandle.ToIntPtr(handle));
            pthread_attr_destroy(attr);
            if (rc != 0)
            {
                handle.Free();
                return false;
            }
            return true;
        }
        finally { Marshal.FreeHGlobal(attr); }
    }

    [UnmanagedCallersOnly]
    private static nint NativeEntry(nint arg)
    {
        var h = GCHandle.FromIntPtr(arg);
        var s = (NativeStart)h.Target!;
        h.Free();
        try
        {
            Thread.CurrentThread.Name ??= s.Name;
        }
        catch { }
        try
        {
            s.Body();
        }
        catch (Exception e) { Console.Error.WriteLine($"[qos] native thread '{s.Name}' ended by {e.GetType().Name}: {e.Message}"); }
        return 0;
    }

    [DllImport("libSystem.dylib")] private static extern int pthread_attr_init(nint attr);
    [DllImport("libSystem.dylib")] private static extern int pthread_attr_destroy(nint attr);
    [DllImport("libSystem.dylib")] private static extern int pthread_attr_set_qos_class_np(nint attr, uint qos, int relativePriority);
    [DllImport("libSystem.dylib")] private static extern int pthread_attr_setdetachstate(nint attr, int state);
    [DllImport("libSystem.dylib")] private static extern int pthread_attr_setstacksize(nint attr, nuint size);
    [DllImport("libSystem.dylib")] private static extern unsafe int pthread_create(nint* thread, nint attr, delegate* unmanaged<nint, nint> start, nint arg);

    [DllImport("libSystem.dylib")] private static extern int pthread_set_qos_class_self_np(uint qos, int relativePriority);
    [DllImport("libSystem.dylib")] private static extern int pthread_get_qos_class_np(nint thread, out uint qos, out int relativePriority);
    [DllImport("libSystem.dylib")] private static extern nint pthread_self();
}
