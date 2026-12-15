// polymorphic calls through base references in hot loops, visitor pattern, double dispatch
interface Visitor<R> { num(n: Num): R; add(a: Add): R; mul(m: Mul): R; neg(n: Neg): R }
abstract class Expr { abstract accept<R>(v: Visitor<R>): R; }
class Num extends Expr { constructor(public v: number) { super(); } accept<R>(v: Visitor<R>) { return v.num(this); } }
class Add extends Expr { constructor(public l: Expr, public r: Expr) { super(); } accept<R>(v: Visitor<R>) { return v.add(this); } }
class Mul extends Expr { constructor(public l: Expr, public r: Expr) { super(); } accept<R>(v: Visitor<R>) { return v.mul(this); } }
class Neg extends Expr { constructor(public e: Expr) { super(); } accept<R>(v: Visitor<R>) { return v.neg(this); } }
const evalV: Visitor<number> = { num: n => n.v, add: a => a.l.accept(evalV) + a.r.accept(evalV), mul: m => m.l.accept(evalV) * m.r.accept(evalV), neg: n => -n.e.accept(evalV) };
const printV: Visitor<string> = { num: n => String(n.v), add: a => `(${a.l.accept(printV)} + ${a.r.accept(printV)})`, mul: m => `${m.l.accept(printV)} * ${m.r.accept(printV)}`, neg: n => `-${n.e.accept(printV)}` };
const countV: Visitor<number> = { num: () => 1, add: a => 1 + a.l.accept(countV) + a.r.accept(countV), mul: m => 1 + m.l.accept(countV) + m.r.accept(countV), neg: n => 1 + n.e.accept(countV) };
const e = new Add(new Mul(new Num(3), new Neg(new Num(4))), new Add(new Num(0.5), new Mul(new Num(2), new Num(2.25))));
console.log(e.accept(printV), '=', e.accept(evalV), 'nodes', e.accept(countV));
let tree: Expr = new Num(1);
for (let i = 2; i <= 200; i++) tree = i % 3 ? new Add(tree, new Num(i)) : new Mul(tree, new Num(1 / i));
console.log(tree.accept(evalV), tree.accept(countV));
abstract class Unit { abstract hitBy(o: Unit): string; abstract vsKnight(): string; abstract vsArcher(): string; }
class Knight extends Unit { hitBy(o: Unit) { return o.vsKnight(); } vsKnight() { return 'clash'; } vsArcher() { return 'knight charges archer'; } }
class Archer extends Unit { hitBy(o: Unit) { return o.vsArcher(); } vsKnight() { return 'archer kites knight'; } vsArcher() { return 'volley'; } }
const us: Unit[] = [new Knight(), new Archer()];
console.log(us.flatMap(a => us.map(b => b.hitBy(a))).join(' | '));
