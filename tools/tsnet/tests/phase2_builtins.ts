// tsnet phase 2 (web games): typed array members, Object.assign with spread sources, multi-line template holes,
// typeof on iterator methods, bind with partial application
const f = new Float32Array([1, 2, 3, 4, 5]);
console.log(f.byteLength, f.byteOffset, Float32Array.BYTES_PER_ELEMENT);
f.copyWithin(0, 3);
console.log(Array.from(f).join());
const u = new Uint8Array(8);
u.set([1, 2, 3], 2);
u.copyWithin(5, 2, 4);
console.log(u.join(), u.byteLength);
const parts = [{ a: 1 }, { b: 2 }, { a: 3 }];
const merged = Object.assign({}, ...parts) as Record<string, number>;
console.log(JSON.stringify(merged));
const target: { a?: number; c?: number } = { c: 9 };
Object.assign(target, ...[{ a: 5 }]);
console.log(target.a, target.c);
const rows = [1, 2];
const s = `start ${rows.map(r => {
  const k = r * 2;
  return `r${k}`;
}).join('|')} end`;
console.log(s);
function* gen() { yield 1; yield 2; }
const it = gen();
console.log(typeof it.next, [...it].join());
function add3(a: number, b: number, c: number) { return a + b * 10 + c * 100; }
const add1 = add3.bind(null, 1);
const add12 = add1.bind(null, 2);
console.log(add1(2, 3), add12(4));
// URI coding (JS keeps !*'() unescaped; encodeURI keeps the reserved set; decodeURI keeps escaped reserved chars)
console.log(encodeURIComponent("a b&c/é€😀!*'()~"), encodeURI('http://x.y/a b?q=1&r=é#h'));
console.log(decodeURIComponent('%E2%82%AC%20x%2F'), decodeURI('%2F%20a%E2%82%AC'));
try { decodeURIComponent('%E2%82'); } catch (e) { console.log((e as Error).name); }
// `??` chains over record lookups (typed `number`, missing at run time → undefined)
const T1: Record<string, number> = { oak: 3 }, T2: Record<string, number> = { fern: 2 }, T3: Record<string, number> = { shrub: 4 };
const variants = (k: string) => T1[k] ?? T2[k] ?? T3[k] ?? 1;
console.log(variants('oak'), variants('fern'), variants('shrub'), variants('none'));
const arrA: number[] = [5];
console.log(arrA[3] ?? arrA[0] ?? 9, arrA[3] ?? arrA[7] ?? 9);
// `{ ...defaults, ...(saved ?? {}) }`: spreading {} copies nothing
interface Cfg { a: number; b: boolean; c: string }
const DEF: Cfg = { a: 20, b: true, c: 'x' };
const metaOf = (s: string): Record<number, Cfg> => JSON.parse(s);
const c1 = { ...DEF, ...(metaOf('{}')[-1] ?? {}) } as Cfg;
const c2 = { ...DEF, ...(metaOf('{"-1":{"a":5,"b":false,"c":"y"}}')[-1] ?? {}) } as Cfg;
console.log(JSON.stringify(c1), JSON.stringify(c2));
