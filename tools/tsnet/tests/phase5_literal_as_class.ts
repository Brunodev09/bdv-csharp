// Object literals used where a class type is expected (structural typing): plain objects, not instances
// structural typing: class instances vs object literals with the same shape, interface merging of shapes
class Point { constructor(public x: number, public y: number) {} }
const literal: Point = { x: 1, y: 2 };
const inst: Point = new Point(1, 2);
console.log(literal instanceof Point, inst instanceof Point, JSON.stringify(literal) === JSON.stringify(inst));
function len(p: Point) { return Math.hypot(p.x, p.y); }
console.log(len(literal), len(inst), len({ x: 3, y: 4 }));
interface HasId { id: number }
class User implements HasId { constructor(public id: number, public name: string) {} }
const ids: HasId[] = [new User(1, 'a'), { id: 2 }, new User(3, 'c')];
console.log(ids.map(i => i.id).join(), ids.filter(i => i instanceof User).length, ids.map(i => ('name' in i ? (i as User).name : '?')).join());
console.log(literal);
console.log(inst);
const copy = { ...inst };
console.log(copy, copy instanceof Point);
// classes with methods and optional fields: the literal's own functions run, reading and writing the same object
class Vec {
  x = 0; y = 0;
  label?: string;
  len(): number { return Math.hypot(this.x, this.y); }
  grow(k: number): void { this.x *= k; this.y *= k; }
}
const v: Vec = { x: 3, y: 4, len() { return this.x * 10 + this.y; }, grow(k: number) { this.x += k; } };
console.log(v.len(), v.x, v instanceof Vec, v.label, 'label' in v);
v.x = 6;
console.log(v.x, v.len(), JSON.stringify(v));
v.grow(2);
console.log(v.x, v.len());
function mk(): Vec { return { x: 1, y: 1, len: () => 42, grow: () => {} }; }
console.log(mk().len(), mk() instanceof Vec, new Vec().len());
const vs: Vec[] = [new Vec(), { x: 1, y: 2, len() { return this.x + this.y; }, grow() {} }];
console.log(vs.map(q => q.len()).join(), vs.map(q => q instanceof Vec).join());
let maybe: Vec | null = null;
maybe = { x: 5, y: 5, len: () => 0, grow: () => {}, label: 'm' };
console.log(maybe.label, maybe.constructor === Object, maybe.constructor.name, new Vec().constructor.name);
console.log(Object.keys(v).join(), Object.keys(new Vec()).join());
