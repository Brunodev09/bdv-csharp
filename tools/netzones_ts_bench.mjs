#!/usr/bin/env node
// [wyrdmark-netzones] Bandwidth of the TS WYRDMARK server (server/server.mjs, WebSocket + JSON) under the scenario of
// tools/check_netzones.cs: 10 players walking the same routes, 600 wandering creatures streamed by their zone owners, the same
// building / digging / felling / chest / hit mix. The clients are synthetic but send the TS client's own message shapes,
// rounding and rates (src/net/client.ts me 15 Hz, puppet.ts ents 10 Hz + chit, mirror.ts new/del/set/terrain/veg, zones 0.3 s,
// ping 4 s, 33 ms flushes). Bytes are counted on the TCP sockets (WebSocket framing and permessage-deflate included).
//
//   node tools/netzones_ts_bench.mjs [--port 5338] [--seconds 45] [--wyrdmark <repo>]
//
// Starts the TS server as a child process on --port with a throw-away world folder, stops it (by its own PID) at the end.
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const arg = (k, d) => { const i = process.argv.indexOf('--' + k); return i > 0 ? process.argv[i + 1] : d; };
const PORT = +arg('port', 5338), SECONDS = +arg('seconds', 45), WARM = 12;
const REPO = arg('wyrdmark', '/Users/brunogiannotti/Desktop/Work/bdv-architect/wyrdmark');
const { WebSocket } = await import(pathToFileURL(path.join(REPO, 'node_modules/ws/index.js')).href).then(m => m.default ? { WebSocket: m.default } : m);
const DIR = fs.mkdtempSync(path.join(os.tmpdir(), 'wm-netbench-'));
const ZONE = 64, HALF = 480, NC = 10, NB = 600;
const zoneKey = (x, z) => (Math.floor(x / ZONE) + 1024) * 2048 + (Math.floor(z / ZONE) + 1024);
const r2 = v => Math.round(v * 100) / 100;

// the native gate's routes (check_netzones.cs World.Route) and creatures (Beast.Step), in doubles
function route(s, t) {
  const ang = (s % 5) * 1.256 + t * (0.035 + (s % 3) * 0.01) * (s % 2 === 0 ? 1 : -1);
  const r = 90 + (s % 4) * 45, cx = (s % 3 - 1) * 110, cz = (Math.floor(s / 3) % 3 - 1) * 110;
  return [cx + r * Math.cos(ang), 0, cz + r * Math.sin(ang)];
}
let seed = 12345; const rnd = () => (seed = (seed * 1103515245 + 12345) >>> 0) / 4294967296;
const beasts = [];
for (let i = 0; i < NB; i++) beasts.push({ id: 1000000 + i, x: (rnd() * 2 - 1) * HALF, z: (rnd() * 2 - 1) * HALF, tx: 0, tz: 0, sp: 1 + rnd() * 2, hp: 100 });
for (const b of beasts) { b.tx = b.x; b.tz = b.z; }
function stepBeasts(dt) {
  for (const b of beasts) {
    const dx = b.tx - b.x, dz = b.tz - b.z, l = Math.hypot(dx, dz);
    if (l < 0.5) { b.tx = Math.max(-HALF, Math.min(HALF, b.x + (rnd() * 2 - 1) * 40)); b.tz = Math.max(-HALF, Math.min(HALF, b.z + (rnd() * 2 - 1) * 40)); continue; }
    const m = Math.min(l, b.sp * dt); b.x += dx / l * m; b.z += dz / l * m; b.yaw = Math.atan2(dx, dz);
  }
}

// ── the TS server ──
const server = spawn(process.execPath, [path.join(REPO, 'server/server.mjs'), '--world', 'netbench', '--port', String(PORT), '--seed', '1234', '--dir', DIR, '--max', '10', '--autosave', '100000'], { stdio: ['ignore', 'pipe', 'pipe'] });
let serverLog = '';
server.stdout.on('data', d => { serverLog += d; });
server.stderr.on('data', d => { serverLog += d; });
const stop = () => { try { process.kill(server.pid, 'SIGTERM'); } catch { /* gone */ } };
process.on('exit', stop);
for (let i = 0; i < 100 && !serverLog.includes('on ws://'); i++) await new Promise(r => setTimeout(r, 100));
if (!serverLog.includes('on ws://')) { console.error('server did not start:\n' + serverLog); process.exit(1); }

