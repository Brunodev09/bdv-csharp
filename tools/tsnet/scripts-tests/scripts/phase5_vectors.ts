import { NodeScript, Vector3, Vector2, Quaternion, Matrix4x4, float } from 'bdv';
import { out, fmt } from './lib/check';

const v3 = (v: Vector3) => `(${fmt(v.X)}, ${fmt(v.Y)}, ${fmt(v.Z)})`;

/** System.Numerics math from TypeScript: methods instead of operators, value semantics, write-back through properties. */
export class Phase5Vectors extends NodeScript {
  vel = new Vector3(1, 0, 0);

  override Ready(): void {
    const a = new Vector3(1, 2, 3);
    const b = new Vector3(4, 5, 6);
    out('vectors', 'ops', v3(a.Add(b)), v3(b.Sub(a)), v3(a.Mul(2)), v3(a.Mul(b)), v3(b.Div(2)), v3(a.Neg()));
    out('vectors', 'dot cross', a.Dot(b), v3(a.Cross(b)), a.Length(), a.LengthSquared(), a.DistanceTo(b));
    out('vectors', 'statics', v3(Vector3.Zero), v3(Vector3.UnitY), Vector3.Dot(a, b), v3(Vector3.Lerp(a, b, 0.5)), v3(Vector3.Normalize(new Vector3(0, 3, 4))));
    out('vectors', 'helpers', v3(a.WithY(0)), v3(new Vector3(0, 0, 0).Normalized()), v3(a.MoveToward(b, 1)), v3(new Vector3(10, 0, 0).LimitLength(2)));
    // value semantics: a copy, like Godot's vectors
    let c = a;
    c.X = 100;
    out('vectors', 'copy', a.X, c.X, a.Equals(new Vector3(1, 2, 3)));
    // fields of a struct field are written in place; through a property (Position) they are written back
    this.vel.Y = 5;
    this.vel.X += 1;
    this.Position = new Vector3(0, 0, 0);
    this.Position.X = 3;
    this.Position.Y += 2;
    this.Position.Z--;
    this.Node.Transform.Scale.X *= 4;
    out('vectors', 'write-back', v3(this.vel), v3(this.Position), v3(this.Node.Transform.Scale));
    const q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, Math.PI / 2);
    out('vectors', 'quat', v3(q.Rotate(Vector3.UnitX)), v3(Vector3.UnitZ.Rotated(Vector3.UnitY, Math.PI)));
    const m = Matrix4x4.CreateTranslation(1, 2, 3);
    out('vectors', 'matrix', v3(m.TransformPoint(Vector3.Zero)), v3(m.TransformDirection(Vector3.UnitX)), v3(m.Inverted().Translation));
    const v2 = new Vector2(3, 4);
    out('vectors', 'vec2', v2.Length(), fmt(v2.Angle()), v3(v2.ToXZ(1)));
  }
}

/* expected:
[vectors] ops (5, 7, 9) (3, 3, 3) (2, 4, 6) (4, 10, 18) (2, 2.5, 3) (-1, -2, -3)
[vectors] dot cross 32 (-3, 6, -3) 3.7417 14 5.1962
[vectors] statics (0, 0, 0) (0, 1, 0) 32 (2.5, 3.5, 4.5) (0, 0.6, 0.8)
[vectors] helpers (1, 0, 3) (0, 0, 0) (1.5774, 2.5774, 3.5774) (2, 0, 0)
[vectors] copy 1 100 true
[vectors] write-back (2, 5, 0) (3, 2, -1) (4, 1, 1)
[vectors] quat (0, 0, -1) (0, 0, -1)
[vectors] matrix (1, 2, 3) (1, 0, 0) (-1, -2, -3)
[vectors] vec2 5 0.9273 (3, 1, 4)
*/
