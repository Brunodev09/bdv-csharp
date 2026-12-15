// object spread / override order / Object.assign / nested copies
interface Cfg { w: number; h: number; title?: string; opts: { vsync: boolean; fps: number } }
const defaults: Cfg = { w: 800, h: 600, title: 'game', opts: { vsync: true, fps: 60 } };
const user = { h: 720, opts: { vsync: false, fps: 144 } };
const merged = { ...defaults, ...user };
console.log(JSON.stringify(merged), merged.opts === user.opts);
const partial: { w?: number; h?: number } = { w: 1 };
const over = { ...partial, ...defaults, h: 2 };
console.log(JSON.stringify(over));
const withUndef = { ...defaults, title: undefined };
console.log(JSON.stringify(withUndef), 'title' in withUndef, withUndef.title);
const deep = { ...defaults, opts: { ...defaults.opts, fps: 30 } };
console.log(JSON.stringify(deep), defaults.opts.fps);
const target = { a: 1, b: 2 };
const ret = Object.assign(target, { b: 3, c: 4 }, { d: 5 }, null, undefined);
console.log(ret === target, JSON.stringify(target));
const empty = {};
const maybe: { q: number } | undefined = undefined as { q: number } | undefined;
console.log(JSON.stringify({ ...empty }), JSON.stringify({ ...maybe }), JSON.stringify({ ...[1, 2] }), JSON.stringify({ a: 0, ...(maybe ?? { q: 5 }) }));
const { w, ...restCfg } = defaults;
console.log(w, JSON.stringify(restCfg));
const { opts: { fps, vsync: vs = false }, title = 'none', missing = 'dflt' } = { ...defaults, missing: undefined as string | undefined };
console.log(fps, vs, title, missing);
const counts = { a: 0 };
const upd = { ...counts, a: counts.a + 1 };
console.log(counts.a, upd.a);
class P { x = 1; y = 2; get sum() { return this.x + this.y; } m() { return 1; } }
const sp = { ...new P() };
console.log(JSON.stringify(sp), Object.keys(sp).join(), 'sum' in sp, 'm' in sp);
