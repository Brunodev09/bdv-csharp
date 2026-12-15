// generic Result type with chained combinators across different payload types (number/string/object/array)
type Ok<T> = { ok: true; value: T };
type Err = { ok: false; error: string };
type Res<T> = Ok<T> | Err;
const ok = <T,>(value: T): Res<T> => ({ ok: true, value });
const err = <T = never,>(error: string): Res<T> => ({ ok: false, error });
const map = <T, U>(r: Res<T>, f: (t: T) => U): Res<U> => (r.ok ? ok(f(r.value)) : r);
const chain = <T, U>(r: Res<T>, f: (t: T) => Res<U>): Res<U> => (r.ok ? f(r.value) : r);
const unwrapOr = <T,>(r: Res<T>, d: T): T => (r.ok ? r.value : d);
const all = <T,>(rs: Res<T>[]): Res<T[]> => { const out: T[] = []; for (const r of rs) { if (!r.ok) return r; out.push(r.value); } return ok(out); };
const parseNum = (s: string): Res<number> => { const n = Number(s); return s.trim() !== '' && Number.isFinite(n) ? ok(n) : err(`NaN: "${s}"`); };
const positive = (n: number): Res<number> => (n > 0 ? ok(n) : err(`not positive: ${n}`));
const show = <T,>(r: Res<T>) => (r.ok ? `Ok(${JSON.stringify(r.value)})` : `Err(${r.error})`);
for (const s of ['42', '-3', 'abc', '', '1e3', '0x10']) console.log(JSON.stringify(s), show(chain(chain(parseNum(s), positive), n => ok(Math.sqrt(n)))), show(map(parseNum(s), n => n.toString(2))));
console.log(show(all(['1', '2', '3'].map(parseNum))), show(all(['1', 'x', '3', 'y'].map(parseNum))), show(all([] as Res<number>[])));
const users = [{ name: 'ann', age: '31' }, { name: 'bob', age: 'old' }, { name: '', age: '20' }];
const validate = (u: { name: string; age: string }): Res<{ name: string; age: number }> => chain(u.name ? ok(u.name) : err('empty name'), name => map(parseNum(u.age), age => ({ name, age })));
console.log(users.map(u => show(validate(u))).join(' | '), unwrapOr(map(parseNum('7'), n => n * 6), 0), unwrapOr(parseNum('?'), -1));
