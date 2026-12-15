// graceful gaps (docs/TSNET.md §12): a built-in method no runtime has (declared by the program) compiles to a dynamic
// call — TypeError with V8's message only when the call runs; feature detection and optional calls read undefined
declare global {
  interface String { shout(): string }
  interface Number { double(): number }
  interface Array<T> { second(): T }
  interface Map<K, V> { firstKey(): K }
}
const s = 'abc', n = 21, xs = [1, 2, 3], m = new Map([['a', 1]]);
const tryIt = (label: string, f: () => unknown) => {
  try { console.log(label, f()); } catch (e) { console.log(label, e instanceof TypeError, (e as Error).message); }
};
tryIt('string', () => s.shout());
tryIt('number', () => n.double());
tryIt('array', () => xs.second());
tryIt('map', () => m.firstKey());
console.log('detect', typeof s.shout, typeof xs.second, typeof m.firstKey);
console.log('optional', s.shout?.(), xs.second?.());
// a function the program adds at run time is found and called with its receiver as `this`
(xs as any).second = function (this: number[]) { return this[1]; };
tryIt('array after', () => xs.second());
let calls = 0;
for (let i = 0; i < 3; i++) tryIt('loop', () => { calls++; return m.firstKey(); });
console.log('calls', calls);
export {};
