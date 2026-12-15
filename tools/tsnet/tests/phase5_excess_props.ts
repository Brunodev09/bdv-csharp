// tsnet phase 5 (Fold of the Lamb, Dive or Die; the Rocket Shop `_dev` gap): properties an object literal has beyond the
// interface it is typed as are kept (JS keeps them): read back dynamically, listed by Object.keys / JSON / `in`, copied
// by spreads and Object.assign, kept through a function typed by the interface and through a materialized copy.
interface DeviceInstance {
  save(): unknown;
  update?(dt: number): void;
  report?(): string[];
}
interface ModuleDef { id: string; create(n: number): DeviceInstance }

const AI: ModuleDef = {
  id: 'ai',
  create(n) {
    let power = n;
    return {
      save: () => ({ power }),
      report: () => ['power ' + power],
      _dev: {
        power(v: number) { power = v; },
        state: () => power,
      },
      tag: 'dev-' + n,
    };
  },
};

const dev = AI.create(5);
const d = (dev as any)._dev;
d.power(7);
console.log(JSON.stringify(dev.save()), d.state(), (dev as any).tag, 'tag' in dev, '_dev' in dev);
console.log(Object.keys(dev).join(','));
console.log(JSON.stringify(dev));
const copy = { ...dev } as DeviceInstance & { tag?: string };
console.log(copy.tag, Object.keys(copy).join(','));
const assigned = Object.assign({}, dev) as unknown as Record<string, unknown>;
console.log(Object.keys(assigned).join(','), typeof assigned._dev);

function keep(x: DeviceInstance): DeviceInstance { return x; }
const k = keep(dev) as any;
console.log(k.tag, typeof k._dev.state, k._dev.state());

// a literal assigned to a typed local, then the extra written and deleted
interface Opts { a: number; b?: string }
const o: Opts = { a: 1, ...({ z: 9 } as object) } as Opts;
(o as any).extra = 'x';
console.log(JSON.stringify(o), Object.keys(o).join(','));
delete (o as any).extra;
console.log(JSON.stringify(o));

// a JSON round trip through the interface keeps the extra keys too
const parsed = JSON.parse('{"a":2,"b":"q","more":[1,2]}') as Opts;
const again = { ...parsed, a: 3 };
console.log(JSON.stringify(again), (again as any).more.length);
