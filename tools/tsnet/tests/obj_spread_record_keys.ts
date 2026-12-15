// spreads of records into literals with explicit members, computed keys naming declared members (key order, no
// duplicates), spreads of interfaces with computed overrides (LATTICE-12's options screen)
const a: Record<string, number> = { x: 1, y: 2 };
const b = { ...a, y: 6 };
console.log(JSON.stringify(b), Object.keys(b).join(), b.y);
const c = { z: 0, ...a, w: 9 };
console.log(JSON.stringify(c), Object.keys(c).join());
interface P { x: number; y: number }
function set(p: P, k: keyof P, v: number): P { return { ...p, [k]: v }; }
const s = set({ x: 1, y: 2 }, 'y', 9);
console.log(JSON.stringify(s), Object.keys(s).join(), JSON.stringify(set(s, 'x', 4)));
interface Crt { curvature: number; scanlines: number; tint: string }
class Options {
  crt: Crt = { curvature: 0.2, scanlines: 0.5, tint: 'green' };
  change<K extends keyof Crt>(k: K, v: Crt[K]) { this.crt = { ...this.crt, [k]: v }; }
}
const o = new Options();
o.change('scanlines', 0.65);
o.change('tint', 'amber');
console.log(JSON.stringify(o.crt), Object.keys(o.crt).length);
const extra = { ...o.crt, ['bloom' as string]: 1 };
console.log(JSON.stringify(extra));
const counts: Record<string, number> = {};
for (const w of ['a', 'b', 'a']) Object.assign(counts, { [w]: (counts[w] ?? 0) + 1 });
const merged = { ...counts, total: 3, ...{ c: 5 } };
console.log(JSON.stringify(merged), Object.keys(merged).join());
