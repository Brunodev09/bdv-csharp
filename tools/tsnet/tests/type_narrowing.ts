// union narrowing via typeof, instanceof, discriminants, `in`, truthiness, equality, user type guards
type Shape = { kind: 'circle'; r: number } | { kind: 'rect'; w: number; h: number } | { kind: 'tri'; a: number; b: number; c: number };
function area(s: Shape): number {
  switch (s.kind) {
    case 'circle': return Math.PI * s.r * s.r;
    case 'rect': return s.w * s.h;
    case 'tri': { const p = (s.a + s.b + s.c) / 2; return Math.sqrt(p * (p - s.a) * (p - s.b) * (p - s.c)); }
  }
}
const shapes: Shape[] = [{ kind: 'circle', r: 1 }, { kind: 'rect', w: 2, h: 3 }, { kind: 'tri', a: 3, b: 4, c: 5 }];
console.log(shapes.map(s => area(s).toFixed(4)).join());
function fmt(v: string | number | boolean | null | undefined | number[]): string {
  if (v == null) return v === null ? 'NULL' : 'UNDEF';
  if (typeof v === 'string') return `"${v}"`;
  if (typeof v === 'number') return v.toFixed(1);
  if (typeof v === 'boolean') return v ? 'yes' : 'no';
  return `[${v.length}]`;
}
console.log([fmt('a'), fmt(2), fmt(true), fmt(null), fmt(undefined), fmt([1, 2]), fmt(''), fmt(0), fmt(false)].join(' '));
class Cat { meow() { return 'meow'; } }
class Dog { bark() { return 'woof'; } }
const pets: (Cat | Dog)[] = [new Cat(), new Dog(), new Cat()];
console.log(pets.map(p => (p instanceof Cat ? p.meow() : p.bark())).join());
type Fish = { swim: () => string }; type Bird = { fly: () => string };
const animals: (Fish | Bird)[] = [{ swim: () => 'swims' }, { fly: () => 'flies' }];
console.log(animals.map(a => ('swim' in a ? a.swim() : a.fly())).join());
const isStringArray = (x: unknown): x is string[] => Array.isArray(x) && x.every(e => typeof e === 'string');
const inputs: unknown[] = [['a', 'b'], [1], [], 'str', null];
console.log(inputs.map(i => (isStringArray(i) ? 'S' + i.length : 'X')).join());
function len(x: string | string[] | undefined) { return x?.length ?? -1; }
console.log(len('abc'), len(['a']), len(undefined));
type Result = { ok: true; value: number } | { ok: false; error: string };
const rs: Result[] = [{ ok: true, value: 5 }, { ok: false, error: 'bad' }];
console.log(rs.map(r => (r.ok ? r.value * 2 : r.error.toUpperCase())).join());
