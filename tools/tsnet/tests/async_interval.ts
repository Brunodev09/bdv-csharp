// setInterval with clearInterval after N ticks, microtasks inside interval callbacks, nested timeout
const log: string[] = [];
let ticks = 0;
const id = setInterval(() => {
  ticks++;
  log.push('tick' + ticks);
  Promise.resolve().then(() => log.push('micro' + ticks));
  if (ticks === 3) { setTimeout(() => log.push('timeout-from-tick3'), 0); }
  if (ticks === 5) { clearInterval(id); log.push('cleared'); }
}, 10);
let selfClear = 0;
const id2: number = setInterval(() => { selfClear++; if (selfClear >= 2) clearInterval(id2); }, 200);
setTimeout(() => console.log(log.join(' '), '| ticks', ticks, '| selfClear', selfClear), 1000);
