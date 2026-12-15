// Symbol(): unique property keys on objects, records and classes; Symbol.for / keyFor; description; well-known
// symbols (toPrimitive, hasInstance, toStringTag)
const ID = Symbol('id');
const ID2 = Symbol('id');
console.log(typeof ID, (ID as symbol) === ID2, ID.description, ID.toString(), String(ID2), Symbol().description);
console.log(Symbol.for('app') === Symbol.for('app'), Symbol.keyFor(Symbol.for('app')), Symbol.keyFor(ID));
// symbol keys on dynamic objects and records: not listed by keys / JSON / for…in, copied by spread / assign
const bag: Record<string | symbol, unknown> = { name: 'bag' };
bag[ID] = 42;
console.log(bag[ID], bag[ID2], ID in bag, Object.keys(bag).join(), JSON.stringify(bag));
console.log(Object.getOwnPropertySymbols(bag).length, Object.getOwnPropertySymbols(bag)[0] === ID);
const copy = { ...bag };
console.log(copy[ID], Object.assign({}, bag)[ID]);
const lit = { [ID]: 'lit-id', plain: 1 };
console.log(lit[ID], Object.keys(lit).join(), lit);
// symbol-keyed class members
const SECRET = Symbol('secret');
const HELLO = Symbol('hello');
class Vault {
  [SECRET] = 'hidden';
  open = 'visible';
  [HELLO](who: string) { return 'hi ' + who + ' ' + this[SECRET]; }
}
const v = new Vault();
console.log(v[SECRET], v[HELLO]('ann'), Object.keys(v).join(), JSON.stringify(v));
v[SECRET] = 'changed';
console.log(v[HELLO]('bob'));
// a Map keyed by symbols
const m = new Map<symbol, number>([[ID, 1], [ID2, 2]]);
console.log(m.get(ID), m.get(ID2), m.size);
// well-known symbols
class Temp {
  constructor(public c: number) {}
  [Symbol.toPrimitive](hint: string) { return hint === 'number' ? this.c : hint === 'string' ? `${this.c}C` : 'default:' + this.c; }
  get [Symbol.toStringTag]() { return 'Temperature'; }
}
const t = new Temp(21);
console.log(+t, `${t}`, t + '', (t as any) * 2, String(t), Object.prototype.toString.call(t));
class Even {
  static [Symbol.hasInstance](x: unknown) { return typeof x === 'number' && x % 2 === 0; }
}
console.log((2 as unknown) instanceof Even, (3 as unknown) instanceof Even);
const tagged = { [Symbol.toStringTag]: 'Custom', x: 1 };
console.log(Object.prototype.toString.call(tagged), String(tagged));
console.log(ID, [ID2], t, typeof Symbol, { [Symbol.toStringTag]: 'Tagged' });
const mk = Symbol;
console.log(mk('made').toString(), Object.getOwnPropertySymbols(new Vault()).map(s => s.description).join());
