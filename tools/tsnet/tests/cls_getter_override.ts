// overriding getters/setters and methods in subclasses, calling super getters, abstract getters, shadowed fields
class Base {
  protected _v = 1;
  get v() { return this._v; }
  set v(x: number) { this._v = x; }
  get desc() { return `Base(${this.v})`; }
  calc() { return this.v * 2; }
}
class Doubler extends Base {
  get v() { return super.v * 2; }
  set v(x: number) { super.v = x + 1; }
  get desc() { return `Doubler<${super.desc}>`; }
}
class Tripler extends Doubler { calc() { return super.calc() * 3; } }
const items: Base[] = [new Base(), new Doubler(), new Tripler()];
for (const it of items) { it.v = 10; console.log(it.constructor.name, it.v, it.desc, it.calc()); }
class Animal { name = 'animal'; sound = 'generic'; speak() { return `${this.name}:${this.sound}`; } }
class Cat extends Animal { name = 'cat'; sound = 'meow'; }
class Kitten extends Cat { sound = 'mew'; speak() { return super.speak().toUpperCase(); } }
console.log(new Animal().speak(), new Cat().speak(), new Kitten().speak(), JSON.stringify(new Kitten()));
abstract class Shape { abstract get area(): number; get label() { return `${this.constructor.name}:${this.area.toFixed(2)}`; } }
class Sq extends Shape { constructor(private s: number) { super(); } get area() { return this.s ** 2; } }
class Ci extends Shape { constructor(private r: number) { super(); } get area() { return Math.PI * this.r ** 2; } }
console.log([new Sq(3), new Ci(1), new Sq(0.5)].map(s => s.label).join(' '));
