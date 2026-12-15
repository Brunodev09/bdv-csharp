// field initializers depending on other fields, parameter properties, initialization order
const log: string[] = [];
const note = (s: string, v: number) => { log.push(s); return v; };
class A {
  a = note('A.a', 1);
  b = this.a + note('A.b', 1);
  constructor(public p: number = note('A.p', 5)) { log.push('A.ctor p=' + p + ' b=' + this.b); }
}
class B extends A {
  c = note('B.c', this.b * 10);
  d: number;
  constructor() { log.push('B.pre'); super(note('B.super-arg', 7)); this.d = this.c + this.p; log.push('B.ctor'); }
}
const b = new B();
console.log(log.join(' > '));
console.log(b.a, b.b, b.c, b.d, b.p, JSON.stringify(b), Object.keys(b).join());
class Point {
  constructor(public readonly x: number, public y: number, private z = x + y, protected w?: number) {}
  sum() { return this.x + this.y + this.z + (this.w ?? 0); }
}
const p = new Point(1, 2);
p.y = 10;
console.log(p.sum(), JSON.stringify(p), Object.keys(p).join());
class Uninit { u?: number; v: number | undefined; w!: string; arr: number[] = []; obj = { n: 0 }; }
const u1 = new Uninit(), u2 = new Uninit();
u1.arr.push(1); u1.obj.n++;
console.log(JSON.stringify(u1), JSON.stringify(u2), 'u' in u1, 'v' in u1, 'w' in u1, Object.keys(u1).join());
class Counter { static next = 1; id = Counter.next++; created = `item-${this.id}`; }
console.log(new Counter().created, new Counter().created, new Counter().id, Counter.next);
