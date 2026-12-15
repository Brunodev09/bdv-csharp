// getters in object literals vs classes: enumeration, JSON, spread, Object.keys; methods are not own on classes
const lit = { a: 1, get b() { return this.a * 2; }, set c(v: number) { this.a = v; }, m() { return 'm'; } };
console.log(Object.keys(lit).join(), JSON.stringify(lit), JSON.stringify({ ...lit }));
lit.c = 10;
console.log(lit.b, JSON.stringify(lit));
class K { x = 1; get y() { return this.x + 1; } m() { return 'm'; } static s = 1; }
const k = new K();
console.log(Object.keys(k).join(), JSON.stringify(k), JSON.stringify({ ...k }), k.y, 'y' in k, Object.hasOwn(k, 'y'));
const entries = Object.entries(lit).map(([key, v]) => `${key}:${typeof v}`);
console.log(entries.join(' '));
const copy = { ...lit };   // (Object.assign({}, objWithAccessors) is not modelled: the target takes the source's shape)
lit.c = 100;
console.log(copy.b, lit.b, Object.keys(copy).join());
