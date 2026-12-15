// generic higher-order utilities: batching, retry with deterministic failures, groupWith, compose
function batcher<T>(size: number, flush: (items: T[]) => void) { let buf: T[] = []; return { push(x: T) { buf.push(x); if (buf.length >= size) { flush(buf); buf = []; } }, end() { if (buf.length) flush(buf); buf = []; } }; }
const flushed: string[] = [];
const b = batcher<number>(3, xs => flushed.push(xs.join('+')));
for (let i = 1; i <= 8; i++) b.push(i);
b.end();
console.log(flushed.join(' | '));
function retry<T>(f: (attempt: number) => T, max: number): { ok: boolean; value?: T; attempts: number; errors: string[] } { const errors: string[] = []; for (let i = 1; i <= max; i++) { try { return { ok: true, value: f(i), attempts: i, errors }; } catch (e) { errors.push((e as Error).message); } } return { ok: false, attempts: max, errors }; }
console.log(JSON.stringify(retry(n => { if (n < 3) throw new Error('fail' + n); return n * 10; }, 5)), JSON.stringify(retry(() => { throw new Error('always'); }, 2)));
const groupWith = <T,>(xs: T[], same: (a: T, b: T) => boolean) => xs.reduce<T[][]>((g, x) => { const last = g[g.length - 1]; if (last && same(last[last.length - 1], x)) last.push(x); else g.push([x]); return g; }, []);
console.log(JSON.stringify(groupWith([1, 2, 4, 5, 6, 9, 11, 12], (a, b) => b - a === 1)), JSON.stringify(groupWith('aabccc'.split(''), (a, b) => a === b)));
const compose2 = <A, B, C>(f: (b: B) => C, g: (a: A) => B) => (a: A) => f(g(a));
const lenThenDouble = compose2((n: number) => n * 2, (s: string) => s.length);
console.log(lenThenDouble('hello'), ['a', 'bb', ''].map(lenThenDouble).join());
