// static getters/setters, static methods using this, class-level caches, instance count tracking via accessors
class Settings {
  static #volume = 0.5;
  static changes: string[] = [];
  static get volume() { return this.#volume; }
  static set volume(v: number) { const c = Math.min(1, Math.max(0, v)); this.changes.push(`${this.#volume}->${c}`); this.#volume = c; }
  static get percent() { return Math.round(this.#volume * 100) + '%'; }
}
Settings.volume = 0.75; Settings.volume += 0.5; Settings.volume = -3;
console.log(Settings.volume, Settings.percent, Settings.changes.join(' '));
class Pooled {
  static #live = 0; static #peak = 0;
  static get live() { return Pooled.#live; } static get peak() { return Pooled.#peak; }
  constructor() { Pooled.#live++; Pooled.#peak = Math.max(Pooled.#peak, Pooled.#live); }
  dispose() { Pooled.#live--; }
}
const ps = Array.from({ length: 5 }, () => new Pooled());
ps.slice(0, 3).forEach(p => p.dispose());
new Pooled();
console.log(Pooled.live, Pooled.peak);
class Units { static readonly table: Record<string, number> = { m: 1, km: 1000, cm: 0.01 }; static convert(v: number, from: string, to: string) { return (v * this.table[from]) / this.table[to]; } }
console.log(Units.convert(1.5, 'km', 'm'), Units.convert(250, 'cm', 'm'), Units.convert(1, 'm', 'km'), Units.convert(3, 'cm', 'km'));
