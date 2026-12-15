// multi-key object sorts, sort by computed keys, stable re-sorts, sort with localeCompare on ASCII names
interface P { name: string; team: string; score: number; time: number }
const ps: P[] = [
  { name: 'zed', team: 'b', score: 50, time: 12.5 }, { name: 'amy', team: 'a', score: 70, time: 10 }, { name: 'bob', team: 'b', score: 70, time: 9.75 },
  { name: 'cal', team: 'a', score: 50, time: 12.5 }, { name: 'dan', team: 'c', score: 90, time: 15 }, { name: 'eve', team: 'c', score: 70, time: 10 },
  { name: 'fay', team: 'a', score: 90, time: 15 }, { name: 'gil', team: 'b', score: 10, time: 1 },
];
const by = <T,>(...fs: ((a: T, b: T) => number)[]) => (a: T, b: T) => { for (const f of fs) { const r = f(a, b); if (r) return r; } return 0; };
console.log(ps.slice().sort(by<P>((a, b) => b.score - a.score, (a, b) => a.time - b.time, (a, b) => a.name.localeCompare(b.name))).map(p => p.name).join(' '));
console.log(ps.slice().sort(by<P>((a, b) => a.team.localeCompare(b.team), (a, b) => b.score - a.score)).map(p => `${p.team}:${p.name}`).join(' '));
const stable = ps.slice().sort((a, b) => a.name.localeCompare(b.name)).sort((a, b) => a.team.localeCompare(b.team)).sort((a, b) => b.score - a.score);
console.log(stable.map(p => p.name).join(' '));
const key = (p: P) => p.score / p.time;
console.log(ps.slice().sort((a, b) => key(b) - key(a)).map(p => `${p.name}=${key(p).toFixed(3)}`).join(' '));
const idx = ps.map((_, i) => i).sort((i, j) => ps[i].time - ps[j].time || j - i);
console.log(idx.join(','));
const groups = new Map<string, P[]>();
for (const p of ps) (groups.get(p.team) ?? groups.set(p.team, []).get(p.team)!).push(p);
for (const [t, g] of [...groups].sort((a, b) => b[1].reduce((s, p) => s + p.score, 0) - a[1].reduce((s, p) => s + p.score, 0))) console.log(t, g.map(p => p.name).join(), g.reduce((s, p) => s + p.score, 0));
