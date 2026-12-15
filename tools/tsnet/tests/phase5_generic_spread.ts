// object literals typed by a type parameter: `{ ...o }` copies the runtime object (same shape), extra members added
function omit<T extends object, K extends keyof T>(o: T, ...ks: K[]): Omit<T, K> { const r = { ...o }; for (const k of ks) delete (r as Partial<T>)[k]; return r; }
console.log(JSON.stringify(omit({ a: 1, b: 2 }, 'a')), JSON.stringify(omit({ x: 'x', y: [1], z: true }, 'y', 'z')));
function withId<T extends object>(o: T, id: number): T & { id: number } { return { ...o, id }; }
const w = withId({ name: 'w', hp: 3 }, 7);
console.log(w.name, w.hp, w.id, JSON.stringify(w), Object.keys(w).join());
function clone<T>(o: T): T { return { ...o }; }
interface Cfg { volume: number; tags: string[] }
const cfg: Cfg = { volume: 0.5, tags: ['a'] };
const cc = clone(cfg);
cc.volume = 1;
console.log(cfg.volume, cc.volume, cc.tags === cfg.tags, JSON.stringify(cc));
function merge<A extends object, B extends object>(a: A, b: B): A & B { return { ...a, ...b }; }
console.log(JSON.stringify(merge({ p: 1, q: 2 }, { q: 3, r: 4 })));
