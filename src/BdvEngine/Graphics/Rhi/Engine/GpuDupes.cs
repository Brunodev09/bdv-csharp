using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BdvEngine.Rhi;

/// <summary>[malleus-perf3] <c>BDV_DUPES=1</c>: a content hash of every whole upload into a GL-model texture (level 0, all
/// layers) or buffer, kept per live object, so <see cref="Report"/> can list the groups of live textures / buffers whose
/// contents are byte-identical — the same texture, atlas or mesh built and uploaded more than once (memory a cache or a
/// shared instance would save). Diagnostics only: off, every hook is one bool test; on, each upload is hashed and its
/// creator taken from a stack walk (slow — never for measuring frame times). <c>--bench</c> prints the report.</summary>
public static class GpuDupes
{
    public static readonly bool On = Environment.GetEnvironmentVariable("BDV_DUPES") == "1";
    /// <summary>Uploads at least this big get their creator from a stack walk (a walk per upload slowed loading 5×).</summary>
    private const int MinStack = 32 * 1024;

    private readonly record struct Entry(ulong Hash, long Bytes, string Desc, string Creator);
    private static readonly Dictionary<(bool tex, uint name), Entry> _live = new();
    private static readonly object _lock = new();

    /// <summary>A 64-bit content hash (8-byte words, multiply-xorshift; the tail byte by byte).</summary>
    public static ulong Hash(ReadOnlySpan<byte> data)
    {
        ulong h = 0x9E3779B97F4A7C15UL ^ (ulong)data.Length;
        var words = MemoryMarshal.Cast<byte, ulong>(data);
        foreach (var w in words)
        {
            h ^= w * 0xC2B2AE3D27D4EB4FUL;
            h = (h << 31 | h >> 33) * 0x9E3779B97F4A7C15UL;
        }
        for (int i = words.Length * 8; i < data.Length; i++)
        {
            h ^= data[i] * 0x165667B19E3779F9UL;
            h = (h << 23 | h >> 41) * 0x9E3779B97F4A7C15UL;
        }
        h ^= h >> 29;
        h *= 0xBF58476D1CE4E5B9UL;
        h ^= h >> 32;
        return h;
    }

    /// <summary>The first frames outside the engine (the app code that made it), or the engine's when there are none.</summary>
    private static string Creator()
    {
        var st = new StackTrace(2, false);
        var parts = new List<string>(3);
        string? firstEngine = null;
        for (int i = 0; i < st.FrameCount && parts.Count < 3; i++)
        {
            var m = st.GetFrame(i)?.GetMethod();
            var t = m?.DeclaringType;
            if (t == null)
                continue;
            var ns = t.Namespace ?? "";
            var name = (t.DeclaringType != null ? t.DeclaringType.Name + "+" : "") + t.Name + "." + m!.Name;
            if (ns.StartsWith("BdvEngine") || ns.StartsWith("System") || ns.StartsWith("Silk"))
            {
                firstEngine ??= name;
                continue;
            }
            parts.Add(name);
        }
        return parts.Count > 0 ? string.Join(" < ", parts) : firstEngine ?? "?";
    }

    internal static void Texture(uint name, int w, int h, int layers, GpuFormat fmt, ReadOnlySpan<byte> data)
    {
        if (!On)
            return;
        var e = new Entry(Hash(data) ^ ((ulong)(uint)w << 40) ^ ((ulong)(uint)h << 20) ^ (ulong)fmt, data.Length, $"tex {w}x{h}x{layers} {fmt}", data.Length >= MinStack ? Creator() : "(small)");
        lock (_lock)
            _live[(true, name)] = e;
    }

    internal static void Buffer(uint name, ReadOnlySpan<byte> data)
    {
        if (!On)
            return;
        var e = new Entry(Hash(data), data.Length, $"buf {data.Length} B", data.Length >= MinStack ? Creator() : "(small)");
        lock (_lock)
            _live[(false, name)] = e;
    }

    /// <summary>The object was deleted or partially overwritten (its whole-content hash no longer holds).</summary>
    internal static void Forget(bool tex, uint name)
    {
        if (!On)
            return;
        lock (_lock)
            _live.Remove((tex, name));
    }

