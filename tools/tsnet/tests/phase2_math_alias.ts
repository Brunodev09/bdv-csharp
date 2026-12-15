// tsnet phase 2 (Nova Roma, Delvehold): `export const { sin, cos, PI } = Math` — the functions called, the constants as values
import { sin, cos, abs, min, max, PI, TAU, SQRT2, E } from './phase2_math_alias/anim';
const xs = [0, 0.25, 0.5, 1].map(t => Math.round(sin(t * PI) * 1000) / 1000);
console.log(xs.join(','), cos(PI), abs(-2), min(3, 1, 2), max(1, 5));
const k = PI / 2, half = TAU / 2 === PI;
console.log(k.toFixed(6), half, SQRT2.toFixed(5), E.toFixed(5));
