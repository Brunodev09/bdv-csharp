// generic Pick helper building objects of mapped types over type parameters
const DEFAULTS = { speed: 5, jump: 2, lives: 3, name: 'hero' };
function pick<T extends object, K extends keyof T>(o: T, ...ks: K[]): Pick<T, K> { const r = {} as Pick<T, K>; for (const k of ks) r[k] = o[k]; return r; }
console.log(JSON.stringify(pick(DEFAULTS, 'name', 'speed')), JSON.stringify(pick(DEFAULTS)));
const p = pick({ a: 1, b: 'x', c: true }, 'c', 'a');
console.log(p.a, p.c, Object.keys(p).join());
