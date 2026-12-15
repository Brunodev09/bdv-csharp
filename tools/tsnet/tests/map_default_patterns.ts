// get-or-insert, counters, nested maps, sorting map entries by value, top-k
const text = 'it was the best of times it was the worst of times it was the age of wisdom';
const freq = new Map<string, number>();
for (const w of text.split(' ')) freq.set(w, (freq.get(w) || 0) + 1);
const top = [...freq.entries()].sort((a, b) => b[1] - a[1] || (a[0] < b[0] ? -1 : 1)).slice(0, 5);
console.log(top.map(([w, c]) => `${w}=${c}`).join(' '));
const bigrams = new Map<string, Map<string, number>>();
const ws = text.split(' ');
for (let i = 0; i + 1 < ws.length; i++) {
  let inner = bigrams.get(ws[i]);
  if (!inner) { inner = new Map(); bigrams.set(ws[i], inner); }
  inner.set(ws[i + 1], (inner.get(ws[i + 1]) ?? 0) + 1);
}
for (const k of ['it', 'was', 'the', 'of']) console.log(k, '->', [...(bigrams.get(k) ?? new Map<string, number>())].map(([n, c]) => n + c).join(','));
const lenGroups = new Map<number, Set<string>>();
for (const w of ws) { if (!lenGroups.has(w.length)) lenGroups.set(w.length, new Set()); lenGroups.get(w.length)!.add(w); }
console.log([...lenGroups.keys()].sort((a, b) => a - b).map(l => `${l}:${[...lenGroups.get(l)!].sort().join('/')}`).join(' '));
const firstSeen = new Map<string, number>();
ws.forEach((w, i) => { if (!firstSeen.has(w)) firstSeen.set(w, i); });
console.log([...firstSeen.values()].join(','));
