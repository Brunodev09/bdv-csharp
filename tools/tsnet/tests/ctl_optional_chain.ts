// optional chaining on nested objects/arrays/calls: a?.b?.c, f?.(), arr?.[i], short-circuit of whole chain
interface Inv { items?: { name: string; qty?: number }[]; owner?: { name: string; greet?: () => string } | null }
const invs: (Inv | undefined | null)[] = [
  { items: [{ name: 'apple', qty: 3 }, { name: 'pear' }], owner: { name: 'ann', greet: () => 'hi from ann' } },
  { items: [], owner: null },
  { owner: { name: 'bob' } },
  undefined,
  null,
];
for (const inv of invs) {
  console.log(inv?.items?.length, inv?.items?.[0]?.name, inv?.items?.[1]?.qty ?? 'noqty', inv?.owner?.name, inv?.owner?.greet?.(), inv?.items?.map(i => i.name).join('|'));
}
let evals = 0;
const side = () => { evals++; return 0; };
const nothing: { arr: number[] } | undefined = undefined as { arr: number[] } | undefined;
const r = nothing?.arr[side()];
console.log(r, evals);
const something: { arr: number[] } | undefined = { arr: [7, 8] };
console.log(something?.arr[side() + 1], evals);
const fnMaybe: ((x: number) => number) | undefined = Math.random === undefined ? undefined : (x: number) => x * 2;
console.log(fnMaybe?.(21));
const obj: { method?(): string; val?: number } = { method() { return 'called'; } };
console.log(obj.method?.(), obj.val?.toFixed(2), (obj as { other?: () => string }).other?.());
const deep = { a: { b: { c: { d: [{ e: 'found' }] } } } };
console.log(deep?.a?.b?.c?.d?.[0]?.e, deep.a.b.c.d[5]?.e, (deep as { x?: { y: string } }).x?.y.length);
const map = new Map<string, { hp: number }>([['p', { hp: 3 }]]);
console.log(map.get('p')?.hp, map.get('q')?.hp, map.get('q')?.hp ?? 0);
const arrs: (number[] | undefined)[] = [[1, 2], undefined];
console.log(arrs.map(a => a?.at(-1) ?? 'none').join(), arrs[1]?.length, arrs[0]?.includes(2));
const s: string | undefined = 'text';
console.log(s?.toUpperCase(), s?.length, (undefined as string | undefined)?.length);
