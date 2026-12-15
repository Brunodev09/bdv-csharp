// deterministic NPC state machine (idle/patrol/chase/attack/flee) driven by a seeded RNG
class Rng { constructor(private s: number) {} next() { this.s = (Math.imul(this.s, 1103515245) + 12345) & 0x7fffffff; return this.s / 0x80000000; } }
type St = 'idle' | 'patrol' | 'chase' | 'attack' | 'flee' | 'dead';
interface Npc { name: string; st: St; x: number; hp: number; timer: number; log: string[] }
const rng = new Rng(7);
const player = { x: 20, hp: 40 };
const npcs: Npc[] = ['grunt', 'scout', 'brute'].map((name, i) => ({ name, st: 'idle', x: i * 15, hp: 10 + i * 5, timer: 0, log: [] }));
function think(n: Npc): St {
  const d = Math.abs(n.x - player.x);
  switch (n.st) {
    case 'dead': return 'dead';
    case 'idle': return n.timer > 2 ? 'patrol' : d < 8 ? 'chase' : 'idle';
    case 'patrol': return d < 8 ? 'chase' : n.timer > 6 ? 'idle' : 'patrol';
    case 'chase': return n.hp < 5 ? 'flee' : d <= 1 ? 'attack' : d > 15 ? 'patrol' : 'chase';
    case 'attack': return n.hp < 5 ? 'flee' : d > 1 ? 'chase' : 'attack';
    case 'flee': return n.hp >= 8 ? 'patrol' : 'flee';
  }
}
for (let t = 0; t < 40; t++) {
  player.x += rng.next() < 0.5 ? -1 : 1;
  for (const n of npcs) {
    const next = n.hp <= 0 ? 'dead' : think(n);
    if (next !== n.st) { n.log.push(`${t}:${n.st}>${next}`); n.st = next; n.timer = 0; } else n.timer++;
    switch (n.st) {
      case 'patrol': n.x += rng.next() < 0.5 ? -1 : 1; break;
      case 'chase': n.x += Math.sign(player.x - n.x); break;
      case 'flee': n.x -= Math.sign(player.x - n.x) || 1; n.hp += 0.5; break;
      case 'attack': if (rng.next() < 0.6) player.hp -= 2; if (rng.next() < 0.5) n.hp -= 3; break;
    }
  }
}
for (const n of npcs) console.log(n.name, n.st, n.x, n.hp, n.log.join(' '));
console.log('player', player.x, player.hp);
