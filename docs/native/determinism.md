# Chrome-exact numerics for deterministic native ports (`ChromeMath`, `ChromeSort`)

[malleus-kernel] A native port of a web game that must rebuild the browser's seeded worlds bit for bit (MALLEUS: the
same seed gives the same valley, villages and people) needs JavaScript's `Math` and `Array.prototype.sort` exactly as
Chrome computes them. .NET's libm differs from Chrome in the last bit on 3–40 % of inputs (sin, cos, exp, log, atan2),
`Math.hypot` is not `sqrt(x² + y²)` in V8, `Math.round` rounds half up, and a sort whose comparator rolls a random
number gives the browser's order only when the comparator is called with the same pairs in the same order.

`src/BdvEngine/Utils/ChromeExact.cs` (namespace `BdvEngine`, no dependency on the three.js or tsnet layers' APIs):

```csharp
double y = ChromeMath.Sin(x);            // Sin Cos Tan Asin Acos Atan Atan2 Exp Expm1 Log Log1p Log2 Log10 Cbrt:
                                         // correctly rounded, as Chrome ≥ 150 (the engine's verified tables)
double p = ChromeMath.Pow(b, e);         // V8 math::pow: x**2 = x·x, x**0.5 = √(x+0), NaN rules, else the platform pow
double h = ChromeMath.Hypot(a, b);       // V8's builtin (scaled by the largest, Kahan sum); 3-argument form too, no allocation
double r = ChromeMath.Round(v);          // V8 Float64Round (half up, −0 kept); Sign keeps NaN / ±0
int i = ChromeMath.ToInt32(d);           // x | 0;  ToUint32 (x >>> 0);  Imul
ChromeSort.Sort(array, n, (a, b) => …);  // Chrome's Array.prototype.sort (binary insertion ≤ 15, powersort + galloping above)
ChromeSort.Sort(list, (a, b) => …);      // a List<T> in place
```

Plain + − × ÷, sqrt, floor, ceil, trunc, min, max and abs are IEEE-exact in both runtimes (and .NET never contracts
`a·b + c` into an FMA), so ported code computes them directly — in double, in the source's evaluation order; a
`Float32Array` store is a `(float)` cast, a `Uint8Array` store truncates modulo 256.

Verified by the MALLEUS determinism self-test (`src/Examples/Malleus`, `dotnet run -- --selftest determinism`): 440
arguments per function against HeadlessChrome 156 (sin, cos, exp, log, atan2, pow, hypot, hypot3, round, asin, acos), an
rng-rolling comparator over arrays of 3 … 200 elements, and — through them — 1 154 checks of a whole generated valley
(height field after erosion, 13 masks, the water raster, every site / road / river / lake record, colliders, the nav
grid and 40 paths per seed) for three seeds, all bit-identical.
