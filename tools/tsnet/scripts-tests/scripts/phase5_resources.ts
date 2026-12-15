import { NodeScript, Resource, Export, int } from 'bdv';
import { CsProbe } from 'bdv:csharp';
import { out } from './lib/check';

/** A custom resource written in TypeScript: `{ "type": "Stats", "health": 12 }` files, exported on scripts, loaded by path. */
export class Stats extends Resource {
  @Export({ Min: 1, Max: 100 }) Health: int = 3;
  @Export({ Min: 0, Max: 10 }) Speed = 2.5;
  @Export Name = 'grunt';
  @Export Drops: string[] = [];

  Power(): number { return this.Health * this.Speed; }
}

export class Phase5Resources extends NodeScript {
  @Export Stats: Stats | null = null;

  override Ready(): void {
    const s = this.Stats!;
    out('resources', 'from scene', s.Name, s.Health, s.Speed, s.Drops.join(','), s.Power(), s.ResourcePath);
    out('resources', 'exports', CsProbe.Exports(s));
  }
}

/* expected:
[resources] from scene brute 12 1.5 bone,club 18 res://resources/brute.res.json
[resources] exports Health:Int/Int32[1..100]=12 Speed:Float/Single[0..10]=1.5 Name:String/String="brute" Drops:Array/JsArray`1=["bone","club"]
*/
