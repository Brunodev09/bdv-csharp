// sequential awaits of timers with different delays; elapsed ordering only (no timing values printed)
const sleep = (ms: number, tag: string, log: string[]) => new Promise<string>(r => setTimeout(() => { log.push(tag); r(tag); }, ms));
async function main() {
  const log: string[] = [];
  await sleep(30, 'first-30', log);
  await sleep(1, 'second-1', log);
  const both = await Promise.all([sleep(40, 'p40', log), sleep(10, 'p10', log), sleep(25, 'p25', log)]);
  log.push('all:' + both.join('+'));
  const winner = await Promise.race([sleep(60, 'r60', log), sleep(15, 'r15', log)]);
  log.push('race:' + winner);
  await sleep(80, 'after-race', log);
  for (const d of [20, 5, 10]) await sleep(d, 'loop' + d, log);
  console.log(log.join(' '));
}
main();
