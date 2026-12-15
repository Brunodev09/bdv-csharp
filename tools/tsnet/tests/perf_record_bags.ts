// Record / any-typed bags (tsnet: a key filter answers most absent-key lookups, storage is allocated on the first
// write, dynamic reads of a bag skip interface dispatch) — every lookup, order and deletion must stay JS's.

// 1. keys that collide in any small filter (same length, same middle char), the empty key, deletes and re-adds
const r: Record<string, number> = {};
const keys = ['ab', 'cb', 'xbx', 'ybx', '', 'b', 'abc', 'zbc', 'powers', 'beasts', 'social', 'zombie'];
keys.forEach((k, i) => { r[k] = i; });
console.log(keys.map(k => r[k]).join(), r['bb'] ?? 'u', r['xby'] ?? 'u', r['q'] ?? 'u', 'cb' in r, 'cc' in r, Object.keys(r).length);
delete r['cb']; delete r['']; delete r['zombie'];
console.log(r['cb'] ?? 'u', r[''] ?? 'u', r['ab'], Object.keys(r).join('|'));
r[''] = 100; r['cb'] = 200;
console.log(Object.keys(r).join('|'), r[''], r['cb']);

// 2. growing past the linear-scan size, integer-like keys first in ascending order, deletion during for…in
const big: Record<string, string> = {};
for (let i = 0; i < 40; i++) big[i % 3 === 0 ? String(40 - i) : 'k' + i] = 'v' + i;
console.log(Object.keys(big).slice(0, 8).join(), Object.keys(big).length, big['k1'], big['40'], big['k3'] ?? 'u');
const seen: string[] = [];
for (const k in big) { seen.push(k); if (k === 'k2') { delete big['k4']; delete big['k5']; big['late'] = 'x'; } }
console.log(seen.length, seen.slice(-4).join(), 'k4' in big, Object.keys(big).length);
for (let i = 0; i < 40; i++) delete big['k' + i];
console.log(Object.keys(big).join(), big['late'], Object.values(big).length);

// 3. any-typed nested bags read dynamically (the `c.mem.powers?.zombie` pattern)
interface Ch { name: string; mem: Record<string, any> }
const chars: Ch[] = [{ name: 'a', mem: {} }, { name: 'b', mem: { powers: { zombie: true, until: 5 } } }, { name: 'c', mem: { powers: {} } }, { name: 'd', mem: { beasts: { aggressive: 1 } } }];
const isZ = (c: Ch) => !!c.mem.powers?.zombie;
const until = (c: Ch) => c.mem.powers?.until ?? -1;
console.log(chars.map(c => `${c.name}:${isZ(c)}:${until(c)}:${!!c.mem.beasts?.aggressive}`).join(' '));
(chars[0].mem.powers ??= {}).zombie = 0;
chars[2].mem.powers.zombie = 'yes';
delete chars[1].mem.powers.zombie;
console.log(chars.map(c => `${c.name}:${isZ(c)}:${JSON.stringify(c.mem)}`).join(' '));
// an empty bag that is read many times, then written
const bag: Record<string, any> = {};
let hits = 0;
for (let i = 0; i < 100; i++) if (bag['k' + (i % 7)] !== undefined) hits++;
bag.k3 = 0; bag.k5 = null;
for (let i = 0; i < 100; i++) if (bag['k' + (i % 7)] !== undefined) hits++;
console.log(hits, Object.keys(bag).join(), 'k5' in bag, bag.k5 === null);

// 4. one read site over many bags with different key layouts (the site remembers a slot; it must never answer for
//    another key): deletes, re-adds at the end, growth past the scan size, computed keys built at run time
const bags: Record<string, any>[] = [];
for (let i = 0; i < 12; i++) {
  const b: Record<string, any> = {};
  for (let k = 0; k < (i % 5); k++) b['f' + k] = k;
  if (i % 2) b.powers = { zombie: i % 3 === 0, n: i };
  if (i % 3 === 0) b.until = i * 10;
  if (i === 7) { delete b.powers; b.powers = { zombie: true, n: 70 }; }
  if (i === 9) for (let k = 0; k < 12; k++) b['g' + k] = k;
  bags.push(b);
}
const readAll = () => bags.map(b => `${b.powers?.zombie ?? '-'}/${b.powers?.n ?? '-'}/${b.until ?? '-'}`).join(' ');
console.log(readAll());
delete bags[1].powers; bags[3].until = 'x'; delete bags[6].until; bags[6].until = 66;
const key = ['un', 'til'].join('');
bags[2][key] = 22;
console.log(readAll());
for (const b of bags) for (const k of Object.keys(b)) if (k.startsWith('f')) delete b[k];
console.log(readAll(), bags.map(b => Object.keys(b).length).join());
