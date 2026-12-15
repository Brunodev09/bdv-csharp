function classify(n: number): string {
  switch (n) {
    case 0: return 'zero';
    case 1: case 2: return 'small';
    case 3:
      n += 10;
    case 4:
      return 'fell ' + n;
    default:
      return 'big';
  }
}
console.log([0, 1, 2, 3, 4, 5].map(classify));
function sw(s: string) {
  let out = '';
  switch (s) {
    case 'a': out += 'A';
    case 'b': out += 'B'; break;
    default: out += 'D';
    case 'c': out += 'C';
  }
  return out;
}
console.log(sw('a'), sw('b'), sw('c'), sw('x'));
outer: for (let i = 0; i < 4; i++) {
  for (let j = 0; j < 4; j++) {
    if (j === 2) continue outer;
    if (i === 3) break outer;
    console.log(i, j);
  }
}
let k = 0;
do { k++; } while (k < 5);
while (true) { k--; if (k < 2) break; }
console.log(k);
lbl: { console.log('in block'); if (k > 0) break lbl; console.log('not printed'); }
const key = 'b';
const val = 2;
switch (true) { case val > 1: console.log('gt1'); break; default: console.log('le1'); }
function tc(x: unknown) {
  try { if (x === 1) throw new Error('one'); if (x === 2) throw 'two'; return 'ok'; }
  catch (e) { return e instanceof Error ? 'Error:' + e.message : 'thrown:' + String(e); }
  finally { console.log('finally', x); }
}
console.log(tc(0), tc(1), tc(2));
class MyErr extends Error { constructor(public code: number) { super('my ' + code); this.name = 'MyErr'; } }
try { throw new MyErr(7); } catch (e) { if (e instanceof MyErr) console.log(e.code, e.message, e.name, String(e)); }
let x = 0;
const sa: string = 'a', se: string = '', zero: number = 0;
const r = x || 'default', r2 = x ?? 'nullish', r3 = sa && 'b', r4 = se || zero || null;
console.log(r, r2, r3, r4);
let y: number | undefined;
y ??= 5; y ||= 7;
console.log(y);
const cond = (n: number) => n > 0 ? 'pos' : n < 0 ? 'neg' : 'zero';
console.log(cond(1), cond(-1), cond(0));
for (let i = 0, j = 10; i < j; i += 3, j -= 3) console.log('ij', i, j);
