// a promise held in an `any` / `unknown` value: typeof p.then, p.then / catch / finally through dynamic calls, thenable
// detection (`typeof x.then === 'function'`), the order of reactions against typed promises
const f: any = async () => 1;
const p: any = f();
console.log(typeof p.then, typeof p.catch, typeof p.finally, typeof (p as { then?: unknown }).then);
const order: string[] = [];
p.then((v: number) => { order.push('any then ' + v); return v + 1; }).then((v: number) => order.push('chained ' + v));
Promise.resolve(0).then(() => order.push('typed 1')).then(() => order.push('typed 2')).then(() => order.push('typed 3'));
const bad: any = Promise.reject(new Error('nope'));
bad.catch((e: Error) => { order.push('caught ' + e.message); return 'recovered'; }).then((v: string) => order.push('after catch ' + v));
const fin: any = Promise.resolve('kept');
fin.finally(() => order.push('finally ran')).then((v: string) => order.push('finally passes ' + v));
async function maybeAwait(result: unknown): Promise<string> {
  if (result && typeof (result as any).then === 'function') return 'awaited ' + JSON.stringify(await (result as Promise<unknown>));
  return 'plain ' + JSON.stringify(result);
}
const hooks: Record<string, () => unknown> = { sync: () => ({ a: 1 }), async: async () => ({ b: 2 }), nothing: () => undefined };
(async () => {
  for (const k of Object.keys(hooks)) order.push(await maybeAwait(hooks[k]()));
  console.log(order.join(' | '));
})();
