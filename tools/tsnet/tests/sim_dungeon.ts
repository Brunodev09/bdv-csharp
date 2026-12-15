// procedural dungeon: random room placement with overlap rejection, L-shaped corridors, ASCII render + hash
let s = 1337;
const rnd = (n: number) => { s = (Math.imul(s, 48271) % 2147483647 + 2147483647) % 2147483647; return s % n; };
const W = 48, H = 20;
const g: string[][] = Array.from({ length: H }, () => new Array<string>(W).fill('#'));
interface Room { x: number; y: number; w: number; h: number }
const rooms: Room[] = [];
const overlaps = (a: Room, b: Room) => a.x - 1 < b.x + b.w && b.x - 1 < a.x + a.w && a.y - 1 < b.y + b.h && b.y - 1 < a.y + a.h;
let attempts = 0;
while (rooms.length < 8 && attempts < 200) {
  attempts++;
  const r: Room = { w: 4 + rnd(7), h: 3 + rnd(4), x: 0, y: 0 };
  r.x = 1 + rnd(W - r.w - 2); r.y = 1 + rnd(H - r.h - 2);
  if (rooms.some(o => overlaps(r, o))) continue;
  rooms.push(r);
  for (let y = r.y; y < r.y + r.h; y++) for (let x = r.x; x < r.x + r.w; x++) g[y][x] = '.';
}
const center = (r: Room) => [r.x + (r.w >> 1), r.y + (r.h >> 1)];
const sorted = [...rooms].sort((a, b) => center(a)[0] - center(b)[0]);
for (let i = 1; i < sorted.length; i++) {
  const [x1, y1] = center(sorted[i - 1]), [x2, y2] = center(sorted[i]);
  const horizFirst = rnd(2) === 0;
  for (let x = Math.min(x1, x2); x <= Math.max(x1, x2); x++) g[horizFirst ? y1 : y2][x] = g[horizFirst ? y1 : y2][x] === '#' ? ',' : g[horizFirst ? y1 : y2][x];
  for (let y = Math.min(y1, y2); y <= Math.max(y1, y2); y++) g[y][horizFirst ? x2 : x1] = g[y][horizFirst ? x2 : x1] === '#' ? ',' : g[y][horizFirst ? x2 : x1];
}
rooms.forEach((r, i) => { const [cx, cy] = center(r); g[cy][cx] = String(i); });
console.log(`rooms=${rooms.length} attempts=${attempts}`);
console.log(g.map(r => r.join('')).join('\n'));
let h = 0;
for (const row of g) for (const c of row) h = (Math.imul(h, 33) ^ c.charCodeAt(0)) >>> 0;
console.log('hash', h, 'floor', g.flat().filter(c => c !== '#').length);
