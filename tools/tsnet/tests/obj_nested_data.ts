// JSON-like nested game data: lookups, updates, aggregation
interface Item { id: string; name: string; weight: number; tags: string[]; stats?: Record<string, number> }
interface Save { player: { name: string; level: number; pos: { x: number; y: number } }; inventory: Item[]; flags: Record<string, boolean>; }
const save: Save = {
  player: { name: 'Hero', level: 3, pos: { x: 10, y: -4 } },
  inventory: [
    { id: 'sw', name: 'Sword', weight: 3.5, tags: ['weapon', 'melee'], stats: { atk: 7 } },
    { id: 'po', name: 'Potion', weight: 0.25, tags: ['consumable'] },
    { id: 'sh', name: 'Shield', weight: 5, tags: ['armor'], stats: { def: 4, atk: -1 } },
  ],
  flags: { metKing: true, sawIntro: false },
};
const total = save.inventory.reduce((s, i) => s + i.weight, 0);
console.log(total, save.inventory.map(i => i.name).join(), save.inventory.filter(i => i.tags.includes('weapon')).length);
const sumStat = (k: string) => save.inventory.reduce((s, i) => s + (i.stats?.[k] ?? 0), 0);
console.log(sumStat('atk'), sumStat('def'), sumStat('hp'));
save.player.pos.x += 5;
save.player.level++;
save.flags.beatBoss = true;
delete save.flags.sawIntro;
save.inventory.splice(1, 1);
console.log(JSON.stringify(save));
const byTag: Record<string, string[]> = {};
for (const it of save.inventory) for (const t of it.tags) (byTag[t] ??= []).push(it.id);
console.log(JSON.stringify(byTag));
const copy: Save = JSON.parse(JSON.stringify(save));
copy.player.name = 'Clone';
console.log(save.player.name, copy.player.name, copy.inventory[0].stats?.atk, copy.inventory.length);
const path = ['player', 'pos', 'y'];
let cur: unknown = save;
for (const p of path) cur = (cur as Record<string, unknown>)[p];
console.log(cur);
