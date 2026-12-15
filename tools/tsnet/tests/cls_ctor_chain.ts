// 3-level constructor chains: field init order, super args computed, overridden method called from base ctor
const order: string[] = [];
class A {
  a = (order.push('A.field'), 'a');
  constructor(public tag: string) { order.push(`A.ctor(${tag})`); order.push('A sees ' + this.describe()); }
  describe() { return 'A:' + this.tag; }
}
class B extends A {
  b = (order.push('B.field'), 'b');
  constructor(tag: string, public n: number) { super(tag.toUpperCase() + n); order.push('B.ctor'); }
  describe() { return 'B:' + this.tag + ':' + this.b; }
}
class C extends B {
  c = (order.push('C.field'), this.n * 2);
  constructor() { order.push('C.before-super'); super('c', 7); order.push('C.ctor c=' + this.c); }
  describe() { return 'C:' + this.tag; }   // (reading this.c here, before C's fields exist, is a documented deviation: 0, not undefined)
}
const c = new C();
console.log(order.join('\n'));
console.log(JSON.stringify(c), c.describe(), c instanceof A);
class Base { static count = 0; id: number; constructor() { this.id = ++Base.count; } }
class Mid extends Base { label = 'mid' + this.id; }
class Leaf extends Mid { constructor(public extra = 'x') { super(); } }
const ls = [new Leaf(), new Mid(), new Leaf('y')];
console.log(ls.map(l => JSON.stringify(l)).join(' '));
class NoCtor extends Mid {}
console.log(JSON.stringify(new NoCtor()), Base.count);
