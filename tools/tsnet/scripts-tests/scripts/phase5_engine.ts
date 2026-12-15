import { NodeScript, Gui, Export, PackedScene, SimObject, Signal, ProcessMode, Input, float } from 'bdv';
import { Wolf } from './phase5_inherit';
import { out } from './lib/check';

export interface Damageable { Hurt(n: number): void; }

/** Engine API breadth: a namespace (Gui), fluent generic extension methods (`Box.Class(…)` returns the box), packed scenes,
 *  script classes as signal arguments and through TS interfaces, engine enums, the input map. */
export class Phase5Engine extends NodeScript implements Damageable {
  @Export Piece: PackedScene | null = null;
  @Export Size: 'small' | 'big' = 'small';
  readonly Found = new Signal<Wolf>();
  hp = 3;

  Hurt(n: number): void { this.hp -= n; }

  override Ready(): void {
    const ui = new Gui.Root();
    ui.ScaleMode = Gui.CanvasScaleMode.ScaleWithScreenSize;
    const panel = ui.Add(new Gui.Box().Class('panel').Row(12).At(Gui.Anchor.TopLeft, 20, 20));
    const label = panel.Add(new Gui.Box('score').FontSize(22).Bold());
    out('engine', 'gui', label.Text, panel.Children.length, label.HasClass('panel'), panel.HasClass('panel'));
    const d: Damageable = this;
    d.Hurt(1);
    out('engine', 'interface', this.hp);
    const piece = this.Piece!.Instantiate();
    piece.Transform.Position.X = 9;
    this.AddChild(piece);
    out('engine', 'packed scene', piece.Name, piece.Transform.Position.X, piece.Parent === this.Node, this.Size);
    this.Found.Connect(w => out('engine', 'signal arg', w.Node.Name, w.Pack));
    const wolf = this.Tree.CurrentScene!.GetNode('Wolf').GetScript(Wolf);
    if (wolf) this.Found.Emit(wolf);
    out('engine', 'enums', this.Node.ProcessMode === ProcessMode.Inherit, ProcessMode.Always, ProcessMode[ProcessMode.Always] ?? 'n/a');
    out('engine', 'input', Input.HasAction('go'), Input.IsActionPressed('go'), Input.GetActionStrength('go'));
  }
}

/* expected:
[engine] gui score 1 false true
[engine] interface 2
[engine] packed scene Piece 9 true big
[engine] signal arg Wolf grey
[engine] enums true 3 Always
[engine] input true false 0
*/
