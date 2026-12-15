// Speculative integer versions (tsnet emits an int-typed copy of a block guarded by "these values are small
// non-negative integers", and the original otherwise) and integer flow analysis: every result must equal JS's,
// whichever copy runs — integers, fractions, negatives, -0, NaN, huge values, fields cached in leaf methods.

// 1. a grid walk: params and grid sizes guarded, loop-body consts guarded
function gridSum(cells: Uint8Array, w: number, h: number, sx: number, sy: number, r: number): number {
  let total = 0, seen = 0;
  for (let y = sy - r; y <= sy + r; y++) {
    for (let x = sx - r; x <= sx + r; x++) {
      if (x < 0 || y < 0 || x >= w || y >= h) continue;
      const i = y * w + x;
      const cx = i % w, cy = (i / w) | 0;
      total += cells[i] * (cx + 1) + cy;
      seen++;
    }
  }
  return total * 1000 + seen;
}
const W = 13, H = 9;
const cells = new Uint8Array(W * H);
for (let i = 0; i < cells.length; i++) cells[i] = (i * 37) % 11;
console.log(gridSum(cells, W, H, 4, 3, 2), gridSum(cells, W, H, 0, 0, 3), gridSum(cells, W, H, 12, 8, 1));
console.log(gridSum(cells, W, H, 4.5, 3, 2), gridSum(cells, W, H, -1, 3, 2), gridSum(cells, W, H, 4, 3, 2.5), gridSum(cells, 13.5, H, 4, 3, 1));
console.log(gridSum(cells, W, H, -0, 0, 1), gridSum(cells, W, H, NaN, 3, 1), gridSum(cells, W, H, 1e10, 3, 1), gridSum(cells, 2 ** 31, H, 4, 3, 1));

// 2. fractions next to ints: x + w / 2 is not an integer; (a / b) | 0 and Math.floor(a / b) are
function centers(n: number, fw: number): string {
  const out: string[] = [];
  for (let x = 0; x < n; x++) {
    const mx = x + fw / 2;
    const q = (x / fw) | 0, f = Math.floor(x / fw), t = Math.trunc(x / fw), c = Math.ceil(x / fw), rd = Math.round(x / fw);
    out.push(`${mx}:${q}:${f}:${t}:${c}:${rd}`);
  }
  return out.join(' ');
}
console.log(centers(5, 2), '|', centers(4, 3), '|', centers(3, 1));
console.log(centers(3, -2), '|', centers(3, 0), '|', centers(2, 0.5));
const neg = (a: number, b: number) => [(a / b) | 0, Math.floor(a / b), Math.trunc(a / b), Object.is(Math.floor(a / b), -0), Object.is(Math.ceil(a / b), -0)].join(',');
console.log(neg(-7, 2), neg(7, -2), neg(-1, 3), neg(0, -5), neg(5, 0), neg(2147483647, 1), neg(-2147483648, -1));

// 3. a binary heap in typed arrays with a count field (leaf methods: the field is cached in an int local)
class Heap {
  idx = new Int32Array(4); key = new Float32Array(4); n = 0;
  push(i: number, k: number) {
    if (this.n >= this.idx.length) {
      const ni = new Int32Array(this.idx.length * 2); ni.set(this.idx); this.idx = ni;
      const nk = new Float32Array(this.key.length * 2); nk.set(this.key); this.key = nk;
    }
    let c = this.n++;
    while (c > 0) {
      const p = (c - 1) >> 1;
      if (this.key[p] <= k) break;
      this.idx[c] = this.idx[p]; this.key[c] = this.key[p]; c = p;
    }
    this.idx[c] = i; this.key[c] = k;
  }
  pop(): number {
    const top = this.idx[0];
    const li = this.idx[--this.n], lk = this.key[this.n];
    let c = 0;
    for (;;) {
      let l = c * 2 + 1;
      if (l >= this.n) break;
      if (l + 1 < this.n && this.key[l + 1] < this.key[l]) l++;
      if (this.key[l] >= lk) break;
      this.idx[c] = this.idx[l]; this.key[c] = this.key[l]; c = l;
    }
    this.idx[c] = li; this.key[c] = lk;
    return top;
  }
}
const hp = new Heap();
const order: number[] = [];
for (let i = 0; i < 40; i++) hp.push(i, ((i * 7919) % 101) / 7);
for (let i = 0; i < 15; i++) order.push(hp.pop());
for (let i = 40; i < 50; i++) hp.push(i, i % 3 === 0 ? -i : i / 3);
while (hp.n > 0) order.push(hp.pop());
console.log(order.join(','), hp.n);
// the count field set to a non-integer from outside: the int copy must not run, the original keeps JS semantics
const odd = new Heap();
odd.push(5, 1); odd.push(6, 0.5);
odd.n = 1.5;
console.log(odd.pop(), odd.n, odd.pop(), odd.n, odd.pop(), odd.n);
const neg2 = new Heap();
neg2.n = -1;
console.log(neg2.pop(), neg2.n);
neg2.n = 0;
console.log(neg2.pop(), neg2.n, Number.isNaN(neg2.pop()));

