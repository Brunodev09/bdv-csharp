// Record<string,T> vs Map<string,T> behaviour differences on the same data
const keys = ['b', '2', 'a', '10', '1', 'b', 'constructor', '__x'];
const rec: Record<string, number> = {};
const map = new Map<string, number>();
keys.forEach((k, i) => { rec[k] = i; map.set(k, i); });
console.log(Object.keys(rec).join(), [...map.keys()].join());
console.log(Object.keys(rec).length, map.size, rec['constructor'], map.get('constructor'), rec.b, map.get('b'));
const numMap = new Map<number, string>([[1, 'num']]);
const numRec: Record<number, string> = { 1: 'num' };
console.log(numMap.get(1), numMap.get(2), numRec[1], numRec['1' as unknown as number]);   // (a string forced into a number-keyed Map converts: documented deviation)
const empty: Record<string, number> = {};
console.log(empty['missing'], 'missing' in empty, new Map<string, number>().get('missing'));
const fromMap = Object.fromEntries(map);
const toMap = new Map(Object.entries(rec));
console.log(JSON.stringify(fromMap), [...toMap.keys()].join());
