// turn-based combat: initiative sorting with ties, crits, buffs with durations, class hierarchy
class Rng { constructor(private s: number) {} next() { let x = this.s; x ^= x << 13; x ^= x >>> 17; x ^= x << 5; this.s = x >>> 0; return this.s / 4294967296; } int(a: number, b: number) { return a + Math.floor(this.next() * (b - a + 1)); } }
const rng = new Rng(99);
abstract class Unit {
  buffs: { name: string; turns: number; atk: number }[] = [];
  constructor(public name: string, public team: 0 | 1, public hp: number, public atk: number, public spd: number) {}
  get alive() { return this.hp > 0; }
  get power() { return this.atk + this.buffs.reduce((s, b) => s + b.atk, 0); }
  abstract act(allies: Unit[], foes: Unit[]): string;
  hit(t: Unit, mult = 1) { const crit = rng.next() < 0.2; const dmg = Math.max(1, Math.round(this.power * mult * (crit ? 1.5 : 1)) - rng.int(0, 2)); t.hp -= dmg; return `${this.name}->${t.name} ${dmg}${crit ? '!' : ''}${t.alive ? '' : ' KO'}`; }
  tickBuffs() { for (const b of this.buffs) b.turns--; this.buffs = this.buffs.filter(b => b.turns > 0); }
}
class Warrior extends Unit { act(_: Unit[], foes: Unit[]) { const t = foes.reduce((a, b) => (b.hp < a.hp ? b : a)); return this.hit(t); } }
class Mage extends Unit { act(_: Unit[], foes: Unit[]) { return foes.map(f => this.hit(f, 0.6)).join(', '); } }
class Bard extends Unit { act(allies: Unit[], foes: Unit[]) { if (rng.next() < 0.5) { for (const a of allies) a.buffs.push({ name: 'song', turns: 2, atk: 2 }); return `${this.name} sings`; } return this.hit(foes[0]); } }
const units: Unit[] = [new Warrior('war', 0, 30, 6, 5), new Mage('mag', 0, 18, 5, 7), new Bard('bar', 0, 20, 3, 7), new Warrior('orc', 1, 35, 7, 4), new Warrior('gob', 1, 15, 4, 9), new Mage('sha', 1, 16, 4, 7)];
for (let round = 1; round <= 12; round++) {
  const order = units.filter(u => u.alive).sort((a, b) => b.spd - a.spd || a.name.localeCompare(b.name));
  const lines: string[] = [];
  for (const u of order) {
    if (!u.alive) continue;
    const foes = units.filter(x => x.team !== u.team && x.alive), allies = units.filter(x => x.team === u.team && x.alive);
    if (!foes.length) break;
    lines.push(u.act(allies, foes));
    u.tickBuffs();
  }
  console.log(`R${round}: ${lines.join(' | ')}`);
  if (new Set(units.filter(u => u.alive).map(u => u.team)).size < 2) break;
}
console.log(units.map(u => `${u.name}:${u.hp}`).join(' '));
