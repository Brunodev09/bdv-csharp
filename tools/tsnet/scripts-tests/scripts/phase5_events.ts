import { NodeScript, float } from 'bdv';
import { out } from './lib/check';

/** The JS event loop runs on the engine's frames: microtasks, timers, async functions. */
export class Phase5Events extends NodeScript {
  private frames = 0;
  private log: string[] = [];

  override Ready(): void {
    queueMicrotask(() => this.log.push('micro'));
    Promise.resolve(1).then(v => this.log.push('then ' + v));
    setTimeout(() => this.log.push('timeout 50'), 50);
    setTimeout(() => this.log.push('timeout 0'), 0);
    const id = setInterval(() => { this.log.push('tick'); if (this.log.filter(x => x === 'tick').length === 2) clearInterval(id); }, 30);
    this.run().then(r => this.log.push('async done ' + r));
    this.log.push('sync');
  }

  private async run(): Promise<number> {
    await new Promise<void>(r => setTimeout(r, 100));
    this.log.push('after await');
    return 42;
  }

  override Process(dt: float): void {
    if (++this.frames === 20) out('events', this.log.join(' | '));
  }
}

/* expected:
[events] sync | micro | then 1 | timeout 0 | tick | timeout 50 | tick | after await | async done 42
*/
