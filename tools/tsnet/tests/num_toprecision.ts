// toPrecision / toExponential edge cases
const vals: number[] = [0, -0, 1, 123.456, 0.00001234, 1e21, 123456, 1.5, 2.5, -2.5, 0.000001, 1e-7, 99.99, 9.995, 1e100, 5e-324, 1 / 3, 255, 1000000];
for (const v of vals) {
  console.log(String(v), v.toPrecision(1), v.toPrecision(2), v.toPrecision(3), v.toPrecision(6), v.toPrecision(21));
}
for (const v of vals) {
  console.log(String(v), v.toExponential(), v.toExponential(0), v.toExponential(2), v.toExponential(5));
}
console.log((NaN).toPrecision(3), (Infinity).toExponential(2), (-Infinity).toPrecision(2));
console.log((123.456).toPrecision(), (0).toPrecision(5), (-0).toExponential(3), (1.25).toExponential(1), (1.35).toExponential(1));
console.log((12345.6789).toPrecision(4), (12345.6789).toPrecision(5), (12345.6789).toPrecision(8), (0.0001).toPrecision(1));
try { (1).toPrecision(0); } catch (e) { console.log((e as Error).name); }
try { (1).toExponential(-1); } catch (e) { console.log((e as Error).name); }
