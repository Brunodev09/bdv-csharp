// closures capturing a `let` loop variable, combined with continue / break / labels
const fns: (() => number)[] = [];
for (let i = 0; i < 6; i++) {
  if (i % 2 === 0) continue;
  fns.push(() => i * 10);
}
console.log(fns.map(f => f()).join());
const out: string[] = [];
outer: for (let a = 0; a < 3; a++) {
  for (let b = 0; b < 3; b++) {
    if (b === 1) continue outer;
    out.push(`${a}${b}`);
    setTimeout(() => out.push(`t${a}${b}`), 0);
  }
}
const g: (() => string)[] = [];
for (let k = 0, s = 'x'; k < 4; k++, s += k) {
  if (k === 2) continue;
  if (k === 3) break;
  g.push(() => s + k);
}
console.log(g.map(f => f()).join(' '));
const pred: ((x: number) => boolean)[] = [];
for (let r = 0; r < 4; r++) { if (r === 1) continue; pred.push(x => x === r); }
console.log(pred.map(p => [0, 1, 2, 3].filter(p).join('')).join('|'));
setTimeout(() => console.log(out.join(' ')), 1);
