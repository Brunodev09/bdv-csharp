using System.Text;
using Event = BdvEngine.Three.Event;

namespace BdvEngine.Dom.Components;

/// <summary>
/// When things run (Preact's timing): state changes queue the component and re-render in a microtask (the DOM's
/// queueMicrotask; after each event handler; and at the latest just before the DOM paints), depth-first-sorted, one render
/// per component per flush. useLayoutEffect runs in the commit; useEffect after the next frame (requestAnimationFrame +
/// setTimeout, Preact's afterPaint). Errors go to the nearest error boundary, or are logged with the component stack.
/// </summary>
internal static class Scheduler
{
    private static readonly List<Component> _queue = new();
    private static int _rerenderCount;
    private static bool _processing;
    /// <summary>A diff / commit is on the stack (renders requested now wait for the queue).</summary>
    internal static int Rendering;
    private static readonly Action _process = Process;
    private static bool _hooked;

    // ── render queue ──

    internal static void Enqueue(Component c)
    {
        if (c._dirty)
            return;
        c._dirty = true;
        _queue.Add(c);
        if (_rerenderCount++ == 0)
            Schedule();
    }

    private static void Schedule()
    {
        if (!_hooked)
        {
            _hooked = true;
            DOM.BeforeRender += FlushBeforePaint;
        }
        DOM.queueMicrotask(_process);
    }

    internal static int Pending => _queue.Count;

    /// <summary>Preact's process(): re-render the queued components, shallowest first.</summary>
    internal static void Process()
    {
        if (_processing || Rendering > 0)
            return;
        _processing = true;
        try
        {
            int l = 1;
            while (_queue.Count > 0)
            {
                if (_queue.Count > l)
                    SortByDepth(_queue);
                var c = _queue[0];
                _queue.RemoveAt(0);
                l = _queue.Count;
                try
                {
                    Reconciler.RenderComponent(c);
                }
                catch (Exception e) { ReportUncaught(e, c._fiber, "re-render"); }
            }
        }
        finally
        {
            _queue.Clear();
            _rerenderCount = 0;
            _processing = false;
        }
    }

    private static void FlushBeforePaint()
    {
        if (_queue.Count > 0)
            Process();
    }

    private static void SortByDepth(List<Component> q)
    {
        // stable insertion sort (JS Array.prototype.sort is stable; queues are short)
        for (int i = 1; i < q.Count; i++)
        {
            var c = q[i];
            int d = c._fiber?.Depth ?? 0;
            int j = i - 1;
            while (j >= 0 && (q[j]._fiber?.Depth ?? 0) > d)
            {
                q[j + 1] = q[j];
                j--;
            }
            q[j + 1] = c;
        }
    }

    /// <summary>Run an event handler (errors are reported with the component that rendered the element). The renders it causes
    /// flush in the DOM's microtask checkpoint that follows every listener of a trusted event (Chrome's "clean up after running
    /// script"; <c>DOM.MicrotaskCheckpoint</c>) — so a parent's handler sees the state its child just set, as with Preact.</summary>
    internal static void RunHandler(PropDef d, Delegate fn, Event e, Fiber f)
    {
        try
        {
            d.Call!(fn, e);
        }
        catch (Exception ex) { ReportUncaught(ex, f, $"'{e.type}' handler on <{(f.Type as string) ?? "?"}>"); }
    }

    // ── effects after paint ──

    private static readonly List<Component> _afterPaint = new();
    private static readonly Action _flushAfterPaint = FlushAfterPaint;

    internal static void AfterPaint(Component c)
    {
        _afterPaint.Add(c);
        if (_afterPaint.Count == 1)
            AfterNextFrame(_flushAfterPaint);
    }

    internal static int PendingEffects => _afterPaint.Count;

    /// <summary>Preact's afterNextFrame: a requestAnimationFrame (or a 35 ms timeout), then a setTimeout — after the frame paints.</summary>
    private static void AfterNextFrame(Action cb)
    {
        int timeout = 0, raf = 0;
        bool done = false;
        void Done()
        {
            if (done)
                return;
            done = true;
            DOM.clearTimeout(timeout);
            DOM.cancelAnimationFrame(raf);
            DOM.setTimeout(cb, 0);
        }
        timeout = DOM.setTimeout(Done, 35);
        raf = DOM.requestAnimationFrame(_ => Done());
    }

