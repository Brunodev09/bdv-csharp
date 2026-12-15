// static fields, methods, static blocks, static inheritance
class Registry {
  static items: string[] = [];
  static count = 0;
  static readonly MAX = 3;
  static { Registry.items.push('boot'); Registry.count = Registry.items.length; }
  static add(s: string) { if (this.items.length >= this.MAX) return false; this.items.push(s); this.count++; return true; }
  static reset() { Registry.items = []; Registry.count = 0; }
}
console.log(Registry.items.join(), Registry.count, Registry.add('a'), Registry.add('b'), Registry.add('c'), Registry.items.join(), Registry.count);
Registry.reset();
console.log(Registry.items.length, Registry.count, Registry.MAX);
class Base {
  static kind = 'base';
  static create() { return new Base(); }
  static describe() { return `Base:${Base.kind}`; }
  who() { return 'Base'; }
}
class Child extends Base {
  static kind = 'child';
  who() { return 'Child'; }
}
console.log(Base.describe(), Child.kind, Base.create().who(), new Child().who(), Base.create() instanceof Child);
class Ids { static #next = 100; static take() { return Ids.#next++; } }
console.log(Ids.take(), Ids.take(), Ids.take());
class Config {
  static values: Record<string, number> = {};
  static {
    for (const [i, k] of ['low', 'mid', 'high'].entries()) Config.values[k] = (i + 1) * 10;
  }
  static get(k: string) { return Config.values[k] ?? -1; }
}
console.log(Config.get('mid'), Config.get('nope'), JSON.stringify(Config.values));
class Math2 { static readonly TAU = Math.PI * 2; static sq = (x: number) => x * x; static cube(x: number) { return x * Math2.sq(x); } }
console.log(Math2.TAU, Math2.sq(5), Math2.cube(3));
