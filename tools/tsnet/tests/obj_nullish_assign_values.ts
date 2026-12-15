// ??= / ||= / &&= on number-valued records and arrays (missing entries are undefined)
const t: Record<string, number> = {};
t.egg ??= 5;
t.egg ??= 9;
t['zero'] = 0;
t.zero ??= 7;
t.zero ||= 8;
console.log(JSON.stringify(t));
const arr: number[] = [1];
arr[3] ??= 4;
arr[0] ??= 10;
console.log(arr.length, arr[3], arr[0]);
const counts: Record<string, number> = {};
for (const k of ['x', 'y', 'x']) { counts[k] ??= 0; counts[k]++; }
console.log(JSON.stringify(counts));
const m: { t?: Record<string, number> } = {};
const v = (m.t ??= {}).egg ??= 3;
console.log(v, JSON.stringify(m));
let flags: Record<string, boolean> = { a: false };
flags.a ||= true; flags.b ??= false; flags.c &&= true;
console.log(JSON.stringify(flags));
