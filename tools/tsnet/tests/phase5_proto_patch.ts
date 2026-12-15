// tsnet phase 5 (Fold of the Lamb's CardBatch / Enemy): methods reached through the prototype — `C.prototype.m =
// function (this: C, …) { … orig.call(this, …) … }` patches every instance (subclasses that override m keep theirs),
// `C.prototype.m.call(x, …)` runs C's own implementation on x (like super.m from outside the class).
class Greeter {
  name = 'g';
  hello(x: number) { return this.name + ':' + x; }
  twice(x: number) { return this.hello(x) + '|' + this.hello(x + 1); }
}
class Loud extends Greeter { hello(x: number) { return 'LOUD ' + super.hello(x); } }
class Quiet extends Greeter { name = 'q'; }
const g = new Greeter(), l = new Loud(), q = new Quiet();
console.log(g.twice(1), l.twice(1), q.twice(1));
const orig = Greeter.prototype.hello;
Greeter.prototype.hello = function (this: Greeter, x: number) { return '<' + orig.call(this, x * 10) + '>'; };
console.log(g.hello(2), l.hello(2), q.hello(2), g.twice(3));
console.log(Greeter.prototype.hello.call(l, 5), Loud.prototype.hello.call(new Loud(), 6));
class Enemy {
  hp = 3;
  onHit(n: number) { this.hp -= n; return this.hp; }
}
class Shield extends Enemy {
  onHit(n: number) { if (n < 2) return this.hp; return Enemy.prototype.onHit.call(this, n); }
}
const s = new Shield();
console.log(s.onHit(1), s.onHit(2), new Enemy().onHit(1));
