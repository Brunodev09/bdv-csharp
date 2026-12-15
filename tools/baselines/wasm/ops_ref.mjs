// ops_ref.mjs: a WebAssembly test module of every numeric operator (one exported function per opcode, operands as
// parameters) plus memory / control-flow probes, and Node's results on edge-case operands, for tools/check_wasm.cs.
// Writes ops.wasm and ops_ref.json. Results: i32 as number, i64 as decimal string, floats as their bit pattern (hex) —
// NaNs as "nan" (payloads differ between engines, wasm leaves them nondeterministic) — and "trap:<message>" for traps.
//   node tools/baselines/wasm/ops_ref.mjs
import fs from 'node:fs';
import path from 'node:path';
const here = path.dirname(new URL(import.meta.url).pathname);
const I32 = 0x7f, I64 = 0x7e, F32 = 0x7d, F64 = 0x7c;
const leb = (n) => { const o = []; n = BigInt(n); for (;;) { let b = Number(n & 0x7fn); n >>= 7n; if ((n === 0n && !(b & 0x40)) || (n === -1n && (b & 0x40))) { o.push(b); return o; } o.push(b | 0x80); } };
const uleb = (n) => { const o = []; do { let b = n & 0x7f; n >>>= 7; if (n) b |= 0x80; o.push(b); } while (n); return o; };
const str = (s) => [...uleb(s.length), ...Buffer.from(s)];
const vec = (items) => [...uleb(items.length), ...items.flat()];
const section = (id, body) => [id, ...uleb(body.length), ...body];
// ops: [name, opcode bytes, params, result]
const ops = [];
const bin = (t, names, base) => names.forEach((n, i) => n && ops.push([n, [base + i], [t, t], n.match(/eq|ne|lt|gt|le|ge/) && !n.includes('neg') ? I32 : t]));
const T = { i32: I32, i64: I64, f32: F32, f64: F64 };
// comparisons
['i32', 'i64'].forEach((ty, k) => {
  ops.push([ty + '.eqz', [k ? 0x50 : 0x45], [T[ty]], I32]);
  ['eq', 'ne', 'lt_s', 'lt_u', 'gt_s', 'gt_u', 'le_s', 'le_u', 'ge_s', 'ge_u'].forEach((n, i) => ops.push([ty + '.' + n, [(k ? 0x51 : 0x46) + i], [T[ty], T[ty]], I32]));
});
['f32', 'f64'].forEach((ty, k) => ['eq', 'ne', 'lt', 'gt', 'le', 'ge'].forEach((n, i) => ops.push([ty + '.' + n, [(k ? 0x61 : 0x5b) + i], [T[ty], T[ty]], I32])));
['i32', 'i64'].forEach((ty, k) => {
  const b = k ? 0x79 : 0x67;
  ['clz', 'ctz', 'popcnt'].forEach((n, i) => ops.push([ty + '.' + n, [b + i], [T[ty]], T[ty]]));
  ['add', 'sub', 'mul', 'div_s', 'div_u', 'rem_s', 'rem_u', 'and', 'or', 'xor', 'shl', 'shr_s', 'shr_u', 'rotl', 'rotr'].forEach((n, i) => ops.push([ty + '.' + n, [b + 3 + i], [T[ty], T[ty]], T[ty]]));
});
['f32', 'f64'].forEach((ty, k) => {
  const b = k ? 0x99 : 0x8b;
  ['abs', 'neg', 'ceil', 'floor', 'trunc', 'nearest', 'sqrt'].forEach((n, i) => ops.push([ty + '.' + n, [b + i], [T[ty]], T[ty]]));
  ['add', 'sub', 'mul', 'div', 'min', 'max', 'copysign'].forEach((n, i) => ops.push([ty + '.' + n, [b + 7 + i], [T[ty], T[ty]], T[ty]]));
});
const conv = [['i32.wrap_i64', 0xa7, I64, I32], ['i32.trunc_f32_s', 0xa8, F32, I32], ['i32.trunc_f32_u', 0xa9, F32, I32], ['i32.trunc_f64_s', 0xaa, F64, I32], ['i32.trunc_f64_u', 0xab, F64, I32],
  ['i64.extend_i32_s', 0xac, I32, I64], ['i64.extend_i32_u', 0xad, I32, I64], ['i64.trunc_f32_s', 0xae, F32, I64], ['i64.trunc_f32_u', 0xaf, F32, I64], ['i64.trunc_f64_s', 0xb0, F64, I64], ['i64.trunc_f64_u', 0xb1, F64, I64],
  ['f32.convert_i32_s', 0xb2, I32, F32], ['f32.convert_i32_u', 0xb3, I32, F32], ['f32.convert_i64_s', 0xb4, I64, F32], ['f32.convert_i64_u', 0xb5, I64, F32], ['f32.demote_f64', 0xb6, F64, F32],
  ['f64.convert_i32_s', 0xb7, I32, F64], ['f64.convert_i32_u', 0xb8, I32, F64], ['f64.convert_i64_s', 0xb9, I64, F64], ['f64.convert_i64_u', 0xba, I64, F64], ['f64.promote_f32', 0xbb, F32, F64],
  ['i32.reinterpret_f32', 0xbc, F32, I32], ['i64.reinterpret_f64', 0xbd, F64, I64], ['f32.reinterpret_i32', 0xbe, I32, F32], ['f64.reinterpret_i64', 0xbf, I64, F64],
  ['i32.extend8_s', 0xc0, I32, I32], ['i32.extend16_s', 0xc1, I32, I32], ['i64.extend8_s', 0xc2, I64, I64], ['i64.extend16_s', 0xc3, I64, I64], ['i64.extend32_s', 0xc4, I64, I64]];
