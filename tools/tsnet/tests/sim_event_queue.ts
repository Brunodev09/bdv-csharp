// discrete-event simulation: time-ordered priority queue with FIFO tie-breaking, customers and servers
type Ev = { t: number; seq: number; kind: 'arrive' | 'done'; who: number; server?: number };
const q: Ev[] = [];
let seq = 0;
const push = (e: Omit<Ev, 'seq'>) => { const ev = { ...e, seq: seq++ }; let i = q.length; q.push(ev); while (i > 0 && (q[i - 1].t > ev.t || (q[i - 1].t === ev.t && q[i - 1].seq > ev.seq))) { q[i] = q[i - 1]; i--; } q[i] = ev; };
let seed = 11;
const rnd = () => { seed = (seed * 16807) % 2147483647; return seed / 2147483647; };
const exp = (mean: number) => Math.round(-Math.log(1 - rnd()) * mean * 10) / 10;
const servers: (number | null)[] = [null, null];
const waiting: number[] = [];
const log: string[] = [];
let served = 0, totalWait = 0;
const arrivedAt = new Map<number, number>();
let t = 0;
for (let i = 0; i < 12; i++) { t = Math.round((t + exp(2)) * 10) / 10; push({ t, kind: 'arrive', who: i }); }
function start(s: number, who: number, now: number) { servers[s] = who; totalWait += now - arrivedAt.get(who)!; push({ t: Math.round((now + exp(3)) * 10) / 10, kind: 'done', who, server: s }); }
while (q.length) {
  const e = q.shift()!;
  if (e.kind === 'arrive') { arrivedAt.set(e.who, e.t); const free = servers.indexOf(null); if (free >= 0) start(free, e.who, e.t); else waiting.push(e.who); log.push(`${e.t.toFixed(1)} +${e.who}`); }
  else { served++; servers[e.server!] = null; log.push(`${e.t.toFixed(1)} -${e.who}@${e.server}`); const nxt = waiting.shift(); if (nxt !== undefined) start(e.server!, nxt, e.t); }
}
console.log(log.join(' '));
console.log('served', served, 'avg wait', (totalWait / served).toFixed(3), 'events', seq);
