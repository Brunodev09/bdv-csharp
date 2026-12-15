// leaderboard: Map of player ids, score updates, dense/standard ranking with ties, top-N, rank changes
let seed = 31337;
const rnd = (n: number) => { seed = (Math.imul(seed ^ (seed >>> 15), 0x2c1b3c6d) + 0x297a2d39) >>> 0; return seed % n; };
const names = ['ann', 'bob', 'cid', 'dee', 'eve', 'fay', 'gus', 'hal', 'ivy', 'jon'];
const scores = new Map<string, number>(names.map(n => [n, 0]));
let prevRank = new Map<string, number>();
function ranking() {
  const list = [...scores].sort((a, b) => b[1] - a[1] || (a[0] < b[0] ? -1 : 1));
  const std = new Map<string, number>(), dense = new Map<string, number>();
  let d = 0;
  list.forEach(([n, s], i) => {
    const tieWithPrev = i > 0 && list[i - 1][1] === s;
    std.set(n, tieWithPrev ? std.get(list[i - 1][0])! : i + 1);
    if (!tieWithPrev) d++;
    dense.set(n, d);
  });
  return { list, std, dense };
}
for (let round = 1; round <= 6; round++) {
  for (let k = 0; k < 8; k++) { const n = names[rnd(names.length)]; scores.set(n, scores.get(n)! + [10, 10, 25, 50][rnd(4)]); }
  const { list, std, dense } = ranking();
  const moves = list.map(([n]) => { const p = prevRank.get(n); const c = std.get(n)!; return p === undefined ? '' : c < p ? `${n}+${p - c}` : c > p ? `${n}-${c - p}` : ''; }).filter(Boolean);
  console.log(`R${round} top3: ${list.slice(0, 3).map(([n, s]) => `${std.get(n)}.${n}(${s})`).join(' ')} | dense max ${Math.max(...dense.values())} | moves ${moves.join(',') || '-'}`);
  prevRank = std;
}
const { list, std } = ranking();
console.log(list.map(([n, s]) => `${std.get(n)}:${n}:${s}`).join(' '));
const buckets = new Map<number, string[]>();
for (const [n, s] of scores) { const b = Math.floor(s / 50) * 50; (buckets.get(b) ?? buckets.set(b, []).get(b)!).push(n); }
console.log([...buckets.entries()].sort((a, b) => a[0] - b[0]).map(([b, ns]) => `${b}+:${ns.sort().join('/')}`).join(' '));
