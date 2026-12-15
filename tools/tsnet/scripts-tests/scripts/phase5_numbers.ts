import { NodeScript, Export, MathX, Vector3, int, float, long } from 'bdv';
import { out } from './lib/check';

/** Numbers at the engine boundary: floats widen to JS numbers (no boxing), JS numbers narrow to float / int parameters,
 *  JS number methods work on engine floats, int fields keep C# int semantics for what they store. */
export class Phase5Numbers extends NodeScript {
  @Export Hits: int = 0;
  @Export Speed = 0.1;
  Frames: long = 0;

  override Ready(): void {
    const f = MathX.Lerp(0, 1, 0.1);                       // float result → JS number
    out('numbers', 'float', f === 0.1, Math.abs(f - 0.1) < 1e-7, f.toFixed(3), (0.1 + 0.2).toFixed(2));
    this.Speed = 1 / 3;                                     // a float field
    out('numbers', 'field', this.Speed === 1 / 3, this.Speed.toFixed(5), Math.round(this.Speed * 1e6));
    this.Hits = 7.9;                                        // an int field: C# conversion (truncation)
    this.Hits++;
    this.Hits += 0.6;
    out('numbers', 'int', this.Hits, this.Hits / 2, typeof this.Hits);
    this.Frames = 2 ** 40;
    this.Frames += 1;
    out('numbers', 'long', this.Frames, this.Frames % 7);
    const v = new Vector3(0.1, 0.2, 0.3);
    out('numbers', 'members', v.X > 0.09 && v.X < 0.11, String(v.Y).length > 3, `${v.Z.toPrecision(3)}`, Math.max(v.X, v.Y, v.Z).toFixed(1));
    const n: number = this.Tree.ProcessFrames;
    out('numbers', 'long read', typeof n, n >= 0);
  }
}

/* expected:
[numbers] float false true 0.100 0.30
[numbers] field false 0.33333 333333
[numbers] int 8 4 number
[numbers] long 1099511627777 3
[numbers] members true true 0.300 0.3
[numbers] long read number true
*/
