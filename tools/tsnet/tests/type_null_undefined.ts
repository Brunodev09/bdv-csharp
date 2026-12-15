// null vs undefined: === null, == null, ?? on both, optional params/props, default params, JSON
const vals: (number | null | undefined | string | boolean)[] = [null, undefined, 0, '', false, NaN, 'x'];
for (const v of vals) console.log(String(v), v === null, v === undefined, v == null, v == undefined, v ?? 'D', v || 'F', !v, typeof v);
function f(a?: number, b: number | null = 5, c = 7) { return `${a} ${b} ${c}`; }
console.log(f(), f(undefined, undefined, undefined), f(1, 2), f(0, 0, 0));   // (an explicit null for a defaulted number parameter acts like undefined: documented deviation)
const o: { x?: number | null } = {};
console.log(o.x, o.x === undefined, 'x' in o, JSON.stringify(o));
// (a number-typed member set to null is indistinguishable from a missing one: documented deviation)
o.x = undefined;
console.log(o.x, JSON.stringify(o), JSON.stringify([undefined, null]), JSON.stringify({ a: undefined, b: null }));
console.log(null == undefined as unknown, (null as unknown) === undefined, null == (0 as unknown), undefined == (0 as unknown), (null as unknown as number) >= 0, (undefined as unknown as number) >= 0);
console.log(Number(null), Number(undefined), String(null) + String(undefined), [null, undefined].join('-'), `${null}/${undefined}`);
const arr: (number | undefined)[] = [1, undefined, 3];
console.log(arr.map(x => x ?? 0).join(), arr.filter(x => x !== undefined).length, arr.indexOf(undefined), arr.includes(undefined));
let lazy: string | undefined;
lazy ??= 'init';
lazy ??= 'again';
console.log(lazy);
const map = new Map<string, number | null>([['a', null]]);
console.log(map.get('a'), map.get('b'), map.get('a') ?? 'nullish-a', map.get('b') ?? 'nullish-b', map.has('a'));
