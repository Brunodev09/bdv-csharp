// `in`, delete, hasOwnProperty, missing members
// (an optional member explicitly set to undefined reads as missing in tsnet: documented deviation)
const o: { a?: number; b?: number | undefined; c?: number } = { a: 1, b: 2 };
console.log('a' in o, 'b' in o, 'c' in o, o.b === undefined, o.c === undefined, Object.keys(o).join(), JSON.stringify(o));
console.log(Object.hasOwn(o, 'b'), Object.prototype.hasOwnProperty.call(o, 'c'), 'toString' in o, Object.hasOwn(o, 'toString'));
delete o.a;
console.log('a' in o, Object.keys(o).join(), JSON.stringify(o));
const rec: Record<string, number> = { x: 1, y: 2, z: 3 };
for (const k of Object.keys(rec)) if (rec[k] % 2) delete rec[k];
console.log(JSON.stringify(rec));
const arr = [1, 2, 3];
console.log(0 in arr, 3 in arr, '1' in arr, 'length' in arr);
class C { x = 1; m() { return 1; } static s = 2; }
const ci = new C();
console.log('x' in ci, 'm' in ci, 's' in ci, Object.keys(ci).join());
type Shape = { kind: 'circle'; r: number } | { kind: 'rect'; w: number; h: number };
const shapes: Shape[] = [{ kind: 'circle', r: 2 }, { kind: 'rect', w: 2, h: 3 }];
for (const s of shapes) console.log('r' in s ? `circle ${s.r}` : `rect ${s.w}x${s.h}`);
