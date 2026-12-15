// TS namespaces: members, nesting (A.B), merging, classes / enums inside, private members, a namespace as a value
namespace Geo {
  export const ORIGIN = { x: 0, y: 0 };
  const secret = 42;
  export let count = 0;
  export function dist(a: { x: number; y: number }, b = ORIGIN) { count++; return Math.hypot(a.x - b.x, a.y - b.y); }
  export function reveal() { return secret; }
  export class Pt { constructor(public x: number, public y: number) {} len() { return dist(this); } }
  export enum Dir { N, E, S, W }
  console.log('Geo evaluated', secret);
}
namespace Geo {
  export function twice() { return dist({ x: 3, y: 4 }) * 2; }
}
namespace Outer.Inner {
  export const deep = 'deep';
  export function hello(n: string) { return `hello ${n} from ${deep}`; }
}
console.log(Geo.dist({ x: 3, y: 4 }), Geo.count, Geo.reveal(), Geo.twice(), Geo.count);
const p = new Geo.Pt(6, 8);
console.log(p.len(), p instanceof Geo.Pt, Geo.Dir.S, Geo.Dir[3], Geo.ORIGIN);
console.log(Outer.Inner.hello('ann'), Outer.Inner.deep);
let d: Geo.Dir = Geo.Dir.E;
const q: Geo.Pt = new Geo.Pt(1, 1);
console.log(d, q.len().toFixed(3));
// merging with a function and an enum
function greet(n: string) { return greet.prefix + n; }
namespace greet { export const prefix = 'Hi, '; }
enum Color { Red, Green }
namespace Color { export function parse(s: string): Color { return s === 'green' ? Color.Green : Color.Red; } }
console.log(greet('bo'), Color.parse('green'), Color.Green);
const ns = Outer.Inner;
console.log(typeof ns, Object.keys(ns).join(), ns.hello('x'));
Geo.count = 100;
console.log(Geo.count);
