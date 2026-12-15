// new.target: the class being constructed (a subclass through super()), undefined outside constructors
abstract class Shape {
  readonly kind: string;
  constructor() {
    if (new.target === Shape) throw new TypeError('abstract');
    this.kind = new.target.name;
  }
}
class Circle extends Shape {}
class Square extends Shape { constructor() { super(); console.log('square sees', new.target === Square); } }
console.log(new Circle().kind, new Square().kind);
class Plain { made: unknown; constructor() { const f = () => new.target; this.made = f(); } }
console.log((new Plain().made as Function).name);
function notCtor() { return new.target === undefined; }
console.log(notCtor());
console.log(typeof import.meta);
