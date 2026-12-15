using System.Diagnostics;

namespace BdvEngine.Dev;

/// <summary>Frame- and game-time-based waits (<see cref="EvalApi.Frames"/>, <see cref="EvalApi.Seconds"/>,
/// <see cref="EvalApi.Until"/>), checked by <see cref="EvalService.Pump"/> at the start of every frame's update. A wait made
/// inside an eval belongs to it: it is cancelled when the eval times out. Game code may use them too (its continuations then
/// run on the main thread, inside the pump).</summary>
internal static class EvalWaits
{
    /// <summary>Waits registered (any kind) / waits that need frames to progress — read by <see cref="EvalService.Pump"/> and
    /// <see cref="EvalService.HostState"/> without a lock.</summary>
    internal static int Count, FrameCount;

    private sealed class Wait
    {
        public EvalJob? Job;
        public long Frame;            // complete when Engine.FramesRendered >= Frame (frames)
        public double GameTime = double.NaN;   // complete when Time.Total >= GameTime (seconds)
        public Func<bool>? Cond;      // complete when it returns true (until)
        public long TimeoutTicks;     // Until: fail after this (Stopwatch ticks), 0 = none
        public double GameTimeout = double.NaN;   // Until with a game-time limit
        public string What = "";
        public readonly TaskCompletionSource Tcs = new();
    }

    private static readonly List<Wait> s_waits = new();
    private static readonly List<Wait> s_ready = new();
    private static readonly object s_lock = new();

    private static Task Add(Wait w)
    {
        w.Job = EvalService.Current;
        if (w.Job is { Cancel.IsCancellationRequested: true })
            return Task.FromCanceled(w.Job.Cancel.Token);
        lock (s_lock)
        {
            s_waits.Add(w);
            Interlocked.Increment(ref Count);
            Interlocked.Increment(ref FrameCount);
        }
        return w.Tcs.Task;
    }

    public static Task Frames(int n)
    {
        if (n <= 0)
            return Task.CompletedTask;
        return Add(new Wait { Frame = Engine.FramesRendered + n, What = $"Frames({n}) — frame {Engine.FramesRendered} → {Engine.FramesRendered + n}" });
    }

    public static Task Seconds(double s)
    {
        if (!(s > 0))
            return Task.CompletedTask;
        return Add(new Wait { GameTime = Time.Total + s, What = $"Seconds({s:0.###}) — game time {Time.Total:0.###} → {Time.Total + s:0.###}" });
    }

    public static Task Until(Func<bool> cond, double timeoutSeconds, bool gameTime, string? what)
    {
        ArgumentNullException.ThrowIfNull(cond);
        try
        {
            if (cond())
                return Task.CompletedTask;
        }
        catch (Exception e) { return Task.FromException(e); }
        var w = new Wait { Cond = cond, What = what != null ? $"Until({what})" : "Until(…) still false" };
        if (timeoutSeconds > 0)
        {
            if (gameTime)
                w.GameTimeout = Time.Total + timeoutSeconds;
            else
                w.TimeoutTicks = Stopwatch.GetTimestamp() + (long)(timeoutSeconds * Stopwatch.Frequency);
        }
        return Add(w);
    }

    /// <summary>Complete what is due (start of a frame's update). Continuations of evals are posted back to the main thread;
    /// game code without a synchronization context continues right here.</summary>
    public static void Poll()
    {
        if (Volatile.Read(ref Count) == 0)
            return;
        long now = Stopwatch.GetTimestamp();
        int frame = Engine.FramesRendered;
        double t = Time.Total;
        lock (s_lock)
        {
            for (int i = s_waits.Count - 1; i >= 0; i--)
            {
                var w = s_waits[i];
                bool due = w.Job is { Cancel.IsCancellationRequested: true }
                        || (w.Cond == null && w.Frame > 0 && frame >= w.Frame)
                        || (w.Cond == null && !double.IsNaN(w.GameTime) && t >= w.GameTime)
                        || w.Cond != null;   // predicates are evaluated below, outside the lock
                if (!due)
                    continue;
                s_waits.RemoveAt(i);
                Interlocked.Decrement(ref Count);
                Interlocked.Decrement(ref FrameCount);
                s_ready.Add(w);
            }
        }
        if (s_ready.Count == 0)
            return;
        var ready = s_ready.ToArray();
        s_ready.Clear();
        foreach (var w in ready)
        {
            if (w.Job is { Cancel.IsCancellationRequested: true })
            {
                w.Tcs.TrySetCanceled(w.Job.Cancel.Token);
                continue;
            }
            if (w.Cond == null)
            {
                w.Tcs.TrySetResult();
                continue;
            }
            bool ok;
            try
            {
                // the predicate is snippet code: it runs with its eval's context (and loop guard)
                bool r = false;
                EvalService.RunAs(w.Job, _ => r = w.Cond(), null);
                ok = r;
            }
            catch (Exception e) { w.Tcs.TrySetException(e); continue; }
            if (ok)
            {
                w.Tcs.TrySetResult();
                continue;
            }
            if (w.TimeoutTicks != 0 && now > w.TimeoutTicks || !double.IsNaN(w.GameTimeout) && t >= w.GameTimeout)
            {
                w.Tcs.TrySetException(new TimeoutException($"{w.What}: still false after the timeout"));
                continue;
            }
            lock (s_lock)
            {
                s_waits.Add(w);
                Interlocked.Increment(ref Count);
                Interlocked.Increment(ref FrameCount);
            }   // not yet
        }
    }

    /// <summary>What an eval is waiting for (its timeout message), or null.</summary>
    public static string? Describe(EvalJob job)
    {
        lock (s_lock)
            foreach (var w in s_waits)
                if (w.Job == job)
                    return "waiting for " + w.What + (w.GameTime is var g && !double.IsNaN(g) ? $" (now {Time.Total:0.###})" : w.Frame > 0 ? $" (now frame {Engine.FramesRendered})" : "");
        return null;
    }

    public static void CancelFor(EvalJob job)
    {
        List<Wait>? gone = null;
        lock (s_lock)
        {
            for (int i = s_waits.Count - 1; i >= 0; i--)
                if (s_waits[i].Job == job)
                {
                    (gone ??= new()).Add(s_waits[i]);
                    s_waits.RemoveAt(i);
                    Interlocked.Decrement(ref Count);
                    Interlocked.Decrement(ref FrameCount);
                }
        }
        if (gone != null)
        foreach (var w in gone)
            w.Tcs.TrySetCanceled(job.Cancel.Token);
    }
}
