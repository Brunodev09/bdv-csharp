// Error subclasses with extra fields, instanceof, name/message, catching
class GameError extends Error {
  constructor(message: string, public code: number) { super(message); this.name = 'GameError'; }
}
class NotFound extends GameError {
  constructor(public what: string) { super(`${what} not found`, 404); this.name = 'NotFound'; }
}
class Plain extends Error {}
function fail(kind: number): never {
  if (kind === 0) throw new GameError('bad move', 400);
  if (kind === 1) throw new NotFound('sword');
  if (kind === 2) throw new Plain('plain one');
  if (kind === 3) throw new RangeError('out of range');
  if (kind === 4) throw new TypeError('wrong type');
  throw new Error('generic');
}
for (let k = 0; k < 6; k++) {
  try { fail(k); } catch (e) {
    if (e instanceof NotFound) console.log('NF', e.name, e.message, e.code, e.what, e instanceof GameError, e instanceof Error);
    else if (e instanceof GameError) console.log('GE', e.name, e.message, e.code);
    else if (e instanceof Error) console.log('E', e.name, e.message, String(e), e instanceof RangeError, e instanceof TypeError, e instanceof Plain);
  }
}
const e = new Error('msg');
console.log(e.message, e.name, String(e), `${e}`, e instanceof Error, typeof e);
const e2 = new Error();
console.log(JSON.stringify(e2.message), String(e2), new RangeError('r').name, new SyntaxError('s').toString());
const ec = new Error('outer', { cause: new Error('inner') });
console.log((ec.cause as Error).message);
try { const nul = null as unknown as { toString(): string }; nul.toString(); } catch (err) { console.log((err as Error).name, err instanceof TypeError); }
try { (undefined as unknown as { f(): void }).f(); } catch (err) { console.log((err as Error).name); }
try { const arr: number[] = []; arr.length = -1; } catch (err) { console.log((err as Error).name); }