// 4. a method that writes the same field through another reference is not cached
class Counter {
  n = 0;
  other: Counter | null = null;
  bump(times: number) {
    for (let i = 0; i < times; i++) {
      this.n++;
      if (this.other) this.other.n += 10;   // may be this very object
    }
    return this.n;
  }
}
const ca = new Counter(); ca.other = ca;
const cb = new Counter(); const cc = new Counter(); cb.other = cc;
console.log(ca.bump(3), cb.bump(3), cc.n);

// 5. loop-body speculation: a value read per iteration (from an array of mixed numbers)
function digest(vals: number[], w: number): number {
  let h = 0;
  for (let k = 0; k < vals.length; k++) {
    const v = vals[k];
    const col = v % w, row = (v / w) | 0;
    h = (Math.imul(h, 31) + col * 7 + row) | 0;
  }
  return h;
}
console.log(digest([0, 1, 2, 17, 255, 1000], 16), digest([3.5, -4, -0, 2 ** 40, NaN, 7], 16), digest([5, 6], 0));

// 6. counters that leave int32 inside a speculated region keep counting exactly
function walk(start: number, steps: number): number {
  let x = start;
  for (let i = 0; i < steps; i++) x = x * 2 + 1;
  return x;
}
console.log(walk(1, 10), walk(1, 40), walk(3, 31), walk(0.5, 3), walk(-1, 5));

// 7. plain assignments to a cached field (statement and expression forms) write through to the object
class Ring {
  n = 0; arr = new Int32Array(8);
  fill(k: number) { for (let i = 0; i < k; i++) { this.n = this.n + 2; this.arr[this.n % 8] = i; } return this.n; }
  drain(k: number) { let s = 0; while (this.n < k) { s += this.arr[this.n % 8]; this.n = this.n + 1; } return s; }
  jump(k: number) { let last = 0; for (let i = 0; i < k; i++) last = (this.n = this.n * 2 + i); return last + this.n; }
}
const rg = new Ring();
console.log(rg.fill(3), rg.n, rg.drain(20), rg.n, rg.fill(2), rg.n, rg.jump(3), rg.n);
rg.n = 1.5;
console.log(rg.fill(2), rg.n, rg.drain(9), rg.n, rg.jump(2), rg.n);
rg.n = 2 ** 30;
console.log(rg.jump(3), rg.n, rg.fill(1), rg.n);

// 8. constant number tables (module const arrays of number constants nothing writes) read at in-range int indices
const STEP_X = [1, -1, 0, 0, 1, 1, -1, -1];
const WEIGHT = [1, 1, 1, 1, Math.SQRT2, Math.SQRT2, -0, 0.1 + 0.2 > 0.3 ? 2 : 3];   // the last two: -0 and a non-constant
const SCALE = [0.5, -2.25, Math.PI, 1e21, 5e-324];
let acc8 = 0;
for (let d = 0; d < 8; d++) acc8 += STEP_X[d] * WEIGHT[d] + SCALE[d % 5];
console.log(acc8, Object.is(WEIGHT[6], -0), 1 / WEIGHT[6], WEIGHT[7], SCALE[4] / 2, STEP_X[8] ?? 'u', SCALE[-1 + 1]);
for (let k = 0; k < 6; k++) console.log(k, SCALE[k], WEIGHT[k + 2], STEP_X[k] * 3);

// 9. index → (x, y) → index again: (i / w) | 0 times w stays within i (and huge / negative / fractional inputs keep JS's results)
function roundTrip(idx: number[], w: number): string {
  const out: number[] = [];
  for (const i of idx) {
    const x = i % w, y = (i / w) | 0, fy = Math.floor(i / w);
    out.push(y * w + x, fy * w + x, w * y - i, (y + 1) * w);
  }
  return out.join(',');
}
console.log(roundTrip([0, 5, 17, 99, 160 * 160 - 1], 160), '|', roundTrip([7, 8], 1), '|', roundTrip([2 ** 31 + 5, 2 ** 40 + 3], 7));
console.log(roundTrip([-5, 3.5], 4), '|', roundTrip([10], 2.5), '|', roundTrip([10], 0), '|', roundTrip([2 ** 31 - 1], 3));
function rowsums(start: number, end: number, w: number): number {
  let s = 0;
  for (let i = start; i < end; i++) {
    const cx = i % w, cy = (i / w) | 0;
    const back = cy * w + cx, below = (cy + 1) * w + cx, up = cy * w - w + cx;
    s += back - i + below * 3 + up;
  }
  return s;
}
console.log(rowsums(0, 50, 7), rowsums(1000, 1100, 160), rowsums(0, 10, 1), rowsums(2 ** 31 - 20, 2 ** 31 + 5, 3), rowsums(-5, 5, 4), rowsums(0.5, 4, 2), rowsums(3, 9, 2.5));
