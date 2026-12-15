/**
 * tsnet proof — headless Netherreign driver. Boots the world exactly like the game's newGame minus rendering
 * (createWorld → Sim → player.init → install life/social/powers/beasts → core powers → portal → opening log), then
 * runs DAYS game days of sim.step(1.5) and prints a deterministic trace: every log line as it appears, and per game
 * hour a state digest (positions, hp, tasks, needs — the C# port's stepHash), the RNG call count, the next entity id
 * and entity counts. Timing goes to stderr so the traces stay comparable.
 * Run identically in Node and compiled through tsnet; the two stdout traces must be byte-identical.
 */
import type { WorldSettings } from './types';
import { createWorld, placePortal } from './game/gen';
import { Sim } from './game/sim';
import { installCorePowers } from './game/corepowers';
import { resetFire } from './game/fire';
import { peekNextId } from './game/entities';
import type { World } from './game/world';
import { module as lifeModule } from './sim/life';
import { module as socialModule } from './sim/social';
import { module as powersModule } from './sim/powers';
import { module as beastsModule } from './sim/beasts';

const DAYS = 2;

function stepHash(w: World): number {
  let h = 2166136261 >>> 0;
  const mix = (v: number) => { h ^= v >>> 0; h = Math.imul(h, 16777619) >>> 0; };
  for (const c of w.chars.values()) {
    mix(c.id); mix(Math.round(c.x * 1e6)); mix(Math.round(c.z * 1e6)); mix(c.alive ? 1 : 0); mix(c.task ? c.task.i + 1 : 0); mix(Math.round(c.hp * 1e3));
    if (c.needs) mix(Math.round(c.needs.fullness * 1e3));
  }
  mix(w.objects.size); mix(w.logs.length); mix(w.structures.size);
  return h >>> 0;
}
function fnvStr(s: string, h0 = 2166136261): number {
  let h = h0 >>> 0;
  for (let i = 0; i < s.length; i++) { h ^= s.charCodeAt(i); h = Math.imul(h, 16777619) >>> 0; }
  return h >>> 0;
}

const s: WorldSettings = {
  seed: 7, size: 'medium', regionBiomes: ['grassland', 'forest', 'snow'],
  factions: [{ type: 'human_empire', name: 'Eraniane', villages: ['medium'] }, { type: 'elven_kingdom', name: 'Sylvanor', villages: ['small'] }],
  mode: 'eradication', sandbox: false, omnipotent: false, archetype: 'ravager',
  cooldownSpeed: 1, powerCost: 1, charges: 'normal', retaliation: 'normal', migration: 'normal', monsters: 1,
};

const tBoot = performance.now();
resetFire();
const { world, gen } = createWorld(s);
let rngCalls = 0;
const baseRng = world.rng;
world.rng = () => { rngCalls++; return baseRng(); };
const sim = new Sim(world, s);
sim.player.init(s);
sim.install([lifeModule, socialModule, powersModule, beastsModule]);
installCorePowers(sim);
const portal = placePortal(sim, gen.portal.tx, gen.portal.ty);
world.log(`Your Portal tears open in ${world.regions[world.region[Math.floor(portal.cz) * world.w + Math.floor(portal.cx)]]?.name ?? 'the world'}. Let the ruin begin.`, 'major');
portal.data.invulnerable = true;   // keep simulating (counterattack parties raze an undefended portal in ~1.5 days)
const bootMs = performance.now() - tBoot;

console.log(`boot seed=${s.seed} chars=${world.chars.size} objects=${world.objects.size} structures=${world.structures.size} villages=${world.villages.size} factions=${world.factions.size} nextId=${peekNextId()} rng=${rngCalls} hash=${stepHash(world)}`);
let lastLogId = -1;
const flushLogs = () => {
  for (const l of world.logs) {
    if (l.id <= lastLogId) continue;
    lastLogId = l.id;
    console.log(`L ${l.day} ${l.time} ${l.category} ${l.text}`);
  }
};
flushLogs();
const DETAIL_FROM = -1;   // ≥ 0: per-character detail lines from this hour on (divergence hunting; run.mjs --detail-from N)
const stepsPerHour = 40;   // 60 game minutes / 1.5
let simMs = 0;
for (let hour = 1; hour <= DAYS * 24; hour++) {
  const t0 = performance.now();
  for (let i = 0; i < stepsPerHour && !sim.over; i++) {
    sim.step(1.5);
    if (DETAIL_FROM >= 0 && hour >= DETAIL_FROM) console.log(`R ${hour}.${i} rng=${rngCalls} next=${peekNextId()} hash=${stepHash(world)}`);
  }
  simMs += performance.now() - t0;
  flushLogs();
  let alive = 0, needSum = 0;
  for (const c of world.chars.values()) { if (c.alive) alive++; if (c.needs) needSum += c.needs.energy + c.needs.fullness + c.needs.fun; }
  let objH = 2166136261;
  for (const o of world.objects.values()) objH = fnvStr(`${o.id}:${o.kind}:${o.tx}:${o.ty}:${o.state}|`, objH);
  if (DETAIL_FROM >= 0 && hour >= DETAIL_FROM) for (const c of world.chars.values()) console.log(`C ${hour} ${c.id} ${c.x} ${c.z} ${c.alive} ${c.task?.id ?? '-'}:${c.task?.i ?? '-'} ${c.hp} ${c.needs?.fullness ?? '-'}`);
  console.log(`H ${world.clock.day} ${world.clock.label()} hash=${stepHash(world)} objs=${objH} rng=${rngCalls} next=${peekNextId()} chars=${world.chars.size}/${alive} mana=${sim.player.mana.toFixed(3)} needs=${needSum.toFixed(4)}`);
  if (sim.over) { console.log(`over: ${sim.over.title}`); break; }
}
const tasks = new Map<string, number>();
for (const c of world.chars.values()) if (c.alive) tasks.set(c.task?.id ?? '-', (tasks.get(c.task?.id ?? '-') ?? 0) + 1);
console.log('tasks', [...tasks.entries()].sort((a, b) => b[1] - a[1] || (a[0] < b[0] ? -1 : 1)).map(([k, v]) => `${k}=${v}`).join(' '));
console.error(`[timing] boot ${bootMs.toFixed(1)} ms, simulate ${DAYS} days (${DAYS * 24 * stepsPerHour} steps) ${simMs.toFixed(1)} ms`);
