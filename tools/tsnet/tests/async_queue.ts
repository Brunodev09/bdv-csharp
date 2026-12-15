// task queue with concurrency limit, deterministic durations, completion order log
type Task = { name: string; ms: number };
async function runQueue(tasks: Task[], limit: number) {
  const log: string[] = [];
  let i = 0, active = 0, maxActive = 0;
  const wait = (ms: number) => new Promise<void>(r => setTimeout(r, ms));
  async function worker(id: number) {
    while (i < tasks.length) {
      const t = tasks[i++];
      active++; maxActive = Math.max(maxActive, active);
      log.push(`w${id}+${t.name}`);
      await wait(t.ms);
      active--;
      log.push(`w${id}-${t.name}`);
    }
  }
  await Promise.all(Array.from({ length: limit }, (_, k) => worker(k)));
  return { log, maxActive };
}
const tasks: Task[] = [{ name: 'A', ms: 60 }, { name: 'B', ms: 20 }, { name: 'C', ms: 200 }, { name: 'D', ms: 20 }, { name: 'E', ms: 20 }];
runQueue(tasks, 2).then(r => { console.log(r.log.join(' '), 'max', r.maxActive); return runQueue(tasks, 1); }).then(r => console.log(r.log.join(' '), 'max', r.maxActive));
