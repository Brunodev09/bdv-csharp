// class expressions: anonymous/named class expressions, classes returned from factories (closure state), class-valued variables
function makeClass(prefix: string) {
  let instances = 0;
  return class Tagged { id: number; constructor(public v: number) { this.id = ++instances; } label() { return `${prefix}-${this.id}:${this.v}`; } static count() { return instances; } };
}
const A = makeClass('a'), B = makeClass('b');
const xs = [new A(1), new A(2), new B(3), new A(4)];
console.log(xs.map(x => x.label()).join(' '), A.count(), B.count(), xs[0] instanceof A, xs[2] instanceof A);
const Anon = class { v = 5; };
const Named = class Inner { w = 6; };
console.log(new Anon().v, new Named().w, Named.name);
const Base = class { hello() { return 'base'; } };
class Derived extends Base { hello() { return 'derived>' + super.hello(); } }
console.log(new Derived().hello());
// classes declared inside functions: each call makes a new class (identity, statics), methods see that call's locals
function makeCounter(start: number) {
  let total = start;
  class Counter {
    static made = 0;
    readonly id: number;
    constructor(public step = 1) { this.id = ++Counter.made; }
    tick() { total += this.step; return total; }
    static total() { return total; }
  }
  return { Counter, peek: () => total };
}
const k1 = makeCounter(10), k2 = makeCounter(100);
const a = new k1.Counter(), b = new k1.Counter(5), c = new k2.Counter(2);
console.log(a.tick(), b.tick(), c.tick(), k1.Counter.total(), k2.Counter.total(), k1.peek(), k1.Counter.made, k2.Counter.made, a instanceof k1.Counter, c instanceof k1.Counter);
// nested class extending a module-level class, and a nested class extending another nested class
class Shape { constructor(public name: string) {} area() { return 0; } describe() { return `${this.name}:${this.area()}`; } }
function shapes(scale: number) {
  class Square extends Shape { constructor(public s: number) { super('square'); } area() { return this.s * this.s * scale; } }
  class Cube extends Square { area() { return super.area() * 6; } }
  return [new Square(2), new Cube(1)];
}
console.log(shapes(1).map(s => s.describe()).join(' '), shapes(10).map(s => s.describe()).join(' '));
// a class expression stored and constructed dynamically, its name, new this() in a static method
const reg: Record<string, new (v: number) => { v: number; show(): string }> = {};
function register(tag: string) { reg[tag] = class { constructor(public v: number) {} show() { return `${tag}=${this.v}`; } }; }
register('x'); register('y');
console.log(new reg.x(1).show(), new reg.y(2).show(), reg.x === reg.y, reg.x.name === '' || reg.x.name === 'reg');
function factory() { return class Thing { static create() { return new this(); } hello() { return 'thing'; } }; }
const T1 = factory();
console.log(T1.create().hello(), T1.name, new T1() instanceof T1, new T1().constructor === T1);
