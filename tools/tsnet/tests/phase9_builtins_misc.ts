// tsnet phase 9 (MALLEUS): built-in odds and ends.
// * optional calls of built-in methods (`world.buildings?.values?.() ?? []`, `p?.catch?.(…)`): the method always exists on a
//   non-null receiver, so only the receiver short-circuits;
// * typed arrays: constructors with arguments known only at run time (any, unions, a constructor value `new C(n)` with
//   `C = Float32Array`), `.keys()` / `.values()` / `.entries()`, `.buffer` / `.byteLength` of a union of typed arrays;
// * generic interface methods implemented by functions (an rng's `pick` / `shuffle` called with arrays of any element
//   type, shuffling in place).
interface Rec { id: string; n: number }
const world: { buildings?: Map<string, Rec>; list?: Rec[] } = { buildings: new Map([['a', { id: 'a', n: 1 }], ['b', { id: 'b', n: 2 }]]) };
let total = 0;
for (const b of world.buildings?.values?.() ?? []) total += b.n;
console.log('total', total);
const none: { buildings?: Map<string, Rec> } = {};
for (const b of none.buildings?.values?.() ?? []) total += b.n * 100;
console.log('total after none', total);
console.log('keys', [...(world.buildings?.keys?.() ?? [])].join(','));
console.log('has', world.list?.includes?.({ id: 'x', n: 0 }) ?? 'no list');

const p = Promise.reject(new Error('boom')) as Promise<void> | undefined;
p?.catch?.((e: Error) => console.log('caught', e.message));
const q = (total > 1000 ? Promise.resolve(1) : undefined) as Promise<number> | undefined;
q?.catch?.(() => console.log('never'));

// typed arrays
const anyData: any = [1, 2, 3, 300];
const u8 = new Uint8Array(anyData);
console.log('u8', u8.join(','), u8.length);
const f32 = new Float32Array(new Uint16Array([5, 6, 7]) as any);
console.log('f32', f32.join(','));
const lenAny: any = 4;
console.log('zeros', new Int32Array(lenAny).join(','));
const pick = (useFloat: boolean, src: number[] | Uint16Array) => useFloat ? new Float32Array(src) : new Uint16Array(src);
console.log('union', pick(true, [1.5, 2.5]).join(','), pick(false, new Uint16Array([9, 8])).join(','));
const grow = <T extends Float32Array | Uint8Array>(a: T, C: new (n: number) => T, n: number): T => { const b = new C(n); b.set(a); return b; };
const g1 = grow(new Float32Array([1, 2]), Float32Array, 4), g2 = grow(new Uint8Array([7]), Uint8Array, 3);
console.log('grow', g1.join(','), g1.constructor === Float32Array, g2.join(','), typeof Float32Array);
const alive = new Uint8Array([1, 0, 1, 1, 0]);
console.log('keys', [...alive.keys()].filter(i => alive[i]).join(','), [...alive.values()].join(''), [...alive.entries()].map(e => e.join(':')).join(' '));
const attrs: (Float32Array | Int8Array | Uint8Array)[] = [new Float32Array(3), new Int8Array(5), new Uint8Array(new Float32Array(2).buffer)];
for (const a of attrs) console.log('attr', a.length, a.byteLength, a.buffer.byteLength, a.BYTES_PER_ELEMENT);
const transfer: ArrayBuffer[] = [];
for (const a of attrs) if (!transfer.includes(a.buffer as ArrayBuffer)) transfer.push(a.buffer as ArrayBuffer);
console.log('transfer', transfer.length);
