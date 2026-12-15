// enums as class fields, default params, generic constraint keys, enum-typed Maps and arrays
enum Rarity { Common = 1, Uncommon, Rare, Epic = 10, Legendary = 20 }
enum Slot { Head = 'head', Body = 'body', Hand = 'hand' }
class Item {
  constructor(public name: string, public slot: Slot, public rarity: Rarity = Rarity.Common) {}
  get score() { return this.rarity * (this.slot === Slot.Hand ? 2 : 1); }
  toString() { return `${this.name}[${Rarity[this.rarity]}/${this.slot}]`; }
}
const items = [new Item('cap', Slot.Head), new Item('sword', Slot.Hand, Rarity.Epic), new Item('mail', Slot.Body, Rarity.Rare), new Item('dagger', Slot.Hand, Rarity.Uncommon), new Item('crown', Slot.Head, Rarity.Legendary)];
console.log(items.join(' '), items.map(i => i.score).join());
const best = new Map<Slot, Item>();
for (const it of items) { const cur = best.get(it.slot); if (!cur || it.rarity > cur.rarity) best.set(it.slot, it); }
console.log([...best].map(([s, i]) => `${s}=${i.name}`).join(' '));
const bySlot: Record<Slot, number> = { [Slot.Head]: 0, [Slot.Body]: 0, [Slot.Hand]: 0 };
for (const it of items) bySlot[it.slot]++;
console.log(JSON.stringify(bySlot));
const sorted = [...items].sort((a, b) => b.rarity - a.rarity || a.name.localeCompare(b.name));
console.log(sorted.map(i => Rarity[i.rarity][0] + ':' + i.name).join(' '));
const rarities = Object.values(Rarity).filter((v): v is Rarity => typeof v === 'number');
console.log(rarities.join(), rarities.map(r => Rarity[r]).join());
function upgrade(r: Rarity): Rarity { const i = rarities.indexOf(r); return rarities[Math.min(i + 1, rarities.length - 1)]; }
console.log(Rarity[upgrade(Rarity.Common)], Rarity[upgrade(Rarity.Rare)], Rarity[upgrade(Rarity.Legendary)]);
console.log(JSON.stringify(items[1]), JSON.stringify({ r: Rarity.Epic, s: Slot.Body }));
