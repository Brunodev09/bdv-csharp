// tsnet phase 3: `new Proxy(target, handler)` — a live stand-in whose reads go through the `get` trap (a typed view of
// the current run state), writes through `set`, `in` through `has`; untrapped operations reach the target
interface RunState { day: number; money: number; tools: string[]; name?: string }
class Game {
  run: RunState | null = null;
  view(): RunState {
    const self = this;
    return new Proxy({} as RunState, { get: (_t, k) => (self.run as any)?.[k] ?? (k === 'tools' ? [] : k === 'money' ? 0 : undefined) });
  }
}
const g = new Game();
const v = g.view();
console.log(v.day === undefined, v.money, v.tools.length, v.name);
g.run = { day: 3, money: 120, tools: ['wrench', 'cutter'], name: 'Wendell' };
console.log(v.day, v.money, v.tools.join('+'), v.name);
g.run = { day: 4, money: 5, tools: [] };
console.log(v.day, v.money, v.tools.length, v.name === undefined);

const log: string[] = [];
const store: { a: number; b?: number; zzz?: number } = { a: 1 };
const p: any = new Proxy(store, {
  get: (t, k) => { log.push('get ' + String(k)); return (t as any)[k] ?? -1; },
  set: (t, k, val) => { log.push('set ' + String(k)); (t as any)[k] = val * 10; return true; },
  has: (t, k) => k === 'magic' || k in t,
});
p.b = 2;
console.log(p.a, p.b, p.zzz, store.b, 'magic' in p, 'a' in p, 'q' in p, log.join(', '));
const plain = new Proxy({ x: 1, y: 2 }, {});
plain.x = 5;
console.log(plain.x, plain.y, JSON.stringify(Object.keys(plain)));
