// #private, TS private, arrow-function fields capturing `this`, methods detached as callbacks
class Clicker {
  #count = 0;
  private label: string;
  constructor(label: string) { this.label = label; }
  onClick = () => { this.#count++; return `${this.label}:${this.#count}`; };
  method() { return this.label; }
  #helper(x: number) { return x * this.#count; }
  calc(x: number) { return this.#helper(x); }
  static isClicker(o: unknown): boolean { return o instanceof Clicker && #count in o; }
}
const c = new Clicker('btn');
const handler = c.onClick;
console.log(handler(), handler(), c.onClick(), c.calc(10), Clicker.isClicker(c), Clicker.isClicker({}));
const handlers = [c.onClick, c.onClick];
console.log(handlers.map(h => h()).join());
console.log([1, 2].map(() => c.method()).join());
class Timer {
  ticks = 0;
  log: string[] = [];
  start() { [1, 2, 3].forEach(n => { this.ticks += n; }); [4, 5].forEach(n => { this.ticks += n; this.log.push(String(this.ticks)); }); return this; }
}
console.log(new Timer().start().ticks, new Timer().start().log.join());
class Outer {
  v = 'outer';
  make() { return { v: 'inner', arrow: () => this.v, regular() { return this.v; } }; }
}
const o = new Outer().make();
console.log(o.arrow(), o.regular());
class Emitter {
  private subs: ((x: number) => void)[] = [];
  on(f: (x: number) => void) { this.subs.push(f); return () => { this.subs = this.subs.filter(s => s !== f); }; }
  emit(x: number) { for (const s of [...this.subs]) s(x); return this.subs.length; }
}
const em = new Emitter();
const got: number[] = [];
const off1 = em.on(x => got.push(x));
em.on(x => got.push(x * 10));
console.log(em.emit(1)); off1(); console.log(em.emit(2), got.join());
