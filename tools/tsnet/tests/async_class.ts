// async methods in classes, this inside async arrows, sequential vs parallel awaits, async iteration over arrays
class Loader {
  loaded: string[] = [];
  private cache = new Map<string, Promise<string>>();
  constructor(private latency: Record<string, number>) {}
  private fetch(name: string): Promise<string> {
    return new Promise(res => setTimeout(() => { this.loaded.push(name); res(name.toUpperCase()); }, this.latency[name] ?? 1));
  }
  load(name: string) { let p = this.cache.get(name); if (!p) { p = this.fetch(name); this.cache.set(name, p); } return p; }
  async loadAllSequential(names: string[]) { const out: string[] = []; for (const n of names) out.push(await this.load(n)); return out; }
  async loadAllParallel(names: string[]) { return Promise.all(names.map(n => this.load(n))); }
}
class Counter { n = 0; async incLater(times: number) { for (let i = 0; i < times; i++) { await null; this.n++; } return this.n; } }
async function main() {
  const lat = { a: 40, b: 10, c: 25, d: 5 };
  const l1 = new Loader(lat);
  const seq = await l1.loadAllSequential(['a', 'b', 'c']);
  console.log('seq', seq.join(), 'order', l1.loaded.join());
  const l2 = new Loader(lat);
  const par = await l2.loadAllParallel(['a', 'b', 'c', 'd', 'b']);
  console.log('par', par.join(), 'order', l2.loaded.join());
  const again = await l2.load('a');
  console.log('cached', again, l2.loaded.length);
  const c = new Counter();
  const [x, y] = await Promise.all([c.incLater(3), c.incLater(2)]);
  console.log(x, y, c.n);
}
main();
