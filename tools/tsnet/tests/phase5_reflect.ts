// Reflect: the object operations as functions (in Proxy handlers and generic code), Object.getOwnPropertyDescriptor
const o: Record<string, unknown> = { a: 1 };
const S = Symbol('s');
(o as any)[S] = 2;
console.log(Reflect.has(o, 'a'), Reflect.has(o, 'b'), Reflect.get(o, 'a'), Reflect.set(o, 'b', 3), o.b);
console.log(Reflect.ownKeys(o).map(k => String(k)).join(), Reflect.deleteProperty(o, 'a'), 'a' in o);
class P { constructor(public x: number, public y = 0) {} sum() { return this.x + this.y; } }
const p = Reflect.construct(P, [4, 5]) as P;
console.log(p instanceof P, p.sum(), Reflect.apply(Math.max, null, [1, 9, 3]), Reflect.getPrototypeOf(p) === P.prototype);
Reflect.defineProperty(o, 'c', { value: 7, enumerable: true });
console.log(o.c, JSON.stringify(Reflect.getOwnPropertyDescriptor(o, 'c')), Reflect.getOwnPropertyDescriptor(o, 'zz'));
console.log(JSON.stringify(Object.getOwnPropertyDescriptor({ k: 'v' }, 'k')), Reflect.isExtensible(o), Reflect.preventExtensions(o), Reflect.isExtensible(o));
const logged: string[] = [];
const target = { n: 1 };
const proxy = new Proxy(target, {
  get(t, k, r) { logged.push('get ' + String(k)); return Reflect.get(t, k, r); },
  set(t, k, v, r) { logged.push('set ' + String(k)); return Reflect.set(t, k, v, r); },
});
proxy.n = proxy.n + 1;
console.log(target.n, logged.join('; '));
const R = Reflect;
console.log(typeof R, R.has({ q: 1 }, 'q'), String(Reflect));
// property attributes from defineProperty: non-enumerable keys are hidden, read-only ones refuse writes (strict mode)
const h: any = { shown: 1 };
Object.defineProperty(h, 'hidden', { value: 2, enumerable: false });
console.log(Object.keys(h).join(), JSON.stringify(h), h.hidden, 'hidden' in h, Object.hasOwn(h, 'hidden'), { ...h });
Object.defineProperty(h, 'ro', { value: 3, writable: false, enumerable: true });
try { h.ro = 4; } catch (e) { console.log('read-only', (e as Error).constructor.name); }
console.log(h.ro, JSON.stringify(Object.getOwnPropertyDescriptor(h, 'hidden')));
