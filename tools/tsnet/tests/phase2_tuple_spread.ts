// tsnet phase 2: fixed-length tuple spreads into positional parameters (array elements, locals, mixed with plain args)
function quad(tag: string, ax: number, ay: number, az: number, bx: number, by: number, bz: number, s = 1): string {
  return `${tag}:${(ax + ay + az) * s}/${(bx + by + bz) * s}`;
}
const pts: [number, number, number][] = [[1, 2, 3], [4, 5, 6]];
const P = (k: number): [number, number, number] => [k, k * 2, k * 3];
const f = (p: [number, number, number][], k: number) => quad('f', ...p[0], ...p[1], k);
console.log(quad('a', ...pts[0], ...pts[1]), f(pts, 2), quad('p', ...P(1), ...P(2)));
for (let i = 0; i < 2; i++) console.log(quad('i' + i, ...pts[i], ...pts[1 - i], i + 1));
