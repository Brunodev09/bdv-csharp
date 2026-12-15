// `this` in a static method seen as a constructor value (new this(), this.name) needs classes as values
class Base { static kind = 'base'; static describe() { return `${this.name}:${this.kind}`; } }
class Child extends Base { static kind = 'child'; }
console.log(Base.describe(), Child.describe());
// statics written through subclasses become the subclass's own (the base keeps its value); static this in inherited
// static methods; new this()
class Counter { static n = 0; static inc() { return ++this.n; } static make() { return new this(); } kind() { return 'counter'; } }
class Sub extends Counter { kind() { return 'sub'; } }
Counter.inc(); Sub.inc(); Sub.inc();
console.log(Counter.n, Sub.n, Object.hasOwn(Sub, 'n'), Object.hasOwn(Counter, 'n'), Sub.make().kind(), Counter.make().kind());
class A { static a = 1; }
class B extends A {}
class C extends B {}
B.a = 50;
console.log(A.a, B.a, C.a, Object.hasOwn(B, 'a'), Object.keys(B).join());
A.a = 2;
console.log(A.a, B.a, C.a);
