// numeric sorting edge cases: NaN/Infinity/-0 in comparator sorts, sorting floats, sort numbers as strings
const xs = [3, -1, 0, -0, 10, 2.5, -Infinity, Infinity, 1e21, 1e-7, -2.5, 100];
console.log(xs.slice().sort((a, b) => a - b).map(String).join(' '));
console.log(xs.slice().sort((a, b) => b - a).map(String).join(' '));
console.log(xs.slice().sort().map(String).join(' '));
console.log(xs.slice().sort((a, b) => (a < b ? -1 : a > b ? 1 : 0)).map(v => (Object.is(v, -0) ? '-0' : String(v))).join(' '));
const withNaN = [3, NaN, 1, NaN, 2];
console.log(withNaN.slice().sort((a, b) => a - b).join(), withNaN.slice().sort((a, b) => (Number.isNaN(a) ? 1 : Number.isNaN(b) ? -1 : a - b)).join());
const fl = Array.from({ length: 15 }, (_, i) => Math.round(Math.sin(i * 1.7) * 1000) / 100);
console.log(fl.join(' '));
console.log(fl.slice().sort((a, b) => a - b).join(' '));
console.log(Math.max(...fl), Math.min(...fl), fl.indexOf(Math.max(...fl)), fl.reduce((a, b) => a + b, 0).toFixed(10));
