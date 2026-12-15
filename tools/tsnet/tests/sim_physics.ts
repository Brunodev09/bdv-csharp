// AABB physics: gravity, collision resolution against static tiles and between boxes, restitution, sleep
interface Box { id: string; x: number; y: number; w: number; h: number; vx: number; vy: number; sleeping: boolean }
const solids = [{ x: 0, y: 20, w: 40, h: 2 }, { x: 15, y: 14, w: 6, h: 1 }, { x: -2, y: 0, w: 2, h: 22 }, { x: 40, y: 0, w: 2, h: 22 }];
const boxes: Box[] = [
  { id: 'a', x: 2, y: 0, w: 2, h: 2, vx: 3, vy: 0, sleeping: false },
  { id: 'b', x: 16, y: 2, w: 3, h: 3, vx: 0, vy: 0, sleeping: false },
  { id: 'c', x: 30, y: 5, w: 1, h: 1, vx: -6, vy: -5, sleeping: false },
];
const overlap = (a: { x: number; y: number; w: number; h: number }, b: { x: number; y: number; w: number; h: number }) => a.x < b.x + b.w && b.x < a.x + a.w && a.y < b.y + b.h && b.y < a.y + a.h;
const dt = 0.05, G = 30;
let contacts = 0;
for (let step = 1; step <= 120; step++) {
  for (const b of boxes) {
    if (b.sleeping) continue;
    b.vy += G * dt;
    b.x += b.vx * dt;
    for (const s of [...solids, ...boxes.filter(o => o !== b)]) if (overlap(b, s)) { b.x = b.vx > 0 ? s.x - b.w : s.x + s.w; b.vx = -b.vx * 0.5; contacts++; }
    b.y += b.vy * dt;
    for (const s of [...solids, ...boxes.filter(o => o !== b)]) if (overlap(b, s)) { if (b.vy > 0) { b.y = s.y - b.h; b.vx *= 0.9; } else b.y = s.y + s.h; b.vy = -b.vy * 0.3; contacts++; }
    if (Math.abs(b.vx) < 0.05 && Math.abs(b.vy) < 0.5 && step > 20) { b.sleeping = true; b.vx = b.vy = 0; }
  }
  if (step % 30 === 0) console.log(step, boxes.map(b => `${b.id}(${b.x.toFixed(3)},${b.y.toFixed(3)} v${b.vx.toFixed(2)},${b.vy.toFixed(2)}${b.sleeping ? ' z' : ''})`).join(' '), 'contacts', contacts);
}
