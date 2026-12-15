using System.Diagnostics;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text;

namespace BdvEngine;

/// <summary>
/// [malleus-memdiet] Where a running game's memory goes (diagnostics, off by default; docs/native/perf.md §memory).
/// <c>BDV_MEM_CENSUS</c> = a comma list of steps, timed in seconds after the app is ready (<see cref="Engine.BenchReadyProbe"/>;
/// no probe: after the first frame):
/// <list type="bullet">
/// <item><c>30</c>: a census at 30 s — footprint (and the kernel's peak), the GC's own view (heap, fragmentation, each
/// generation, committed, the GC settings), the GPU tally by owner (with <c>BDV_GPU_TALLY=1</c>), meshes, the pipeline
/// precache, and the OS tools' breakdown (<c>footprint -p</c>, <c>vmmap --summary</c>) of this process;</item>
/// <item><c>walk60</c>: the same, then a full collection and a walk of the managed heap from every static field: retained
/// bytes by root (each object charged to the first root that reaches it), by type, and every object over 1 MB with the
/// path that holds it;</item>
/// <item><c>every20</c>: a one-line sample every 20 s from ready on;</item>
/// <item><c>quit90</c>: <see cref="Engine.Quit"/> at 90 s;</item>
/// <item><c>shotevery300</c>: a screenshot (PPM, the frame as shown) every 300 s into <c>BDV_MEM_SHOTS</c> (long sessions).</item>
/// </list>
/// Lines start with <c>[memcensus]</c>. Runs on its own background thread; the walk reads objects while the game runs (a
/// diagnostic picture, not an exact snapshot).
/// </summary>
public static class MemCensus
{
    private static Thread? _thread;

    /// <summary>Called by the engine at start: <c>BDV_MEM_CENSUS</c> starts the census thread.</summary>
    public static void FromEnvironment()
    {
        var spec = Environment.GetEnvironmentVariable("BDV_MEM_CENSUS");
        if (string.IsNullOrWhiteSpace(spec) || _thread != null)
            return;
        var steps = new List<(double At, string Kind)>();
        double every = 0;
        _shotEvery = 0;
        foreach (var raw in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string kind = new string(raw.TakeWhile(char.IsLetter).ToArray());
            if (!double.TryParse(raw[kind.Length..], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s))
                continue;
            if (kind == "every")
                every = s;
            else if (kind == "shotevery")
                _shotEvery = s;
            else
                steps.Add((s, kind == "" ? "census" : kind));
        }
        steps.Sort((a, b) => a.At.CompareTo(b.At));
        _thread = new Thread(() => Run(steps, every)) { IsBackground = true, Name = "bdv-memcensus" };
        _thread.Start();
    }

