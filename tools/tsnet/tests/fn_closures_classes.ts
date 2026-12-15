// closures capturing class instances and private state, method references, handlers registered from constructors
class Bank {
  private balance = 0;
  private history: string[] = [];
  depositor() { return (n: number) => { this.balance += n; this.history.push('+' + n); return this.balance; }; }
  withdrawer() { const self = this; return function (n: number) { if (n > self.balance) return false; self.balance -= n; self.history.push('-' + n); return true; }; }
  get summary() { return `${this.balance} [${this.history.join(' ')}]`; }
}
const bank = new Bank();
const dep = bank.depositor(), wd = bank.withdrawer();
dep(100); wd(30); wd(500); dep(5);
console.log(bank.summary);
const handlers = new Map<string, () => string>();
class Widget { constructor(public name: string) { handlers.set(name, () => this.describe()); } describe() { return 'widget ' + this.name; } }
const w1 = new Widget('w1');
new Widget('w2');
w1.name = 'renamed';
console.log([...handlers.values()].map(h => h()).join(', '));
const counters = [1, 2, 3].map(step => { let c = 0; return { step, tick: () => (c += step) }; });
for (let i = 0; i < 3; i++) counters.forEach(c => c.tick());
console.log(counters.map(c => c.tick()).join());
