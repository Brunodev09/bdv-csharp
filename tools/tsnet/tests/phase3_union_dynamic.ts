// tsnet phase 3: dynamic objects (JSON, `Omit<…>`-typed spreads) seen as a union of object types: the constituent the
// discriminant (`k`) names is materialized
type FF = { k: 'rect'; x: number; c: number } | { k: 'text'; s: string; size: number };
interface Spec { w: number; h: number; base: number; features?: FF[] }
function box(spec: Omit<Spec, 'w' | 'h'>, w: number) { const fs: Spec = { ...spec, w, h: 2 }; return fs; }
const r = box({ base: 3, features: [{ k: 'rect', x: 1, c: 2 }, { k: 'text', s: 'hi', size: 4 }] }, 7);
const f0 = r.features![0], f1 = r.features![1];
console.log(r.w, r.base, f0.k === 'rect' ? f0.x : -1, f1.k === 'text' ? f1.s : '', r.features!.length);
const dyn: any = JSON.parse('[{"k":"text","s":"json","size":1},{"k":"rect","x":5,"c":0}]');
const typed = dyn as FF[];
console.log(typed.map(f => f.k === 'rect' ? 'r' + f.x : 't' + f.s).join(','));
