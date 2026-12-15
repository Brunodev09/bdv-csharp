#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true
// The engine's WebAssembly runtime (src/BdvEngine.WebCompat/Wasm: parser + compiler to .NET IL) and the npm package meshoptimizer
// running its own WASM on it (src/BdvEngine.WebCompat/Npm/Meshoptimizer.cs), against Node (V8) on the same bytes.
//
//   dotnet run tools/check_wasm.cs        (~20 s)
//
// 1. tools/baselines/wasm/ops.wasm (every numeric opcode as an exported function, memory / control-flow / table probes;
//    built by ops_ref.mjs) on edge-case operands: each of ~19 000 results equals V8's (i32 / i64 exactly, floats by bit
//    pattern, any NaN for NaN — wasm leaves payloads open; a trap where V8 traps).
// 2. meshoptimizer 1.1.1's simplifier (MeshoptSimplifier: simplify ×3, simplifySloppy, simplifyWithAttributes,
//    simplifyWithUpdate, simplifyPrune, simplifyPoints, getScale, generatePositionRemap, compactMesh) on a sphere, a 20k-
//    triangle torus and a terrain (tools/baselines/wasm/meshes.bin): indices (sha256), counts and error values equal
//    Node's (meshopt_ref.mjs → meshopt_ref.json). `ready` is fulfilled before first use; calls from worker threads run
//    concurrently on per-thread instances.
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using BdvEngine.Js;
using BdvEngine.Three;
using BdvEngine.Wasm;
using GateKit;
using Path = System.IO.Path;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
string dir = Path.Combine(Gate.Root, "tools", "baselines", "wasm");

// ── 1. operators ─────────────────────────────────────────────────────────────────────────────────────────────────────
Gate.Info("1. WebAssembly operators vs V8 (tools/baselines/wasm/ops.wasm, ops_ref.json)");
{
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var module = WasmModule.Compile(File.ReadAllBytes(Path.Combine(dir, "ops.wasm")));
    var inst = new WasmInstance(module);
    Gate.Info($"  compiled {module.FuncTypes.Count} functions in {sw.ElapsedMilliseconds} ms");
    using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "ops_ref.json")));
    var root = doc.RootElement;
    var vals = root.GetProperty("__vals");
    int[] i32v = vals.GetProperty("i32").EnumerateArray().Select(e => e.GetInt32()).ToArray();
    long[] i64v = vals.GetProperty("i64").EnumerateArray().Select(e => long.Parse(e.GetString()!)).ToArray();
    float[] f32v = vals.GetProperty("f32").EnumerateArray().Select(e => BitConverter.Int32BitsToSingle((int)uint.Parse(e.GetString()!, NumberStyles.HexNumber))).ToArray();
    double[] f64v = vals.GetProperty("f64").EnumerateArray().Select(e => BitConverter.Int64BitsToDouble((long)ulong.Parse(e.GetString()!, NumberStyles.HexNumber))).ToArray();
    var types = module.Exports.Where(e => e.Kind == 0).ToDictionary(e => e.Name, e => module.Types[module.FuncTypes[e.Index]]);
    object Arg(WasmType t, int i) => t switch { WasmType.I32 => (object)i32v[i], WasmType.I64 => (object)i64v[i], WasmType.F32 => (object)f32v[i], _ => (object)f64v[i] };
    string Fmt(WasmType t, object? v) => t switch
    {
        WasmType.I32 => ((int)v!).ToString(),
        WasmType.I64 => ((long)v!).ToString(),
        WasmType.F32 => float.IsNaN((float)v!) ? "nan" : ((uint)BitConverter.SingleToInt32Bits((float)v!)).ToString("x"),
        _ => double.IsNaN((double)v!) ? "nan" : ((ulong)BitConverter.DoubleToInt64Bits((double)v!)).ToString("x"),
    };
    string Run(Func<string> f) { try { return f(); } catch (WasmTrap t) { return "trap:" + t.Message; } catch (Exception e) { return "error:" + e.GetType().Name + " " + e.Message; } }
    object? Call(string name, params object[] a) => inst.Invoke(name, a);
    int total = 0, bad = 0, opTotal = 0, opBad = 0;
    var detail = new List<string>();
    var badOps = new SortedSet<string>();
    foreach (var p in root.EnumerateObject())
    {
        if (p.Name == "__vals") continue;
        string want = p.Value.ValueKind == JsonValueKind.Number ? p.Value.GetRawText() : p.Value.GetString()!;
        string key = p.Name, got;
        int paren = key.IndexOf('(');
        string name = paren < 0 ? key : key[..paren];
        if (!name.StartsWith("mem.") && !name.StartsWith("ctl.") && !name.StartsWith("glob.") && types.TryGetValue(name, out var ft))
        {
            var idx = key[(paren + 1)..^1].Split(',').Select(int.Parse).ToArray();
            got = Run(() => Fmt(ft.Results[0], Call(name, idx.Select((ix, k) => Arg(ft.Params[k], ix)).ToArray())));
            opTotal++;
        }
        else if (name.StartsWith("mem.") && paren > 0 && types.TryGetValue(name, out var mt))
            got = Run(() => Fmt(mt.Results[0], Call(name, int.Parse(key[(paren + 1)..^1]))));
        else got = key switch
        {
            "mem.store64" => Run(() => { Call("mem.store64", 100, -2L); Call("mem.store8", 200, 0x1ff); Call("mem.store16", 202, 0x12345); return $"{Call("mem.i64.load", 97)} {Call("mem.i32.load16_u", 197)} {Call("mem.i32.load", 199)}"; }),
            "mem.store_oob" => Run(() => { Call("mem.store64", 65530, 1L); return "ok"; }),
            "mem.grow" => Run(() => $"{Call("mem.size")} {Call("mem.grow", 1)} {Call("mem.size")} {Call("mem.grow", 5)} {Call("mem.grow", 1)} {Call("mem.size")} {Call("mem.i32.load", 131069)}"),
            "mem.fill_copy" => Run(() => { Call("mem.fill", 300, 0xab, 10); Call("mem.copy", 305, 16, 8); Call("mem.copy", 17, 16, 5); return $"{Call("mem.i32.load", 302)} {Call("mem.i32.load", 306)} {Call("mem.i64.load", 14)}"; }),
            "mem.fill_oob" => Run(() => { Call("mem.fill", 196600, 1, 100); return "ok"; }),
            "ctl.unreachable" => Run(() => Call("ctl.unreachable")!.ToString()!),
            "glob.counter" => Run(() => $"{Call("glob.counter", 5)} {Call("glob.counter", -20)}"),
            _ when name == "ctl.select" => Run(() => Call("ctl.select", 11, 22, int.Parse(key[(paren + 1)..^1]))!.ToString()!),
            _ when name == "ctl.indirect" => Run(() => Call("ctl.indirect", int.Parse(key[(paren + 1)..^1]), 5)!.ToString()!),
            _ when paren > 0 => Run(() => Call(name, int.Parse(key[(paren + 1)..^1]))!.ToString()!),
            _ => "?",
        };
        total++;
        bool ok = want == got || (want.StartsWith("trap:") && got.StartsWith("trap:"));
        if (!ok)
        {
            bad++; if (types.ContainsKey(name) && !name.StartsWith("mem.") && !name.StartsWith("ctl.")) { opBad++; badOps.Add(name); }
            if (detail.Count < 12) detail.Add($"\n      {key}: V8 {want}, engine {got}");
        }
    }
    Gate.Check($"numeric operators ({opTotal} results)", opBad == 0, opBad == 0 ? "identical to V8" : $"{opBad} differ in {string.Join(", ", badOps)}");
    Gate.Check($"memory / control flow / tables / globals ({total - opTotal} results)", bad - opBad == 0, bad - opBad == 0 ? "identical to V8" : $"{bad - opBad} differ");
    if (detail.Count > 0) Gate.Info("  first differences:" + string.Concat(detail));
}
Gate.Blank();

