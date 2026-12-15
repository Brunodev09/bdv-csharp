// `this` in function expressions / declarations: the receiver of the call (o.f(), f.call / apply / bind, a thisArg,
// a DOM-style listener's element), undefined for plain calls
function describe(this: unknown, suffix: string) { return (this === undefined ? 'undefined' : (this as { name: string }).name) + suffix; }
const who = { name: 'who' };
console.log(describe.call(who, '!'), describe.apply({ name: 'ap' }, ['?']), describe.bind({ name: 'bd' })('.'));
const getName = function (this: { name: string }) { return this.name; };
console.log(getName.call({ name: 'call' }), getName.bind({ name: 'bound' })());
const counter = { total: 0, items: [1, 2, 3] };
counter.items.forEach(function (this: typeof counter, x) { this.total += x; }, counter);
console.log(counter.total);
const mapped = [1, 2].map(function (this: { k: number }, x) { return x * this.k; }, { k: 10 });
console.log(mapped.join());
const dyn: any = { name: 'dyn', hello: function () { return 'hello ' + this.name; } };
console.log(dyn.hello());
const objs: any[] = [{ name: 'a' }, { name: 'b' }];
for (const o of objs) o.say = function () { return 'say ' + this.name; };
console.log(objs.map(o => o.say()).join());
const plain = function (this: unknown) { return this === undefined; };
console.log(plain(), (function (this: unknown) { return typeof this; })());
class Emitter {
  private ls: ((this: Emitter, v: number) => void)[] = [];
  name = 'emitter';
  on(f: (this: Emitter, v: number) => void) { this.ls.push(f); }
  emit(v: number) { for (const f of this.ls) f.call(this, v); }
}
const em = new Emitter();
em.on(function (v) { console.log('listener this', this.name, v); });
em.emit(5);