    private static void Run(List<(double At, string Kind)> steps, double every)
    {
        var t0 = Stopwatch.StartNew();
        while (!(Engine.BenchReadyProbe is { } p ? SafeProbe(p) : Engine.Current != null))
            Thread.Sleep(200);
        Console.WriteLine($"[memcensus] ready at {t0.Elapsed.TotalSeconds:0.0} s after the engine start · {Line()}");
        var tr = Stopwatch.StartNew();
        double nextEvery = every > 0 ? every : double.MaxValue;
        double nextShot = _shotEvery > 0 ? _shotEvery : double.MaxValue;
        int i = 0;
        while (i < steps.Count || every > 0 || _shotEvery > 0)
        {
            double now = tr.Elapsed.TotalSeconds;
            if (now >= nextShot)
            {   // a frame as the player sees it (PPM, the next frame's end): long sessions, to see when a picture goes wrong
                string dir = Environment.GetEnvironmentVariable("BDV_MEM_SHOTS") is { Length: > 0 } sd ? sd : Directory.GetCurrentDirectory();
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, $"census_{now:00000}s.ppm");
                if (Screenshot.PendingPath == null)
                {
                    Screenshot.PendingPath = path;
                    Console.WriteLine($"[memcensus] shot ready+{now:0}s → {path} · {Line()}");
                }
                nextShot += _shotEvery;
            }
            if (i < steps.Count && now >= steps[i].At)
            {
                var (at, kind) = steps[i++];
                try
                {
                    if (kind == "quit")
                    {
                        Console.WriteLine($"[memcensus] quit at {at:0} s · {Line()}");
                        Engine.Quit();
                        continue;
                    }
                    Console.WriteLine(Report($"ready+{at:0}s"));
                    if (kind == "walk")
                        Console.WriteLine(Walk());
                }
                catch (Exception e) { Console.WriteLine("[memcensus] failed: " + e); }
                continue;
            }
            if (now >= nextEvery)
            {
                Console.WriteLine($"[memcensus] ready+{now:0}s · {Line()}");
                nextEvery += every;
            }
            Thread.Sleep(100);
        }
    }

    private static double _shotEvery;
    /// <summary>[perf-mem] Fields after the root in a walk's "owner" key (<c>BDV_MEM_OWNER_DEPTH</c>, default 4).</summary>
    private static readonly int OwnerDepth = int.TryParse(Environment.GetEnvironmentVariable("BDV_MEM_OWNER_DEPTH"), out var od) ? Math.Clamp(od, 1, 40) : 4;
    private static bool SafeProbe(Func<bool> p)
    {
        try
        {
            return p();
        }
        catch { return false; }
    }

    /// <summary>One line: footprint, peak, managed heap (live / committed), Metal, GC counts.</summary>
    public static string Line()
    {
        var gi = GC.GetGCMemoryInfo();
        return $"foot {ProcessMemory.PhysFootprint / 1048576} MB (peak {ProcessMemory.PhysFootprintPeak / 1048576}) · heap {GC.GetTotalMemory(false) / 1048576} MB, committed {gi.TotalCommittedBytes / 1048576} · metal {ProcessMemory.MetalAllocated / 1048576} MB · gc {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}";
    }

    /// <summary>The full census (see the class summary).</summary>
    public static string Report(string tag)
    {
        var sb = new StringBuilder();
        void L(string s) => sb.Append("[memcensus] ").Append(s).Append('\n');
        L($"==== census {tag} · {Line()}");
        L($"rss {ProcessMemory.Resident / 1048576} MB (peak {ProcessMemory.ResidentPeak / 1048576}) · threads {Process.GetCurrentProcess().Threads.Count}");
        // the GC's own view of its last collection
        var gi = GC.GetGCMemoryInfo(GCKind.Any);
        L($"gc: server {GCSettings.IsServerGC} · latency {GCSettings.LatencyMode} · concurrent {AppContext.GetData("System.GC.Concurrent") ?? "default"} · conserve {AppContext.GetData("System.GC.ConserveMemory") ?? "0"} · LOH threshold {AppContext.GetData("System.GC.LOHThreshold") ?? "default"} · gen0size {AppContext.GetData("System.GC.Gen0Size") ?? "default"}");
        L($"gc last (#{gi.Index}, gen {gi.Generation}, compacted {gi.Compacted}, concurrent {gi.Concurrent}): heap {gi.HeapSizeBytes / 1048576} MB · fragmented {gi.FragmentedBytes / 1048576} MB · committed {gi.TotalCommittedBytes / 1048576} MB · promoted {gi.PromotedBytes / 1048576} MB · pinned objects {gi.PinnedObjectsCount} · load {gi.MemoryLoadBytes / 1048576} / {gi.TotalAvailableMemoryBytes / 1048576} MB (high {gi.HighMemoryLoadThresholdBytes / 1048576})");
        string[] gens = { "gen0", "gen1", "gen2", "LOH", "POH" };
        var gl = new StringBuilder();
        for (int g = 0; g < gi.GenerationInfo.Length && g < gens.Length; g++)
            gl.Append($"{gens[g]} {gi.GenerationInfo[g].SizeAfterBytes / 1048576} MB (frag {gi.GenerationInfo[g].FragmentationAfterBytes / 1048576}) · ");
        L("gc gens after: " + gl.ToString().TrimEnd(' ', '·'));
        L($"allocated so far {GC.GetTotalAllocatedBytes(false) / 1048576} MB · pause {GC.GetTotalPauseDuration().TotalMilliseconds:0} ms total");
        L(MeshMemory.Summary());
        if (MeshMemory.Track)
        foreach (var l in MeshMemory.KeptReport(40).Split('\n'))
            L("mesh kept " + l);   // BDV_MESH_TRACK=1
        L(Rhi.Shaders.PipelinePrecache.Summary() + $" · waiting unclaimed {Rhi.Shaders.PipelinePrecache.Unclaimed} · created {Rhi.Shaders.PipelineStats.Created} (+{Rhi.Shaders.PipelineStats.CreatedAsync} on workers)");
        foreach (var l in Rhi.Shaders.GpuGlslProgram.CensusReport().Split('\n'))
            L(l);
        if (Rhi.WebGpu.GpuTally.On)
        {
            // by owner (GpuNames: the engine object's name or the GL layer's caller), then by kind
            var snap = Rhi.WebGpu.GpuTally.Snapshot();
            var by = new Dictionary<string, (long B, int N)>();
            long tex = 0, buf = 0, other = 0;
            foreach (var (label, b, n) in snap)
            {
                if (b <= 0)
                    continue;
                if (label.StartsWith("gltex"))
                    tex += b;
                else if (label.StartsWith("glbuf"))
                    buf += b;
                else
                    other += b;
                string o = Rhi.WebGpu.GpuNames.Owner(label) ?? label;
                by.TryGetValue(o, out var v);
                by[o] = (v.B + b, v.N + n);
            }
            L($"gpu total {(tex + buf + other) / 1048576.0:F1} MB: GL textures {tex / 1048576.0:F1} · GL buffers {buf / 1048576.0:F1} · engine-labelled {other / 1048576.0:F1}");
            foreach (var (o, (b, n)) in by.OrderByDescending(x => x.Value.B).Take(60))
                L($"gpu {b / 1048576.0,8:F1} MB {n,5}  {o}");
        }
        foreach (var (name, f) in Owners.ToArray())
        {
            try
            {
                L($"owner {name}: {f() / 1048576.0:F1} MB");
            }
            catch { }
        }
        foreach (var f in Notes.ToArray())
        {
            try
            {
                L(f());
            }
            catch { }
        }
        if (Environment.GetEnvironmentVariable("BDV_MEM_TOOLS") != "0")
        {
            int pid = Environment.ProcessId;
            foreach (var l in Tool("/usr/bin/footprint", $"-p {pid}").Split('\n'))
            if (l.Trim().Length > 0)
                L("footprint " + l);
            foreach (var l in Tool("/usr/bin/vmmap", $"--summary {pid}").Split('\n'))
            if (l.Trim().Length > 0)
                L("vmmap " + l);
        }
        L($"==== end {tag}");
        return sb.ToString();
    }

    /// <summary>Named byte counts the engine or the game report into the census (diagnostics: read on the census thread).</summary>
    public static readonly List<(string Name, Func<long> Bytes)> Owners = new();
    /// <summary>Free-form lines the engine or the game add to every census (counters, states).</summary>
    public static readonly List<Func<string>> Notes = new();

    private static string Tool(string exe, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            string o = p.StandardOutput.ReadToEnd();
            p.WaitForExit(60000);
            return o;
        }
        catch (Exception e) { return $"({exe} failed: {e.Message})"; }
    }

    // ───────────── the managed heap walk ─────────────

    private static readonly Func<object, nuint>? RawSize = (Func<object, nuint>?)typeof(RuntimeHelpers)
        .GetMethod("GetRawObjectDataSize", BindingFlags.NonPublic | BindingFlags.Static)?.CreateDelegate(typeof(Func<object, nuint>));
    private static readonly MethodInfo? IsRefOrContains = typeof(RuntimeHelpers).GetMethod("IsReferenceOrContainsReferences", BindingFlags.Public | BindingFlags.Static);
    private static readonly Dictionary<Type, FieldInfo[]> _refFields = new();
    private static readonly Dictionary<Type, bool> _hasRefs = new();

    private static bool HasRefs(Type t)
    {
        if (!t.IsValueType)
            return !t.IsPointer;
        if (t.IsPrimitive || t.IsEnum)
            return false;
        if (_hasRefs.TryGetValue(t, out var v))
            return v;
        try
        {
            v = (bool)IsRefOrContains!.MakeGenericMethod(t).Invoke(null, null)!;
        }
        catch { v = true; }
        return _hasRefs[t] = v;
    }

    private static FieldInfo[] RefFields(Type t)
    {
        if (_refFields.TryGetValue(t, out var f))
            return f;
        var list = new List<FieldInfo>();
        for (var c = t; c != null && c != typeof(object); c = c.BaseType)
            foreach (var fi in c.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (!fi.FieldType.IsPointer && !fi.FieldType.IsByRef && HasRefs(fi.FieldType) && !fi.FieldType.IsByRefLike)
                    list.Add(fi);
        return _refFields[t] = list.ToArray();
    }

    private static readonly HashSet<string> _collFields = new() { "_entries", "[]", "value", "key", "_items", "_tables", "_buckets", "_node", "_next", "_value", "m_result", "_array", "_head", "_tail", "_slots", "<Entries>k__BackingField", "_children", "_components", "Children", "Parent", "_parent", "_owner", "_root", "<Root>k__BackingField", "Target", "_target", "m_value", "_list", "_dictionary", "Item1", "Item2", "Item3" };
    private static bool CollectionField(string f) => _collFields.Contains(f);

    private static long SizeOf(object o)
    {
        try
        {
            if (RawSize != null)
                return (long)RawSize(o) + 2 * IntPtr.Size;
        }
        catch { }
        return o is Array a ? 24 + a.LongLength * 8 : 24;
    }

    /// <summary>Walk the managed heap from every static field (game assemblies first, then the engine, then the rest):
    /// retained bytes per root (first reach wins), per type, and every object over 1 MB with its path.</summary>
    public static string Walk(int topRoots = 70, int topTypes = 45, long bigBytes = 1 << 20)
    {
        var sw = Stopwatch.StartNew();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
        GC.WaitForPendingFinalizers();
        long live = GC.GetTotalMemory(false);
        var seen = new HashSet<object>(1 << 20, ReferenceEqualityComparer.Instance);
        var byRoot = new List<(string Root, long Bytes, long N)>();
        var byType = new Dictionary<Type, (long Bytes, long N)>();
        var big = new List<(long Bytes, string Type, string Path)>();
        var byRoot2 = new Dictionary<string, long>();   // root + first field
        var byOwner = new Dictionary<string, (long Bytes, long N)>();   // [objects ≥ 16 KB] root + 4 fields, collections' internals skipped
        long smallBytes = 0;
        var stack = new Stack<(object O, int Depth, string Label, bool Inline)>();
        var path = new List<string>();
        string? entryAsm = Assembly.GetEntryAssembly()?.GetName().Name;
        var asms = AppDomain.CurrentDomain.GetAssemblies()
            .OrderBy(a => a.GetName().Name == entryAsm ? 0 : a.GetName().Name == "BdvEngine" ? 1 : a.GetName().Name!.StartsWith("BdvEngine") ? 2 : a.GetName().Name!.StartsWith("System") ? 4 : 3)
            .ThenBy(a => a.GetName().Name, StringComparer.Ordinal).ToArray();
        long totalSeen = 0;
        int roots = 0;
        foreach (var asm in asms)
        {
            Type[] types;
            try
            {
                types = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray()!; }
            catch { continue; }
            foreach (var t in types.OrderBy(t => t.FullName, StringComparer.Ordinal))
            {
                if (t.ContainsGenericParameters)
                    continue;
                FieldInfo[] sf;
                try
                {
                    sf = t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                }
                catch { continue; }
                foreach (var f in sf)
                {
                    if (f.IsLiteral || f.FieldType.IsPointer || f.FieldType.IsByRefLike || !HasRefs(f.FieldType))
                        continue;
                    if (f.GetCustomAttribute<ThreadStaticAttribute>() != null)
                        continue;
                    object? v;
                    try
                    {
                        v = f.GetValue(null);
                    }
                    catch { continue; }
                    if (v == null)
                        continue;
                    roots++;
                    string root = $"{asm.GetName().Name}:{t.FullName}.{f.Name}";
                    long bytes = 0, n = 0;
                    stack.Clear();
                    stack.Push((v, 0, root, f.FieldType.IsValueType));
                    while (stack.Count > 0)
                    {
                        var (o, d, label, inl) = stack.Pop();
                        while (path.Count <= d)
                            path.Add("");
                        path[d] = label;
                        if (!inl)
                        {
                            if (!seen.Add(o))
                                continue;
                            long s = SizeOf(o);
                            bytes += s;
                            n++;
                            var ot = o.GetType();
                            byType.TryGetValue(ot, out var bt);
                            byType[ot] = (bt.Bytes + s, bt.N + 1);
                            if (d >= 1)
                            {
                                string k2 = root + " → " + path[1];
                                byRoot2.TryGetValue(k2, out var b2);
                                byRoot2[k2] = b2 + s;
                            }
                            if (s >= bigBytes)
                                big.Add((s, ot.Name, string.Join(" → ", path.Take(d + 1))));
                            if (s >= 16384)
                            {
                                var sem = new StringBuilder(root.Substring(root.IndexOf(':') + 1));
                                int k = 0;
                                for (int pi = 1; pi <= d && k < OwnerDepth; pi++)
                                if (!CollectionField(path[pi]))
                                {
                                    sem.Append(" → ").Append(path[pi]);
                                    k++;
                                }
                                string key = sem.ToString();
                                byOwner.TryGetValue(key, out var bo);
                                byOwner[key] = (bo.Bytes + s, bo.N + 1);
                            }
                            else
                                smallBytes += s;
                        }
                        if (o is string)
                            continue;
                        if (o is Array arr)
                        {
                            var et = arr.GetType().GetElementType()!;
                            if (!HasRefs(et))
                                continue;
                            if (!et.IsValueType)
                            {
                                if (arr.Rank == 1 && o is object?[] oa)
                                {
                                    for (int i = oa.Length - 1; i >= 0; i--)
                                    if (oa[i] is { } e)
                                        stack.Push((e, d + 1, "[]", false));
                                }
                                else
                                foreach (var e in arr)
                                if (e != null)
                                    stack.Push((e, d + 1, "[]", false));
                            }
                            else if (arr.Rank == 1)
                            {
                                for (int i = arr.Length - 1; i >= 0; i--)
                                {
                                    object? e = null;
                                    try
                                    {
                                        e = arr.GetValue(i);
                                    }
                                    catch { }
                                    if (e != null)
                                        stack.Push((e, d + 1, "[]", true));
                                }
                            }
                            continue;
                        }
                        foreach (var fi in RefFields(o.GetType()))
                        {
                            object? c;
                            try
                            {
                                c = fi.GetValue(o);
                            }
                            catch { continue; }
                            if (c == null)
                                continue;
                            stack.Push((c, d + 1, fi.Name, fi.FieldType.IsValueType));
                        }
                    }
                    if (bytes > 0)
                        byRoot.Add((root, bytes, n));
                    totalSeen += bytes;
                }
            }
        }
        var sb = new StringBuilder();
        void L(string s) => sb.Append("[memcensus] ").Append(s).Append('\n');
        L($"==== walk: live heap {live / 1048576} MB after a full collection · reached from {roots} static roots {totalSeen / 1048576} MB in {seen.Count} objects · not reached (stacks, GC handles, thread statics, generic statics) {(live - totalSeen) / 1048576} MB · {sw.Elapsed.TotalSeconds:0.0} s");
        foreach (var (r, b, n) in byRoot.OrderByDescending(x => x.Bytes).Take(topRoots))
            L($"root {b / 1048576.0,8:F1} MB {n,9} objs  {r}");
        foreach (var (k, b) in byRoot2.OrderByDescending(x => x.Value).Take(topRoots))
            L($"root2 {b / 1048576.0,8:F1} MB  {k}");
        L($"owners (objects of 16 KB and more; {smallBytes / 1048576} MB in smaller objects):");
        foreach (var (k, (b, n)) in byOwner.OrderByDescending(x => x.Value.Bytes).Take(80))
            L($"owner {b / 1048576.0,8:F1} MB {n,6}  {k}");
        foreach (var (t, (b, n)) in byType.OrderByDescending(x => x.Value.Bytes).Take(topTypes))
            L($"type {b / 1048576.0,8:F1} MB {n,9}  {t.FullName}");
        foreach (var (b, t, p) in big.OrderByDescending(x => x.Bytes).Take(150))
            L($"big {b / 1048576.0,7:F1} MB {t,-14} {p}");
        L("==== end walk");
        seen.Clear();
        seen.TrimExcess();
        return sb.ToString();
    }
}
