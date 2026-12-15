// switch: fallthrough, default in the middle, strings/numbers, strict equality, block scoping
function f(x: number): string {
  const out: string[] = [];
  switch (x) {
    case 1: out.push('one');
    case 2: out.push('two'); break;
    default: out.push('dflt');
    case 3: out.push('three');
    case 4: { const local = 'four'; out.push(local); break; }
    case 5: out.push('five');
  }
  return out.join('+') || 'none';
}
for (const x of [0, 1, 2, 3, 4, 5, 6]) console.log(x, f(x));
function g(s: string | number): string {
  switch (s) {
    case 'a': case 'b': return 'ab';
    case '1': return 'string-one';
    case 1: return 'number-one';
    case '': return 'empty';
    default: return 'other:' + typeof s;
  }
}
console.log(['a', 'b', '1', 1, '', 'z', 2].map(g).join(' '));
function h(v: number): string {
  switch (true) {
    case v < 0: return 'neg';
    case v === 0: return 'zero';
    case v < 10: return 'small';
    default: return 'big';
  }
}
console.log([-5, 0, 3, 99, NaN].map(h).join());
let calls = 0;
const key = (n: number) => { calls++; return n; };
switch (3) { case key(1): case key(2): break; case key(3): console.log('matched 3'); case key(4): console.log('fell to 4'); }
console.log('calls', calls);
function noDefault(n: number) { let r = 'init'; switch (n) { case 1: r = 'one'; } return r; }
console.log(noDefault(1), noDefault(2));
const nan = NaN;
switch (nan) { case NaN: console.log('nan matched'); break; default: console.log('nan not matched'); }
switch (-0) { case 0: console.log('-0 matches 0'); }
for (let i = 0; i < 4; i++) { switch (i) { case 1: continue; case 2: break; } console.log('loop', i); }