// ── 2. meshoptimizer ─────────────────────────────────────────────────────────────────────────────────────────────────
Gate.Info("2. meshoptimizer 1.1.1 MeshoptSimplifier (its WASM on the engine) vs Node (meshopt_ref.json)");
{
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var S = BdvEngine.Npm.Meshoptimizer.MeshoptSimplifier;
    long initMs = sw.ElapsedMilliseconds;
    Gate.Check("ready is fulfilled at first use (supported)", S.supported && !S.ready.IsPending, $"module compiled + instantiated in {initMs} ms");
    using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "meshopt_ref.json")));
    var refs = doc.RootElement;
    var bin = File.ReadAllBytes(Path.Combine(dir, "meshes.bin"));
    string H(TypedArray a)
    {
        var bytes = new byte[a.length * a.BYTES_PER_ELEMENT];
        for (int i = 0; i < a.length; i++)
        {
            if (a is Float32Array) BitConverter.TryWriteBytes(bytes.AsSpan(i * 4), (float)a[i]);
            else BitConverter.TryWriteBytes(bytes.AsSpan(i * 4), (uint)a[i]);
        }
        return Convert.ToHexString(SHA256.HashData(bytes))[..16].ToLowerInvariant();
    }
    string N(double d) => JsMath.NumberToString(d);
    string J(JsonElement e) => e.ValueKind == JsonValueKind.Array ? "[" + string.Join(",", e.EnumerateArray().Select(J)) + "]" : e.ValueKind == JsonValueKind.String ? e.GetString()! : N(e.GetDouble());
    int p = 0;
    var meshes = new List<(string name, Float32Array pos, Uint32Array idx)>();
    while (p < bin.Length)
    {
        int nl = bin[p++]; var name = System.Text.Encoding.UTF8.GetString(bin, p, nl); p += nl;
        int np = BitConverter.ToInt32(bin, p), ni = BitConverter.ToInt32(bin, p + 4); p += 8;
        var pos = new Float32Array(np); Buffer.BlockCopy(bin, p, pos.array, 0, np * 4); p += np * 4;
        var idx = new Uint32Array(ni); for (int i = 0; i < ni; i++) idx[i] = BitConverter.ToUInt32(bin, p + i * 4); p += ni * 4;
        meshes.Add((name, pos, idx));
    }
    foreach (var (name, pos, idx) in meshes)
    {
        var want = refs.GetProperty(name);
        int n = idx.length, vc = pos.length / 3;
        var got = new Dictionary<string, string>();
        string Pair(JsArray<object?> r) => r[0] is TypedArray t ? $"[{t.length},{H(t)},{N((double)r[1]!)}]" : $"[{N((double)r[0]!)},{N((double)r[1]!)}]";
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        got["simplify"] = Pair(S.simplify(idx, pos, 3, Math.Floor(n / 3 * 0.1) * 3, 0.05, JsArray<string>.Of("LockBorder")));
        double ms = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        got["simplify2"] = Pair(S.simplify(idx, pos, 3, Math.Floor(n / 3 * 0.25) * 3, 0.01, new JsArray<string>()));
        got["simplify3"] = Pair(S.simplify(idx, pos, 3, 0, 0.2, JsArray<string>.Of("ErrorAbsolute", "Regularize")));
        got["sloppy"] = Pair(S.simplifySloppy(idx, pos, 3, null, Math.Floor(n / 3 * 0.1) * 3, 0.2));
        var attr = new Float32Array(vc * 5);
        for (int i = 0; i < vc; i++) { attr[i * 5] = pos[i * 3]; attr[i * 5 + 1] = pos[i * 3 + 1]; attr[i * 5 + 2] = pos[i * 3 + 2]; attr[i * 5 + 3] = (i % 7) / 7.0; attr[i * 5 + 4] = (i % 3) / 3.0; }
        got["attributes"] = Pair(S.simplifyWithAttributes(idx, pos, 3, attr, 5, JsArray<double>.Of(0.35, 0.35, 0.35, 1.0, 0.4), null, Math.Floor(n / 3 * 0.2) * 3, 0.05, new JsArray<string>()));
        var idx2 = new Uint32Array(n); for (int i = 0; i < n; i++) idx2[i] = idx[i];
        var pos2 = new Float32Array((float[])pos.array.Clone());
        var up = S.simplifyWithUpdate(idx2, pos2, 3, new Float32Array(0), 0, new JsArray<double>(), null, Math.Floor(n / 3 * 0.2) * 3, 0.05, JsArray<string>.Of("Regularize"));
        int cnt = (int)(double)up[0]!;
        var sub = new Uint32Array(cnt); for (int i = 0; i < cnt; i++) sub[i] = idx2[i];
        got["update"] = $"[{cnt},{H(sub)},{H(pos2)},{N((double)up[1]!)}]";
        var pr = S.simplifyPrune(idx, pos, 3, 0.05); got["prune"] = $"[{pr.length},{H(pr)}]";
        var pts = S.simplifyPoints(pos, 3, Math.Floor(vc / 4.0)); got["points"] = $"[{pts.length},{H(pts)}]";
        got["scale"] = N(S.getScale(pos, 3));
        got["remap"] = H(S.generatePositionRemap(pos, 3));
        var ci = new Uint32Array(n); for (int i = 0; i < n; i++) ci[i] = idx[i];
        var cm = S.compactMesh(ci); got["compact"] = $"[{N((double)cm[1]!)},{H((TypedArray)cm[0]!)},{H(ci)}]";
        var diffs = got.Where(kv => J(want.GetProperty(kv.Key)) != kv.Value).Select(kv => $"{kv.Key}: Node {J(want.GetProperty(kv.Key))} engine {kv.Value}").ToList();
        Gate.Check($"{name} ({n / 3} triangles): {got.Count} calls", diffs.Count == 0,
                   diffs.Count == 0 ? $"identical to Node; simplify {ms:F1} ms (Node {want.GetProperty("simplifyMs").GetDouble():F1} ms)" : string.Join("; ", diffs));
    }
    // worker threads: concurrent calls on per-thread instances give the same results
    var (_, tpos, tidx) = meshes[1];
    string expect = H((TypedArray)S.simplify(tidx, tpos, 3, Math.Floor(tidx.length / 3 * 0.1) * 3, 0.05, JsArray<string>.Of("LockBorder"))[0]!);
    var results = new string[4];
    var threads = Enumerable.Range(0, 4).Select(k => new Thread(() => results[k] = H((TypedArray)S.simplify(tidx, tpos, 3, Math.Floor(tidx.length / 3 * 0.1) * 3, 0.05, JsArray<string>.Of("LockBorder"))[0]!))).ToList();
    threads.ForEach(t => t.Start()); threads.ForEach(t => t.Join());
    Gate.Check("4 threads simplifying concurrently", results.All(r => r == expect), string.Join(" ", results));
    // the wrapper's assertions
    string err = "";
    try { S.simplify(tidx, tpos, 3, 1, 0.05); } catch (JsError e) { err = e.Message; }
    Gate.Check("a bad argument throws Error('Assertion failed')", err == "Assertion failed", err);
}
return Gate.Report("WASM PASS", "WASM FAIL");