conv.forEach(([n, op, p, r]) => ops.push([n, [op], [p], r]));
[['i32.trunc_sat_f32_s', F32, I32], ['i32.trunc_sat_f32_u', F32, I32], ['i32.trunc_sat_f64_s', F64, I32], ['i32.trunc_sat_f64_u', F64, I32],
 ['i64.trunc_sat_f32_s', F32, I64], ['i64.trunc_sat_f32_u', F32, I64], ['i64.trunc_sat_f64_s', F64, I64], ['i64.trunc_sat_f64_u', F64, I64]].forEach(([n, p, r], i) => ops.push([n, [0xfc, i], [p], r]));
// memory: load/store round trips at an address + offset (memory of 1 page, growable to 3)
const mem = [['i32.load8_s', 0x2c, I32], ['i32.load8_u', 0x2d, I32], ['i32.load16_s', 0x2e, I32], ['i32.load16_u', 0x2f, I32], ['i32.load', 0x28, I32],
  ['i64.load8_s', 0x30, I64], ['i64.load8_u', 0x31, I64], ['i64.load16_s', 0x32, I64], ['i64.load16_u', 0x33, I64], ['i64.load32_s', 0x34, I64], ['i64.load32_u', 0x35, I64], ['i64.load', 0x29, I64],
  ['f32.load', 0x2a, F32], ['f64.load', 0x2b, F64]];
// types: one per distinct signature
const sigs = [], sigKey = (p, r) => p.join(',') + '>' + r;
const typeOf = (p, r) => { const k = sigKey(p, r); let i = sigs.findIndex(s => s.k === k); if (i < 0) { sigs.push({ k, p, r }); i = sigs.length - 1; } return i; };
const funcs = [];   // {name, type, body}
for (const [name, opb, params, result] of ops) funcs.push({ name, type: typeOf(params, [result]), body: [...params.flatMap((_, i) => [0x20, i]), ...opb] });
for (const [name, op, t] of mem) funcs.push({ name: 'mem.' + name, type: typeOf([I32], [t]), body: [0x20, 0, op, 0, ...uleb(3)] });   // load at addr + 3
funcs.push({ name: 'mem.store64', type: typeOf([I32, I64], []), body: [0x20, 0, 0x20, 1, 0x37, 0, ...uleb(3)] });
funcs.push({ name: 'mem.store8', type: typeOf([I32, I32], []), body: [0x20, 0, 0x20, 1, 0x3a, 0, 0] });
funcs.push({ name: 'mem.store16', type: typeOf([I32, I32], []), body: [0x20, 0, 0x20, 1, 0x3b, 0, 0] });
funcs.push({ name: 'mem.size', type: typeOf([], [I32]), body: [0x3f, 0] });
funcs.push({ name: 'mem.grow', type: typeOf([I32], [I32]), body: [0x20, 0, 0x40, 0] });
funcs.push({ name: 'mem.fill', type: typeOf([I32, I32, I32], []), body: [0x20, 0, 0x20, 1, 0x20, 2, 0xfc, 11, 0] });
funcs.push({ name: 'mem.copy', type: typeOf([I32, I32, I32], []), body: [0x20, 0, 0x20, 1, 0x20, 2, 0xfc, 10, 0, 0] });
// control flow: sum 1..n with a loop + br_if; br_table dispatch with block results; select; recursion (fib); call_indirect
funcs.push({ name: 'ctl.sum', type: typeOf([I32], [I32]), locals: [[1, I32]], body: [
  0x02, 0x40, 0x03, 0x40, 0x20, 0, 0x45, 0x0d, 1, 0x20, 1, 0x20, 0, 0x6a, 0x21, 1, 0x20, 0, 0x41, 1, 0x6b, 0x21, 0, 0x0c, 0, 0x0b, 0x0b, 0x20, 1] });
