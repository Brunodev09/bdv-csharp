import { NodeScript, Export, Vector3, Color, ProcessMode, SimObject, int, float, double, Range, Tooltip } from 'bdv';
import { CsProbe } from 'bdv:csharp';
import { out } from './lib/check';

export enum Mood { Calm, Angry = 5, Sleepy }

/** Exported fields: C# types, ranges, groups, enums, defaults and values from the scene file. */
export class Phase5Exports extends NodeScript {
  @Export({ Min: 0, Max: 5, Group: 'Motion' }) OpenTime = 1;
  @Export Count: int = 3;
  @Export Precise: double = 0.1;
  @Export Ratio: float = 0.5;
  @Export On = true;
  @Export Label = 'door';
  @Export Offset = new Vector3(1, 2, 3);
  @Export Tint = new Color(255, 128, 0, 255);
  @Export Mode = ProcessMode.Always;
  @Export Feeling = Mood.Angry;
  @Export Target: SimObject | null = null;
  @Export Tags: string[] = ['a'];
  @Export @Range(1, 9) Level: int = 2;
  plain = 1.5;

  override Ready(): void {
    out('exports', CsProbe.Exports(this));
    out('exports', 'types', CsProbe.TypeOf(this, 'OpenTime'), CsProbe.TypeOf(this, 'Count'), CsProbe.TypeOf(this, 'Precise'), CsProbe.TypeOf(this, 'Feeling'), CsProbe.TypeOf(this, 'Tags'), CsProbe.TypeOf(this, 'plain'));
    out('exports', 'values', this.OpenTime, this.Count, this.Label, this.Feeling === Mood.Sleepy, this.Target?.Name ?? 'none', this.Tags.join('+'));
    this.Count += 2.7;          // stored as int (C# conversion)
    this.OpenTime = this.OpenTime / 3;
    out('exports', 'after', this.Count, this.OpenTime);
    out('exports', 'class', CsProbe.ClassOf(this));
  }
}

/* expected:
[exports] OpenTime:Float/Single[0..5]<Motion>=2.5 Count:Int/Int32=7 Precise:Double/Double=0.1 Ratio:Float/Single=0.5 On:Bool/Boolean=false Label:String/String="gate" Offset:Vector3/Vector3={"x":1,"y":2,"z":3} Tint:Color/Color="#FF8000" Mode:Enum/ProcessMode{Inherit|Pausable|WhenPaused|Always|Disabled}="Always" Feeling:Enum/Mood{Calm|Angry|Sleepy}="Sleepy" Target:Node/SimObject=null Tags:Array/JsArray`1=["x","y"] Level:Int/Int32[1..9]=4
[exports] types System.Single System.Int32 System.Double ScriptTests.Mood BdvEngine.Js.JsArray`1[System.String] System.Double
[exports] values 2.5 7 gate true none x+y
[exports] after 9 0.8333
[exports] class ScriptTests.Phase5Exports sealed=True ctor=True
*/
