// object literals with [Symbol.iterator]: a method returning a hand-written iterator, a generator method, used by
// spread, for…of, Array.from and destructuring; `this` inside them is the literal
const custom = { from: 1, to: 4, [Symbol.iterator]() { let c = this.from; const t = this.to; return { next: () => (c <= t ? { value: c++, done: false } : { value: undefined, done: true as const }) }; } };
console.log([...custom].join(), Array.from(custom).length, JSON.stringify(custom), Object.keys(custom).join());
const bag = { items: ['x', 'y', 'z'], *[Symbol.iterator]() { for (const it of this.items) yield it.toUpperCase(); } };
for (const v of bag) console.log('bag', v);
bag.items.push('w');
const [p, q] = bag;
console.log(p, q, [...bag].join(''));
interface Deck extends Iterable<number> { size: number }
function makeDeck(n: number): Deck { return { size: n, *[Symbol.iterator]() { for (let i = n; i > 0; i--) yield i; } }; }
const d = makeDeck(3);
console.log(d.size, [...d].join(), Math.max(...makeDeck(5)));
