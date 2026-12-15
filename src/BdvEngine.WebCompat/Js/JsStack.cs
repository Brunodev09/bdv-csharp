using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BdvEngine.Js;

/// <summary>
/// Runaway recursion as browsers report it: a catchable <c>RangeError("Maximum call stack size exceeded")</c> instead of
/// a .NET stack overflow, which kills the process. tsnet calls <see cref="Check"/> on entry to every compiled function
/// that may recurse (a cycle in the program's call graph — direct, mutual, or through closures it creates) and the
/// runtime on every dynamic call (<see cref="JsDyn.Call"/>). The check compares the stack pointer with a per-thread limit
/// that keeps a reserve (an eighth of the thread's stack, 256 KB – 2 MB) for the code that catches and reports the error
/// — .NET runs catch blocks before it unwinds the stack. Cost: one compare of a thread-static (under 1 ns).
/// </summary>
public static class JsStack
{
    // ~limit (0 = not measured yet on this thread: the compare below then always takes the slow path once)
    [ThreadStatic] private static nuint t_notLimit;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe void Check()
    {
        byte b;
        if ((nuint)(&b) < ~t_notLimit)
            Slow((nuint)(&b));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Slow(nuint sp)
    {
        if (t_notLimit == 0)
        {
            t_notLimit = ~Measure(sp);
            if (sp >= ~t_notLimit)
                return;
        }
        throw new JsError.RangeError("Maximum call stack size exceeded");
    }

    /// <summary>Stack bytes this thread may still use before <see cref="Check"/> throws (diagnostics, tests).</summary>
    public static unsafe long Remaining()
    {
        byte b;
        if (t_notLimit == 0)
            t_notLimit = ~Measure((nuint)(&b));
        return (long)(nuint)(&b) - (long)~t_notLimit;
    }

    private static nuint Measure(nuint sp)
    {
        try
        {
            if (TryBounds(out nuint low, out nuint high) && sp > low && sp <= high)
            {
                nuint size = high - low;
                nuint reserve = Math.Clamp(size / 8, (nuint)(256 * 1024), (nuint)(2 * 1024 * 1024));
                return low + reserve;
            }
        }
        catch { }
        // unknown bounds: assume .NET's smallest default thread stack (1.5 MB on macOS / Linux) below the current point
        nuint guess = (nuint)(1024 * 1024);
        return sp > guess ? sp - guess : 1;
    }

    private static bool TryBounds(out nuint low, out nuint high)
    {
        low = high = 0;
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS())
        {
            nint self = pthread_self();
            nuint top = (nuint)pthread_get_stackaddr_np(self);
            nuint size = (nuint)pthread_get_stacksize_np(self);
            if (top == 0 || size == 0)
                return false;
            high = top;
            low = top - size;
            return true;
        }
        if (OperatingSystem.IsWindows())
        {
            GetCurrentThreadStackLimits(out nuint lo, out nuint hi);
            low = lo;
            high = hi;
            return hi > lo;
        }
        if (OperatingSystem.IsLinux())
        {
            nint attr = Marshal.AllocHGlobal(256);
            try
            {
                if (pthread_getattr_np(pthread_self(), attr) != 0)
                    return false;
                try
                {
                    if (pthread_attr_getstack(attr, out nint addr, out nuint size) != 0)
                        return false;
                    low = (nuint)addr;
                    high = low + size;
                    return size > 0;
                }
                finally { pthread_attr_destroy(attr); }
            }
            finally { Marshal.FreeHGlobal(attr); }
        }
        return false;
    }

    [DllImport("libc")] private static extern nint pthread_self();
    [DllImport("libc")] private static extern nint pthread_get_stackaddr_np(nint thread);
    [DllImport("libc")] private static extern nint pthread_get_stacksize_np(nint thread);
    [DllImport("libc")] private static extern int pthread_getattr_np(nint thread, nint attr);
    [DllImport("libc")] private static extern int pthread_attr_getstack(nint attr, out nint addr, out nuint size);
    [DllImport("libc")] private static extern int pthread_attr_destroy(nint attr);
    [DllImport("kernel32")] private static extern void GetCurrentThreadStackLimits(out nuint low, out nuint high);
}
