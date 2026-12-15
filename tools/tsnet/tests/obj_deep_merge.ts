// recursive deep merge / deep equal / deep clone utilities on plain objects and arrays
type Plain = { [k: string]: unknown };
const isPlain = (v: unknown): v is Plain => typeof v === 'object' && v !== null && !Array.isArray(v);
function deepMerge(a: Plain, b: Plain): Plain { const out: Plain = { ...a }; for (const [k, v] of Object.entries(b)) out[k] = isPlain(v) && isPlain(out[k]) ? deepMerge(out[k] as Plain, v) : Array.isArray(v) ? [...v] : v; return out; }
function deepEqual(a: unknown, b: unknown): boolean {
  if (Object.is(a, b)) return true;
  if (Array.isArray(a) && Array.isArray(b)) return a.length === b.length && a.every((x, i) => deepEqual(x, b[i]));
  if (isPlain(a) && isPlain(b)) { const ka = Object.keys(a), kb = Object.keys(b); return ka.length === kb.length && ka.every(k => k in b && deepEqual(a[k], b[k])); }
  return false;
}
const deepClone = <T,>(v: T): T => (Array.isArray(v) ? v.map(deepClone) : isPlain(v) ? Object.fromEntries(Object.entries(v).map(([k, x]) => [k, deepClone(x)])) : v) as T;
const a = { gfx: { res: [1920, 1080], fx: { bloom: true, ssao: false } }, keys: ['w', 'a'], vol: 0.5 };
const b = { gfx: { fx: { ssao: true, dof: 1 } }, keys: ['up'], extra: null };
const m = deepMerge(a, b);
console.log(JSON.stringify(m));
console.log(deepEqual(a, deepClone(a)), deepEqual(a, m), deepEqual([1, [2, { x: NaN }]], [1, [2, { x: NaN }]]), deepEqual({ a: 1, b: 2 }, { b: 2, a: 1 }), deepEqual({ a: undefined }, {}), deepEqual(0, -0));
const c = deepClone(a);
c.gfx.res.push(0); c.gfx.fx.bloom = false;
console.log(JSON.stringify(a.gfx), JSON.stringify(c.gfx));
