// setTimeout ordering: equal delays FIFO, different delays, 0 vs 1 ms (Node clamps 0 to 1), microtasks between timers
const log: string[] = [];
setTimeout(() => log.push('t100'), 100);
setTimeout(() => log.push('t0-a'), 0);
setTimeout(() => log.push('t1'), 1);
setTimeout(() => log.push('t0-b'), 0);
setTimeout(() => log.push('t-undef'));
setTimeout(() => { log.push('t5'); Promise.resolve().then(() => log.push('t5-micro')); setTimeout(() => log.push('t5-inner0'), 0); queueMicrotask(() => log.push('t5-qm')); }, 5);
setTimeout(() => log.push('t5-second'), 5);
setTimeout(() => log.push('t250'), 250);
const id = setTimeout(() => log.push('cancelled!'), 10);
clearTimeout(id);
clearTimeout(undefined);
Promise.resolve().then(() => log.push('micro-first'));
setTimeout(() => console.log(log.join(' ')), 600);
