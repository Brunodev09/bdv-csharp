// abstract classes with template methods, abstract properties, protected members
abstract class Weapon {
  protected abstract readonly baseDamage: number;
  abstract readonly kind: string;
  constructor(protected level: number) {}
  protected bonus(): number { return this.level * 2; }
  damage(): number { return this.baseDamage + this.bonus(); }
  describe(): string { return `${this.kind} L${this.level} dmg=${this.damage()}`; }
}
class Sword extends Weapon { protected readonly baseDamage = 10; readonly kind = 'sword'; }
class Bow extends Weapon {
  protected readonly baseDamage = 6; readonly kind: string = 'bow';
  protected bonus() { return super.bonus() * 3; }
}
class MagicBow extends Bow {
  readonly kind = 'magic-bow';
  damage() { return Math.round(super.damage() * 1.5); }
}
const ws: Weapon[] = [new Sword(1), new Bow(2), new MagicBow(3), new Sword(5)];
for (const w of ws) console.log(w.describe());
console.log(ws.map(w => w.damage()).reduce((a, b) => a + b, 0), ws.filter(w => w instanceof Bow).length);
abstract class State { abstract next(input: string): State; abstract get name(): string; enter(): string { return 'enter ' + this.name; } }
class Idle extends State { get name() { return 'idle'; } next(i: string): State { return i === 'go' ? new Running(0) : this; } }
class Running extends State {
  constructor(private steps: number) { super(); }
  get name() { return `running(${this.steps})`; }
  next(i: string): State { return i === 'stop' ? new Idle() : new Running(this.steps + 1); }
}
let s: State = new Idle();
const trace: string[] = [];
for (const i of ['wait', 'go', 'step', 'step', 'stop', 'go']) { const n = s.next(i); if (n !== s) trace.push(n.enter()); s = n; }
console.log(trace.join(' | '), s.name);
