// Typed-array stores at int indices (tsnet: an int value is stored without a double round trip, an element copied
// between arrays of the same type moves as is) — wrapping, clamping, rounding, out-of-range reads and writes, and the
// value of the assignment expression must stay JS's.

// 1. int values into every element type (wrap / clamp / round to float32), indices past either end ignored
const i8 = new Int8Array(4), u8 = new Uint8Array(4), c8 = new Uint8ClampedArray(4), i16 = new Int16Array(4), u16 = new Uint16Array(4);
const i32 = new Int32Array(4), u32 = new Uint32Array(4), f32 = new Float32Array(4), f64 = new Float64Array(4);
const vals = [200, -1, 300, 16777217];
for (let k = -1; k <= 4; k++) {
  const v = vals[(k + 4) % 4] * (k === 2 ? -1 : 1);
  i8[k] = v; u8[k] = v; c8[k] = v; i16[k] = v * 300; u16[k] = v * 300; i32[k] = v * 100; u32[k] = v; f32[k] = v; f64[k] = v * 3;
}
console.log([...i8].join(), [...u8].join(), [...c8].join(), [...i16].join(), [...u16].join());
console.log([...i32].join(), [...u32].join(), [...f32].join(), [...f64].join());
// the value of a store expression is the assigned value, not the converted element
let last = 0;
for (let k = 0; k < 3; k++) last = (u8[k] = 250 + k * 5);
console.log(last, [...u8].join(), (i8[1] = 129), i8[1], (c8[0] = -7), c8[0]);

// 2. element moves between arrays of the same type: as is, and undefined (out of range) converted on store
const a = new Int32Array([1, -2, 2147483647, -2147483648]);
const b = new Int32Array(5);
for (let k = 0; k < 5; k++) b[k] = a[k];            // a[4] is undefined → 0
for (let k = 0; k < 4; k++) b[k + 3] = a[k];        // b[5], b[6] out of range: ignored
console.log([...b].join());
const fa = new Float32Array([1.5, -0, NaN, 3.4028234663852886e38]);
const fb = new Float32Array(6);
for (let k = 0; k < 6; k++) fb[k] = fa[k];
console.log([...fb].join(), Object.is(fb[1], -0), Number.isNaN(fb[4]));
const ua = new Uint32Array([4294967295, 2147483648, 7]);
const ub = new Uint32Array(3);
let moved = 0;
for (let k = 0; k < 3; k++) moved += (ub[2 - k] = ua[k]);
console.log([...ub].join(), moved, (ub[0] = ua[9]), ub[0]);
const ca = new Uint8ClampedArray([255, 0, 128]);
const cb = new Uint8ClampedArray(4);
for (let k = 0; k < 4; k++) cb[k] = ca[k];
console.log([...cb].join());

// 3. in-place moves (a heap sift) with negative / overflowing indices around them
const heap = new Int32Array(8), keys = new Float64Array(8);
let n = 0;
function push(id: number, key: number) {
  let c = n++;
  while (c > 0) { const p = (c - 1) >> 1; if (keys[p] <= key) break; heap[c] = heap[p]; keys[c] = keys[p]; c = p; }
  heap[c] = id; keys[c] = key;
}
for (let k = 0; k < 8; k++) push(k * 11, ((k * 37) % 10) - 4.5);
console.log([...heap].join(), [...keys].join());
const t = new Int16Array(3);
for (let k = -3; k < 6; k++) t[k] = t[k - 1] + 1;    // reads before the start are undefined → NaN + 1 → 0 stored
console.log([...t].join());