    /// <summary>Groups of live objects with identical contents (≥ 2 members), by the bytes the extra copies hold.</summary>
    public static string Report(int top = 40)
    {
        lock (_lock)
        {
            var groups = _live.Values.GroupBy(e => (e.Hash, e.Bytes)).Where(g => g.Count() > 1)
                .Select(g => (Extra: g.Key.Bytes * (g.Count() - 1), N: g.Count(), First: g.First(), Creators: g.Select(e => e.Creator).Distinct().Take(3).ToArray()))
                .OrderByDescending(g => g.Extra).ToList();
            long texAll = _live.Where(kv => kv.Key.tex).Sum(kv => kv.Value.Bytes), bufAll = _live.Where(kv => !kv.Key.tex).Sum(kv => kv.Value.Bytes);
            long texDup = groups.Where(g => g.First.Desc.StartsWith("tex")).Sum(g => g.Extra), bufDup = groups.Where(g => g.First.Desc.StartsWith("buf")).Sum(g => g.Extra);
            var lines = groups.Take(top).Select(g => $"{g.Extra / 1048576.0,8:F2} MB extra  ×{g.N,-4} {g.First.Desc}  ← {string.Join("  |  ", g.Creators)}");
            return string.Join("\n", lines) + $"\n   hashed live: textures {texAll / 1048576.0:F1} MB (identical extra copies {texDup / 1048576.0:F1} MB), buffers {bufAll / 1048576.0:F1} MB (extra {bufDup / 1048576.0:F1} MB), {groups.Count} groups";
        }
    }
}

/// <summary>[malleus-perf3] <c>BDV_DRAWLOG=1</c> with <c>--bench</c>: every WebGPU draw of one measured frame (the 60th) is
/// recorded — pass, program, vertex / index buffers and range, instances, the material bind group and a hash of every
/// uniform block — and the report lists (1) exact repeats (the same draw with the same uniforms and textures into the same
/// pass: pure waste), (2) groups that differ only in their uniforms (the same mesh and material drawn one by one: what
/// instancing could merge). Diagnostics only.</summary>
public static class DrawLog
{
    public static readonly bool On = Environment.GetEnvironmentVariable("BDV_DRAWLOG") == "1";
    /// <summary>Set by the bench for the frame to record.</summary>
    public static volatile bool Recording;
    private readonly record struct D(long Pass, string Prog, string Vbufs, uint Ibuf, int Count, long Offset, int BaseVertex, int Instances, int Mdi, int MatGroup, ulong Uniforms, int Target, string Lane);
    private static readonly List<D> _draws = new();
    private static readonly System.Text.StringBuilder _sb = new();

    internal static void Record(long pass, string prog, ReadOnlySpan<uint> vbufs, uint ibuf, int count, long offset, int baseVertex, int instances, int mdi, object? matGroup, ulong uniforms, object target)
    {
        _sb.Clear();
        foreach (var v in vbufs)
            _sb.Append(v).Append(',');
        _draws.Add(new D(pass, prog, _sb.ToString(), ibuf, count, offset, baseVertex, instances, mdi, matGroup == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(matGroup),
                         uniforms, System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(target), RenderStats.Lane));
    }

    public static string Report()
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"{_draws.Count} draws in {_draws.Select(d => d.Pass).Distinct().Count()} passes\n");
        var exact = _draws.GroupBy(d => d).Where(g => g.Count() > 1).OrderByDescending(g => g.Count()).ToList();
        sb.Append($"exact repeats: {exact.Sum(g => g.Count() - 1)} extra draws in {exact.Count} groups\n");
        foreach (var g in exact.Take(25))
            sb.Append($"  ×{g.Count()} {g.Key.Prog} lane '{g.Key.Lane}' pass {g.Key.Pass} vb {g.Key.Vbufs} ib {g.Key.Ibuf} n {g.Key.Count} inst {g.Key.Instances}\n");
        var inst = _draws.GroupBy(d => (d.Pass, d.Prog, d.Vbufs, d.Ibuf, d.Count, d.Offset, d.BaseVertex, d.MatGroup)).Where(g => g.Count() > 1 && g.Select(x => x.Uniforms).Distinct().Count() > 1)
            .OrderByDescending(g => g.Count()).ToList();
        sb.Append($"same mesh + material + pass, different uniforms: {inst.Sum(g => g.Count() - 1)} draws instancing could merge, in {inst.Count} groups\n");
        foreach (var g in inst.Take(25))
            sb.Append($"  ×{g.Count()} {g.Key.Prog} lane '{g.First().Lane}' pass {g.Key.Pass} vb {g.Key.Vbufs} n {g.Key.Count}\n");
        sb.Append("draws by lane / program:\n");
        foreach (var g in _draws.GroupBy(d => (d.Lane, d.Prog)).OrderByDescending(g => g.Count()).Take(40))
            sb.Append($"  {g.Count(),5} '{g.Key.Lane}' {g.Key.Prog}  (distinct meshes {g.Select(x => (x.Vbufs, x.Ibuf, x.Offset)).Distinct().Count()})\n");
        _draws.Clear();
        return sb.ToString();
    }
}
