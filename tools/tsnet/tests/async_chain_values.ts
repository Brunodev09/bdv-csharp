// promise chains: values passed through then, undefined returns, error recovery mid-chain, finally passthrough, nested chains
const log: string[] = [];
Promise.resolve(1)
  .then(v => { log.push('a' + v); return v + 1; })
  .then(v => { log.push('b' + v); })
  .then(v => { log.push('c' + v); throw new Error('boom'); })
  .then(() => log.push('skipped'))
  .catch(e => { log.push('caught ' + (e as Error).message); return 'recovered'; })
  .finally(() => log.push('finally'))
  .then(v => { log.push('d ' + v); return Promise.resolve(Promise.resolve('deep')); })
  .then(v => log.push('e ' + v))
  .then(() => Promise.reject('rejected-string'))
  .then(null, r => log.push('onRejected ' + r))
  .then(() => new Promise<number>(res => setTimeout(() => res(99), 5)))
  .then(v => log.push('timer ' + v))
  .then(() => { console.log(log.join('\n')); });
const p = Promise.resolve('shared');
p.then(v => v + '1').then(v => log.push(v));
p.then(v => v + '2').then(v => log.push(v));
