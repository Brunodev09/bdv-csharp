// singletons, static factories with private constructors, registries keyed by class name, lazy static instances
class Config {
  private static instance: Config | undefined;
  static created = 0;
  private values = new Map<string, string>();
  private constructor() { Config.created++; }
  static get(): Config { return (Config.instance ??= new Config()); }
  set(k: string, v: string) { this.values.set(k, v); return this; }
  read(k: string) { return this.values.get(k) ?? `<${k}?>`; }
}
Config.get().set('mode', 'hard');
console.log(Config.get().read('mode'), Config.get().read('x'), Config.created, Config.get() === Config.get());
abstract class Shape { abstract area(): number; static create(kind: string, ...a: number[]): Shape { const C = Shape.registry.get(kind); if (!C) throw new Error('unknown shape ' + kind); return C(...a); } static registry = new Map<string, (...a: number[]) => Shape>(); }
class Rect extends Shape { constructor(private w: number, private h: number) { super(); } area() { return this.w * this.h; } }
class Circle extends Shape { constructor(private r: number) { super(); } area() { return +(Math.PI * this.r * this.r).toFixed(3); } }
Shape.registry.set('rect', (w, h) => new Rect(w, h)).set('circle', r => new Circle(r));
console.log(Shape.create('rect', 2, 3).area(), Shape.create('circle', 2).area(), [...Shape.registry.keys()].join());
try { Shape.create('hex', 1); } catch (e) { console.log((e as Error).message); }
class Id { private static counters = new Map<string, number>(); static next(prefix: string) { const n = (Id.counters.get(prefix) ?? 0) + 1; Id.counters.set(prefix, n); return `${prefix}-${String(n).padStart(3, '0')}`; } }
console.log([Id.next('orc'), Id.next('elf'), Id.next('orc'), Id.next('orc')].join(' '));
