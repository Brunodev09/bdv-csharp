// iterating Map/Set/string/array iterators, entries(), spreading iterators, iterator objects reuse
const arr = ['a', 'b', 'c'];
const it = arr.values();
console.log(JSON.stringify(it.next()), JSON.stringify([...it]), JSON.stringify([...it]));
const m = new Map([['x', 1], ['y', 2]]);
for (const e of m) console.log('map entry', JSON.stringify(e));
for (const [k, v] of m.entries()) console.log('kv', k, v);
const s = new Set(['p', 'q']);
for (const v of s) console.log('set', v);
for (const [a, b] of s.entries()) console.log('set entry', a, b);
let str = '';
for (const ch of 'añ😀z') str += `[${ch}]`;
console.log(str);
const keysIt = m.keys();
console.log(keysIt.next().value, [...keysIt].join(), [...keysIt].length);
for (const [i, ch] of [...'hey'].entries()) console.log(i, ch);
const vals = Array.from(m.values(), v => v * 10);
console.log(vals.join(), Math.max(...m.values()), [...m.keys(), ...s].join());
class Range { constructor(private a: number, private b: number) {} *[Symbol.iterator]() { for (let i = this.a; i < this.b; i++) yield i; } }
const r = new Range(3, 7);
console.log([...r].join(), [...r].length, Array.from(r, x => x * x).join(), Math.min(...r));
for (const x of r) if (x % 2) console.log('odd', x);
