// sort with odd comparators; call counts are printed (must match V8's TimSort exactly)
function run(name: string, input: number[], cmp: (a: number, b: number) => number) {
  let calls = 0;
  const out = input.slice().sort((a, b) => { calls++; return cmp(a, b); });
  console.log(name, out.join(','), 'calls=' + calls);
}
const base = [5, 3, 8, 1, 9, 2, 7, 4, 6, 0];
run('asc', base, (a, b) => a - b);
run('desc', base, (a, b) => b - a);
run('nan', base, () => NaN);
run('zero', base, () => 0);
run('bool', base, (a, b) => +(a > b));
run('boolneg', base, (a, b) => +(a < b) * -1);
run('always1', base, () => 1);
run('alwaysm1', base, () => -1);
run('mod3', base, (a, b) => (a % 3) - (b % 3));
run('inconsistent', base, (a, b) => ((a * 7 + b * 3) % 5) - 2);
run('big', base, (a, b) => (a - b) * 1e300);
run('frac', base, (a, b) => (a - b) / 1000);
run('inf', base, (a, b) => (a < b ? -Infinity : a > b ? Infinity : 0));
const sorted = Array.from({ length: 30 }, (_, i) => i);
run('sorted30', sorted, (a, b) => a - b);
run('rev30', sorted.slice().reverse(), (a, b) => a - b);
const saw = Array.from({ length: 40 }, (_, i) => (i * 17) % 23);
run('saw40', saw, (a, b) => a - b);
run('saw40desc', saw, (a, b) => b - a);
const many = Array.from({ length: 100 }, (_, i) => (i * 37 + 11) % 101);
run('many100', many, (a, b) => a - b);
