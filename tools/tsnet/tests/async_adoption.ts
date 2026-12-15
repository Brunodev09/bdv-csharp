// promise adoption tick counts: returning a promise from then/async takes extra ticks (observable ordering)
const log: string[] = [];
Promise.resolve().then(() => { log.push('A1'); return Promise.resolve('x'); }).then(v => log.push('A2 ' + v));
Promise.resolve().then(() => log.push('B1')).then(() => log.push('B2')).then(() => log.push('B3')).then(() => log.push('B4')).then(() => log.push('B5'));
async function asyncReturnsPromise() { return Promise.resolve('ar'); }
async function asyncReturnsValue() { return 'av'; }
asyncReturnsPromise().then(v => log.push('C ' + v));
asyncReturnsValue().then(v => log.push('D ' + v));
new Promise(res => res(Promise.resolve('nested'))).then(v => log.push('E ' + v));
// (thenables — non-Promise objects with a then method — are outside the tsnet subset: compile error)
setTimeout(() => console.log(log.join('\n')), 0);
