// tsnet phase 8 (Darker Below's adventurer: `this.mats.get(p.mat, tints[p.mat])` with tints: Record<string, number> = {},
// into `get(key, tintColor?: number | THREE.Color)` which tints `if (tintColor !== undefined)`): a missing number / boolean
// key of a record (or an index past an array's end) passed where undefined can arrive stays undefined — not NaN / false
// (the shirt was multiplied by Color(NaN) → black).
class Color3 { r = 1; constructor(hex?: number) { if (hex !== undefined) this.r = ((hex >> 16) & 255) / 255; } }
const tints: Record<string, number> = { skin: 0x804020 };
function get(key: string, tint?: number | Color3): string {
  return tint === undefined ? `${key}: no tint` : `${key}: tint ${typeof tint === 'number' ? tint.toString(16) : 'color ' + tint.r}`;
}
for (const k of ['skin', 'fabric']) console.log(get(k, tints[k]));
console.log(get('c', new Color3(0xff0000)));
function show(v: unknown): string { return v === undefined ? 'undefined' : String(v); }
const flags: Record<string, boolean> = { a: true, b: false };
console.log(show(tints['nope']), show(flags['nope']), show(flags['a']), show(flags['b']));
const arr = [1, 2];
const bools = [true];
console.log(show(arr[5]), show(arr[1]), show(bools[3]), show(bools[0]));
function opt(n?: number): string { return n === undefined ? 'u' : String(n); }
function optB(b?: boolean): string { return b === undefined ? 'u' : String(b); }
console.log(opt(tints['x']), opt(tints['skin']), optB(flags['zz']), optB(flags['b']));
const anyv: any = tints['missing'];
console.log(anyv === undefined, typeof anyv);
