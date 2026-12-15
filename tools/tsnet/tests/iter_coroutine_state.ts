// generators holding state across yields: tokenizer, interleaving round-robin
function* tokenize(src: string): Generator<[string, string]> {
  let i = 0;
  while (i < src.length) {
    const c = src[i];
    if (/\s/.test(c)) { i++; continue; }
    if (/\d/.test(c)) { let j = i; while (j < src.length && /[\d.]/.test(src[j])) j++; yield ['num', src.slice(i, j)]; i = j; continue; }
    if (/[a-z_]/i.test(c)) { let j = i; while (j < src.length && /\w/.test(src[j])) j++; yield ['id', src.slice(i, j)]; i = j; continue; }
    if (c === '"') { let j = i + 1; while (j < src.length && src[j] !== '"') j++; yield ['str', src.slice(i + 1, j)]; i = j + 1; continue; }
    yield ['op', c]; i++;
  }
}
console.log([...tokenize('let x1 = 3.14 * (y + 2) ; print("hi there")')].map(([k, v]) => `${k}:${v}`).join(' '));
function* roundRobin<T>(...its: Iterator<T>[]) { const live = [...its]; while (live.length) { for (let i = 0; i < live.length; ) { const r = live[i].next(); if (r.done) live.splice(i, 1); else { yield r.value; i++; } } } }
function* gseq(s: string, n: number) { for (let i = 0; i < n; i++) yield s + i; }
const g = (s: string, n: number) => gseq(s, n);
console.log([...roundRobin(g('a', 3), g('b', 1), g('c', 4))].join(' '));
