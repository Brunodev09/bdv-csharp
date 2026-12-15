// truthiness of 0, '', NaN, -0, [], {}, '0', 'false', etc. in if/while/ternary/!!/filter(Boolean)
const vals: unknown[] = [0, -0, NaN, '', ' ', '0', 'false', false, true, null, undefined, [], [0], {}, 1, -1, Infinity, 0.0001, () => 0];
console.log(vals.map(v => (v ? 'T' : 'F')).join(''));
console.log(vals.map(v => Number(!!v)).join(''));
console.log(vals.filter(Boolean).length, vals.filter(v => !v).map(v => JSON.stringify(v) ?? String(v)).join(' '));
let n = 3, iterations = 0;
while (n) { n--; iterations++; }
console.log(iterations);
let s = 'abc';
while (s) s = s.slice(1);
console.log(JSON.stringify(s));
const counts = [0, 2, 0, 5];
console.log(counts.map(c => c || 'none').join(), counts.map(c => c && c * 10).join(), counts.find(c => c) ?? -1);
const name = '';
console.log(name || 'anonymous', name ?? 'anonymous', JSON.stringify(name && 'x'));
const arr: number[] = [];
if (arr) console.log('empty array is truthy'); if (!arr.length) console.log('but has no length');
const nan = NaN;
if (!nan) console.log('NaN is falsy');
console.log(!!document_like(), Boolean('false'), Boolean(Number('0')));
function document_like(): object | null { return null; }
