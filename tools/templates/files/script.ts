import { NodeScript, Signal, Export, float } from 'bdv';

/** TODO: what this node does. */
export class __CLASS__ extends NodeScript {
  /** Tunable from the scene file and the inspector (an exported number is a C# float; `Count: int = 3` for an int). */
  @Export({ Min: 0, Max: 10 }) Speed = 1;

  /** Tell others something happened: connect in a scene's "connections" or with .Connect(…). */
  readonly Triggered = new Signal();

  override Ready(): void {
    // resolve nodes here: const body = this.GetNode('Body');
  }

  override Process(dt: float): void {
  }
}
