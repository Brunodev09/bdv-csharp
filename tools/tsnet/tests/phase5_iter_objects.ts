// iterator objects written by hand: `{ next: () => ({ value, done }) }` returned from [Symbol.iterator]() of a class or
// typed as Iterator<T>; `return()` called when a for…of leaves early; results built by hand
class Range {
  constructor(private lo: number, private hi: number) {}
  [Symbol.iterator](): Iterator<number> {
    let c = this.lo; const hi = this.hi;
    return { next: () => (c <= hi ? { value: c++, done: false } : { value: undefined, done: true }) };
  }
}
console.log([...new Range(1, 4)].join(), Array.from(new Range(2, 3)).join());
for (const x of new Range(5, 6)) console.log('x', x);
const log: string[] = [];
function closable(n: number): Iterator<string> {
  let i = 0;
  return {
    next() { return i < n ? { value: 'v' + i++, done: false } : { value: undefined, done: true }; },
    return() { log.push('closed at ' + i); return { value: undefined, done: true }; },
  };
}
const it = closable(3);
console.log(JSON.stringify(it.next()), JSON.stringify(it.next()), JSON.stringify(it.next()), JSON.stringify(it.next()));
class Bag { items = ['a', 'b', 'c', 'd']; [Symbol.iterator]() { return closable(this.items.length); } }
for (const v of new Bag()) { if (v === 'v1') break; }
console.log(log.join(), [...new Bag()].join());
const [first, second] = new Bag();
console.log(first, second, log.join());
