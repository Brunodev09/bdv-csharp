// small entity-component style simulation with classes, maps of ids, polymorphic update
interface Component { readonly type: string }
class Position implements Component { readonly type = 'pos'; constructor(public x: number, public y: number) {} }
class Velocity implements Component { readonly type = 'vel'; constructor(public dx: number, public dy: number) {} }
class Health implements Component { readonly type = 'hp'; constructor(public hp: number, public max = hp) {} }
class World {
  private nextId = 1;
  comps = new Map<number, Map<string, Component>>();
  spawn(...cs: Component[]) { const id = this.nextId++; this.comps.set(id, new Map(cs.map(c => [c.type, c]))); return id; }
  get<T extends Component>(id: number, type: string): T | undefined { return this.comps.get(id)?.get(type) as T | undefined; }
  query(...types: string[]) { return [...this.comps.keys()].filter(id => types.every(t => this.comps.get(id)!.has(t))); }
  kill(id: number) { return this.comps.delete(id); }
}
const w = new World();
const a = w.spawn(new Position(0, 0), new Velocity(1, 2), new Health(10));
const b = w.spawn(new Position(5, 5), new Health(3));
const c = w.spawn(new Position(-1, 4), new Velocity(-0.5, 0));
for (let t = 1; t <= 4; t++) {
  for (const id of w.query('pos', 'vel')) { const p = w.get<Position>(id, 'pos')!, v = w.get<Velocity>(id, 'vel')!; p.x += v.dx; p.y += v.dy; }
  for (const id of w.query('hp')) { const h = w.get<Health>(id, 'hp')!; h.hp -= t; if (h.hp <= 0) w.kill(id); }
  console.log(t, w.query('pos').map(id => { const p = w.get<Position>(id, 'pos')!; const h = w.get<Health>(id, 'hp'); return `${id}@${p.x},${p.y}${h ? ' hp' + h.hp + '/' + h.max : ''}`; }).join(' | '));
}
console.log(w.comps.size, a, b, c, w.query('vel').join());
