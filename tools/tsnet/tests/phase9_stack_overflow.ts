// tsnet phase 9 (MALLEUS): runaway recursion is a catchable RangeError("Maximum call stack size exceeded"), as in
// browsers, not a process-killing stack overflow — direct, mutual, through closures a function creates (MALLEUS's
// dialogue menu → lazy → back → menu …), through a method replaced at run time, through a dynamic (any) call; the
// program continues after the catch, and deep but finite recursion still works.
function down(n: number): number { return n <= 0 ? 0 : 1 + down(n - 1); }
function forever(n: number): number { return forever(n + 1) + 1; }
const isEven = (n: number): boolean => n === 0 ? true : isOdd(n - 1);
const isOdd = (n: number): boolean => n === 0 ? false : isEven(n - 1);

function report(label: string, f: () => unknown) {
  try { console.log(label, 'returned', f()); }
  catch (e) { console.log(label, e instanceof RangeError, (e as Error).name, (e as Error).message); }
}
console.log('deep', down(3000), isEven(3000));
report('direct', () => forever(0));
report('mutual', () => isEven(1e9));

// closures created by one function call each other back into it
interface Opt { text: string; next: { lines: string[]; options: Opt[] } }
let menus = 0;
function menu(depth: number): Opt[] {
  menus++;
  const back = (lines: string[]) => ({ lines, options: menu(depth + 1) });
  const lazy = (text: string): Opt => ({ text, next: back(['…']) });
  return [lazy('a'), lazy('b')];
}
report('closures', () => menu(0).length);
console.log('menus built', menus > 100);

// a method calling itself through another object's method of the same name
class Node2 { constructor(public next: Node2 | null) {} size(): number { return 1 + (this.next ? this.next.size() : 0); } }
const ring = new Node2(null); ring.next = new Node2(ring);
report('method', () => ring.size());
let chain: Node2 | null = null;
for (let i = 0; i < 2000; i++) chain = new Node2(chain);
console.log('chain', chain!.size());

// recursion through a dynamic function value and a replaced method
const dyn: any = { f: (n: number): number => dyn.f(n + 1) };
report('dynamic', () => dyn.f(0));
class Walker { step(n: number): number { return n; } }
const w = new Walker();
w.step = (n: number) => w.step(n + 1) * 2;
report('replaced', () => w.step(0));

// the error is an ordinary Error: finally blocks ran, the stack unwound, recursion works again
let finals = 0;
function guarded(n: number): number { try { return guarded(n + 1); } finally { finals++; } }
report('finally', () => guarded(0));
console.log('finally ran', finals > 100, 'after', down(1000));
try { forever(0); } catch (e) { console.log('rethrow', String(e).startsWith('RangeError')); }
console.log('done');
