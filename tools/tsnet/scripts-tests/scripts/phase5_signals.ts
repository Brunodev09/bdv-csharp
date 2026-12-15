import { NodeScript, Signal, ConnectFlags, int, float } from 'bdv';
import { CsProbe } from 'bdv:csharp';
import { out } from './lib/check';

/** Signals declared in TypeScript: emit / connect (lambdas, method references) / disconnect / flags, C# handlers on them
 *  (by name, with numeric conversions), TS handlers on C# signals, and a connection made in the scene file. */
export class Phase5Signals extends NodeScript {
  readonly Fired = new Signal();
  readonly Counted = new Signal<int>();
  readonly Pair = new Signal<number, string>();
  readonly Three = new Signal<int, float, boolean>();
  total = 0;

  OnCounted(n: number): void { this.total += n; out('signals', 'OnCounted', n, this.total); }

  /** Connected in main.scene.json from Probe (a C# CsProbe) Ticked → here. */
  OnTicked(n: number): void { out('signals', 'scene connection OnTicked', n); }

  override Ready(): void {
    this.Fired.Connect(() => out('signals', 'fired'));
    this.Fired.Emit();
    this.Counted.Connect(this.OnCounted);
    this.Counted.Emit(2);
    this.Counted.Emit(3);
    out('signals', 'disconnect', this.Counted.Disconnect(this.OnCounted), this.Counted.ConnectionCount);
    this.Counted.Emit(100);
    this.Pair.Connect((n, s) => out('signals', 'pair', n * 2, s.toUpperCase()));
    this.Pair.Emit(1.25, 'ab');
    this.Three.Connect((a, b, c) => out('signals', 'three', a, b, c));
    this.Three.Emit(7, 0.5, true);
    this.Fired.Connect(() => out('signals', 'once'), ConnectFlags.OneShot);
    this.Fired.Emit();
    this.Fired.Emit();
    // C# handlers by name: int signal → C# int, number signal → C# int (converted) and double
    const probe = this.Tree.CurrentScene!.GetNode('Probe');
    CsProbe.ListenByName(this.Node, 'Counted', probe, 'OnInts');
    this.Counted.Emit(9);
    out('signals', 'cs', CsProbe.Last);
    CsProbe.ListenByName(this.Node, 'Pair', probe, 'OnNumber');
    this.Pair.Emit(2.5, 'x');
    out('signals', 'cs', CsProbe.Last);
    // a TS lambda on a C# Signal<int>
    const cs = probe.GetScript(CsProbe)!;
    cs.Ticked.Connect(n => out('signals', 'ts got', n * 10));
    cs.Bump(4);
  }
}

/* expected:
[signals] fired
[signals] OnCounted 2 2
[signals] OnCounted 3 5
[signals] disconnect true 0
[signals] pair 2.5 AB
[signals] three 7 0.5 true
[signals] fired
[signals] once
[signals] fired
[signals] cs cs OnInts 9
[signals] pair 5 X
[signals] cs cs OnNumber 2.5
[signals] scene connection OnTicked 4
[signals] ts got 40
*/
