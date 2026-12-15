// generator-based coroutines as game scripts: wait N ticks, wait for condition, parallel scripts, cancellation
type Cmd = { wait: number } | { until: () => boolean } | null;
const log: string[] = [];
let tick = 0, doorOpen = false, hp = 10;
function* guard(): Generator<Cmd, string, void> { log.push(`${tick} guard: patrol`); yield { wait: 3 }; log.push(`${tick} guard: check door`); yield { until: () => doorOpen }; log.push(`${tick} guard: alarm!`); return 'alarm'; }
function* thief(): Generator<Cmd, string, void> { yield { wait: 2 }; for (let i = 0; i < 3; i++) { log.push(`${tick} thief: pick ${i}`); yield { wait: 1 }; } doorOpen = true; log.push(`${tick} thief: door open`); yield { wait: 2 }; return 'escaped'; }
function* poison(): Generator<Cmd, string, void> { try { for (;;) { hp--; yield { wait: 2 }; } } finally { log.push(`${tick} poison cured at hp ${hp}`); } }
class Runner {
  tasks: { name: string; gen: Generator<Cmd, string, void>; wait: number; until?: () => boolean }[] = [];
  results: string[] = [];
  add(name: string, gen: Generator<Cmd, string, void>) { this.tasks.push({ name, gen, wait: 0 }); }
  cancel(name: string) { const t = this.tasks.find(x => x.name === name); if (t) { t.gen.return('cancelled'); this.tasks = this.tasks.filter(x => x !== t); this.results.push(`${name}=cancelled`); } }
  step() {
    for (const t of [...this.tasks]) {
      if (t.wait > 0) { t.wait--; continue; }
      if (t.until && !t.until()) continue;
      t.until = undefined;
      const r = t.gen.next();
      if (r.done) { this.results.push(`${t.name}=${r.value}@${tick}`); this.tasks = this.tasks.filter(x => x !== t); continue; }
      if (r.value && 'wait' in r.value) t.wait = r.value.wait - 1; else if (r.value && 'until' in r.value) t.until = r.value.until;
    }
  }
}
const run = new Runner();
run.add('guard', guard()); run.add('thief', thief()); run.add('poison', poison());
for (tick = 0; tick < 15; tick++) { run.step(); if (tick === 9) run.cancel('poison'); }
console.log(log.join('\n'));
console.log(run.results.join(' '), 'hp', hp, 'left', run.tasks.length);
