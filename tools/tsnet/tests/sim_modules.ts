// multi-file predator/prey simulation: imports a class, enum, functions and constants from helper modules
import { Rng } from './sim_modules/rng';
import { World, Kind, SIZE, wrap, type Ent } from './sim_modules/world';
const w = new World(new Rng(2024));
for (let i = 0; i < 60; i++) w.spawn(Kind.Grass, w.rng.int(0, SIZE - 1), w.rng.int(0, SIZE - 1), 1);
for (let i = 0; i < 16; i++) w.spawn(Kind.Sheep, w.rng.int(0, SIZE - 1), w.rng.int(0, SIZE - 1), 12);
for (let i = 0; i < 3; i++) w.spawn(Kind.Wolf, w.rng.int(0, SIZE - 1), w.rng.int(0, SIZE - 1), 15);
const DIRS = [[0, 1], [1, 0], [0, -1], [-1, 0]] as const;
function step() {
  w.tick++;
  const dead = new Set<number>();
  for (const e of w.ents) {
    if (e.kind === Kind.Grass || dead.has(e.id)) continue;
    const [dx, dy] = w.rng.pick(DIRS);
    e.x = wrap(e.x + dx); e.y = wrap(e.y + dy); e.energy--;
    const food = e.kind === Kind.Sheep ? Kind.Grass : Kind.Sheep;
    const prey = w.at(e.x, e.y, food).find(p => !dead.has(p.id));
    if (prey) { dead.add(prey.id); e.energy += e.kind === Kind.Wolf ? 6 : 3; }
    if (e.energy <= 0) dead.add(e.id);
    else if (e.energy > 10 && w.rng.chance(0.4)) { e.energy = Math.floor(e.energy / 2); const c: Ent = w.spawn(e.kind, e.x, e.y, e.energy); dead.delete(c.id); }
  }
  w.ents = w.ents.filter(e => !dead.has(e.id));
  if (w.tick % 2 === 0) for (let i = 0; i < 8; i++) w.spawn(Kind.Grass, w.rng.int(0, SIZE - 1), w.rng.int(0, SIZE - 1), 1);
}
for (let t = 0; t < 30; t++) { step(); if (w.tick % 5 === 0) console.log(w.tick, 'grass', w.count(Kind.Grass), 'sheep', w.count(Kind.Sheep), 'wolf', w.count(Kind.Wolf), w.hash()); }
console.log(Object.values(Kind).join(), SIZE, w.ents.length);
