import { NodeScript, Engine, Project, float } from 'bdv';

/** Autoload: runs the frames the tests need, then prints PHASE5 DONE and quits (--frames N to change). */
export class TestRunner extends NodeScript {
  private frames = 0;
  override Process(dt: float): void {
    this.frames++;
    if (this.frames === Project.Args.Int('test-frames', 40)) {
      console.log('PHASE5 DONE');
      Engine.Quit();
    }
  }
}
