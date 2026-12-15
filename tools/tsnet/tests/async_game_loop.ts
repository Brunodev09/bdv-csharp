// fixed-timestep loop driven by chained setTimeout + awaits; only one timer pending at a time (deterministic)
interface Ball { x: number; y: number; vx: number; vy: number }
const balls: Ball[] = [{ x: 0, y: 10, vx: 2, vy: 0 }, { x: 5, y: 3, vx: -1, vy: 4 }];
const nextFrame = () => new Promise<void>(r => setTimeout(r, 2));
async function run(frames: number) {
  const dt = 1 / 30;
  const events: string[] = [];
  for (let f = 1; f <= frames; f++) {
    await nextFrame();
    for (const [i, b] of balls.entries()) {
      b.vy -= 9.8 * dt; b.x += b.vx * dt; b.y += b.vy * dt;
      if (b.y < 0) { b.y = -b.y * 0.5; b.vy = -b.vy * 0.7; events.push(`f${f}:bounce${i}`); }
    }
    if (f % 15 === 0) console.log(f, balls.map(b => `${b.x.toFixed(3)},${b.y.toFixed(3)}`).join(' | '));
    await Promise.resolve();
  }
  return events;
}
run(60).then(ev => console.log(ev.join(' ')));
