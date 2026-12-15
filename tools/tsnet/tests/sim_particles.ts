// particle system with object pooling, gravity, lifetimes, float accumulation; summaries per frame
interface P { x: number; y: number; vx: number; vy: number; life: number; active: boolean }
let seed = 42;
const rnd = () => { seed ^= seed << 13; seed ^= seed >>> 17; seed ^= seed << 5; return (seed >>> 0) / 4294967296; };
const pool: P[] = [];
let created = 0, reused = 0;
function emit(x: number, y: number) {
  let p = pool.find(q => !q.active);
  if (p) reused++; else { p = { x: 0, y: 0, vx: 0, vy: 0, life: 0, active: false }; pool.push(p); created++; }
  const a = rnd() * Math.PI * 2, s = 1 + rnd() * 3;
  Object.assign(p, { x, y, vx: Math.cos(a) * s, vy: Math.sin(a) * s - 2, life: 0.5 + rnd(), active: true });
}
const dt = 1 / 60;
for (let frame = 1; frame <= 120; frame++) {
  if (frame <= 60) for (let i = 0; i < 3; i++) emit(0, 0);
  for (const p of pool) {
    if (!p.active) continue;
    p.vy += 9.8 * dt; p.x += p.vx * dt; p.y += p.vy * dt; p.life -= dt;
    if (p.y > 3) { p.y = 3; p.vy *= -0.5; }
    if (p.life <= 0) p.active = false;
  }
  if (frame % 20 === 0) {
    const act = pool.filter(p => p.active);
    const cx = act.reduce((s, p) => s + p.x, 0) / (act.length || 1), cy = act.reduce((s, p) => s + p.y, 0) / (act.length || 1);
    console.log(frame, act.length, cx.toFixed(4), cy.toFixed(4), Math.max(...act.map(p => p.y), -Infinity).toFixed(3));
  }
}
console.log('pool', pool.length, 'created', created, 'reused', reused);
