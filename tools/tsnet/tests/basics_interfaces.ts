interface Vec { x: number; y: number }
interface Named { name: string; tag?: string }
interface Entity extends Named { pos: Vec; hp: number }
function len(v: Vec) { return Math.hypot(v.x, v.y); }
const e: Entity = { name: 'orc', pos: { x: 3, y: 4 }, hp: 10 };
console.log(e.name, len(e.pos), e.tag, e.tag ?? 'none');
e.tag = 'boss';
console.log(e.tag, JSON.stringify(e));
function rename(n: Named, s: string) { n.name = s; }
rename(e, 'troll');
console.log(e.name);
class Hero implements Named { name = 'hero'; level = 3; }
const named: Named[] = [e, new Hero(), { name: 'plain' }];
console.log(named.map(n => n.name).join(','));
type Shape = { kind: 'circle'; r: number } | { kind: 'rect'; w: number; h: number };
function area(s: Shape): number {
  switch (s.kind) {
    case 'circle': return Math.PI * s.r ** 2;
    case 'rect': return s.w * s.h;
  }
}
const ss: Shape[] = [{ kind: 'circle', r: 1 }, { kind: 'rect', w: 2, h: 5 }];
console.log(ss.map(area).map(a => a.toFixed(3)));
for (const s of ss) { if (s.kind === 'rect') console.log('rect', s.w, s.h); else console.log('circle', s.r); }
const p = { x: 1, y: 2 };
console.log(len(p), p);
const moved: Vec = { ...p, x: 10 };
console.log(moved, p);
interface Stats { hp: number; mp?: number; tags: string[] }
const st: Stats = { hp: 5, tags: [] };
st.tags.push('a');
st.mp = (st.mp ?? 0) + 3;
console.log(st);
type Callback = (n: number) => string;
interface Btn { label: string; onClick: Callback; onHover?: () => void }
const b: Btn = { label: 'ok', onClick: n => 'clicked ' + n };
console.log(b.onClick(3), b.onHover === undefined);
b.onHover?.();
b.onHover = () => console.log('hover!');
b.onHover?.();
const obj = { a: 1, nested: { b: 'x', arr: [1, 2] } };
console.log(obj, obj.nested.arr.length);
