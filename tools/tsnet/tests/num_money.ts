// money-like rounding: toFixed vs Math.round, cents integers, percentage splits, banker-vs-half-up differences
const prices = [0.1, 0.2, 0.7, 1.005, 1.015, 1.025, 2.675, 10.235, 99.995, 0.045, 1234.5649, 5.555];
for (const p of prices) console.log(p, p.toFixed(2), (Math.round(p * 100) / 100).toFixed(2), Math.round(p * 100), (p * 100).toFixed(0), Number(p.toFixed(1)));
const total = 100;
const shares = [1 / 3, 1 / 3, 1 / 3];
const naive = shares.map(s => (total * s).toFixed(2));
const cents = shares.map(s => Math.floor(total * 100 * s));
let rem = total * 100 - cents.reduce((a, b) => a + b, 0);
for (let i = 0; rem > 0; i++, rem--) cents[i]++;
console.log(naive.join(), cents.map(c => (c / 100).toFixed(2)).join());
const tax = (x: number, r: number) => Math.round(x * r * 100) / 100;
console.log(tax(19.99, 0.0825), tax(0.5, 0.2), tax(1000, 0.07), tax(3.3, 0.15), tax(12.345, 1));
let balance = 0;
for (let i = 0; i < 30; i++) balance += 0.07;
console.log(balance, balance.toFixed(2), Math.round(balance * 100) / 100);
const fmt = (n: number) => (n < 0 ? '-' : '') + '$' + Math.abs(n).toFixed(2).replace(/\B(?=(\d{3})+(?!\d))/g, ',');
console.log([0, -0, 0.004, -0.004, 1e6, -1234.5, 999999.995, 0.5].map(fmt).join(' '));
