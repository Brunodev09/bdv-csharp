// counting/aggregation idioms with plain objects: histograms, nested counters, max-by via entries, ??= vs ||=
const events = ['hit', 'miss', 'hit', 'crit', 'hit', 'miss', 'block', 'crit', 'hit'];
const hist: Record<string, number> = {};
for (const e of events) hist[e] = (hist[e] || 0) + 1;
console.log(JSON.stringify(hist));
const nested: Record<string, Record<string, number>> = {};
const log = [['ann', 'hit'], ['bob', 'miss'], ['ann', 'crit'], ['ann', 'hit'], ['bob', 'hit'], ['cid', 'block']];
for (const [who, what] of log) { (nested[who] ??= {})[what] = (nested[who][what] ?? 0) + 1; }
console.log(JSON.stringify(nested));
const [topKey, topVal] = Object.entries(hist).reduce((best, cur) => (cur[1] > best[1] ? cur : best));
console.log(topKey, topVal);
const zeroes: Record<string, number> = { a: 0 };
zeroes.a ||= 5; zeroes.b ??= 0; zeroes.b ||= 7; zeroes.c ??= 3;
console.log(JSON.stringify(zeroes));
const totals = Object.values(nested).map(r => Object.values(r).reduce((s, x) => s + x, 0));
console.log(totals.join(), Object.keys(nested).length, Object.entries(nested).filter(([, r]) => 'hit' in r).map(([k]) => k).join());
