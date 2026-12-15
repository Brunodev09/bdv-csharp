// composition over inheritance: classes holding components, delegation, interfaces with default-like helpers
interface Health { hp: number; max: number }
interface Movable { x: number; y: number; speed: number }
class HealthComp implements Health { constructor(public hp: number, public max = hp) {} damage(n: number) { this.hp = Math.max(0, this.hp - n); return this.hp === 0; } heal(n: number) { this.hp = Math.min(this.max, this.hp + n); } get pct() { return Math.round((this.hp / this.max) * 100); } }
class MoveComp implements Movable { constructor(public x = 0, public y = 0, public speed = 1) {} moveTo(tx: number, ty: number) { const d = Math.hypot(tx - this.x, ty - this.y); if (d <= this.speed) { this.x = tx; this.y = ty; return true; } this.x += ((tx - this.x) / d) * this.speed; this.y += ((ty - this.y) / d) * this.speed; return false; } }
class Actor {
  readonly health: HealthComp; readonly move: MoveComp;
  constructor(public name: string, hp: number, speed: number) { this.health = new HealthComp(hp); this.move = new MoveComp(0, 0, speed); }
  get alive() { return this.health.hp > 0; }
  toString() { return `${this.name}(${this.health.hp}/${this.health.max} ${this.health.pct}% @${this.move.x.toFixed(2)},${this.move.y.toFixed(2)})`; }
}
const a = new Actor('scout', 20, 3), b = new Actor('tank', 80, 1);
let arrived = 0;
for (let t = 0; t < 10; t++) { if (a.move.moveTo(10, 5)) arrived++; b.move.moveTo(-2, 2); if (t % 3 === 0) { a.health.damage(7); b.health.damage(25); } if (t === 5) a.health.heal(100); }
console.log(`${a}`, `${b}`, arrived, a.alive, b.alive);
class LoggedHealth extends HealthComp { log: string[] = []; damage(n: number) { this.log.push('damage' + n); return super.damage(n); } heal(n: number) { this.log.push('heal' + n); super.heal(n); } }
const h = new LoggedHealth(10);
const dead = [h.damage(3), (h.heal(1), false), h.damage(100)];
console.log(h.hp, h.pct, dead.join(), h.log.join(','));
