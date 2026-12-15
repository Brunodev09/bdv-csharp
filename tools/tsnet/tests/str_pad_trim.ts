// padStart/padEnd, trim, repeat
const vals = ['', 'a', 'abc', 'abcdef', '  spaced  ', '\t\ntabs\n\t'];
for (const v of vals) {
  console.log(JSON.stringify(v), '[' + v.padStart(5) + ']', '[' + v.padEnd(5, '.') + ']', '[' + v.padStart(8, 'xy') + ']', '[' + v.padEnd(4, '') + ']', '[' + v.trim() + ']', '[' + v.trimStart() + ']', '[' + v.trimEnd() + ']');
}
console.log('5'.padStart(3, '0'), '-5'.padStart(4, '0'), 'abc'.padStart(2), 'abc'.padStart(-1), 'x'.padStart(6, 'abc'), 'x'.padEnd(6, 'abc'), '1'.padStart(2.9, '0'));
console.log(JSON.stringify('  ﻿ x  \n'.trim()), JSON.stringify('\r\n x\v\f'.trim()));
console.log('ab'.repeat(0) === '', 'ab'.repeat(1), 'ab'.repeat(3), '-'.repeat(20), ''.repeat(5) === '', 'x'.repeat(2.9));
try { 'a'.repeat(-1); } catch (e) { console.log((e as Error).name); }
const table = [['id', 'name', 'score'], ['1', 'Alice', '93.5'], ['22', 'Bob', '7'], ['333', 'Christina', '100']];
const widths = table[0].map((_, i) => Math.max(...table.map(r => r[i].length)));
for (const r of table) console.log(r.map((c, i) => (i === 2 ? c.padStart(widths[i]) : c.padEnd(widths[i]))).join(' | '));
