// tsnet phase 2 (Nova Roma, Darker Below): an object literal asserted to a class (`{ … } as unknown as Kit`) — its
// function members answer the class's methods, its data members (including function-valued fields) are the fields
class Kit {
  seed: number;
  rng: () => number;
  parts: string[] = [];
  constructor(seed: number) { this.seed = seed; let s = seed; this.rng = () => (s = (s * 16807) % 2147483647) / 2147483647; }
  add(name: string, n?: number): number { this.parts.push(name); return this.parts.length + (n ?? 0); }
  describe(): string { return `kit ${this.seed} with ${this.parts.length} parts`; }
}
class Xf {
  log: string[] = [];
  constructor(private k: Kit) {}
  add(name: string, n?: number): number { this.log.push('xf:' + name); return this.k.add(name, n) * 10; }
  asKit(): Kit { return { add: (name: string, n?: number) => this.add(name, n), rng: this.k.rng, seed: this.k.seed + 1 } as unknown as Kit; }
}
function plank(k: Kit, name: string): string {
  const r = Math.round(k.rng() * 1000);
  return `${name}: add=${k.add(name, 1)} seed=${k.seed} r=${r}`;
}
const base = new Kit(7);
const x = new Xf(base);
const kk = x.asKit();
console.log(plank(base, 'direct'));
console.log(plank(kk, 'through-xf'));
console.log(plank(kk, 'again'));
console.log(base.describe(), x.log.join(','));
kk.seed = 99;
console.log(kk.seed, base.seed);
