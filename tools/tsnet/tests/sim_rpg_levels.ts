// RPG progression: xp curves with Math.pow/floor, stat growth with rounding, level-up events, damage formulas
const xpFor = (lvl: number) => Math.floor(100 * Math.pow(lvl, 1.5) + 0.5 * lvl * lvl);
console.log(Array.from({ length: 12 }, (_, i) => xpFor(i + 1)).join(' '));
interface Hero { name: string; lvl: number; xp: number; str: number; vit: number; luck: number }
const grow = (h: Hero) => { h.str = Math.round(h.str * 1.08 + 1); h.vit = Math.round((h.vit + 2.5) * 1.05); h.luck = Math.min(99, +(h.luck * 1.1).toFixed(2)); };
const heroes: Hero[] = [{ name: 'ayla', lvl: 1, xp: 0, str: 5, vit: 8, luck: 3.3 }, { name: 'brom', lvl: 1, xp: 0, str: 9, vit: 6, luck: 1.1 }];
let seed = 3;
const rnd = () => { seed = (seed * 279470273) % 4294967291; return seed / 4294967291; };
for (let fight = 1; fight <= 40; fight++) {
  for (const h of heroes) {
    const enemyLvl = Math.max(1, h.lvl + Math.floor(rnd() * 3) - 1);
    const gained = Math.floor(30 * enemyLvl * (1 + h.luck / 100) * (rnd() < h.luck / 50 ? 2 : 1));
    h.xp += gained;
    while (h.xp >= xpFor(h.lvl)) { h.xp -= xpFor(h.lvl); h.lvl++; grow(h); if (h.lvl % 3 === 0) console.log(`fight ${fight}: ${h.name} -> L${h.lvl} str=${h.str} vit=${h.vit} luck=${h.luck}`); }
  }
}
const dmg = (atk: number, def: number, crit: boolean) => Math.max(1, Math.floor((atk * atk) / (atk + def) * (crit ? 1.75 : 1)));
console.log(heroes.map(h => `${h.name} L${h.lvl} xp=${h.xp}/${xpFor(h.lvl)} hp=${h.vit * 10 + h.lvl * 5} dmg=${dmg(h.str, 10, false)}/${dmg(h.str, 10, true)}`).join('\n'));
console.log([1, 5, 10, 50, 100].map(a => [0, 10, 100].map(d => dmg(a, d, false)).join('/')).join(' '));
