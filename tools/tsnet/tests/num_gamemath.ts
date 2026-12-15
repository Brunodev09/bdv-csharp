// typical game math: integer division, wrapping, angles, distances, rounding to grid
const W = 7;
for (const idx of [0, 6, 7, 13, 48]) console.log(idx, Math.floor(idx / W), idx % W, (idx / W) | 0);
const wrap = (v: number, n: number) => ((v % n) + n) % n;
console.log(wrap(-1, 8), wrap(8, 8), wrap(-9, 8), wrap(3.5, 2), wrap(-0.5, 1));
const toDeg = (r: number) => (r * 180) / Math.PI, toRad = (d: number) => (d * Math.PI) / 180;
for (const d of [0, 30, 45, 90, 180, 270, 360, -45]) {
  const r = toRad(d);
  console.log(d, r.toFixed(6), Math.cos(r).toFixed(6), Math.sin(r).toFixed(6), toDeg(Math.atan2(Math.sin(r), Math.cos(r))).toFixed(3));
}
const dist = (x1: number, y1: number, x2: number, y2: number) => Math.sqrt((x2 - x1) ** 2 + (y2 - y1) ** 2);
console.log(dist(0, 0, 3, 4), dist(1, 1, 2, 2), dist(-1, -1, 1, 1).toFixed(10), Math.hypot(5, 12));
const snap = (v: number, g: number) => Math.round(v / g) * g;
console.log(snap(13, 5), snap(12.4, 5), snap(-7.5, 5), snap(0.3, 0.1), snap(17, 16), snap(-0.1, 1));
let vx = 3, vy = 4;
const len = Math.hypot(vx, vy);
vx /= len; vy /= len;
console.log(vx, vy, Math.hypot(vx, vy));
let pos = 0, vel = 10;
const dt = 1 / 60;
for (let step = 0; step < 60; step++) { vel -= 9.81 * dt; pos += vel * dt; }
console.log(pos.toFixed(9), vel.toFixed(9), pos, vel);
const hp = 100;
console.log(Math.max(0, hp - 37.5), Math.ceil(hp * 0.33), Math.floor(hp / 3), Math.round(hp * 0.155), (hp * 0.1) | 0, Math.trunc(-hp / 3));
console.log(Number((0.1 + 0.2).toFixed(2)), +(2.345).toFixed(2), +(1.005 * 100).toFixed(0), Math.round(1.005 * 100) / 100);
