// minimax with alpha-beta on tic-tac-toe: full game self-play, node counts, move ordering determinism
type Cell = 'X' | 'O' | '.';
const LINES = [[0, 1, 2], [3, 4, 5], [6, 7, 8], [0, 3, 6], [1, 4, 7], [2, 5, 8], [0, 4, 8], [2, 4, 6]];
const winner = (b: Cell[]): Cell | null => { for (const [a, c, d] of LINES) if (b[a] !== '.' && b[a] === b[c] && b[a] === b[d]) return b[a]; return null; };
let nodes = 0;
function minimax(b: Cell[], turn: 'X' | 'O', alpha: number, beta: number, depth: number): number {
  nodes++;
  const w = winner(b);
  if (w) return w === 'X' ? 10 - depth : depth - 10;
  if (!b.includes('.')) return 0;
  for (let i = 0; i < 9; i++) {
    if (b[i] !== '.') continue;
    b[i] = turn;
    const s = minimax(b, turn === 'X' ? 'O' : 'X', alpha, beta, depth + 1);
    b[i] = '.';
    if (turn === 'X') alpha = Math.max(alpha, s); else beta = Math.min(beta, s);
    if (alpha >= beta) break;
  }
  return turn === 'X' ? alpha : beta;
}
function best(b: Cell[], turn: 'X' | 'O'): number {
  let bi = -1, bs = turn === 'X' ? -Infinity : Infinity;
  for (let i = 0; i < 9; i++) { if (b[i] !== '.') continue; b[i] = turn; const s = minimax(b, turn === 'X' ? 'O' : 'X', -Infinity, Infinity, 1); b[i] = '.'; if (turn === 'X' ? s > bs : s < bs) { bs = s; bi = i; } }
  return bi;
}
for (const opening of [[], [4], [0], [1, 4]]) {
  const b: Cell[] = new Array<Cell>(9).fill('.');
  let turn: 'X' | 'O' = 'X';
  for (const m of opening) { b[m] = turn; turn = turn === 'X' ? 'O' : 'X'; }
  nodes = 0;
  const moves: number[] = [];
  while (!winner(b) && b.includes('.')) { const m = best(b, turn); moves.push(m); b[m] = turn; turn = turn === 'X' ? 'O' : 'X'; }
  console.log(`opening [${opening}] moves ${moves.join('')} result ${winner(b) ?? 'draw'} nodes ${nodes}`);
  console.log([0, 3, 6].map(r => b.slice(r, r + 3).join('')).join('/'));
}
