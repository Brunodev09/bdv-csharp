// string building patterns: loops, arrays, char codes, simple formatting helpers
let out = '';
for (let i = 0; i < 26; i++) out += String.fromCharCode(65 + i);
console.log(out, out.length, out.toLowerCase().split('').reverse().join(''));
const caesar = (s: string, k: number) => s.replace(/[a-z]/gi, c => {
  const base = c <= 'Z' ? 65 : 97;
  return String.fromCharCode(((c.charCodeAt(0) - base + k) % 26 + 26) % 26 + base);
});
console.log(caesar('Hello, World!', 3), caesar(caesar('Hello, World!', 3), -3), caesar('xyz', 30));
const fmt = (n: number) => n.toFixed(2).replace(/\B(?=(\d{3})+(?!\d))/g, ',');
console.log(fmt(1234567.891), fmt(0), fmt(-9876543.21), fmt(999.999), fmt(1e15));
const hex = (n: number) => '#' + n.toString(16).padStart(6, '0');
console.log(hex(0), hex(255), hex(0xabcdef), hex(0x10));
const rows: string[] = [];
for (let y = 0; y < 5; y++) {
  let row = '';
  for (let x = 0; x < 9; x++) row += (x + y) % 3 === 0 ? '#' : x === y ? '@' : '.';
  rows.push(row);
}
console.log(rows.join('\n'));
const sb: string[] = [];
for (const [k, v] of Object.entries({ hp: 10, mp: 2.5, name: 'orc', alive: true })) sb.push(`${k}=${v}`);
console.log(sb.join('&'));
const words = 'one two three four five six seven'.split(' ');
let line = '', lines: string[] = [];
for (const w of words) { if ((line + ' ' + w).trim().length > 10) { lines.push(line.trim()); line = ''; } line += ' ' + w; }
lines.push(line.trim());
console.log(JSON.stringify(lines));
const bar = (v: number, max: number, w: number) => '[' + '='.repeat(Math.round((v / max) * w)).padEnd(w, ' ') + ']';
console.log(bar(0, 10, 10), bar(3, 10, 10), bar(10, 10, 10), bar(6.66, 10, 12));