// ── clients ──
const T0 = Date.now(), now = () => (Date.now() - T0) / 1000;
const anim = [['run', 1, 3, 1], 0, 0];
class Client {
  constructor(i) {
    this.i = i; this.peer = ''; this.out = []; this.zones = ''; this.owned = new Set(); this.ready = false; this.ids = [0, 0]; this.recs = [];
    this.ws = new WebSocket(`ws://127.0.0.1:${PORT}`);
    this.ws.on('open', () => this.ws.send(JSON.stringify([{ t: 'hello', proto: 1, name: 'Bench' + i, charId: 'c' + i, look: { hair: 2, beard: 1, skin: 0.4, body: 0 }, eq: [], password: '' }])));
    this.ws.on('message', data => {
      let list; try { list = JSON.parse(data.toString()); } catch { return; }
      this.textIn = (this.textIn ?? 0) + data.length;
      for (const m of list) {
        this.byType ??= {}; this.byType[m.t] = (this.byType[m.t] ?? 0) + 1;
        if (m.t === 'welcome') { this.peer = m.peer; this.ready = true; this.ids = m.ids; this.nextId = m.ids[0]; for (const [k, p] of m.owners ?? []) if (p === this.peer) this.owned.add(k); }
        else if (m.t === 'own') for (const [k, p] of m.l) { if (p === this.peer) this.owned.add(k); else this.owned.delete(k); }
        else if (m.t === 'new' && m.rec?.t === 'piece') this.recs.push(m.rec.id);
      }
    });
  }
  send(m) { this.out.push(m); }
  flush() { if (this.out.length && this.ws.readyState === 1) { this.ws.send(JSON.stringify(this.out)); this.out = []; } }
  get rx() { return this.ws._socket?.bytesRead ?? 0; }
  get tx() { return this.ws._socket?.bytesWritten ?? 0; }
}
const cl = []; for (let i = 1; i <= NC; i++) cl.push(new Client(i));
for (let k = 0; k < 100 && !cl.every(c => c.ready); k++) await new Promise(r => setTimeout(r, 100));
// the creature records exist on the server (TS spawners make them as records)
for (const b of beasts) cl[0].send({ t: 'new', rec: { id: b.id, t: 'boar', p: [r2(b.x), 0, r2(b.z)], r: 0, d: { hp: 100, sp: 1 } } });
cl[0].flush();

