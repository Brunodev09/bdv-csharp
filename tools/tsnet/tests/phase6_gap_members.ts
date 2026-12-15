// graceful gaps (docs/TSNET.md §12): properties a program adds to built-in objects (declared by augmentation): undefined
// until written, then the object's own property; a primitive cannot hold one (strict mode: TypeError)
declare global {
  interface Array<T> { total?: number; tag: string }
  interface Map<K, V> { owner?: string }
  interface String { extra: number }
}
const xs = [1, 2];
console.log('read', xs.total, xs.tag);
xs.total = 3;
xs.tag = 'two';
console.log('after write', xs.total, xs.tag, xs.length);
xs.total += 2;
console.log('compound', xs.total);
const m = new Map<string, number>();
console.log('map', m.owner);
m.owner = 'me';
console.log('map after', m.owner, m.size);
const s = 'abc';
console.log('primitive read', s.extra);
try { s.extra = 1; console.log('primitive write ok'); } catch (e) { console.log('primitive write', (e as Error).name, (e as Error).message); }
export {};
