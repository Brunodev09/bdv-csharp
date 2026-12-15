// arrow `this` inside class methods, callbacks inside methods, setTimeout-free
class Game {
  score = 0;
  entities = [1, 2, 3];
  bonus = 10;
  tickArrow() { this.entities.forEach(e => { this.score += e * this.bonus; }); return this.score; }
  tickMap() { return this.entities.map(e => e + this.score); }
  makeScorer() { return (n: number) => { this.score += n; return this.score; }; }
  nested() { const lvl1 = () => { const lvl2 = () => this.bonus * 2; return lvl2() + this.bonus; }; return lvl1(); }
  sorted() { return [...this.entities].sort((a, b) => (b % this.bonus) - (a % this.bonus)); }
  reduceSum() { return this.entities.reduce((s, e) => s + e * this.bonus, 0); }
}
const g = new Game();
console.log(g.tickArrow(), g.tickMap().join(), g.nested(), g.sorted().join(), g.reduceSum());
const scorer = g.makeScorer();
console.log(scorer(5), scorer(5), g.score);
const other = new Game();
other.bonus = 1;
const s2 = other.makeScorer();
console.log(s2(1), g.score, other.score);
class Btn {
  clicks = 0;
  label: string;
  constructor(label: string) { this.label = label; }
  handlers() { return { arrow: () => this.label, func: () => this.label + '!' }; }
}
const bt = new Btn('ok');
const h = bt.handlers();
console.log(h.arrow(), h.func());
class Chain { v = 1; add(n: number) { this.v += n; return this; } mul(n: number) { this.v *= n; return this; } }
console.log(new Chain().add(2).mul(5).add(1).v);
