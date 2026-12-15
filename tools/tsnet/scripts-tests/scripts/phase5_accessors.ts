import { NodeScript, Export, Range, Tooltip, int } from 'bdv';
import { CsProbe } from 'bdv:csharp';
import { out } from './lib/check';

/** Exported accessors (C# properties) and engine attributes as decorators. */
export class Phase5Accessors extends NodeScript {
  private _size = 2;
  private _count = 1;
  sets = 0;

  @Export({ Min: 1, Max: 8, Tooltip: 'Edge length' })
  get Size(): number { return this._size; }
  set Size(v: number) { this._size = v; this.sets++; }

  @Export
  get Count(): int { return this._count; }
  set Count(v: int) { this._count = Math.max(0, v); }

  @Tooltip('Shown in the inspector') @Export Note = 'hi';

  override Ready(): void {
    out('accessors', CsProbe.Exports(this), this.sets);
    out('accessors', 'types', CsProbe.TypeOf(this, 'Size'), CsProbe.TypeOf(this, 'Count'));
  }
}

/* expected:
[accessors] Note:String/String="hi" Size:Float/Single[1..8]=6 Count:Int/Int32=3 1
[accessors] types System.Single System.Int32
*/
