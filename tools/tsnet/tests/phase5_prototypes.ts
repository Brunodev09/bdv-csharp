// prototypes: Object.getPrototypeOf / Object.create / Object.setPrototypeOf, C.prototype, isPlainObject checks
class Animal { speak() { return 'generic'; } }
class Dog extends Animal { override speak() { return 'woof'; } }
const d = new Dog();
console.log(Object.getPrototypeOf(d) === Dog.prototype, Object.getPrototypeOf(d) === Animal.prototype, Dog.prototype.constructor === Dog);
console.log(Object.getPrototypeOf(Dog) === Animal, Object.getPrototypeOf(Object.getPrototypeOf(d)) === Animal.prototype || 'no-chain');
const isPlainObject = (v: unknown) => v !== null && typeof v === 'object' && Object.getPrototypeOf(v) === Object.prototype;
console.log(isPlainObject({ a: 1 }), isPlainObject([1]), isPlainObject(d), isPlainObject(new Map()), isPlainObject(null), isPlainObject(JSON.parse('{"x":1}')));
console.log(Object.getPrototypeOf([]) === Array.prototype, Object.getPrototypeOf('s') === String.prototype, Object.getPrototypeOf(new Map()) === Map.prototype);
// Object.create with an object prototype: reads fall through to it, own writes shadow it
const base = { greet() { return 'hi'; }, kind: 'base' };
const child = Object.create(base);
child.own = 1;
console.log(child.kind, child.greet(), child.own, Object.keys(child).join(), 'kind' in child, Object.getPrototypeOf(child) === base);
child.kind = 'child';
console.log(child.kind, base.kind);
const bare = Object.create(null);
bare.x = 1;
console.log(Object.getPrototypeOf(bare), bare.x, Object.keys(bare).join());
const withProps = Object.create(Object.prototype, { v: { value: 5, enumerable: true } });
console.log(withProps.v, Object.getPrototypeOf(withProps) === Object.prototype);
// the custom-error idiom
class AppError extends Error {
  constructor(msg: string) { super(msg); this.name = 'AppError'; Object.setPrototypeOf(this, AppError.prototype); }
}
const e = new AppError('boom');
console.log(e instanceof AppError, e instanceof Error, e.message, e.name, Object.getPrototypeOf(e) === AppError.prototype);
// setPrototypeOf linking two plain objects
const defaults = { color: 'red', size: 2 };
const opts = Object.setPrototypeOf({ size: 5 }, defaults);
console.log(opts.color, opts.size, Object.getPrototypeOf(opts) === defaults);
console.log(Object.getOwnPropertyNames({ p: 1, q: 2 }).join());
console.log(bare, Object.create(null));
