// toJSON on classes incl. inheritance and nesting, toJSON receiving the key, replacer arrays on nested objects
class Vec { constructor(public x: number, public y: number) {} toJSON() { return [this.x, this.y]; } }
class Entity { constructor(public id: number, public pos: Vec, private secret = 'hidden') {} toJSON(key: string) { return { id: this.id, pos: this.pos, key }; } }
class Player extends Entity { constructor(id: number, pos: Vec, public name: string) { super(id, pos); } toJSON(key: string) { return { ...super.toJSON(key), name: this.name }; } }
const world = { entities: [new Entity(1, new Vec(0.5, -1)), new Player(2, new Vec(3, 4), 'ann')], origin: new Vec(0, 0), meta: { tag: 'w' } };
console.log(JSON.stringify(world));
console.log(JSON.stringify(world, null, 1).split('\n').length);
console.log(JSON.stringify({ a: { b: 1, c: 2, d: { b: 3, e: 4 } }, b: 5 }, ['a', 'b', 'd']));
console.log(JSON.stringify(new Vec(1, 2)), JSON.stringify([new Vec(1, 2)]), JSON.stringify({ v: new Vec(9, 9) }));
const withDate = { when: { toJSON: () => '2026-10-05T00:00:00.000Z' }, n: 1 };
console.log(JSON.stringify(withDate));
class Lazy { private cache: number | null = null; get value() { return (this.cache ??= 42); } toJSON() { return { value: this.value }; } }
console.log(JSON.stringify(new Lazy()), JSON.stringify([new Lazy(), null, new Lazy()]));
