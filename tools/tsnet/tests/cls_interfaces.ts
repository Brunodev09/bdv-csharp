// classes implementing interfaces, interface-typed polymorphism, structural typing with classes
interface Damageable { hp: number; takeDamage(n: number): boolean; }
interface Named { readonly name: string; }
interface Updatable { update(dt: number): void; }
class Wall implements Damageable, Named { hp = 50; readonly name = 'wall'; takeDamage(n: number) { this.hp = Math.max(0, this.hp - n); return this.hp === 0; } }
class Goblin implements Damageable, Named, Updatable {
  hp = 12; x = 0;
  constructor(public readonly name: string, private speed: number) {}
  takeDamage(n: number) { this.hp -= n * 2; return this.hp <= 0; }
  update(dt: number) { this.x += this.speed * dt; }
}
const things: (Damageable & Named)[] = [new Wall(), new Goblin('gob1', 2), new Goblin('gob2', 3)];
for (let round = 1; round <= 4; round++) {
  const died = things.filter(t => t.hp > 0).filter(t => t.takeDamage(round * 3)).map(t => t.name);
  console.log(round, things.map(t => `${t.name}=${t.hp}`).join(' '), died.join() || '-');
}
const ups: Updatable[] = things.filter((t): t is Goblin => t instanceof Goblin);
for (let i = 0; i < 3; i++) ups.forEach(u => u.update(0.5));
console.log(things.map(t => (t instanceof Goblin ? t.x : 'n/a')).join());
const fake: Damageable = { hp: 1, takeDamage(n) { this.hp -= n; return this.hp <= 0; } };
console.log(fake.takeDamage(1), fake.hp);
function describe(n: Named & Partial<Damageable>) { return `${n.name}${n.hp !== undefined ? '(' + n.hp + ')' : ''}`; }
console.log(describe({ name: 'plain' }), describe(new Wall()), describe(things[1]));
