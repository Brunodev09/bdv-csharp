import { NodeScript, SimObject, Out, AnimationClip, Resources, PackedScene, float } from 'bdv';
import { CsProbe } from 'bdv:csharp';
import { TestRunner } from './TestRunner';
import { Stats } from './phase5_resources';
import { out } from './lib/check';

/** Generic engine methods (`GetNode<T>(…)` and the class-argument form), autoloads, out parameters through Out<T>. */
export class Phase5Generics extends NodeScript {
  override Ready(): void {
    const runner = this.Tree.Autoload<TestRunner>();
    const runner2 = this.Tree.Autoload(TestRunner);
    out('generics', 'autoload', runner.Name, runner === runner2);
    const scene = this.Tree.CurrentScene!;
    const probe = scene.GetNode<SimObject>('Probe');
    const cs = probe.GetScript(CsProbe);
    const cs2 = probe.GetScript<CsProbe>();
    out('generics', 'scripts', cs !== null, cs === cs2, probe.GetScript(TestRunner) === null);
    const self = scene.GetNode('Generics').GetScript(Phase5Generics);
    out('generics', 'self', self === this);
    const stats = Resources.Load<Stats>('res://resources/brute.res.json');
    const stats2 = Resources.Load(Stats, 'res://resources/brute.res.json');
    out('generics', 'resource', stats.Health, stats === stats2);
    // out parameters: an Out<T> box (exact type), and a box of another number type (converted after the call)
    const clip = new AnimationClip('c', [], 2);
    clip.Mark('step', 0.75);
    const t = new Out<float>();
    out('generics', 'out', clip.TryGetMarker('step', t), t.Value, clip.TryGetMarker('none', t));
    const t2 = new Out<number>(-1);
    out('generics', 'out converted', clip.TryGetMarker('step', t2), t2.Value);
  }
}

/* expected:
[generics] autoload Runner true
[generics] scripts true true true
[generics] self true
[generics] resource 12 true
[generics] out true 0.75 false
[generics] out converted true 0.75
*/
