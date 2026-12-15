// toString/valueOf overrides used by template literals, String(), concatenation, join
class Money {
  constructor(private cents: number) {}
  toString() { return `$${(this.cents / 100).toFixed(2)}`; }
  valueOf() { return this.cents; }
}
const m = new Money(1234), n = new Money(66);
console.log(`${m}`, String(m), [m, n].join(' + '), `${[m, n]}`);
console.log(m.valueOf() + n.valueOf(), +m + +n, m > n, (m as unknown as number) - (n as unknown as number));
console.log('total: ' + m);
class Card {
  constructor(public rank: number, public suit: string) {}
  toString() { return 'A23456789TJQK'[this.rank - 1] + this.suit; }
}
const hand = [new Card(1, 's'), new Card(13, 'h'), new Card(10, 'd')];
console.log(hand.join(' '), `${hand}`, String(hand), hand.map(String).sort().join());
class NoToString { x = 1; }
console.log(`${new NoToString()}`, String(new NoToString()), '' + new NoToString());
class Base { toString() { return 'Base(' + this.inner() + ')'; } inner() { return 'b'; } }
class Derived extends Base { inner() { return 'd'; } }
console.log(`${new Base()} ${new Derived()}`, [new Derived()].join());
const objWithToString = { toString() { return 'custom-obj'; } };
console.log(`${objWithToString}`, String(objWithToString), 'x' + objWithToString);
