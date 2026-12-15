// generic classes declared inside functions / generic class expressions: each call makes a new class; type arguments
// per `new`; methods see the call's locals
function makeStack<T>(label: string) {
  class Stack<U = T> {
    items: U[] = [];
    static made = 0;
    constructor() { Stack.made++; }
    push(x: U) { this.items.push(x); return this; }
    peek(): U | undefined { return this.items[this.items.length - 1]; }
    describe() { return `${label}[${this.items.join(',')}]`; }
  }
  return Stack;
}
const NumStack = makeStack<number>('nums');
const s1 = new NumStack<number>().push(1).push(2);
const s2 = new NumStack<string>().push('a');
console.log(s1.describe(), s1.peek(), s2.describe(), NumStack.made, s1 instanceof NumStack, s2 instanceof makeStack('other'));
function pairOf<A>(a: A) {
  const Pair = class<B> { constructor(public b: B) {} both(): [A, B] { return [a, this.b]; } };
  return new Pair(42).both();
}
console.log(pairOf('x').join('|'), pairOf(true).join('|'));
function boxes() {
  class Box<V> { constructor(public v: V) {} map<W>(f: (v: V) => W): Box<W> { return new Box(f(this.v)); } }
  return new Box(3).map(n => n * 2).map(n => 'v' + n).v;
}
console.log(boxes());
