// two-way generators: values sent with next(v) are received by `const x = yield ...`; yield* result values; throw()
function* accumulator(): Generator<number, string, number | undefined> {
  let total = 0;
  while (true) { const v = yield total; if (v === undefined) return `final ${total}`; total += v; }
}
const acc = accumulator();
console.log(acc.next().value, acc.next(5).value, acc.next(10).value, acc.next(-3).value, JSON.stringify(acc.next()), JSON.stringify(acc.next(1)));
function* trafficLight(): Generator<string, never, number | undefined> {
  while (true) { let t = yield 'green'; if (t !== undefined && t > 5) yield 'emergency'; yield 'yellow'; t = yield 'red'; }
}
const tl = trafficLight();
const states: string[] = [tl.next().value];
for (const t of [1, 9, 0, 0, 2, 0, 0]) states.push(tl.next(t).value);
console.log(states.join(' > '));
function* inner() { yield 'i1'; return 'inner-result'; }
function* outer() { const r = yield* inner(); yield `got:${r}`; }
console.log([...outer()].join(' '));
function* catcher() { while (true) { try { yield 'waiting'; } catch (e) { yield 'recovered from ' + e; } } }
const c = catcher();
c.next();
console.log(JSON.stringify(c.throw('oops')), JSON.stringify(c.next()));
