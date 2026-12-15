abstract class Shape {
  static count = 0;
  readonly id: number;
  constructor(public name: string) { Shape.count++; this.id = Shape.count; }
  abstract area(): number;
  describe(): string { return `${this.name}#${this.id} area=${this.area().toFixed(2)}`; }
  get kind() { return 'shape'; }
}
class Circle extends Shape {
  constructor(public r: number) { super('circle'); }
  area() { return Math.PI * this.r * this.r; }
  get kind() { return 'round ' + super.kind; }
}
class Rect extends Shape {
  w: number; h: number;
  constructor(w: number, h: number) { super('rect'); this.w = w; this.h = h; }
  area() { return this.w * this.h; }
  describe() { return 'R:' + super.describe(); }
}
class Square extends Rect {
  constructor(s: number) { super(s, s); this.name = 'square'; }
}
const shapes: Shape[] = [new Circle(1), new Rect(2, 3), new Square(2)];
for (const s of shapes) console.log(s.describe(), s.kind, s instanceof Rect, s instanceof Circle, s instanceof Shape);
console.log(Shape.count);
class Counter {
  private n = 0;
  static readonly STEP = 2;
  inc() { this.n += Counter.STEP; return this; }
  get value() { return this.n; }
  set value(v: number) { this.n = v * 10; }
}
const c = new Counter();
c.inc().inc();
console.log(c.value);
c.value = 3;
console.log(c.value);
class Point { constructor(public x = 0, public y = 0) { } plus(o: Point) { return new Point(this.x + o.x, this.y + o.y); } toString() { return `(${this.x}, ${this.y})`; } }
const p = new Point(1, 2).plus(new Point(10));
console.log(`${p}`, String(p), p.x, p.y);
console.log(new Point(3, 4));
class Node2<T> { constructor(public value: T, public next: Node2<T> | null = null) { } }
let list: Node2<string> | null = new Node2('a', new Node2('b', new Node2('c')));
const vals: string[] = [];
while (list) { vals.push(list.value); list = list.next; }
console.log(vals.join('>'));
class Base { greet() { return 'base'; } hello() { return 'hello ' + this.greet(); } }
class Derived extends Base { greet() { return 'derived'; } }
console.log(new Derived().hello(), new Base().hello());
class WithArrow { k = 5; get = () => this.k * 2; }
const wa = new WithArrow();
const g = wa.get;
console.log(g());
class Init { a = 1; b = this.a + 1; c: number; constructor() { this.c = this.b * 10; } }
console.log(new Init());
