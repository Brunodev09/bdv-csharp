import { NodeScript } from 'bdv';
import { out } from './lib/check';
import { moduleLines } from './lib/p5modules.ts';

/** Modules in script mode: dynamic import() (every script module is loaded by Init(); the promise resolves in a later
 *  task with the namespace object), namespaces as values, re-exported object constants, object rest with methods, two
 *  modules exporting a class of the same name (non-engine classes stay in their module's namespace).
 *  Expected lines: Node (`node-expect.ts`). */
export class Phase5Modules extends NodeScript {
  override Ready(): void {
    moduleLines().then(ls => { for (const l of ls) out('modules', l); }, e => out('modules', 'failed ' + String(e)));
  }
}

/* expected:
[modules] keys LOGO,TABLE,describe,withoutDamage
[modules] LOGO {"tagline":"TESSELLATED PROCESSING SYSTEM","maker":"CORVANE"}
[modules] CORVANE
[modules] rest id,order,generate -> 3,6
[modules] classes a:30 b:7 b:9 true false
[modules] before import resolves
[modules] import TESSELLATED PROCESSING SYSTEM | p5mod 3 | 3
[modules] same namespace true
*/
