#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-memdiet] ArrayPack (BdvEngine/Utils/ArrayPack.cs): packing and unpacking give back the same bits, for any data.
//
//   dotnet run -c Release tools/check_arraypack.cs
//
//   1. Floats: random bit patterns (NaN payloads, ±0, ±inf, denormals, every exponent), smooth vertex-like data, at strides
//      1 / 3 / 7 / 20 and lengths 0, 1, 19, 20, 21, 1 000 003 (a length that is not a multiple of the stride packs as stride 1).
//   2. Unsigned ints with and without delta coding: random, ascending, descending, wrap-around (0xFFFFFFFF → 0).
//   3. Size and speed on a skinned-vertex-like stream (20 floats per vertex, 400 000 vertices = 32 MB): the ratio, MB/s.
using System.Diagnostics;
using BdvEngine;

int fails = 0;
void C(bool ok, string what, string detail = "") { Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what,-64} {detail}"); if (!ok) fails++; }
static bool SameBits(ReadOnlySpan<float> a, ReadOnlySpan<float> b) { if (a.Length != b.Length) return false; for (int i = 0; i < a.Length; i++) if (BitConverter.SingleToUInt32Bits(a[i]) != BitConverter.SingleToUInt32Bits(b[i])) return false; return true; }
var rng = new Random(1487);

Console.WriteLine("1. floats");
foreach (int stride in new[] { 1, 3, 7, 20 })
    foreach (int n in new[] { 0, 1, 19, 20, 21, 1_000_003 })
    {
        var raw = new float[n];
        for (int i = 0; i < n; i++)
        {
            uint bits = (uint)rng.NextInt64(0, 1L << 32);
            raw[i] = (i % 5) switch { 0 => BitConverter.UInt32BitsToSingle(bits), 1 => -0f, 2 => float.NaN, 3 => (float)Math.Sin(i * 0.001), _ => BitConverter.UInt32BitsToSingle(bits & 0x807FFFFF) };   // (denormals)
        }
        if (n > 2) { raw[0] = float.PositiveInfinity; raw[1] = BitConverter.UInt32BitsToSingle(0x7FC01234); }
        var p = ArrayPack.Pack(raw, stride);
        C(SameBits(raw, ArrayPack.UnpackFloats(p)), $"stride {stride}, {n} floats", $"{n * 4} → {p.Data.Length} B");
    }

Console.WriteLine("2. unsigned ints");
foreach (bool delta in new[] { false, true })
    foreach (var kind in new[] { "random", "ascending", "descending", "wrap" })
    {
        int n = 300_001; var raw = new uint[n];
        for (int i = 0; i < n; i++) raw[i] = kind switch { "random" => (uint)rng.NextInt64(0, 1L << 32), "ascending" => (uint)(i * 3 + rng.Next(3)), "descending" => (uint)(n - i), _ => (uint)(0xFFFFFFF0u + (uint)i) };
        var p = ArrayPack.Pack(raw, delta);
        C(raw.AsSpan().SequenceEqual(ArrayPack.UnpackUInts(p)), $"{kind}, delta {delta}", $"{n * 4} → {p.Data.Length} B");
    }

Console.WriteLine("3. a skinned-vertex-like stream (pos 3, normal 3, uv 2, joints 4, weights 4, rgba 4)");
{
    int nv = 400_000; var v = new float[nv * 20];
    for (int i = 0; i < nv; i++)
    {
        int o = i * 20; double t = i * 0.0007;
        v[o] = (float)Math.Sin(t) * 0.3f; v[o + 1] = (float)(i % 1700) / 1000f; v[o + 2] = (float)Math.Cos(t) * 0.2f;
        var nn = System.Numerics.Vector3.Normalize(new System.Numerics.Vector3((float)Math.Sin(t * 3), 0.3f, (float)Math.Cos(t * 3)));
        v[o + 3] = nn.X; v[o + 4] = nn.Y; v[o + 5] = nn.Z; v[o + 6] = (float)(i % 997) / 997f; v[o + 7] = (float)(i % 541) / 541f;
        v[o + 8] = (i / 300) % 60; v[o + 9] = ((i / 300) + 1) % 60; v[o + 10] = 0; v[o + 11] = 0;
        float w = (float)(0.5 + 0.5 * Math.Sin(t * 7)); v[o + 12] = w; v[o + 13] = 1 - w; v[o + 14] = 0; v[o + 15] = 0;
        v[o + 16] = 0.8f; v[o + 17] = 0.7f + (i % 7) * 0.01f; v[o + 18] = 0.6f; v[o + 19] = 1;
    }
    var sw = Stopwatch.StartNew(); var p = ArrayPack.Pack(v, 20); double packMs = sw.Elapsed.TotalMilliseconds;
    sw.Restart(); var back = ArrayPack.UnpackFloats(p); double unMs = sw.Elapsed.TotalMilliseconds;
    double mb = v.Length * 4 / 1048576.0;
    C(SameBits(v, back), "round trip", $"{mb:F0} MB → {p.Data.Length / 1048576.0:F1} MB (×{v.Length * 4.0 / p.Data.Length:F2}), pack {mb / (packMs / 1000):F0} MB/s, unpack {mb / (unMs / 1000):F0} MB/s");
    var pp = ArrayPack.Pack(v, 1);
    Console.WriteLine($"     (stride 1 instead of 20: ×{v.Length * 4.0 / pp.Data.Length:F2} — the field transpose is what pays)");
}

Console.WriteLine(fails == 0 ? "PASS" : $"FAIL ({fails})");
return fails == 0 ? 0 : 1;
