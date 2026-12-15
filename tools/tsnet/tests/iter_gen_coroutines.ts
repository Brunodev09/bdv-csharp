// Full generator semantics: yield as a value anywhere in an expression, yield* forwarding next / throw / return and
// evaluating to the inner return value, throw() / return() at the suspended yield (catch / finally), re-entrancy.
const log: string[] = [];
const show = (r: IteratorResult<unknown, unknown>) => JSON.stringify(r) ?? String(r);

// yield inside expressions (evaluation order: operands before the yield are evaluated first)
function* exprs(): Generator<string, string, number> {
  const parts: string[] = [];
  parts.push('a' + (yield 'first'));
  const sum = (yield 'x') + (yield 'y') * 2;
  parts.push(`sum=${sum}`);
  const pick = (yield 'cond') > 5 ? 'big' : 'small';
  parts.push(pick, `${yield 'tpl'}!`);
  const arr = [yield 'e0', yield 'e1'];
  parts.push(arr.join('+'));
  return parts.join(',');
}
const ex = exprs();
const outs: string[] = [];
let sent = 1;
for (let r = ex.next(0); ; r = ex.next(sent++)) { if (r.done) { outs.push('ret:' + r.value); break; } outs.push(r.value); }
console.log(outs.join(' | '));

// yield* evaluates to the inner return value and forwards sent values
function* inner(tag: string): Generator<string, number, string | undefined> {
  const a = yield `${tag}:1`;
  const b = yield `${tag}:2 got ${a}`;
  return (a?.length ?? 0) + (b?.length ?? 0);
}
function* outer(): Generator<string, string, string | undefined> {
  const n = yield* inner('in');
  const m = yield* inner('again');
  const last = yield `n=${n} m=${m}`;
  return `done ${last}`;
}
const o = outer();
console.log([o.next(), o.next('hello'), o.next('xy'), o.next('abc'), o.next('z'), o.next('end'), o.next('after')].map(show).join(' '));

// throw() at the suspended yield: catch blocks see it, the generator goes on
function* worker(): Generator<string, string, unknown> {
  let errors = 0;
  for (let i = 0; i < 3; i++) {
    try {
      const v = yield `job${i}`;
      log.push(`job${i} got ${String(v)}`);
    } catch (e) {
      errors++;
      log.push(`job${i} failed: ${e instanceof Error ? e.message : String(e)}`);
      yield `recover${i}`;
    } finally {
      log.push(`cleanup${i}`);
    }
  }
  return `errors=${errors}`;
}
const w = worker();
console.log([w.next(), w.throw(new Error('boom')), w.next(), w.next('ok'), w.throw('str'), w.next(), w.next()].map(show).join(' '));
console.log(log.splice(0).join('; '));

// return() runs finally blocks only; not-started generators never run; a finished one returns the value
function* guarded(): Generator<number, string, void> {
  try {
    yield 1;
    try { yield 2; } finally { log.push('inner finally'); }
    yield 3;
  } catch { log.push('never caught'); } finally { log.push('outer finally'); }
  return 'normal';
}
const g1 = guarded();
console.log(show(g1.next()), show(g1.next()), show(g1.return('early')), show(g1.next()));
const g2 = guarded();
console.log(show(g2.return('before start')), show(g2.next()));
const g3 = guarded();
console.log([...g3].join(), show(g3.return('late')));
console.log(log.splice(0).join('; '));

// a finally block that yields while return() unwinds: the generator yields again
function* stubborn(): Generator<string, string, void> {
  try { yield 'working'; } finally { yield 'cleaning up'; log.push('cleaned'); }
  return 'fin';
}
const st = stubborn();
console.log(show(st.next()), show(st.return('stop')), show(st.next()), show(st.next()), log.splice(0).join());

// throw() forwarded through yield* to the inner generator, which recovers
function* innerCatch(): Generator<string, string, void> {
  try { yield 'i1'; } catch (e) { yield `inner caught ${String(e)}`; }
  return 'inner done';
}
function* outerCatch(): Generator<string, void, void> {
  try { const r = yield* innerCatch(); yield `outer got ${r}`; } catch (e) { yield `outer caught ${String(e)}`; }
}
const oc = outerCatch();
console.log([oc.next(), oc.throw('E1'), oc.next(), oc.next()].map(show).join(' '));
const oc2 = outerCatch();
console.log([oc2.next(), oc2.throw('E1'), oc2.throw('E2'), oc2.next()].map(show).join(' '));

