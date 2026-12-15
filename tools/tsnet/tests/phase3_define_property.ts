// tsnet phase 3: Object.defineProperty with accessors — on objects of an interface type (members chained through a
// generic `K extends keyof T` key), on class instances, on dynamic objects — and get / set accessors in `any` literals
interface Providers {
  label?(id: string): string;
  count?: number;
  pinned?(): string[];
  note: string;
}

/** Wrap a provider so values set later by other modules are combined with ours (the getter returns a chained function). */
function chain<K extends keyof Providers>(p: Providers, key: K, combine: (other: Providers[K] | undefined) => NonNullable<Providers[K]>): void {
  let other = p[key];
  Object.defineProperty(p, key, { configurable: true, enumerable: true, get: () => combine(other), set: v => { other = v; } });
}

const api: Providers = { note: 'n' };
api.label = id => `base:${id}`;
chain(api, 'label', other => (id: string) => `[${other ? other(id) : 'none'}]`);
console.log(api.label?.('a'));
api.label = id => `late:${id}`;          // goes through the setter: chained under ours
console.log(api.label!('b'), typeof api.label);
chain(api, 'pinned', other => () => ['mine', ...(other?.() ?? [])]);
console.log(api.pinned!().join(','));
api.pinned = () => ['theirs'];
console.log(api.pinned!().join(','), Object.keys(api).join(','));

// a counter property with a getter only: writes throw (strict mode), reads compute
let reads = 0;
Object.defineProperty(api, 'count', { get: () => ++reads, configurable: true });
console.log(api.count, api.count, reads);
try { api.count = 5; console.log('no error'); } catch (e) { console.log((e as Error).name); }
// back to a data property
Object.defineProperty(api, 'count', { value: 42, writable: true, configurable: true });
console.log(api.count, reads);

// class instances
class Box {
  w = 2;
  h = 3;
  area(): number { return this.w * this.h; }
}
const b = new Box();
let wReads = 0;
Object.defineProperty(b, 'w', { get() { wReads++; return 10; }, set(v: number) { console.log('set w', v); } });
console.log(b.area(), b.w, wReads);
b.w = 7;
console.log(b.w, b.h, wReads);

// dynamic objects: defineProperty, accessors in literals, `this` in methods and accessors
const dyn: any = { a: 1 };
Object.defineProperty(dyn, 'b', { get: () => dyn.a * 2, enumerable: true, configurable: true });
dyn.a = 5;
console.log(dyn.b, Object.keys(dyn).join(','), JSON.stringify(dyn));
let store = 0;
const slider: any = {
  min: 0, max: 10,
  get span() { return this.max - this.min; },
  get value() { return store; },
  set value(v: number) { store = Math.max(this.min, Math.min(this.max, v)); },
  describe() { return `${this.min}..${this.max} = ${this.value}`; },
};
slider.value = 42;
console.log(slider.span, slider.value, store, slider.describe());
slider.max = 20;
slider.value = 15;
console.log(slider.span, slider.value, JSON.stringify(slider), Object.keys(slider).join(','));
const copy = { ...slider };
slider.value = 3;
console.log(copy.value, slider.value);
const ro: any = { get k() { return 'K'; } };
try { ro.k = 'x'; console.log('no error'); } catch (e) { console.log((e as Error).name, ro.k); }
Object.defineProperties(dyn, { c: { value: 'C', enumerable: true }, d: { get: () => 'D', enumerable: true } });
console.log(dyn.c, dyn.d, Object.keys(dyn).join(','));
