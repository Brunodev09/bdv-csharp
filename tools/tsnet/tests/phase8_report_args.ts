// tsnet phase 8 (Dive or Die's camp report): an object passed through `any` (a screen registry's args) to a function whose
// parameter is an object type with the same members as the caller's interface — the members must read the same.
interface LogEntry { day: number; text: string; kind: 'good' | 'bad' | 'info' | 'death' }
interface DayReport { day: number; lines: LogEntry[] }
interface GameState { day: number; data: Record<string, any> }
const state: GameState = { day: 1, data: {} };

async function passDay(): Promise<DayReport> {
  const s = state;
  const lines: LogEntry[] = [{ day: s.day, text: 'Ned died', kind: 'death' }];
  (s.data.survivors ??= {}).ledger = { day: s.day, nutrition: { value: 15 }, morale: { value: 15 } };
  s.day++;
  return { day: s.day - 1, lines };
}
interface ScreenDef { id: string; open(el: string, args: any, close: (r?: any) => void): void | (() => void) }
const screens = new Map<string, ScreenDef>();
const guard = (id: string, fn: (el: string, args: any, close: (r?: any) => void) => void | (() => void)) =>
  (el: string, args: any, close: (r?: any) => void) => { try { return fn(el, args, close); } catch (e) { console.log(`[hud] ${id} failed`, String(e)); return undefined; } };

function resolveLedger(s: GameState, day: number): { nutrition: any; morale: any } | null {
  const L = s.data.survivors?.ledger;
  if (L && L.nutrition && L.morale && (L.day === undefined || L.day === day)) return { nutrition: L.nutrition, morale: L.morale };
  return null;
}
function openDayReport(root: string, rep: { day: number; lines: LogEntry[] } | undefined, close: () => void): () => void {
  const s = state;
  const lines = rep?.lines ?? [];
  const day = rep?.day ?? s.day - 1;
  console.log(root, 'day', day, typeof day, 'lines', lines.length, lines[0]?.text, JSON.stringify(rep));
  const ledger = s ? resolveLedger(s, rep?.day ?? s.day - 1) : null;
  console.log('ledger', ledger !== null, ledger?.nutrition.value);
  close();
  return () => {};
}
screens.set('day-report', { id: 'day-report', open: guard('day-report', (el, args, close) => openDayReport(el, args, close)) });

function open<T = any>(id: string, args?: any): Promise<T> {
  const def = screens.get(id)!;
  return new Promise<T>(resolve => { def.open('el:' + id, args, (r?: any) => resolve(r)); });
}
async function main() {
  const rep: DayReport = await passDay();
  await open('day-report', rep);
  // the same through a typed local of the parameter's shape, and a literal
  openDayReport('direct', rep, () => {});
  openDayReport('literal', { day: 7, lines: [] }, () => {});
  openDayReport('none', undefined, () => {});
}
main();