    internal static void FlushAfterPaint()
    {
        while (_afterPaint.Count > 0)
        {
            var c = _afterPaint[0];
            _afterPaint.RemoveAt(0);
            var hooks = c._hooks;
            if (c._parentDom == null || hooks == null)
                continue;
            try
            {
                var pe = hooks.PendingEffects;
                for (int i = 0; i < pe.Count; i++)
                    HookRuntime.InvokeCleanup(pe[i]);
                for (int i = 0; i < pe.Count; i++)
                    HookRuntime.InvokeEffect(pe[i]);
                pe.Clear();
            }
            catch (Exception e)
            {
                hooks.PendingEffects.Clear();
                CatchError(e, c._fiber);
            }
        }
    }

    /// <summary>Tests: run everything pending now — renders, layout effects and passive effects — until nothing is left.</summary>
    internal static void Flush()
    {
        for (int i = 0; i < 100; i++)
        {
            Process();
            if (_afterPaint.Count == 0)
            {
                if (_queue.Count == 0)
                    return;
                continue;
            }
            FlushAfterPaint();
        }
        Warn("Flush(): still rendering after 100 rounds (a component updates its state on every render / effect?)");
    }

    // ── errors ──

    /// <summary>Preact's _catchError: walk up to the nearest error boundary that handles the error (calls SetState), else
    /// log it with the component stack. The frame loop always carries on.</summary>
    internal static void CatchError(Exception error, Fiber? at)
    {
        var info = new ErrorInfo { ComponentStack = ComponentStack(at) };
        for (var v = at?.Parent; v != null; v = v.Parent)
        {
            var c = v.Comp;
            if (c == null || c._processingException != null)
                continue;
            try
            {
                bool handled = false;
                if (c.HasDerivedStateFromError)
                {
                    c.CallDerivedStateFromError(error);
                    handled = c._dirty;
                }
                if (c.HasDidCatch)
                {
                    c.DidCatch(error, info);
                    handled = c._dirty;
                }
                if (handled)
                {
                    c._pendingError = c;
                    return;
                }
            }
            catch (Exception e2) { error = e2; }
        }
        ReportUncaught(error, at, null);
    }

    internal static string ComponentStack(Fiber? f)
    {
        var sb = new StringBuilder();
        for (; f != null; f = f.Parent)
            if (f.Kind == FKind.Component && f.Comp != null)
            {
                if (sb.Length > 0)
                    sb.Append('\n');
                sb.Append(" in ").Append(f.Comp.DisplayName);
            }
        return sb.ToString();
    }

    internal static void ReportUncaught(Exception e, Fiber? at, string? where)
    {
        var inner = e is System.Reflection.TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : e;
        string name = at?.Comp?.DisplayName ?? (at != null ? Owner(at) : "?");
        string stack = ComponentStack(at);
        if (Html.OnError != null)
        {
            try
            {
                Html.OnError(inner, $"{name}{(where != null ? " (" + where + ")" : "")}\n{stack}");
                return;
            }
            catch (Exception) { }
        }
        Console.Error.WriteLine($"[ui] uncaught exception in {name}{(where != null ? " (" + where + ")" : "")}: {inner}\n{stack}");
    }

    private static string Owner(Fiber f)
    {
        for (var p = f.Parent; p != null; p = p.Parent)
        if (p.Comp != null)
            return p.Comp.DisplayName;
        return "?";
    }

    private static readonly HashSet<string> _warned = new();
    internal static void Warn(string msg)
    {
        lock (_warned)
        if (!_warned.Add(msg))
            return;
        Console.Error.WriteLine("[ui] " + msg);
    }

    // ── pooled queues (renders can nest: portals, Render() inside effects) ──

    private static readonly Stack<List<Component>> _cqs = new();
    private static readonly Stack<RefQueue> _rqs = new();
    internal static List<Component> RentCommitQueue() => _cqs.Count > 0 ? _cqs.Pop() : new List<Component>();
    internal static RefQueue RentRefQueue() => _rqs.Count > 0 ? _rqs.Pop() : new RefQueue();
    internal static void ReturnQueues(List<Component> cq, RefQueue rq)
    {
        cq.Clear();
        rq.Clear();
        _cqs.Push(cq);
        _rqs.Push(rq);
    }
}
