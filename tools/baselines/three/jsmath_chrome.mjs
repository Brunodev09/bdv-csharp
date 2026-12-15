// Chrome reference for JsMath (tools/check_three_rt.cs): run in Chrome (scratchpad cr_chrome.mjs: page.evaluate of this body) →
// jsmath_chrome.json = [[fn, args…, result]] as JS number strings.
let s = 123457; const r = () => { s = (s * 16807) % 2147483647; return s / 2147483647; };
const out = [];
const add = (f, args) => out.push([f, ...args.map(v => Object.is(v, -0) ? '-0' : String(v)), (v => Object.is(v, -0) ? '-0' : String(v))(Math[f](...args))]);
const mag = () => Math.pow(10, Math.floor(r() * 10) - 5);
for (let i = 0; i < 400; i++) {
  const x = (r() - 0.5) * mag() * 2;
  for (const f of ['sin', 'cos', 'tan', 'atan', 'cbrt']) add(f, [x]);
  add('sin', [x * 1000]); add('cos', [(r() - 0.5) * 20]); add('tan', [(r() - 0.5) * 6.4]);
  add('exp', [(r() - 0.5) * 60]); add('expm1', [(r() - 0.5) * mag()]); add('expm1', [(r() - 0.5) * 6]);
  const u = r() * 2 - 1; add('asin', [u]); add('acos', [u]); add('asin', [u * mag() * 0.01]);
  const p = r() * mag() * 10; add('log', [p]); add('log2', [p]); add('log10', [p]); add('log1p', [(r() - 0.5) * 2 * Math.min(mag(), 0.99)]); add('log', [0.5 + r() * 1.5]);
  add('atan2', [(r() - 0.5) * mag(), (r() - 0.5) * mag()]);
  add('pow', [r() * 10, (r() - 0.5) * 20]); add('pow', [r() * 2, Math.floor(r() * 40) - 20]); add('pow', [(r() - 0.5) * 8, Math.floor(r() * 10)]); add('pow', [r(), 2]); add('pow', [r() * 100, 0.5]);
}
for (const v of [0, -0, 1, -1, Infinity, -Infinity, NaN, 0.5, 2, 10, 100, 1e-300, 1e300, Math.PI, Math.PI / 2, Math.PI / 4, 1e21, 1e-320])
  for (const f of ['sin', 'cos', 'tan', 'asin', 'acos', 'atan', 'exp', 'expm1', 'log', 'log2', 'log10', 'log1p', 'cbrt']) add(f, [v]);
for (const [a, b] of [[0, 0], [-0, 0], [0, -0], [-0, -0], [1, 0], [0, 1], [-1, -0], [Infinity, Infinity], [-Infinity, 1], [1, -Infinity], [NaN, 1], [2, 0.5], [-8, 1 / 3], [1, Infinity], [-1, Infinity], [1, NaN], [0, -1], [-0, -1], [-0, -3], [Infinity, -2], [-Infinity, 3]]) { add('pow', [a, b]); add('atan2', [a, b]); }
console.log(JSON.stringify(out));
