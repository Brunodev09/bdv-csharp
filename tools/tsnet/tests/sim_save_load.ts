// save/load: serialize class-based game state to JSON and rebuild instances; state equality after reload
class Item { constructor(public id: string, public qty: number) {} weight() { return this.qty * 0.5; } }
class Hero {
  inventory: Item[] = []; flags = new Set<string>(); visits = new Map<string, number>();
  constructor(public name: string, public x: number, public y: number, public hp: number) {}
  visit(place: string) { this.visits.set(place, (this.visits.get(place) ?? 0) + 1); this.flags.add('visited_' + place); }
  toJSON() { return { name: this.name, pos: [this.x, this.y], hp: this.hp, inventory: this.inventory, flags: [...this.flags], visits: Object.fromEntries(this.visits) }; }
  static fromJSON(o: { name: string; pos: [number, number]; hp: number; inventory: { id: string; qty: number }[]; flags: string[]; visits: Record<string, number> }): Hero {
    const h = new Hero(o.name, o.pos[0], o.pos[1], o.hp);
    h.inventory = o.inventory.map(i => new Item(i.id, i.qty));
    h.flags = new Set(o.flags);
    h.visits = new Map(Object.entries(o.visits));
    return h;
  }
  summary() { return `${this.name}@${this.x},${this.y} hp=${this.hp} items=${this.inventory.map(i => i.id + 'x' + i.qty).join('/')} w=${this.inventory.reduce((s, i) => s + i.weight(), 0)} flags=${[...this.flags].sort().join('|')} visits=${[...this.visits].map(([k, v]) => k + v).join(',')}`; }
}
const h = new Hero('Ayla', 3, -2, 27.5);
h.inventory.push(new Item('potion', 3), new Item('arrow', 41));
['town', 'cave', 'town', 'forest', 'town'].forEach(p => h.visit(p));
const save = JSON.stringify({ version: 2, hero: h, seed: 99 });
console.log(save);
const loaded = JSON.parse(save) as { version: number; hero: Parameters<typeof Hero.fromJSON>[0]; seed: number };
const h2 = Hero.fromJSON(loaded.hero);
console.log(h.summary());
console.log(h2.summary());
console.log(h.summary() === h2.summary(), JSON.stringify(h2) === JSON.stringify(h), h2 instanceof Hero, h2.inventory[0] instanceof Item);
h2.visit('cave'); h2.inventory[1].qty -= 10;
console.log(h2.summary());
console.log(JSON.stringify(h2, null, 1).split('\n').length);