// return() forwarded through yield*: inner finally first, then outer finally
function* innerFin(): Generator<number, void, void> { try { yield 1; yield 2; } finally { log.push('innerFin'); } }
function* outerFin(): Generator<number, void, void> { try { yield* innerFin(); yield 3; } finally { log.push('outerFin'); } }
const of = outerFin();
console.log(show(of.next()), show(of.return(undefined)), show(of.next()), log.splice(0).join());

// for…of leaving early closes the generator (finally runs); exceptions propagate and finish it
for (const v of outerFin()) { if (v === 2) break; }
console.log(log.splice(0).join());
function* failing(): Generator<number, void, number> { const x = yield 1; if (x > 1) throw new RangeError(`too big: ${x}`); yield x; }
const fg = failing();
fg.next();
try { fg.next(5); } catch (e) { console.log('caught', (e as Error).name, (e as Error).message); }
console.log(show(fg.next(1)));
try { fg.throw(new Error('after done')); } catch (e) { console.log('rethrown', (e as Error).message); }
const fresh = failing();
try { fresh.throw(new TypeError('unstarted')); } catch (e) { console.log('unstarted throw', (e as Error).message, show(fresh.next(0))); }

// generator methods of classes (this, fields, yield* of another method), defaults evaluated at call time
let calls = 0;
class Tokenizer {
  pos = 0;
  constructor(private src: string) {}
  *tokens(sep = (calls++, ' ')): Generator<string, number, boolean | undefined> {
    let count = 0;
    while (this.pos < this.src.length) {
      let end = this.src.indexOf(sep, this.pos);
      if (end < 0) end = this.src.length;
      const skip = yield this.src.slice(this.pos, end);
      this.pos = end + 1;
      count++;
      if (skip) { const n = yield* this.peekRest(); log.push(`peeked ${n}`); }
    }
    return count;
  }
  private *peekRest(): Generator<string, number, boolean | undefined> { yield `<rest:${this.src.slice(this.pos)}>`; return this.src.length - this.pos; }
}
const tk = new Tokenizer('let x = 42');
const it = tk.tokens();
console.log(calls, show(it.next()), show(it.next(true)), show(it.next()), show(it.next()), show(it.next()), show(it.next()), log.splice(0).join());

// yield* over arrays / strings / sets / maps / plain iterators inside a coroutine (sent values are ignored there)
function* mixed(): Generator<unknown, string, unknown> {
  const a = yield* [1, 2];
  const s = yield* 'ab';
  yield* new Set(['s']);
  yield* new Map([['k', 'v']]);
  const got = yield 'last';
  return `${String(a)} ${String(s)} ${String(got)}`;
}
const mx = mixed();
const mo: string[] = [];
for (let r = mx.next(); !r.done; r = mx.next('sent')) mo.push(JSON.stringify(r.value));
console.log(mo.join(' '), [...mixed()].length, Array.from(mixed()).join('/'));

// yield with no operand, yield in switch / labelled loops / conditions, an infinite generator with take
function* control(): Generator<number | undefined, void, string | undefined> {
  outer: for (let i = 0; ; i++) {
    for (let j = 0; j < 3; j++) {
      const cmd = yield i * 10 + j;
      switch (cmd) {
        case 'skip': continue outer;
        case 'stop': break outer;
        case 'blank': yield; break;
        default: if ((yield -1) === 'again') j--;
      }
    }
  }
}
const ctl = control();
const cmds = [undefined, 'x', 'skip', 'blank', 'y', 'again', 'z', 'q', 'stop', 'after'];
console.log(cmds.map(c => show(ctl.next(c))).join(' '));
function* naturals() { let n = 0; while (true) { const reset = (yield n++) as boolean | undefined; if (reset) n = 0; } }
function take<T>(it: Iterator<T>, n: number): T[] { const r: T[] = []; for (let i = 0; i < n; i++) r.push(it.next().value); return r; }
const nat = naturals();
console.log(take(nat, 4).join(), nat.next(true).value, take(nat, 3).join());

// destructuring and spread consume only what they need (then close the generator)
function* closer(): Generator<number, void, unknown> { try { yield 1; yield 2; yield 3; } finally { log.push('closed'); } }
const [first, second] = closer();
console.log(first, second, log.splice(0).join());
