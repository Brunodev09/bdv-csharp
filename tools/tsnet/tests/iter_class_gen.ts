// generator methods on classes (using this), iterable classes, generator-based state machines
class Grid {
  constructor(public w: number, public h: number, private cells: number[] = new Array(w * h).fill(0)) {}
  set(x: number, y: number, v: number) { this.cells[y * this.w + x] = v; return this; }
  *coords() { for (let y = 0; y < this.h; y++) for (let x = 0; x < this.w; x++) yield [x, y] as [number, number]; }
  *nonZero() { for (const [x, y] of this.coords()) { const v = this.cells[y * this.w + x]; if (v) yield { x, y, v }; } }
  *neighbors(x: number, y: number) { for (const [dx, dy] of [[0, -1], [1, 0], [0, 1], [-1, 0]]) { const nx = x + dx, ny = y + dy; if (nx >= 0 && ny >= 0 && nx < this.w && ny < this.h) yield [nx, ny]; } }
  [Symbol.iterator]() { return this.cells.values(); }
}
const g = new Grid(4, 3).set(1, 1, 5).set(3, 0, 2).set(0, 2, 7);
console.log([...g.nonZero()].map(c => `${c.x},${c.y}=${c.v}`).join(' '), [...g].join(''), [...g.coords()].length);
console.log([...g.neighbors(0, 0)].map(p => p.join(',')).join(' '), [...g.neighbors(1, 1)].length, [...g.neighbors(3, 2)].map(p => p.join(',')).join(' '));
class Countdown { constructor(private n: number) {} *[Symbol.iterator]() { while (this.n > 0) yield this.n--; } }
const cd = new Countdown(3);
console.log([...cd].join(), [...cd].length);
class Deck {
  private cards: string[] = [];
  constructor() { for (const s of 'SH') for (const r of 'A23') this.cards.push(r + s); }
  *deal(hands: number) { for (let i = 0; i < this.cards.length; i++) yield { hand: i % hands, card: this.cards[i] }; }
}
const hands: string[][] = [[], []];
for (const { hand, card } of new Deck().deal(2)) hands[hand].push(card);
console.log(hands.map(h => h.join(' ')).join(' | '));
