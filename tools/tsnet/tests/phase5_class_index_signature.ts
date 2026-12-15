// classes with index signatures: instances hold arbitrary keys next to their declared members
class Bag {
  [k: string]: number | ((k: string) => number);
  x = 1;
  get(k: string): number { return (this[k] as number) ?? 0; }
}
const b = new Bag();
b['y'] = 2;
b.z = 3;
const key = 'w' + 1;
b[key] = 4;
console.log(b.x, b['y'], b.z, b[key], b.get('y'), b.get('nope'));
console.log(Object.keys(b).join(), JSON.stringify(b), 'z' in b, 'q' in b);
for (const k in b) console.log('key', k);
delete b['y'];
console.log(Object.keys(b).join(), b['y']);
class Counts {
  [name: string]: number | ((name: string) => void);
  add(name: string) { this[name] = ((this[name] as number | undefined) ?? 0) + 1; }
}
const c = new Counts();
for (const w of 'a b a c a b'.split(' ')) c.add(w);
console.log(c, Object.entries(c).map(([k, v]) => k + '=' + v).join(' '));
class Reg {
  [id: number]: string;
  size = 0;
  put(id: number, v: string) { this[id] = v; this.size++; }
}
const r = new Reg();
r.put(3, 'three'); r.put(1, 'one');
console.log(r[3], r[1], r[2], r.size, Object.keys(r).join());
