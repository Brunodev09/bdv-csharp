// mixins: functions returning `class extends Base { … }` applied to classes; classes extending a mixin application
type Ctor<T = {}> = new (...args: any[]) => T;
class Entity {
  static count = 0;
  constructor(public id: number) { Entity.count++; }
  describe() { return `entity#${this.id}`; }
  update() { return this.tick() + 1; }
  tick() { return 0; }
}
function Named<B extends Ctor>(Base: B) {
  return class extends Base {
    name = 'unnamed';
    rename(n: string) { this.name = n; return this; }
  };
}
function Ticking<B extends Ctor<Entity>>(Base: B) {
  return class Ticking extends Base {
    ticks = 0;
    override tick() { return ++this.ticks * 10; }
    override describe() { return 'ticking ' + super.describe(); }
  };
}
const NamedEntity = Named(Entity);
const ne = new NamedEntity(7);
console.log(ne.id, ne.name, ne.rename('bob').name, ne.describe(), ne instanceof Entity, ne instanceof NamedEntity);
class Player extends Ticking(Named(Entity)) {
  constructor(id: number, public hp = 100) { super(id); }
  override describe() { return 'player ' + super.describe() + ' ' + this.name; }
}
const p = new Player(1);
p.rename('ann');
console.log(p.describe(), p.update(), p.update(), p.hp, p.ticks, p instanceof Entity, p instanceof Player);
const list: Entity[] = [new Entity(2), p, new NamedEntity(3)];
console.log(list.map(e => e.update()).join(), list.map(e => e.describe()).join(' | '), Entity.count);
console.log(Player.name, Object.getPrototypeOf(Player) !== Entity);
// arrow-function mixins, explicit rest constructors, statics, one mixin over two bases
const Stamped = <B extends Ctor>(Base: B) => class extends Base {
  static stamps = 0;
  stamp: number;
  constructor(...args: any[]) { super(...args); this.stamp = 1000 + Stamped.length; (this.constructor as any).stamps++; }
  age(now: number) { return now - this.stamp; }
};
class Item { constructor(public label: string) {} }
const StampedItem = Stamped(Item);
const StampedEntity = Stamped(Entity);
const si = new StampedItem('box');
const se = new StampedEntity(9);
const se2 = new StampedEntity(10);
console.log(si.label, si.age(1500), se.describe(), se.age(2000), StampedItem.stamps, StampedEntity.stamps, si instanceof Item, se instanceof Entity);
class Crate extends Stamped(Item) { weight = 3; }
const cr = new Crate('crate');
console.log(cr.label, cr.weight, cr.age(1001), cr instanceof Crate, cr instanceof Item);
