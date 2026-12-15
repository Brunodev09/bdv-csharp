// static initialization order: static fields / blocks interleaved in source order, referencing earlier statics, statics
// inherited by subclasses, a class's own static fields as its keys (Object.keys / hasOwn on the class value)
const log: string[] = [];
class A {
  static a = (log.push('A.a'), 1);
  static { log.push('A.block1 a=' + A.a); }
  static b = (log.push('A.b'), A.a + 1);
  static { log.push('A.block2 b=' + this.b); }
  static make() { return new A(); }
  inst = (log.push('A.inst'), A.b * 10);
}
log.push('between');
class B extends A {
  static c = (log.push('B.c'), B.b + 100);
  static { log.push('B.block c=' + B.c + ' a=' + this.a); }
}
log.push('before new');
const b = new B();
console.log(log.join(' | '));
console.log(B.a, B.b, B.c, b.inst, Object.keys(B).join(), Object.keys(A).join());
A.a = 50;
console.log(A.a, B.a, Object.hasOwn(B, 'a'), Object.hasOwn(A, 'a'), Object.keys(A).length);
class Counter { static n = 0; static inc() { return ++Counter.n; } }
class Sub extends Counter {}
Counter.inc(); Sub.inc(); Sub.inc();
console.log(Counter.n, Sub.n, Object.hasOwn(Sub, 'n'), Object.hasOwn(Counter, 'n'));
