// text layout helpers: word wrap, center/justify, truncation with ellipsis, boxes
const text = 'The quick brown fox jumps over the lazy dog while the cat watches silently from the old wooden fence';
function wrap(t: string, w: number): string[] { const lines: string[] = []; let cur = ''; for (const word of t.split(' ')) { if (cur && (cur + ' ' + word).length > w) { lines.push(cur); cur = word; } else cur = cur ? cur + ' ' + word : word; } if (cur) lines.push(cur); return lines; }
const center = (s: string, w: number) => { const pad = w - s.length; return ' '.repeat(Math.floor(pad / 2)) + s + ' '.repeat(Math.ceil(pad / 2)); };
function justify(line: string, w: number) { const ws = line.split(' '); if (ws.length === 1) return line.padEnd(w); const gaps = ws.length - 1, spaces = w - ws.join('').length; return ws.map((x, i) => (i < gaps ? x + ' '.repeat(Math.floor(spaces / gaps) + (i < spaces % gaps ? 1 : 0)) : x)).join(''); }
const trunc = (s: string, n: number) => (s.length <= n ? s : s.slice(0, Math.max(0, n - 1)) + '…');
const lines = wrap(text, 24);
console.log('+' + '-'.repeat(26) + '+');
for (const l of lines) console.log('| ' + justify(l, 24) + ' |');
console.log('+' + '-'.repeat(26) + '+');
for (const l of wrap(text, 30)) console.log('[' + center(l, 32) + ']');
console.log([3, 5, 10, 200].map(n => trunc(text, n)).join(' / '));
console.log(wrap('', 10).length, wrap('supercalifragilistic', 5).join('|'), justify('a b', 7), center('x', 4) + '|');
