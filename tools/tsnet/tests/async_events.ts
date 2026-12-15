// awaiting events: once() helper over a tiny emitter, timeouts racing events, async producer/consumer
class Emitter<T> { private ls = new Set<(v: T) => void>(); on(f: (v: T) => void) { this.ls.add(f); return () => this.ls.delete(f); } emit(v: T) { for (const f of [...this.ls]) f(v); return this.ls.size; } }
const once = <T,>(e: Emitter<T>, pred: (v: T) => boolean = () => true) => new Promise<T>(res => { const off = e.on(v => { if (pred(v)) { off(); res(v); } }); });
const timeout = (ms: number) => new Promise<'timeout'>(r => setTimeout(() => r('timeout'), ms));
const ev = new Emitter<number>();
async function consumer(name: string, want: number) { const v = await Promise.race([once(ev, x => x >= want), timeout(100)]); return `${name}:${v}`; }
async function main() {
  const pending = [consumer('low', 2), consumer('mid', 5), consumer('high', 1000)];
  for (let i = 1; i <= 6; i++) { await new Promise<void>(r => setTimeout(r, 5)); const listeners = ev.emit(i); console.log('emit', i, 'listeners', listeners); }
  console.log((await Promise.all(pending)).join(' '));
  const queue: number[] = [];
  const items = new Emitter<void>();
  const produced: string[] = [];
  const producer = (async () => { for (let i = 0; i < 5; i++) { await null; queue.push(i * i); items.emit(); produced.push('p' + i); } })();
  const consumed: number[] = [];
  while (consumed.length < 5) { if (!queue.length) await once(items); consumed.push(queue.shift()!); }
  await producer;
  console.log(consumed.join(), produced.join());
}
main();
