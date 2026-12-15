// limit order book matching engine: price-time priority, partial fills, cancels, trade log
type Side = 'buy' | 'sell';
interface Order { id: number; side: Side; price: number; qty: number; t: number }
const bids: Order[] = [], asks: Order[] = [];
const trades: string[] = [];
let clock = 0, nextId = 1;
const insert = (book: Order[], o: Order, better: (a: Order, b: Order) => boolean) => { let i = 0; while (i < book.length && !better(o, book[i])) i++; book.splice(i, 0, o); };
function submit(side: Side, price: number, qty: number) {
  const o: Order = { id: nextId++, side, price, qty, t: clock++ };
  const opp = side === 'buy' ? asks : bids;
  while (o.qty > 0 && opp.length && (side === 'buy' ? opp[0].price <= price : opp[0].price >= price)) {
    const m = opp[0], q = Math.min(o.qty, m.qty);
    trades.push(`#${o.id}x#${m.id} ${q}@${m.price.toFixed(2)}`);
    o.qty -= q; m.qty -= q;
    if (m.qty === 0) opp.shift();
  }
  if (o.qty > 0) insert(side === 'buy' ? bids : asks, o, side === 'buy' ? (a, b) => a.price > b.price : (a, b) => a.price < b.price);
  return o.id;
}
const cancel = (id: number) => { for (const book of [bids, asks]) { const i = book.findIndex(o => o.id === id); if (i >= 0) { book.splice(i, 1); return true; } } return false; };
submit('sell', 101.5, 10); submit('sell', 101.25, 5); const c = submit('sell', 102, 20); submit('buy', 100, 15); submit('buy', 100.75, 5);
submit('buy', 101.5, 12);
console.log(cancel(c), cancel(999));
submit('sell', 100, 25); submit('buy', 103, 4); submit('sell', 99.99, 1);
console.log(trades.join(' | '));
const fmt = (b: Order[]) => b.map(o => `${o.price.toFixed(2)}x${o.qty}(#${o.id})`).join(' ');
console.log('bids', fmt(bids)); console.log('asks', fmt(asks));
const vwap = trades.map(t => t.split(' ')[1].split('@').map(Number)).reduce((a, [q, p]) => [a[0] + q * p, a[1] + q], [0, 0]);
console.log('vwap', (vwap[0] / vwap[1]).toFixed(4), 'volume', vwap[1]);
