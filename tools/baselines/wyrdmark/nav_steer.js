// [engine-nav] WYRDMARK creature steering cost in Chrome: 200 hunting creatures (the native gate's roster) around the player.
await qa.instrument();
await qa.settle(40);
const d = dbg, T = d.THREE;
const cm = await qa.mod('/src/kernel/creature.ts');
const roster = ['grimling', 'wight', 'frostwolf', 'bloodtick', 'barkbrute', 'gloamtroll', 'drowned', 'skorn_strawman'];
const p0 = d.p.pos.clone();
const spawned = [];
for (let i = 0; i < 200; i++) {
  const id = roster[i % roster.length];
  if (!qa.reg.creatures.get(id)) { spawned.push('MISSING ' + id); continue; }
  const a = (i / 200) * Math.PI * 2, r = 40 + (i % 5) * 4;
  const p = new T.Vector3(p0.x + Math.cos(a) * r, 0, p0.z + Math.sin(a) * r); p.y = d.TERRAIN.heightAt(p.x, p.z);
  const c = cm.spawnCreature(id, p, { hunt: true }); spawned.push(c ? id : 'FAIL ' + id);
}
qa.instrumentCreatures([...qa.ENTS.values()].find(e => e.kind === 'creature'));
d.step(1, 1 / 30);
const cpu = await qa.stepSample(150, 'cpu-step');
const alive = [...qa.ENTS.values()].filter(e => e.kind === 'creature' && !e.dead).length;
const sys = cpu.sys, pick = k => sys[k] ? { msPerFrame: sys[k].ms, callsPerFrame: sys[k].calls, usPerCall: sys[k].calls ? Math.round(sys[k].ms / sys[k].calls * 1000 * 100) / 100 : null, max: sys[k].max } : null;
const ent = Object.entries(sys).filter(([k]) => k.startsWith('ent:creature'));
return { alive, spawnedFail: spawned.filter(s => s.startsWith('FAIL') || s.startsWith('MISSING')).length, tick: cpu.tick,
  steer: pick('c:ai.steer'), think: pick('c:ai.think'), canSee: pick('c:ai.canSee'), kcc: pick('c:kcc.move'), anim: pick('c:anim.update'),
  creatureUpdate: ent.map(([k, v]) => ({ k, ms: v.ms, calls: v.calls, usPer: v.calls ? Math.round(v.ms / v.calls * 1000 * 100) / 100 : null })) };
