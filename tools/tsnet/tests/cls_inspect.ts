// console.log of class instances: `ClassName { a: 1 }` etc.
class Empty {}
class P { x = 1; y = 'two'; }
class Q { constructor(public a: number, private b: string, protected c = [1, 2]) {} }
class WithMethod { v = 3; m() { return this.v; } get g() { return 1; } }
class Nested { child = new P(); list = [new P()]; map = new Map([['k', new Empty()]]); }
class Sub extends P { z = true; }
class Priv { #secret = 1; pub = 2; reveal() { return this.#secret; } }
console.log(new Empty());
console.log(new P());
console.log(new Q(5, 'bee'));
console.log(new WithMethod());
console.log(new Nested());
console.log(new Sub());
console.log(new Priv());
console.log([new P(), new Empty()]);
console.log({ inst: new P() });
console.log('mixed', new P(), 42);
class Undef { a?: number; b = null; c = undefined; }
console.log(new Undef());
class Long { alpha = 'aaaaaaaaaaaaaaa'; beta = 'bbbbbbbbbbbbbbb'; gamma = 'ccccccccccccccc'; delta = 'ddddddddddddddd'; }
console.log(new Long());
