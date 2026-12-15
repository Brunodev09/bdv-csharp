// typeof on various values
class C {}
const vals: unknown[] = [0, -0, NaN, Infinity, 1.5, '', 'str', true, false, null, undefined, [], [1], {}, { a: 1 }, () => 1, function () {}, new C(), new Map(), new Set(), new Error('e'), /re/, Promise.resolve(), Math.max];
console.log(vals.map(v => typeof v).join(' '));
let u: string | undefined;
console.log(typeof u, typeof undeclaredCheck(), typeof typeof 1, typeof (1 as unknown as string), typeof [].length, typeof ''.length);
function undeclaredCheck(): unknown { return undefined; }
const counts: Record<string, number> = {};
for (const v of vals) counts[typeof v] = (counts[typeof v] ?? 0) + 1;
console.log(JSON.stringify(counts));
const describe = (v: unknown): string => {
  if (typeof v === 'number') return Number.isNaN(v) ? 'nan' : Number.isInteger(v) ? 'int' : 'float';
  if (typeof v === 'string') return v.length ? 'str' : 'empty-str';
  if (typeof v === 'function') return 'fn';
  if (typeof v === 'object') return v === null ? 'null' : Array.isArray(v) ? 'array' : 'object';
  return typeof v;
};
console.log(vals.map(describe).join(' '));
