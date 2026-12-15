// toFixed edge cases
const vals: number[] = [0, -0, 1, -1, 0.5, 1.5, 2.5, -0.5, -1.5, -2.5, 1.005, 1.045, 1.255, 10.235, 0.125, 0.375,
  1234.5678, 0.000001, 1e-10, 123.456, 999.995, 99.995, 1e20, 1e21, 1.23e21, -1e21, 3.14159265358979, 0.1 + 0.2, 8.345, 8.335];
for (const v of vals) {
  console.log(String(v), v.toFixed(0), v.toFixed(1), v.toFixed(2), v.toFixed(5));
}
console.log((NaN).toFixed(2), (Infinity).toFixed(2), (-Infinity).toFixed(1));
console.log((0.1).toFixed(20), (1.1).toFixed(17), (2 ** 60).toFixed(2), (123).toFixed(10));
console.log((-0.0001).toFixed(2), (-0.005).toFixed(2), (-0.0).toFixed(2), (0.0049).toFixed(2));
console.log((4.5).toFixed(), (5.5).toFixed(), (-4.5).toFixed(), (0.05).toFixed(1), (0.15).toFixed(1), (0.25).toFixed(1), (0.35).toFixed(1));
let total = 0;
for (let i = 1; i <= 20; i++) total += i * 0.37;
console.log(total.toFixed(2), (total / 7).toFixed(4), (total * 1000).toFixed(0));
try { (1).toFixed(101); } catch (e) { console.log((e as Error).name); }
