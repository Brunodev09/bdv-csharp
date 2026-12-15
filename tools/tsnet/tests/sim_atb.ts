// active-time-battle scheduler: gauges filled by speed with float accumulation, ties broken by id, haste/slow
interface Actor { id: number; name: string; speed: number; gauge: number; acts: number; mod: number; modTurns: number }
const actors: Actor[] = [
  { id: 1, name: 'knight', speed: 7, gauge: 0, acts: 0, mod: 1, modTurns: 0 },
  { id: 2, name: 'thief', speed: 11.5, gauge: 0, acts: 0, mod: 1, modTurns: 0 },
  { id: 3, name: 'mage', speed: 8.25, gauge: 0, acts: 0, mod: 1, modTurns: 0 },
  { id: 4, name: 'slime', speed: 3.3, gauge: 0, acts: 0, mod: 1, modTurns: 0 },
];
const order: string[] = [];
let time = 0;
while (order.length < 30) {
  const ready = actors.map(a => ({ a, t: (100 - a.gauge) / (a.speed * a.mod) })).sort((p, q) => p.t - q.t || p.a.id - q.a.id);
  const dt = ready[0].t;
  time += dt;
  for (const a of actors) a.gauge += a.speed * a.mod * dt;
  const actor = ready[0].a;
  actor.gauge = 0; actor.acts++;
  order.push(actor.name[0]);
  if (actor.name === 'mage' && actor.acts % 3 === 1) { const target = actors[actor.acts % 2 ? 0 : 3]; target.mod = target.name === 'slime' ? 0.5 : 1.5; target.modTurns = 3; }
  if (actor.modTurns > 0 && --actor.modTurns === 0) actor.mod = 1;
}
console.log(order.join(''), time.toFixed(6));
console.log(actors.map(a => `${a.name}:${a.acts} g=${a.gauge.toFixed(3)} mod=${a.mod}`).join(' '));
