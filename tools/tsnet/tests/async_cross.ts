// timers scheduled from microtasks and microtasks scheduled from timers, await inside timer callbacks
const log: string[] = [];
const sleep = (ms: number) => new Promise<void>(r => setTimeout(r, ms));
Promise.resolve().then(() => { log.push('m1'); setTimeout(() => { log.push('t-from-m1'); Promise.resolve().then(() => log.push('m-from-t')); }, 0); });
setTimeout(() => { log.push('t1'); queueMicrotask(() => log.push('qm-from-t1')); }, 0);
setTimeout(async () => { log.push('t2-start'); await null; log.push('t2-after-await'); await sleep(50); log.push('t2-after-sleep'); }, 0);
setTimeout(() => log.push('t3'), 0);
(async () => {
  log.push('iife-start');
  await sleep(20);
  log.push('iife-20');
  await sleep(100);
  log.push('iife-120');
})();
setTimeout(() => console.log(log.join(' ')), 400);
