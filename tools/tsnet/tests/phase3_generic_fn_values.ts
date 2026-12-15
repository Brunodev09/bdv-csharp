// tsnet phase 3: generic function VALUES — arrows / function expressions / literal methods with their own type parameters
// (C# lambdas cannot be generic: T is erased to its constraint) stored in object literals and passed as arguments
interface Loop { t0: number; name: string; tick?(dt: number): void }
class Spin implements Loop { t0 = 0; name = 'spin'; turns = 3; tick(dt: number) { this.turns += dt; } }
interface Sys {
  time: number;
  addLoop<T extends Loop>(l: T): T;
  wrap<U>(x: U): U[];
  pick<K extends string>(k: K, alts: Record<K, number>): number;
}
const loops: Loop[] = [];
const sys: Sys = {
  time: 5,
  addLoop: <T extends Loop>(l: T): T => { l.t0 = sys.time; loops.push(l); return l; },
  wrap<U>(x: U): U[] { return [x, x]; },
  pick: function <K extends string>(k: K, alts: Record<K, number>) { return alts[k] * 2; },
};
const s = sys.addLoop(new Spin());
s.tick(2);
console.log(s.turns, s.t0, loops.length, loops[0] === s, sys.wrap('a').join('+'), sys.wrap(2).length, sys.pick<'a' | 'b'>('b', { a: 1, b: 4 }));
const lit = sys.addLoop({ t0: 1, name: 'lit' });
console.log(lit.name, lit.t0, loops.map(l => l.name).join(','));

function apply<A, R>(xs: A[], f: (x: A) => R): R[] { return xs.map(f); }
const firsts = apply([[1, 2], [3, 4]], <T,>(pair: T[]): T => pair[0]);
const lens = apply(['ab', 'cde'], function <S extends { length: number }>(x: S) { return x.length; });
console.log(firsts.join(','), lens.join(','));
let t = 0;
const tick = { every: <T extends Loop>(l: T, n: number) => { for (let i = 0; i < n; i++) l.tick?.(1); t += n; return l; } };
console.log((tick.every(new Spin(), 4) as Spin).turns, t);
