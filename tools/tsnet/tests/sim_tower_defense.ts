// tower defense: enemies walk a path, towers target first/nearest/strongest, splash damage, waves
type Enemy = { id: number; hp: number; maxHp: number; speed: number; dist: number; armor: number };
type Tower = { name: string; pos: number; range: number; dmg: number; rate: number; cd: number; mode: 'first' | 'strong' | 'near'; splash: number };
const PATH_LEN = 60;
const towers: Tower[] = [
  { name: 'arrow', pos: 10, range: 8, dmg: 3, rate: 2, cd: 0, mode: 'first', splash: 0 },
  { name: 'cannon', pos: 30, range: 6, dmg: 8, rate: 5, cd: 0, mode: 'strong', splash: 2 },
  { name: 'mage', pos: 45, range: 10, dmg: 5, rate: 3, cd: 0, mode: 'near', splash: 0 },
];
let enemies: Enemy[] = [], nextId = 1, leaked = 0, killed = 0, gold = 0;
const waves = [{ n: 5, hp: 10, speed: 1, armor: 0 }, { n: 4, hp: 25, speed: 0.75, armor: 1 }, { n: 8, hp: 8, speed: 1.5, armor: 0 }];
let tick = 0;
for (const [wi, w] of waves.entries()) {
  for (let i = 0; i < w.n; i++) enemies.push({ id: nextId++, hp: w.hp, maxHp: w.hp, speed: w.speed, dist: -i * 2, armor: w.armor });
  while (enemies.length) {
    tick++;
    for (const e of enemies) e.dist += e.speed;
    for (const t of towers) {
      if (t.cd > 0) { t.cd--; continue; }
      const inRange = enemies.filter(e => e.dist >= 0 && Math.abs(e.dist - t.pos) <= t.range);
      if (!inRange.length) continue;
      const target = inRange.reduce((a, b) => t.mode === 'first' ? (b.dist > a.dist ? b : a) : t.mode === 'strong' ? (b.hp > a.hp ? b : a) : (Math.abs(b.dist - t.pos) < Math.abs(a.dist - t.pos) ? b : a));
      for (const e of enemies) if (e === target || (t.splash && Math.abs(e.dist - target.dist) <= t.splash)) e.hp -= Math.max(1, t.dmg - e.armor);
      t.cd = t.rate;
    }
    const before = enemies.length;
    const dead = enemies.filter(e => e.hp <= 0);
    killed += dead.length; gold += dead.reduce((s, e) => s + e.maxHp, 0);
    enemies = enemies.filter(e => e.hp > 0);
    const out = enemies.filter(e => e.dist >= PATH_LEN);
    leaked += out.length;
    enemies = enemies.filter(e => e.dist < PATH_LEN);
    if (tick % 10 === 0) console.log(`t${tick} wave${wi + 1} alive=${enemies.length} hp=[${enemies.map(e => e.hp).join(',')}] -${before - enemies.length}`);
  }
  console.log(`wave ${wi + 1} done at t${tick}: killed=${killed} leaked=${leaked} gold=${gold}`);
}
