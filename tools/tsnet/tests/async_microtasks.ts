// microtask ordering: then chains, nested then, queueMicrotask, Promise.resolve/reject, sync code first
const log: string[] = [];
log.push('sync1');
Promise.resolve().then(() => log.push('p1')).then(() => log.push('p1b')).then(() => log.push('p1c'));
queueMicrotask(() => log.push('qm1'));
Promise.resolve().then(() => { log.push('p2'); Promise.resolve().then(() => log.push('p2-nested')); queueMicrotask(() => log.push('p2-qm')); });
Promise.reject(new Error('r')).catch(e => log.push('caught ' + (e as Error).message)).then(() => log.push('after-catch'));
new Promise<string>(res => { log.push('executor'); res('v'); }).then(v => log.push('resolved ' + v));
const p = Promise.resolve(1);
p.then(v => log.push('a' + v)); p.then(v => log.push('b' + v));
log.push('sync2');
setTimeout(() => { console.log(log.join('\n')); }, 0);
