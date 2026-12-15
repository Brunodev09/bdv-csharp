// getters/setters on classes (incl. validation, lazy caching, inherited accessors)
class Temp {
  private _c = 0;
  get c() { return this._c; }
  set c(v: number) { this._c = Math.max(-273.15, v); }
  get f() { return this._c * 9 / 5 + 32; }
  set f(v: number) { this.c = (v - 32) * 5 / 9; }
}
const t = new Temp();
t.c = 100; console.log(t.c, t.f);
t.f = -1000; console.log(t.c, t.f.toFixed(2));
t.c += 50; console.log(t.c);
class Lazy {
  calls = 0;
  private _v?: number;
  get value() { if (this._v === undefined) { this.calls++; this._v = 42; } return this._v; }
}
const l = new Lazy();
console.log(l.value, l.value, l.calls);
class Base {
  protected _hp = 10;
  get hp() { return this._hp; }
  set hp(v: number) { this._hp = Math.min(100, v); }
  get label() { return 'base:' + this.hp; }
}
class Derived extends Base {
  get label() { return 'derived:' + super.label; }
  heal(n: number) { this.hp += n; return this; }
}
const d = new Derived();
console.log(d.hp, d.label, d.heal(500).hp, d.label);
class Vec { constructor(public x: number, public y: number) {} get length() { return Math.hypot(this.x, this.y); } set length(n: number) { const k = n / this.length; this.x *= k; this.y *= k; } }
const v = new Vec(3, 4);
v.length = 10;
console.log(v.x, v.y, v.length, JSON.stringify(v), Object.keys(v).join());
class Counter { static #count = 0; static get count() { return Counter.#count; } static inc() { Counter.#count++; } }
Counter.inc(); Counter.inc();
console.log(Counter.count);
