// card game: deck building, seeded shuffle, dealing, hand evaluation (poker-lite), scoring rounds
const SUITS = ['♠', '♥', '♦', '♣'], RANKS = ['2', '3', '4', '5', '6', '7', '8', '9', 'T', 'J', 'Q', 'K', 'A'];
type Card = { r: number; s: number };
let seed = 424242;
const rnd = () => { seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5; return (seed >>> 0) / 4294967296; };
const deck = (): Card[] => SUITS.flatMap((_, s) => RANKS.map((_, r) => ({ r, s })));
const shuffle = (d: Card[]) => { for (let i = d.length - 1; i > 0; i--) { const j = Math.floor(rnd() * (i + 1)); [d[i], d[j]] = [d[j], d[i]]; } return d; };
const str = (c: Card) => RANKS[c.r] + SUITS[c.s];
function evaluate(hand: Card[]): [number, string] {
  const counts = new Map<number, number>();
  for (const c of hand) counts.set(c.r, (counts.get(c.r) ?? 0) + 1);
  const groups = [...counts.values()].sort((a, b) => b - a);
  const ranks = hand.map(c => c.r).sort((a, b) => a - b);
  const flush = hand.every(c => c.s === hand[0].s);
  const straight = counts.size === 5 && (ranks[4] - ranks[0] === 4 || ranks.join() === '0,1,2,3,12');
  if (straight && flush) return [8, 'straight flush'];
  if (groups[0] === 4) return [7, 'four of a kind'];
  if (groups[0] === 3 && groups[1] === 2) return [6, 'full house'];
  if (flush) return [5, 'flush'];
  if (straight) return [4, 'straight'];
  if (groups[0] === 3) return [3, 'three of a kind'];
  if (groups[0] === 2 && groups[1] === 2) return [2, 'two pair'];
  if (groups[0] === 2) return [1, 'pair'];
  return [0, 'high card ' + RANKS[ranks[4]]];
}
const players = ['north', 'east', 'south', 'west'];
const totals = new Map(players.map(p => [p, 0]));
const tally = new Map<string, number>();
for (let round = 1; round <= 40; round++) {
  const d = shuffle(deck());
  const hands = players.map((p, i) => ({ p, h: d.slice(i * 5, i * 5 + 5) }));
  const scored = hands.map(({ p, h }) => ({ p, h, e: evaluate(h) }));
  for (const s of scored) tally.set(s.e[1].startsWith('high') ? 'high card' : s.e[1], (tally.get(s.e[1].startsWith('high') ? 'high card' : s.e[1]) ?? 0) + 1);
  const best = scored.reduce((a, b) => (b.e[0] > a.e[0] ? b : a));
  totals.set(best.p, totals.get(best.p)! + best.e[0] + 1);
  if (round <= 3 || best.e[0] >= 4) console.log(`round ${round}: ${scored.map(s => `${s.p}[${s.h.map(str).join(' ')}]=${s.e[1]}`).join(' ; ')}`);
}
console.log([...totals].map(([p, t]) => `${p}:${t}`).join(' '));
console.log([...tally].sort((a, b) => b[1] - a[1]).map(([k, v]) => `${k}=${v}`).join(', '));
