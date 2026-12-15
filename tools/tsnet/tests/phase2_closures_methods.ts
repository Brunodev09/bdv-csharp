// tsnet phase 2 (web games): closures over later declarations, methods reassigned on instances, `this:` functions,
// overrides with fewer parameters, `new (cond ? A : B)()`, mutually assignable shapes
// 1. a function declared before the const it reads (called once the const exists)
function readLater() { return later * 2; }
const later = 21;
console.log(readLater());
// a closure in a block capturing a let declared after it
{
  const get = () => counter + 1;
  let counter = 5;
  console.log(get());
  counter = 9;
  console.log(get());
}
// 2. a method reassigned on one instance (the original kept and called); other instances unchanged
class Greeter {
  name = 'ann';
  greet(p: string): string { return `${p} ${this.name}`; }
  twice(p: string) { return this.greet(p) + '/' + this.greet(p); }
}
const g = new Greeter();
const orig = g.greet;
function bracketed(this: Greeter, p: string) { return '[' + orig.call(this, p) + ']'; }
g.greet = bracketed;
console.log(g.twice('hi'));
console.log(new Greeter().twice('yo'));
// 3. a function with a `this` parameter: assigned as an object's method (bound to it), and called through call
class Box { v = 3; scale!: (this: Box, k: number) => number; }
function scaleImpl(this: Box, k: number) { return this.v * k; }
const box = new Box();
box.scale = scaleImpl;
const other = new Box();
other.v = 5;
console.log(box.scale(4), scaleImpl.call(other, 2));
// 4. an override with fewer parameters (called through the base signature)
class Base {
  area(w: number, h: number): number { return w * h; }
  describe(w: number, h: number) { return `area ${this.area(w, h)}`; }
}
class Square extends Base { override area(w: number): number { return w * w; } }
console.log(new Base().describe(2, 3), new Square().describe(4, 99));
// 5. new on a conditional class expression
class A1 { constructor(public n: number) {} kind() { return 'A' + this.n; } }
class B1 extends A1 { override kind() { return 'B' + this.n; } }
for (const flag of [true, false]) console.log(new (flag ? A1 : B1)(7).kind());
// 6. mutually assignable shapes share the object
interface P2 { x: number; y: number }
interface Q2 { x: number; y: number; z?: number }
const p: P2 = { x: 1, y: 2 };
const q: Q2 = p;
const back: P2 = q;
q.x = 10;
console.log(p.x, back.y, q.z === undefined, back === p);
