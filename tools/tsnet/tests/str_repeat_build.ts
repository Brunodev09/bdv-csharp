// building large strings: repeat, join of many parts, += in loops; lengths and checksums only (small output)
const a = 'ab'.repeat(5000);
let b = '';
for (let i = 0; i < 5000; i++) b += i % 10;
const parts: string[] = [];
for (let i = 0; i < 2000; i++) parts.push(i.toString(36));
const c = parts.join(',');
const sum = (s: string) => { let h = 0; for (let i = 0; i < s.length; i++) h = (h * 31 + s.charCodeAt(i)) >>> 0; return h; };
console.log(a.length, sum(a), b.length, sum(b), c.length, sum(c), c.slice(0, 30), c.slice(-20));
console.log(a.indexOf('ba', 9990), a.lastIndexOf('ab'), b.split('9').length, c.split(',').length, b.slice(4990), b.at(-1));
const pyramid = Array.from({ length: 5 }, (_, i) => ' '.repeat(4 - i) + '*'.repeat(2 * i + 1)).join('\n');
console.log(pyramid);
console.log('-'.repeat(0) === '', 'xy'.repeat(3).replaceAll('yx', '|'), '='.repeat(10).split('').length);
