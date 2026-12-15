import { NodeScript, float } from 'bdv';
import { out } from './lib/check';
import { generatorLines, Typer } from './lib/p5gen.ts';

/** Generators: two-way (next(v)), `const x = yield* gen` (LATTICE-12's boot screen), throw / return, generator methods
 *  of a script class and of object literals, generator function expressions. The pure part's expected lines come from
 *  Node (`node-expect.ts`); the script class drives a typewriter one engine frame at a time. */
export class Phase5Generators extends NodeScript {
  private typer = new Typer(['LATTICE-12', 'NODES 12']);
  private ticker: Generator<string, string, number> | null = null;
  private frames = 0;
  private seen: string[] = [];

  override Ready(): void {
    for (const l of generatorLines()) out('generators', l);
    this.ticker = this.ticks(3);
    this.ticker.next();
  }

  private *ticks(n: number): Generator<string, string, number> {
    let sum = 0;
    for (let i = 0; i < n; i++) sum += yield `tick${i}`;
    return `sum ${sum}`;
  }

  override Process(dt: float): void {
    this.frames++;
    this.typer.step();
    if (this.ticker) {
      const r = this.ticker.next(this.frames);
      if (r.done) { this.seen.push(r.value); this.ticker = null; } else this.seen.push(r.value);
    }
    if (this.frames === 30) out('generators', `engine: ${this.typer.text()} | ${this.seen.join(' ')}`);
  }
}

/* expected:
[generators] 0 5 15 {"value":"final 15","done":true}
[generators] ready working recovered more {"value":"stop","done":true} {"done":true} | got job,caught oops,finally
[generators] 0:0 1:1 2:4 3:9
[generators] 5 4 2 1 true
[generators] frame 3: BOOT
[generators] done after 22 frames: BOOT_/MEMORY OK/READY
[generators] engine: LATTICE-12_/NODES 12 | tick1 tick2 sum 6
*/