let last = now(), meT = 0, entT = 0, zoneT = 0, actT = new Array(NC).fill(0), hitT = new Array(NC).fill(0), pingT = 0, flushT = 0;
let rx0 = null, tx0 = null, frames0 = null, tw0 = 0, text0 = null;
const frames = new Array(NC).fill(0);
for (const c of cl) { const s = c.ws._socket; const w = s.write.bind(s); s.write = (...a) => { frames[c.i - 1]++; return w(...a); }; }
const tick = () => {
  const t = now(), dt = t - last; last = t;
  stepBeasts(dt);
  meT -= dt; entT -= dt; zoneT -= dt; pingT -= dt; flushT -= dt;
  for (const c of cl) {
    const p = route(c.i, t), pv = route(c.i, t - 0.05);
    if (meT <= 0) c.send({ t: 'me', s: { p: [r2(p[0]), r2(p[1]), r2(p[2])], y: r2(Math.atan2(p[0] - pv[0], p[2] - pv[2])), a: anim, hp: 100, mhp: 100, f: 0, v: [r2((p[0] - pv[0]) * 20), 0, r2((p[2] - pv[2]) * 20)] } });
    if (zoneT <= 0) {
      const zx = Math.floor(p[0] / ZONE), zz = Math.floor(p[2] / ZONE), l = [];
      for (let dz = -2; dz <= 2; dz++) for (let dx = -2; dx <= 2; dx++) l.push((zx + dx + 1024) * 2048 + (zz + dz + 1024));
      l.sort((a, b) => a - b); const sig = l.join(',');
      if (sig !== c.zones) { c.zones = sig; c.send({ t: 'zones', l }); }
    }
    if (entT <= 0) {
      const l = [];
      for (const b of beasts) if (c.owned.has(zoneKey(b.x, b.z))) l.push([b.id, r2(b.x), 0, r2(b.z), r2(b.yaw ?? 0), b.hp, 4, 100, anim, '']);
      if (l.length) c.send({ t: 'ents', l });
    }
    // a hit every 0.4–0.8 s on a creature within 40 m (forwarded to its owner: chit, answered by ack)
    hitT[c.i - 1] -= dt;
    if (hitT[c.i - 1] <= 0) {
      hitT[c.i - 1] = 0.4 + rnd() * 0.4;
      const b = beasts.find(b => Math.hypot(b.x - p[0], b.z - p[2]) < 40);
      if (b) { const owner = cl.find(o => o.owned.has(zoneKey(b.x, b.z))); if (owner && owner !== c) { c.send({ t: 'chit', to: owner.peer, id: b.id, h: { d: { slash: 12.5 }, p: [r2(b.x), 1, r2(b.z)], dir: [0.707, 0, 0.707], push: 2, sk: 'swords' }, a: { p: c.peer } }); owner.send({ t: 'ack', to: c.peer, id: b.id, dmg: 12.5 }); } }
    }
    // the action mix of the native gate, every 0.8–2 s
    actT[c.i - 1] -= dt;
    if (actT[c.i - 1] <= 0) {
      actT[c.i - 1] = 0.8 + rnd() * 1.2;
      const roll = rnd() * 100;
      if (roll < 30) { const id = c.nextId++; c.recs.push(id); c.send({ t: 'new', rec: { id, t: 'piece', p: [r2(p[0] + 2), r2(0.5), r2(p[2] - 1)], r: 1.57, d: { piece: 'wood_wall', hp: 400, sup: 1 } } }); }
      else if (roll < 42) { const id = c.recs.shift(); if (id) c.send({ t: 'del', id, b: 0 }); }
      else if (roll < 62) {
        const cx = Math.floor(p[0] / 32), cz = Math.floor(p[2] / 32), dh = [], paint = [];
        for (let k = 0; k < 21; k++) dh.push([Math.floor(rnd() * 1024), r2(rnd() - 0.5)]);
        if (rnd() < 0.25) for (let k = 0; k < 21; k++) paint.push([Math.floor(rnd() * 3072), r2(rnd())]);
        c.send({ t: 'terrain', c: [{ cx, cz, dh, paint }] });
      }
      else if (roll < 72) c.send({ t: 'veg', zk: zoneKey(p[0], p[2]), k: `${Math.floor(rnd() * 4)}:${Math.floor(rnd() * 200)}` });
      else if (roll < 90) { const id = beasts[0].id; c.send({ t: 'set', id, k: 'inv', v: Array.from({ length: 16 }, () => Math.floor(rnd() * 10)) }); }
      else c.send({ t: 'del', id: c.recs[0] ?? 1, b: 0 });
    }
    if (pingT <= 0) c.send({ t: 'ping', c: t });
  }
  if (meT <= 0) meT = 1 / 15;
  if (entT <= 0) entT = 0.1;
  if (zoneT <= 0) zoneT = 0.3;
  if (pingT <= 0) pingT = 4;
  if (flushT <= 0) { flushT = 1 / 30; for (const c of cl) c.flush(); }
  if (t >= WARM && !rx0) { rx0 = cl.map(c => c.rx); tx0 = cl.map(c => c.tx); frames0 = [...frames]; tw0 = t; text0 = cl.map(c => c.textIn ?? 0); }
};
const timer = setInterval(tick, 1000 / 60);
await new Promise(r => setTimeout(r, SECONDS * 1000));
clearInterval(timer);
const span = now() - tw0;
const rx = cl.map((c, k) => (c.rx - rx0[k]) / span), tx = cl.map((c, k) => (c.tx - tx0[k]) / span), fr = cl.map((c, k) => (frames[k] - frames0[k]) / span);
const avg = a => a.reduce((s, v) => s + v, 0) / a.length;
const txt = cl.map((c, k) => ((c.textIn ?? 0) - text0[k]) / span);
const owned = cl.map(c => c.owned.size);
console.log(`TS server (WebSocket + JSON), ${NC} clients, ${NB} creatures, ${span.toFixed(1)} s measured after ${WARM} s:`);
console.log(`  into each client ${(Math.min(...rx) / 1024).toFixed(1)}–${(Math.max(...rx) / 1024).toFixed(1)} KB/s (avg ${(avg(rx) / 1024).toFixed(1)}), out ${(Math.min(...tx) / 1024).toFixed(1)}–${(Math.max(...tx) / 1024).toFixed(1)} KB/s (avg ${(avg(tx) / 1024).toFixed(1)}) — TCP payload incl. WebSocket framing + deflate`);
console.log(`  + TCP/IP headers (40 B per segment, ≥ 1 per frame): out frames ${avg(fr).toFixed(0)}/s per client; zones owned per client ${owned.join(',')}`);
console.log(`  client 1 received by type: ${JSON.stringify(cl[0].byType)}; text bytes in ${(cl[0].textIn / 1024).toFixed(0)} KB vs socket ${(cl[0].rx / 1024).toFixed(0)} KB`);
console.log(`  JSON text into each client before deflate: avg ${(avg(txt) / 1024).toFixed(1)} KB/s`);
console.log(`TS_JSON_IN_AVG=${avg(txt).toFixed(0)} TS_IN_AVG=${avg(rx).toFixed(0)} TS_OUT_AVG=${avg(tx).toFixed(0)} TS_OUT_FRAMES=${avg(fr).toFixed(0)}`);
for (const c of cl) { try { c.ws.close(); } catch { /* */ } }
stop();
setTimeout(() => { try { fs.rmSync(DIR, { recursive: true, force: true }); } catch { /* */ } process.exit(0); }, 400);
