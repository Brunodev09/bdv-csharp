// fluent builders returning this, method chaining across subclasses, immutable updates via with-methods
class QueryBuilder {
  protected parts: string[] = [];
  select(...cols: string[]) { this.parts.push('SELECT ' + (cols.length ? cols.join(', ') : '*')); return this; }
  from(t: string) { this.parts.push('FROM ' + t); return this; }
  where(c: string) { this.parts.push((this.parts.some(p => p.startsWith('WHERE')) ? 'AND ' : 'WHERE ') + c); return this; }
  build() { return this.parts.join(' '); }
}
class PagedQuery extends QueryBuilder {
  page(n: number, size = 10) { this.parts.push(`LIMIT ${size} OFFSET ${n * size}`); return this; }
}
console.log(new QueryBuilder().select().from('t').build());
console.log(new PagedQuery().select('a', 'b').from('users').where('a > 1').where('b < 2').page(3).build());
class Vec2 {
  constructor(readonly x = 0, readonly y = 0) {}
  add(o: Vec2) { return new Vec2(this.x + o.x, this.y + o.y); }
  scale(k: number) { return new Vec2(this.x * k, this.y * k); }
  withX(x: number) { return new Vec2(x, this.y); }
  eq(o: Vec2) { return this.x === o.x && this.y === o.y; }
  toString() { return `(${this.x}, ${this.y})`; }
  static readonly ZERO = new Vec2();
  static readonly ONE = new Vec2(1, 1);
}
const v = Vec2.ONE.scale(3).add(new Vec2(0.5, -1)).withX(10);
console.log(`${v}`, `${Vec2.ZERO}`, v.eq(new Vec2(10, 2)), Vec2.ONE.eq(Vec2.ONE.scale(1)), Vec2.ONE === Vec2.ONE.scale(1));
let acc = Vec2.ZERO;
for (let i = 0; i < 10; i++) acc = acc.add(new Vec2(0.1, 0.2));
console.log(`${acc}`);
