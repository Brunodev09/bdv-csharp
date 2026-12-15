// numeric enums: auto-increment, explicit values, reverse mapping, computed members
enum Dir { Up, Down, Left = 10, Right }
enum Flags { None = 0, A = 1 << 0, B = 1 << 1, C = 1 << 2, AB = A | B, All = A | B | C }
enum Neg { M = -2, N, O, P = 5 * 2, Q }
console.log(Dir.Up, Dir.Down, Dir.Left, Dir.Right, Dir[0], Dir[1], Dir[10], Dir[11], Dir[2], Dir[Dir.Right]);
console.log(Flags.AB, Flags.All, Flags[3], Flags[7], (Flags.A | Flags.C) & Flags.C, Flags[Flags.B]);
console.log(Neg.M, Neg.N, Neg.O, Neg.P, Neg.Q, Neg[-1], Neg[11]);
const d: Dir = Dir.Left;
console.log(d === Dir.Left, d > Dir.Down, d + 1, `${d}`, String(Dir.Right), typeof Dir.Up);
let f = Flags.None;
f |= Flags.A; f |= Flags.C;
console.log(f, (f & Flags.B) !== 0, (f & Flags.C) !== 0, Flags[f] ?? 'unnamed', f.toString(2));
const moves = [Dir.Up, Dir.Right, Dir.Right, Dir.Down, Dir.Left];
console.log(moves.map(m => Dir[m]).join(' '), moves.filter(m => m >= Dir.Left).length);
const delta: Record<Dir, [number, number]> = { [Dir.Up]: [0, -1], [Dir.Down]: [0, 1], [Dir.Left]: [-1, 0], [Dir.Right]: [1, 0] };
let x = 0, y = 0;
for (const m of moves) { x += delta[m][0]; y += delta[m][1]; }
console.log(x, y, JSON.stringify(delta));
console.log(Dir['Up' as keyof typeof Dir], Object.keys(Dir).join(), Object.values(Dir).join());
