// early return/break out of for...of over a generator runs finally; return()/throw() on generators
const log: string[] = [];
function* res(name: string): Generator<number, number, unknown> { try { log.push(name + ':open'); yield 1; yield 2; yield 3; return 0; } finally { log.push(name + ':close'); } }
for (const v of res('A')) { if (v === 2) break; }
console.log(log.join(' ')); log.length = 0;
function firstOver(n: number) { for (const v of res('B')) if (v > n) return v; return -1; }
console.log(firstOver(1), log.join(' ')); log.length = 0;
try { for (const v of res('C')) { if (v === 1) throw new Error('boom'); } } catch (e) { log.push('caught ' + (e as Error).message); }
console.log(log.join(' ')); log.length = 0;
const [d1] = res('D');
console.log(d1, log.join(' ')); log.length = 0;
const g = res('E');
g.next();
console.log(JSON.stringify(g.return(99)), JSON.stringify(g.next()), log.join(' ')); log.length = 0;
const unstarted = res('F');
console.log(JSON.stringify(unstarted.return(5)), log.length);
outer: for (const a of res('G')) { for (const b of res('H' + a)) { if (b === 2) continue outer; } }
console.log(log.join(' '));
