namespace BdvEngine.Js;

/// <summary>
/// Module evaluation with top-level <c>await</c> (tsnet): a module that awaits at top level — or depends on one that does —
/// evaluates asynchronously (its <c>__evaluate</c> returns a promise). A module runs as soon as its asynchronous
/// dependencies have finished (at once when there are none pending), like the ES module evaluation algorithm: modules
/// that do not depend on an awaiting module are not held up by it.
/// </summary>
public static class JsTla
{
    /// <summary>The evaluation <paramref name="run"/> after <paramref name="deps"/> are fulfilled (rejected with the first
    /// rejection). <paramref name="run"/> returns the module body's promise (null: a synchronous body).</summary>
    public static JsPromise<object?> After(JsPromise<object?>[] deps, Func<JsPromise<object?>?> run)
    {
        int pending = 0;
        foreach (var d in deps)
        {
            if (d.IsRejected)
                return Rejected(d);
            if (d.IsPending)
                pending++;
        }
        if (pending == 0)
            return Run(run);
        var result = new JsPromise<object?>();
        bool done = false;
        foreach (var d in deps)
        {
            if (!d.IsPending)
                continue;
            ((IJsPromise)d).ThenUntyped(_ =>
            {
                if (done || --pending > 0)
                    return;
                done = true;
                ((IJsPromise)Run(run)).ThenUntyped(v => result.Resolve(v), r => result.Reject(r));
            }, r => { if (done) return; done = true; result.Reject(r); });
        }
        return result;
    }
    private static JsPromise<object?> Run(Func<JsPromise<object?>?> run)
    {
        try
        {
            return run() ?? JsPromise.Resolve<object?>(null);
        }
        catch (Exception e) { var p = new JsPromise<object?>(); p.Reject(JsError.ToJsValue(e)); return p; }
    }
    private static JsPromise<object?> Rejected(JsPromise<object?> d)
    {
        var p = new JsPromise<object?>();
        ((IJsPromise)d).ThenUntyped(_ => { }, r => p.Reject(r));
        return p;
    }

    /// <summary>The evaluation of the last module graph evaluated (a dynamic import() waits for it).</summary>
    [ThreadStatic] public static JsPromise<object?>? Last;
    public static void Watch(JsPromise<object?> evaluation) => Last = evaluation;
    public static JsPromise<object?>? TakeLast()
    {
        var l = Last;
        Last = null;
        return l;
    }
}
