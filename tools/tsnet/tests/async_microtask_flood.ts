// many microtasks scheduled recursively all run before the next timer; ordering between timers and microtask bursts
const log: string[] = [];
let count = 0;
const burst = (n: number): void => { if (n === 0) { log.push('burst done ' + count); return; } count++; queueMicrotask(() => burst(n - 1)); };
setTimeout(() => log.push('timer1 sees count ' + count), 0);
burst(1000);
let chain = Promise.resolve(0);
for (let i = 0; i < 500; i++) chain = chain.then(v => v + 1);
chain.then(v => log.push('chain ' + v));
setTimeout(() => {
  log.push('timer2');
  for (let i = 0; i < 3; i++) Promise.resolve(i).then(v => log.push('t2 micro ' + v));
  setTimeout(() => log.push('timer3'), 0);
}, 0);
setTimeout(() => console.log(log.join('\n')), 20);
