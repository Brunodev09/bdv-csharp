// switch with block-scoped declarations, closures capturing case-local lets, switch inside loops with labels
const fns: (() => string)[] = [];
for (const k of ['a', 'b', 'c', 'd']) {
  switch (k) {
    case 'a': { const v = 'A1'; fns.push(() => v); break; }
    case 'b': { let v = 'B1'; fns.push(() => v); v = 'B2'; break; }
    case 'c':
    case 'd': { const v = k.toUpperCase() + '!'; fns.push(() => v + k); break; }
  }
}
console.log(fns.map(f => f()).join(' '));
const out: string[] = [];
outer: for (let i = 0; i < 5; i++) {
  switch (i % 3) {
    case 0: out.push('z' + i); continue outer;
    case 1: if (i > 3) break outer; out.push('o' + i); break;
    default: out.push('t' + i);
  }
  out.push('|');
}
console.log(out.join(''));
function classify(x: unknown): string {
  switch (typeof x) {
    case 'number': switch (true) { case Number.isNaN(x): return 'nan'; case (x as number) < 0: return 'neg'; default: return 'num'; }
    case 'string': return (x as string).length ? 'str' : 'empty';
    case 'object': return x === null ? 'null' : Array.isArray(x) ? 'array' : 'object';
    default: return typeof x;
  }
}
console.log([1, -1, NaN, 'a', '', null, [], {}, undefined, true].map(classify).join());
let acc = 0;
for (let i = 0; i < 10; i++) switch (i & 3) { case 0: acc += 1; case 1: acc += 10; break; case 2: acc += 100; default: acc += 1000; }
console.log(acc);