funcs.push({ name: 'ctl.table', type: typeOf([I32], [I32]), body: [
  0x02, I32, 0x02, I32, 0x02, I32, 0x41, 10, 0x20, 0, 0x0e, 2, 0, 1, 2, 0x0b, 0x41, 1, 0x6a, 0x0b, 0x41, 2, 0x6a, 0x0b] });
funcs.push({ name: 'ctl.select', type: typeOf([I32, I32, I32], [I32]), body: [0x20, 0, 0x20, 1, 0x20, 2, 0x1b] });
const fibIndex = funcs.length;
funcs.push({ name: 'ctl.fib', type: typeOf([I32], [I32]), body: [
  0x20, 0, 0x41, 2, 0x48, 0x04, I32, 0x20, 0, 0x05, 0x20, 0, 0x41, 1, 0x6b, 0x10, ...uleb(fibIndex), 0x20, 0, 0x41, 2, 0x6b, 0x10, ...uleb(fibIndex), 0x6a, 0x0b] });
funcs.push({ name: 'ctl.indirect', type: typeOf([I32, I32], [I32]), body: [0x41, 7, 0x20, 1, 0x20, 0, 0x11, ...uleb(typeOf([I32, I32], [I32])), 0] });
funcs.push({ name: 'ctl.unreachable', type: typeOf([], [I32]), body: [0x00] });
funcs.push({ name: 'ctl.if_noelse', type: typeOf([I32], [I32]), locals: [[1, I32]], body: [0x41, 5, 0x21, 1, 0x20, 0, 0x04, 0x40, 0x41, 9, 0x21, 1, 0x0b, 0x20, 1] });
funcs.push({ name: 'glob.counter', type: typeOf([I32], [I32]), body: [0x23, 0, 0x20, 0, 0x6a, 0x24, 0, 0x23, 0] });
// table: [i32.add, i32.sub, i32.mul, i64.add (wrong type)]
const elems = ['i32.add', 'i32.sub', 'i32.mul', 'i64.add'].map(n => funcs.findIndex(f => f.name === n));

const typeSec = vec(sigs.map(s => [0x60, ...vec(s.p.map(x => [x])), ...vec(s.r.map(x => [x]))]));
const funcSec = vec(funcs.map(f => uleb(f.type)));
const tableSec = vec([[0x70, 0x00, ...uleb(elems.length)]]);
const memSec = vec([[0x01, 1, 3]]);
const globSec = vec([[I32, 1, 0x41, ...leb(100), 0x0b]]);
const exportSec = vec([...funcs.map((f, i) => [...str(f.name), 0, ...uleb(i)]), [...str('memory'), 2, 0]]);
const elemSec = vec([[0x00, 0x41, 0, 0x0b, ...vec(elems.map(e => uleb(e)))]]);
const codeSec = vec(funcs.map(f => { const b = [...vec((f.locals ?? []).map(([n, t]) => [...uleb(n), t])), ...f.body, 0x0b]; return [...uleb(b.length), ...b]; }));
const dataSec = vec([[0x00, 0x41, 16, 0x0b, ...vec([...Buffer.from([0x81, 0xff, 0x7f, 0x80, 0x01, 0x02, 0x03, 0xfe, 0x40, 0x49, 0x0f, 0xdb, 0x3f, 0xc0, 0xde, 0xad])].map(x => [x]))]]);
const bytes = new Uint8Array([0, 0x61, 0x73, 0x6d, 1, 0, 0, 0, ...section(1, typeSec), ...section(3, funcSec), ...section(4, tableSec), ...section(5, memSec),
  ...section(6, globSec), ...section(7, exportSec), ...section(9, elemSec), ...section(10, codeSec), ...section(11, dataSec)]);
fs.writeFileSync(path.join(here, 'ops.wasm'), bytes);

