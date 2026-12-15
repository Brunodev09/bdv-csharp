// snake game with greedy AI, seeded food placement, collision detection using Set of keys
const W = 12, H = 8;
let seed = 2026;
const rnd = (n: number) => { seed = (seed * 9301 + 49297) % 233280; return Math.floor((seed / 233280) * n); };
let snake: [number, number][] = [[3, 3], [2, 3], [1, 3]];
const key = (x: number, y: number) => y * W + x;
const occupied = () => new Set(snake.map(([x, y]) => key(x, y)));
const placeFood = (): [number, number] => { const occ = occupied(); for (;;) { const f: [number, number] = [rnd(W), rnd(H)]; if (!occ.has(key(...f))) return f; } };
let food = placeFood(), eaten = 0, steps = 0;
const dirs: [number, number][] = [[1, 0], [0, 1], [-1, 0], [0, -1]];
while (steps < 300) {
  steps++;
  const [hx, hy] = snake[0];
  const occ = occupied();
  const options = dirs.map(([dx, dy]) => [hx + dx, hy + dy] as [number, number])
    .filter(([x, y]) => x >= 0 && y >= 0 && x < W && y < H && !occ.has(key(x, y)))
    .sort((a, b) => Math.abs(a[0] - food[0]) + Math.abs(a[1] - food[1]) - (Math.abs(b[0] - food[0]) + Math.abs(b[1] - food[1])));
  if (!options.length) { console.log('trapped at step', steps); break; }
  const nh = options[0];
  snake.unshift(nh);
  if (nh[0] === food[0] && nh[1] === food[1]) { eaten++; if (snake.length >= W * H - 1) break; food = placeFood(); if (eaten % 4 === 0) console.log(`step ${steps} eaten ${eaten} len ${snake.length} food ${food}`); }
  else snake.pop();
}
const grid = Array.from({ length: H }, () => new Array<string>(W).fill('.'));
snake.forEach(([x, y], i) => { grid[y][x] = i === 0 ? '@' : 'o'; });
grid[food[1]][food[0]] = '*';
console.log(grid.map(r => r.join('')).join('\n'));
console.log('eaten', eaten, 'steps', steps, 'len', snake.length);
