// generic containers of class hierarchies: arrays of base types holding subtypes, readonly views, covariance at runtime
class Animal { constructor(public name: string) {} speak() { return '...'; } }
class Dog extends Animal { speak() { return 'woof'; } fetch() { return this.name + ' fetches'; } }
class Cat extends Animal { speak() { return 'meow'; } }
class Shelter<T extends Animal> {
  private pets: T[] = [];
  admit(p: T) { this.pets.push(p); return this; }
  adopt(): T | undefined { return this.pets.shift(); }
  view(): readonly T[] { return this.pets; }
  chorus() { return this.pets.map(p => `${p.name}:${p.speak()}`).join(' '); }
}
const dogs = new Shelter<Dog>().admit(new Dog('rex')).admit(new Dog('fido'));
const all = new Shelter<Animal>().admit(new Cat('tom')).admit(new Dog('spot')).admit(new Animal('generic'));
console.log(dogs.chorus(), '|', all.chorus());
const d = dogs.adopt();
console.log(d?.fetch(), dogs.view().length, all.view().filter((a): a is Dog => a instanceof Dog).map(x => x.fetch()).join());
const asAnimals: readonly Animal[] = dogs.view();
console.log(asAnimals.map(a => a.speak()).join(), asAnimals[0] instanceof Dog);
const boxes: Array<{ v: Animal }> = [{ v: new Cat('a') }, { v: new Dog('b') }];
console.log(boxes.map(b => b.v.constructor.name + ':' + b.v.speak()).join(' '));
const m = new Map<string, Animal[]>([['cats', [new Cat('c1')]], ['dogs', [new Dog('d1'), new Dog('d2')]]]);
m.get('cats')!.push(new Dog('impostor'));
console.log([...m].map(([k, v]) => `${k}=${v.map(x => x.speak()).join('/')}`).join(' '));
