// flag enums: combine, test, list set flags by name, parse from strings, toggle, iterate all members
enum Perm { None = 0, Read = 1, Write = 2, Exec = 4, Delete = 8, All = Read | Write | Exec | Delete }
const names = (p: Perm) => (Object.keys(Perm).filter(k => isNaN(Number(k))) as (keyof typeof Perm)[]).filter(k => Perm[k] !== Perm.None && Perm[k] !== Perm.All && (p & Perm[k]) === Perm[k]);
const parse = (s: string) => s.split('|').map(x => x.trim()).reduce((acc, n) => acc | (Perm[n as keyof typeof Perm] ?? 0), Perm.None);
for (const p of [Perm.None, Perm.Read, Perm.Read | Perm.Exec, Perm.All, 6, 16]) console.log(p, Perm[p] ?? '-', names(p).join('|') || 'none', p.toString(2).padStart(4, '0'));
console.log(parse('Read | Write'), parse('Exec|Bogus'), parse(''), names(parse('Delete|Read')).join());
let p: Perm = Perm.Read;
for (const f of [Perm.Write, Perm.Read, Perm.Exec, Perm.Write]) { p ^= f; console.log('toggle', Perm[f], '->', names(p).join('|') || 'none'); }
const has = (x: Perm, f: Perm) => (x & f) === f;
console.log(has(Perm.All, Perm.Write | Perm.Exec), has(Perm.Read | Perm.Write, Perm.Write | Perm.Exec), (Perm.All & ~Perm.Write) === (Perm.Read | Perm.Exec | Perm.Delete));
