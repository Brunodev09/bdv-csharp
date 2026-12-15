// implicit number<->string coercion in common game code: keys, concatenation in loops, +str, template math
const scores: Record<string, number> = {};
for (let i = 0; i < 5; i++) scores[i * 1.5] = i;
console.log(JSON.stringify(scores), Object.keys(scores).map(k => +k * 2).join());
const id = 7;
const key = 'unit' + id + '_' + (id + 1) + '_' + id * 2;
console.log(key, key.split('_').map(Number).join('|'));
let total = '';
for (let i = 0; i < 4; i++) total += i + 1;
console.log(total, +total + 1, total.length);
const parsed = ['12', '12.50', '-3', '1e2', ' 7 ', '0x1f', ''].map(s => +s);
console.log(parsed.join(' '), parsed.reduce((a, b) => a + b, 0));
const pos = { x: 1.25, y: -0 };
console.log(`(${pos.x}, ${pos.y})`, pos.x + ',' + pos.y, [pos.x, pos.y].join(';'), String(pos.y), JSON.stringify(pos));
const n = 0.1 * 3;
console.log(n + '', n.toString(), `${n}`, n.toFixed(1), Number(n.toFixed(1)) === 0.3, String(n) === '0.30000000000000004');
console.log(1 + 2 + '3' + 4 + 5, '1' + 2 * 3, '6' as unknown as number / 2, '' + 1 / 3);
