// string index access: s[i], charAt, at, out of range, iteration by index vs for-of, string immutability
const s = 'hello';
console.log(s[0], s[4], s[5], s[-1], s.charAt(5) === '', s.at(-1), s.at(5));
let built = '';
for (let i = s.length - 1; i >= 0; i--) built += s[i];
console.log(built);
const chars: string[] = [];
for (const c of s) chars.push(c.toUpperCase());
console.log(chars.join('-'));
const counts: Record<string, number> = {};
for (let i = 0; i < s.length; i++) counts[s[i]] = (counts[s[i]] ?? 0) + 1;
console.log(JSON.stringify(counts));
const emoji = '😀x';
console.log(emoji[0] === '\ud83d', emoji.length, emoji[2], [...emoji].length, emoji.at(-1));
const grid = ['#..', '.#.', '..#'];
let diag = '';
for (let i = 0; i < 3; i++) diag += grid[i][i] + grid[i][2 - i];
console.log(diag, grid.map(r => r[1]).join(''), grid[1][5] ?? 'oob');
const isUpper = (c: string) => c >= 'A' && c <= 'Z';
const camel = 'parseHTTPResponseCode';
const words: string[] = [];
let cur = '';
for (let i = 0; i < camel.length; i++) { const c = camel[i]; if (isUpper(c) && cur && (!isUpper(camel[i - 1]) || (camel[i + 1] && !isUpper(camel[i + 1])))) { words.push(cur); cur = ''; } cur += c; }
words.push(cur);
console.log(words.join('_').toLowerCase());
