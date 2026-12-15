// Enum members with computed (run-time) values: evaluated in order with the module's code; members read each other
let calls = 0;
function next(): number { calls++; console.log('next() call', calls); return calls * 100; }
console.log('before the enum');
enum E { X = 'x'.length, Y = X + 10, Z = next(), W = 7, V = Z + W, U = Math.max(Y, 3) * 2 }
console.log('after the enum', calls);
console.log(E.X, E.Y, E.Z, E.W, E.V, E.U, E[11], E[100], E[7], E[999]);
console.log(Object.keys(E).join(','));
console.log(Object.values(E).join(','));
console.log(JSON.stringify(E));
console.log('Z' in E, E['V'], typeof E.Z);
const pick = (e: number) => e === E.Z ? 'z' : e === E.W ? 'w' : 'other';
console.log(pick(E.Z), pick(E.W), pick(E.X));
function sw(e: E): string {
  switch (e) {
    case E.X: return 'X';
    case E.Y: return 'Y';
    case E.Z: return 'Z';
    default: return '?';
  }
}
console.log(sw(E.X), sw(E.Y), sw(E.Z), sw(E.U));
for (const k in E) if (isNaN(Number(k))) console.log('key', k, (E as any)[k]);
// computed members in an exported enum, used from a function
export enum Flags { None = 0, A = 1 << 0, B = 1 << 1, AB = A | B, Mask = (1 << 4) - 1, Dyn = 'abc'.length << 4 }
console.log(Flags.AB, Flags.Mask, Flags.Dyn, Flags[48], (Flags.Dyn & Flags.Mask) === 0);
