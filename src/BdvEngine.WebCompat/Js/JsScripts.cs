namespace BdvEngine.Js;

/// <summary>
/// Runtime support for TypeScript scripts compiled into an engine project (tsnet script mode, docs/TSNET.md "Script
/// projects"): the generated <c>__Program.Init()</c> calls <see cref="Attach"/> before it evaluates the modules, so
/// promises, <c>setTimeout</c> / <c>setInterval</c> and <c>requestAnimationFrame</c> run on the scene tree's frames
/// (<see cref="SceneTree.FrameHook"/>), and errors thrown by them are printed with their TypeScript file:line instead of
/// stopping the game.
/// </summary>
public static class JsScripts
{
    private static bool _attached;

    /// <summary>Hook the JS event loop to the engine's frames (once per run).</summary>
    public static void Attach()
    {
        if (_attached)
            return;
        _attached = true;
        BdvEngine.Dev.DevConsole.Enabled = true;   // F12: the overlay console (gaps, uncaught errors, console.error / warn)
        // the run-time console's summary when the process exits, if anything was logged (docs/TSNET.md §12) — not in the live
        // host, whose runs unload (a ProcessExit handler would keep this collectible copy of the engine alive; /status has it)
        if (!BdvEngine.Dev.LiveHosting.IsHosted)
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                var (g, _, er, w) = JsDiag.Counts();
                if (g + er + w > 0)
                    try
                    {
                        Console.WriteLine(JsDiag.Summary());
                    }
                    catch { }
            };
        JsEventLoop.OnUncaught ??= e => { JsDiag.Log(JsDiagLevel.Error, "uncaught", "Uncaught " + Describe(e), e: e); Console.Error.WriteLine("[ts] uncaught " + Describe(e)); };
        var prev = SceneTree.FrameHook;
        SceneTree.FrameHook = dt => { prev?.Invoke(dt); JsEventLoop.Frame(dt * 1000.0); };
    }

    /// <summary>A module's top-level code threw while the scripts were being loaded: print it (the other modules still
    /// load; the scripts of the failed module run with whatever its top level had set up).</summary>
    public static void ModuleInitFailed(string file, Exception e)
    {
        JsDiag.Log(JsDiagLevel.Error, "uncaught", $"{file}: module initialisation threw: {Describe(e)}", e: e);
        Console.Error.WriteLine($"[ts] {file}: module initialisation threw: {Describe(e)}");
    }

    private static string Describe(Exception e) => JsError.ToJsValue(e) is JsError je ? je.ToString() + (e.StackTrace is { } st ? "\n" + st : "") : e.ToString();
}

/// <summary>
/// A member of a struct read through a property, written back (tsnet: TypeScript's <c>this.Position.X = 1</c>, where C#
/// would refuse to modify the copy a property returns): read the struct, change the copy, store it again. The lambdas
/// the compiler passes are static (no allocation).
/// </summary>
public static class JsStruct
{
    public delegate V Mut<S, V>(ref S s, V v);

    /// <summary>`o.P.F op= v` for an instance property P of <paramref name="o"/>. Returns the member's new value.</summary>
    public static V Set<O, S, V>(O o, Func<O, S> get, Action<O, S> set, Mut<S, V> mut, V v)
    {
        var s = get(o);
        var r = mut(ref s, v);
        set(o, s);
        return r;
    }

    /// <summary>`T.P.F op= v` for a static property P.</summary>
    public static V SetStatic<S, V>(Func<S> get, Action<S> set, Mut<S, V> mut, V v)
    {
        var s = get();
        var r = mut(ref s, v);
        set(s);
        return r;
    }
}

/// <summary>tsnet: an <c>Out&lt;T&gt;</c> box passed to a C# out parameter of another number type (<c>Out&lt;number&gt;</c> for
/// <c>out float</c>): the call writes a temporary, then <see cref="After{R, B}"/> stores it into the box.</summary>
public static class JsOut
{
    /// <summary>Return the call's result <paramref name="r"/> after storing <paramref name="v"/> (evaluated after the call).</summary>
    public static R After<R, B>(R r, BdvEngine.Out<B> box, B v)
    {
        box.Value = v;
        return r;
    }
}

/// <summary>tsnet: a method used as a value through an adapter (a TS handler <c>OnHit(n: number)</c> connected to a C#
/// <c>Signal&lt;int&gt;</c>) gets the SAME adapter every time for the same object and method, so
/// <c>sig.Disconnect(this.OnHit)</c> finds what <c>sig.Connect(this.OnHit)</c> added (delegate equality, like C# method
/// groups). Adapters live as long as their object.</summary>
public static class JsDelegates
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, Dictionary<(System.Reflection.MethodInfo, Type), Delegate>> Cache = new();

    public static TTo Adapt<TFrom, TTo>(TFrom f, Func<TFrom, TTo> make) where TFrom : Delegate where TTo : Delegate
    {
        if (f == null)
            return null!;
        var target = f.Target;
        if (target == null || f.HasSingleTarget == false)
            return make(f);
        var table = Cache.GetOrCreateValue(target);
        lock (table)
        {
            var key = (f.Method, typeof(TTo));
            if (!table.TryGetValue(key, out var d))
                table[key] = d = make(f);
            return (TTo)d;
        }
    }
}
