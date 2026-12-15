import { NodeScript, Export, Tool, float } from 'bdv';
import { CsProbe } from 'bdv:csharp';
import { out } from './lib/check';

/** Script classes extending script classes: the engine's callbacks reach the most derived override; abstract bases. */
export abstract class Creature extends NodeScript {
  @Export({ Min: 0, Max: 100 }) Health = 10;
  abstract Sound(): string;
  Describe(): string { return `${this.Sound()} (${this.Health})`; }
  override Ready(): void { out('inherit', 'ready', this.Node.Name, this.Describe()); }
}

export class Wolf extends Creature {
  @Export Pack = 'grey';
  Sound(): string { return 'howl'; }
  override Describe(): string { return 'wolf ' + super.Describe(); }
}

export class Alpha extends Wolf {
  override Sound(): string { return 'HOWL'; }
  override Ready(): void {
    super.Ready();
    out('inherit', 'alpha exports', CsProbe.Exports(this));
    out('inherit', 'tool', CsProbe.IsTool(this), CsProbe.IsTool(this.Tree.CurrentScene!.GetNode('Fence').GetScript(Phase5Tool)!));
  }
}

/** A @Tool script (runs in the editor's edit mode too). */
@Tool
export class Phase5Tool extends NodeScript {
  override Ready(): void { out('inherit', 'tool ready'); }
}

/* expected:
[inherit] ready Wolf wolf howl (10)
[inherit] tool ready
[inherit] ready Alpha wolf HOWL (55)
[inherit] alpha exports Health:Float/Single[0..100]=55 Pack:String/String="white"
[inherit] tool false true
*/
