// market simulation: supply/demand price updates with floats, rounding to cents, sorting goods by value
interface Good { name: string; price: number; supply: number; demand: number }
const goods: Good[] = [
  { name: 'grain', price: 2.5, supply: 120, demand: 100 },
  { name: 'iron', price: 11.25, supply: 30, demand: 45 },
  { name: 'wine', price: 7.1, supply: 60, demand: 55 },
  { name: 'silk', price: 33.333, supply: 10, demand: 14 },
];
let seed = 12345;
const rnd = () => { seed = (seed * 16807) % 2147483647; return (seed - 1) / 2147483646; };
const cents = (x: number) => Math.round(x * 100) / 100;
let treasury = 1000;
for (let day = 1; day <= 12; day++) {
  for (const g of goods) {
    const ratio = g.demand / Math.max(1, g.supply);
    g.price = cents(g.price * (1 + (ratio - 1) * 0.1) * (0.98 + rnd() * 0.04));
    const sold = Math.min(g.supply, Math.floor(g.demand * (0.8 + rnd() * 0.4)));
    g.supply = g.supply - sold + Math.floor(20 + rnd() * 40);
    g.demand = Math.max(5, Math.round(g.demand * (0.95 + rnd() * 0.1)));
    treasury = cents(treasury + sold * g.price * 0.05);
  }
  if (day % 3 === 0) console.log(`day ${day}`, goods.map(g => `${g.name}=$${g.price.toFixed(2)}(${g.supply}/${g.demand})`).join(' '), 'treasury', treasury.toFixed(2));
}
const ranked = [...goods].sort((a, b) => b.price * b.supply - a.price * a.supply);
console.log(ranked.map(g => `${g.name}:${(g.price * g.supply).toFixed(1)}`).join(' > '));
console.log(treasury, String(treasury), JSON.stringify(goods.map(g => g.price)));
