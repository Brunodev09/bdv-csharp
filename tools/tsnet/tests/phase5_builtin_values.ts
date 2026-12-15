// The built-in namespace objects as values: Math / JSON / console in arrays, variables, parameters and object fields
const tools: unknown[] = [Math, JSON, console];
console.log(tools.length, typeof tools[0], typeof Math, typeof JSON, typeof console);
console.log(String(Math), `${JSON}`, Object.prototype.toString.call(Math), Object.prototype.toString.call(JSON));
const m: any = Math;
console.log(m.max(1, 5, 3), m.min(), m.max(), m.PI, m.floor(2.7), m.abs(-3), m.pow(2, 10), m.hypot(3, 4));
console.log(typeof m.sqrt, m.sqrt === m.sqrt, m.nope);
const r = m.random();
console.log(r >= 0 && r < 1);
const J: typeof JSON = JSON;
console.log(J.stringify({ a: 1, b: [1, 2] }), J.parse('[1,2,3]').length, J.stringify([1, 2], null, 1));
const c = console;
c.log('via console value', 1, true);
const log = console.log;
log('log as value', 2);
const ns = { Math, JSON };
console.log(ns.Math.sqrt(16), ns.JSON.stringify([1]), ns.Math.round(2.5), ns.Math.sign(-4));
function use(mm: Math) { return mm.round(2.5) + mm.trunc(-1.5); }
console.log(use(Math));
function round2(x: number, M: typeof Math = Math) { return M.round(x * 100) / 100; }
console.log(round2(1.23456));
console.log(Math === Math, tools[0] === Math, tools[1] === JSON, (tools[0] as any) === JSON);
const fns = ['floor', 'ceil', 'round'].map(k => (Math as any)[k](1.5));
console.log(fns.join(','));
const pick = (o: Record<string, any>, k: string) => o[k];
console.log(pick(Math, 'E') > 2.7, typeof pick(JSON, 'parse'));
try { J.parse('{bad'); } catch (e) { console.log('parse threw', e instanceof SyntaxError); }
const tag = (v: unknown) => Object.prototype.toString.call(v);
console.log([1, 'a', true, null, undefined, [1], {}, () => 1, new Date(0), /x/, new Map(), new Set(), new Error('e'), Promise.resolve(1), new Float32Array(2), console].map(tag).join(' '));
console.log(Object.keys(Math).length, 'max' in Math, (Math as any).nope, (m as any).seed);
const saved = console.log;
const cv: any = console;
cv.log = (...a: unknown[]) => saved('[patched]', ...a);
console.log('through the patch', 3);
cv.log = saved;
console.log('restored');
