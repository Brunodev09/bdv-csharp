// instanceof and constructor names (classes as values / class expressions are unsupported by tsnet)
class Entity { constructor(public id: number) {} }
class Player extends Entity { score = 0; }
class Monster extends Entity { hp = 10; }
class Boss extends Monster { phase = 1; }
const ents: Entity[] = [new Player(1), new Monster(2), new Boss(3), new Entity(4)];
for (const e of ents) {
  const kinds: string[] = [];
  if (e instanceof Entity) kinds.push('E');
  if (e instanceof Player) kinds.push('P');
  if (e instanceof Monster) kinds.push('M');
  if (e instanceof Boss) kinds.push('B');
  console.log(e.id, e.constructor.name, kinds.join(''));
}
const arr: unknown[] = [new Player(1), [1], { id: 1 }, 'str', 5, null, new Map(), new Error('x')];
console.log(arr.map(x => [x instanceof Entity, x instanceof Array, x instanceof Object, x instanceof Map, x instanceof Error].map(Number).join('')).join(' '));
