// early returns, guard clauses, exceptions inside loops with continue, nested function returns
interface Order { id: number; qty: number; price?: number; status: 'new' | 'paid' | 'cancelled' }
function validate(o: Order): string {
  if (o.status === 'cancelled') return 'skip';
  if (o.qty <= 0) return 'bad-qty';
  if (o.price === undefined) return 'no-price';
  if (o.price * o.qty > 1000) return 'needs-approval';
  return 'ok';
}
const orders: Order[] = [
  { id: 1, qty: 2, price: 10, status: 'new' }, { id: 2, qty: 0, price: 5, status: 'new' }, { id: 3, qty: 1, status: 'paid' },
  { id: 4, qty: 100, price: 20, status: 'new' }, { id: 5, qty: 1, price: 1, status: 'cancelled' },
];
console.log(orders.map(o => `${o.id}:${validate(o)}`).join(' '));
function process(list: Order[]) {
  const done: number[] = [], failed: string[] = [];
  for (const o of list) {
    try {
      if (o.status === 'cancelled') continue;
      if (!o.price) throw new Error(`order ${o.id} has no price`);
      if (o.qty > 50) throw o.qty;
      done.push(o.id);
    } catch (e) {
      failed.push(e instanceof Error ? e.message : `qty ${e}`);
      continue;
    } finally {
      done.length > 5 && done.pop();
    }
  }
  return { done, failed };
}
console.log(JSON.stringify(process(orders)));
function findFirst(m: number[][], target: number): [number, number] | null {
  for (let y = 0; y < m.length; y++) for (let x = 0; x < m[y].length; x++) if (m[y][x] === target) return [x, y];
  return null;
}
console.log(JSON.stringify(findFirst([[1, 2], [3, 4], [4, 5]], 4)), findFirst([[1]], 9));
function classify(n: number) {
  const check = (k: number) => { if (n % k === 0) return true; return false; };
  if (check(15)) return 'FizzBuzz';
  if (check(5)) return 'Buzz';
  if (check(3)) return 'Fizz';
  return String(n);
}
console.log(Array.from({ length: 16 }, (_, i) => classify(i + 1)).join(' '));
