import { NodeScript } from 'bdv';
import { CsProbe } from 'bdv:csharp';
import { out } from './lib/check';

/** Engine overloads by number type (`Material.Set(name, int | float)`, `Shader.SetUniform`): a TS number that is not
 *  statically an integer reaches the float overload (an int one would truncate); an integer literal written as one, or a
 *  value proven int, reaches the int overload — like C# resolves `Set("x", 2)` / `Set("x", 2.5f)`. */
export class Phase5Overloads extends NodeScript {
  override Ready(): void {
    let t = 0;
    t = Math.sin(1) * 0.5;
    const n = 7;
    let i = 0;
    for (let k = 0; k < 3; k++) i += k;
    out('overloads', CsProbe.Pick('a', t), '|', CsProbe.Pick('b', 1.0), '|', CsProbe.Pick('c', 2), '|', CsProbe.Pick('d', -3), '|', CsProbe.Pick('e', 0x10));
    out('overloads', CsProbe.Pick('f', i | 0), '|', CsProbe.Pick('g', n / 2), '|', CsProbe.Pick('h', t * 0), '|', CsProbe.Clamp(t * 4, 0, 1), '|', CsProbe.Clamp(5, 0, 3));
  }
}

/* expected:
[overloads] a:float 0.42073548 | b:float 1 | c:int 2 | d:int -3 | e:int 16
[overloads] f:int 3 | g:float 3.5 | h:float 0 | float 1 | int 3
*/
