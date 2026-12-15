// Object.freeze/isFrozen, readonly-ish patterns, frozen arrays, Object.entries on class instances
const cfg = Object.freeze({ w: 10, nested: { h: 5 }, list: [1, 2] });
cfg.nested.h = 6;
cfg.list.push(3);
console.log(Object.isFrozen(cfg), Object.isFrozen(cfg.nested), JSON.stringify(cfg));
const arr = Object.freeze([3, 1, 2]);
console.log(arr.slice().sort().join(), arr.join(), Object.isFrozen(arr), arr.length);
const deepFreeze = <T,>(o: T): T => { if (o && typeof o === 'object') { Object.freeze(o); for (const v of Object.values(o)) deepFreeze(v); } return o; };
const df = deepFreeze({ a: { b: { c: 1 } }, l: [{ x: 1 }] });
console.log(Object.isFrozen(df.a.b), Object.isFrozen(df.l[0]));
class Stats { str = 1; dex = 2; private secret = 3; get total() { return this.str + this.dex; } method() { return 0; } }
const st = new Stats();
console.log(Object.keys(st).join(), Object.values(st).join(), JSON.stringify(Object.entries(st)), 'total' in st, Object.keys(st).includes('total'));
console.log(typeof st.method, st.total);
const sealed = Object.seal({ p: 1 });
sealed.p = 2;
console.log(sealed.p, Object.isSealed(sealed), Object.isFrozen(sealed));
