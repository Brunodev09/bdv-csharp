// inheritance chains, super calls in methods and constructors, overriding, polymorphism
abstract class Shape {
  static created = 0;
  constructor(public name: string) { Shape.created++; }
  abstract area(): number;
  perimeter(): number { return 0; }
  describe() { return `${this.name} area=${this.area().toFixed(2)} per=${this.perimeter().toFixed(2)}`; }
}
class Rect extends Shape {
  constructor(public w: number, public h: number, name = 'rect') { super(name); }
  area() { return this.w * this.h; }
  perimeter() { return 2 * (this.w + this.h); }
}
class Square extends Rect {
  constructor(s: number) { super(s, s, 'square'); }
  describe() { return '[' + super.describe() + ']'; }
}
class Circle extends Shape {
  constructor(public r: number) { super('circle'); }
  area() { return Math.PI * this.r ** 2; }
  perimeter() { return 2 * Math.PI * this.r; }
}
const shapes: Shape[] = [new Rect(2, 3), new Square(4), new Circle(1), new Square(1.5)];
for (const s of shapes) console.log(s.describe());
console.log(Shape.created, shapes.reduce((t, s) => t + s.area(), 0).toFixed(4));
console.log(shapes.map(s => [s instanceof Shape, s instanceof Rect, s instanceof Square, s instanceof Circle].map(Number).join('')).join(' '));
class A { m() { return 'A'; } call() { return this.m(); } }
class B extends A { m() { return 'B>' + super.m(); } }
class C extends B { m() { return 'C>' + super.m(); } }
console.log(new A().call(), new B().call(), new C().call());
class Animal { sound() { return '...'; } speak() { return `${this.constructor.name} says ${this.sound()}`; } }
class Dog extends Animal { sound() { return 'woof'; } }
class Puppy extends Dog { sound() { return super.sound() + '!'; } }
for (const a of [new Animal(), new Dog(), new Puppy()]) console.log(a.speak());
