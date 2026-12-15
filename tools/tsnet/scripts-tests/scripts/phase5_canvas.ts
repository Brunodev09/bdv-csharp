import { NodeScript, Canvas2D, InputManager, InputEvent, InputEventText, InputEventMouseButton } from 'bdv';
import { out } from './lib/check';

/** Engine members with C# conversions and indexers (bdv.d.ts): `ctx.fillStyle = '#ff8000'` (a string for a CanvasStyle
 *  property, through its op_Implicit), `img.data[i]` (an int indexer: Uint8ClampedArray), the input additions
 *  (InputManager.CursorShape, text / mouse button events with modifiers). */
export class Phase5Canvas extends NodeScript {
  override Ready(): void {
    const c = new Canvas2D(4, 2);
    c.fillStyle = '#ff8000';
    c.fillRect(0, 0, 2, 2);
    c.fillStyle = 'rgba(0, 0, 255, 1)';
    c.fillRect(2, 0, 2, 2);
    const img = c.getImageData(0, 0, 4, 2);
    const d = img.data;
    out('canvas', [d[0], d[1], d[2], d[3]].join(','), [d[8], d[9], d[10], d[11]].join(','));
    d[0] = 7;
    img.data[1] = 300;
    d[2] += 40.6;
    c.putImageData(img, 0, 0);
    const back = c.getImageData(0, 0, 1, 1).data;
    out('canvas', [back[0], back[1], back[2]].join(','), img.width + 'x' + img.height);
    InputManager.CursorShape = 'pointer';
    out('canvas', InputManager.CursorShape, describe(null));
  }
}

function describe(e: InputEvent | null): string {
  if (e instanceof InputEventText) return 'text ' + e.Text;
  if (e instanceof InputEventMouseButton) return `button ${e.ButtonIndex} left=${e.IsLeft} right=${e.IsRight} shift=${e.Shift} cmd=${e.CommandOrCtrl}`;
  return 'no event';
}

/* expected:
[canvas] 255,128,0,255 0,0,255,255
[canvas] 7,255,41 4x2
[canvas] pointer no event
*/