// operands
const i32v = [0, 1, -1, 2, 31, 32, 33, 0x7fffffff, -0x80000000, 0x12345678, -7, 7, 3, 0xff, 0x80];
const i64v = [0n, 1n, -1n, 2n, 63n, 64n, 65n, 0x7fffffffffffffffn, -0x8000000000000000n, 0x123456789abcdefn, -7n, 7n, 3n, 0xffffffffn, 0x80000000n];
const f32v = [0, -0, 1, -1, 0.5, -0.5, 1.5, 2.5, -2.5, 3.7, Math.fround(1e-40), Infinity, -Infinity, NaN, 2147483647, 2147483648, -2147483649, 4294967296, Math.fround(1.8446744073709552e19), Math.fround(9.223372036854776e18), 3.4028234663852886e38];
const f64v = [0, -0, 1, -1, 0.5, -0.5, 1.5, 2.5, -2.5, 3.7, 5e-324, Infinity, -Infinity, NaN, 2147483647.9, 2147483648, -2147483648.9, -2147483649, 4294967295.5, 4294967296, 9223372036854775807, 18446744073709551616, 1.7976931348623157e308];
const vals = { [I32]: i32v, [I64]: i64v, [F32]: f32v, [F64]: f64v };
const bits = (t, v) => {
  if (t === I32) return v;
  if (t === I64) return BigInt.asIntN(64, v).toString();
  if (Number.isNaN(v)) return 'nan';
  const b = Buffer.alloc(8);
  if (t === F32) { b.writeFloatLE(v); return b.readUInt32LE(0).toString(16); }
  b.writeDoubleLE(v); return b.readBigUInt64LE(0).toString(16);
};
const inst = new WebAssembly.Instance(new WebAssembly.Module(bytes), {});
const E = inst.exports;
const out = {};
const run = (key, fn) => { try { out[key] = fn(); } catch (e) { out[key] = 'trap:' + (e instanceof WebAssembly.RuntimeError ? e.message : 'other ' + e.message); } };
for (const [name, , params, result] of ops) {
  const xs = vals[params[0]];
  if (params.length === 1) for (let i = 0; i < xs.length; i++) run(`${name}(${i})`, () => bits(result, E[name](xs[i])));
  else for (let i = 0; i < xs.length; i++) for (let j = 0; j < xs.length; j += (params[0] === I32 || params[0] === I64 ? 1 : 2)) run(`${name}(${i},${j})`, () => bits(result, E[name](xs[i], xs[j])));
}
for (const [name, , t] of mem) for (const a of [13, 16, 17, 65530, 65533, 65534, -1]) run(`mem.${name}(${a})`, () => bits(t, E['mem.' + name](a)));
run('mem.store64', () => { E['mem.store64'](100, -2n); E['mem.store8'](200, 0x1ff); E['mem.store16'](202, 0x12345); return [bits(I64, E['mem.i64.load'](97)), E['mem.i32.load16_u'](197), E['mem.i32.load'](199)].join(' '); });
run('mem.store_oob', () => E['mem.store64'](65530, 1n));
run('mem.grow', () => [E['mem.size'](), E['mem.grow'](1), E['mem.size'](), E['mem.grow'](5), E['mem.grow'](1), E['mem.size'](), bits(I32, E['mem.i32.load'](131069))].join(' '));
run('mem.fill_copy', () => { E['mem.fill'](300, 0xab, 10); E['mem.copy'](305, 16, 8); E['mem.copy'](17, 16, 5); return [E['mem.i32.load'](302), E['mem.i32.load'](306), E['mem.i64.load'](14).toString()].join(' '); });
run('mem.fill_oob', () => E['mem.fill'](196600, 1, 100));
for (const n of [0, 1, 10, 1000]) run(`ctl.sum(${n})`, () => E['ctl.sum'](n));
for (const n of [0, 1, 2, 3, 99, -1]) run(`ctl.table(${n})`, () => E['ctl.table'](n));
for (const c of [0, 1, -5]) run(`ctl.select(${c})`, () => E['ctl.select'](11, 22, c));
for (const n of [0, 1, 10, 20]) run(`ctl.fib(${n})`, () => E['ctl.fib'](n));
for (const i of [0, 1, 2, 3, 4, -1]) run(`ctl.indirect(${i})`, () => E['ctl.indirect'](i, 5));
run('ctl.unreachable', () => E['ctl.unreachable']());
for (const c of [0, 1]) run(`ctl.if_noelse(${c})`, () => E['ctl.if_noelse'](c));
run('glob.counter', () => [E['glob.counter'](5), E['glob.counter'](-20)].join(' '));
out.__vals = { i32: i32v, i64: i64v.map(String), f32: f32v.map(v => { const b = Buffer.alloc(4); b.writeFloatLE(v); return b.readUInt32LE(0).toString(16); }),
  f64: f64v.map(v => { const b = Buffer.alloc(8); b.writeDoubleLE(v); return b.readBigUInt64LE(0).toString(16); }) };
fs.writeFileSync(path.join(here, 'ops_ref.json'), JSON.stringify(out, null, 0));
console.log(Object.keys(out).length, 'results', bytes.length, 'bytes');
