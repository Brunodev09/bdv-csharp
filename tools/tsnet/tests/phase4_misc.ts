// tsnet phase 4 (Pummel Quest): smaller gaps — `return cond ? voidA() : voidB()` in a void function, a generic method
// constrained to a leaf class, super(...) after statements with a defaulted parameter, `await` of a `void | Promise`,
// a `number | null = null` parameter, `(x as Name) ?? 'dflt'` on a dynamic value, a dynamic array cast to a function
// array then mutated, truthiness-only locals, Date setters (UTC: the engine's Date is UTC-only), integer
// toString(radix), override return types.
const log: string[] = [];
function stairs(n: number) { log.push('stairs' + n); }
function grate(n: number) { log.push('grate' + n); }
function strip(k: number): void {
  switch (k) {
    case 0: return k > 5 ? stairs(k) : grate(k);
    default: return k % 2 ? stairs(k) : grate(k);
  }
}
strip(0); strip(3); strip(4);
console.log(log.join(','));

class Widget { id = 0; constructor(public label: string) {} }
class Ui { widgets: Widget[] = []; add<T extends Widget>(w: T): T { this.widgets.push(w); return w; } }
const ui = new Ui();
console.log(ui.add(new Widget('ok')).label, ui.widgets.length);

class Pickup { constructor(public x: number, public o: { value: number; float?: boolean }) {} }
class Coin extends Pickup {
  spin = 1;
  constructor(x: number, value: number, o: { float?: boolean; delay?: number } = {}) {
    const v = value * 2;
    super(x, { value: v, float: o.float });
    this.spin = o.delay ?? 0.3;
  }
}
const coin = new Coin(5, 3), coin2 = new Coin(1, 1, { float: true, delay: 2 });
console.log(coin.o.value, coin.o.float, coin.spin, coin2.o.float, coin2.spin);

async function main() {
  const defs: { id: string; preload?: () => void | Promise<void> }[] = [
    { id: 'a', preload() { log.push('pa'); } },
    { id: 'b', preload: async () => { log.push('pb'); } },
    { id: 'c' },
  ];
  for (const d of defs) { if (!d.preload) continue; await d.preload(); }
  console.log(log.slice(-2).join(','));
}

function shard(L: number, rim: number | null = null) { return `${L}|${rim}|${rim === null ? 'none' : rim.toString(16)}`; }
console.log(shard(3), shard(4, null), shard(5, 0x1a2a5a));

const opts: any = { ramp: [1, 2, 3] };
type RampName = 'wood' | 'fire';
const pick = (r: RampName | readonly number[]) => typeof r === 'string' ? r : r.join('/');
console.log(pick((opts.ramp as RampName) ?? 'wood'), pick((opts.none as RampName) ?? 'wood'));

const hooks: Record<string, ((x: number) => void)[]> = { tick: [] };
function on(k: string, fn: (x: number) => void) {
  (hooks[k] as unknown as Function[]).push(fn);
  return () => { const a = hooks[k] as unknown as Function[]; const i = a.indexOf(fn); if (i >= 0) a.splice(i, 1); };
}
const off = on('tick', x => log.push('t' + x));
on('tick', x => log.push('u' + x));
for (const f of hooks.tick) f(1);
off();
for (const f of hooks.tick) f(2);
console.log(hooks.tick.length, log.slice(-3).join(','));

const solid = new Uint8Array([0, 1, 0, 0, 1, 1, 0, 0, 0]);
let marks = '';
for (let i = 0; i < 9; i++) {
  const x = i % 3, y = (i / 3) | 0;
  let hit = (x > 0 && solid[i - 1]) || (x < 2 && solid[i + 1]) || (y > 0 && solid[i - 3]);
  if (!hit && y < 2) hit = solid[i + 3];
  marks += hit ? '#' : '.';
}
console.log(marks);

const d = new Date(Date.UTC(2026, 0, 31, 10, 0, 0));
d.setUTCDate(d.getUTCDate() + 1);
const y = new Date(d.getTime()); y.setUTCDate(y.getUTCDate() - 2); y.setUTCHours(23, 59); y.setUTCMonth(13, 3);
console.log(d.toISOString(), y.toISOString(), new Date(0).setUTCFullYear(2000), new Date(NaN).setUTCDate(3));
console.log((255).toString(16), (-4096).toString(2), (0x7fffff).toString(36), (2 ** 52 + 1).toString(16), (0.5).toString(2));

class Box0 { body(): { x: number; w: number } { return { x: 1, w: 2 }; } }
class Box1 extends Box0 { override body() { return { x: 5, w: 6 }; } }
const bb = new Box1().body();
console.log(bb.x + bb.w);
main();
