// tsnet phase 2 (Darker Below): a dynamic call of a variadic method passes the remaining arguments as its rest array
const a: any = [1];
a.push(2, 3, 4);
a.push();
a.unshift(-1, 0);
console.log(a.length, a.join(','));
const parts: any = ['x'];
console.log(parts.concat(['y'], ['z', 'w']).join('|'));
class Bag { items: number[] = []; add(...xs: number[]) { this.items.push(...xs); return this; } }
const b: any = new Bag();
b.add(1, 2).add().add(3);
console.log(b.items.join(','));
