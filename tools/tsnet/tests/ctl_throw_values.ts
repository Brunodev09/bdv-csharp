// throwing non-Error values: string, number, object, null, undefined, arrays; rethrow; catch narrowing
const throwers: (() => never)[] = [
  () => { throw 'a string'; },
  () => { throw 42; },
  () => { throw { code: 7, msg: 'obj' }; },
  () => { throw null; },
  () => { throw undefined; },
  () => { throw [1, 2]; },
  () => { throw new Error('real'); },
  () => { throw false; },
];
for (const t of throwers) {
  try { t(); } catch (e: unknown) {
    const kind = e instanceof Error ? 'Error' : e === null ? 'null' : Array.isArray(e) ? 'array' : typeof e;
    const detail = e instanceof Error ? e.message : typeof e === 'object' && e !== null && 'code' in e ? `code=${(e as { code: number }).code}` : String(e);
    console.log(kind, detail);
  }
}
function risky(n: number): number { if (n < 0) throw new RangeError('negative'); if (n === 0) throw 'zero'; return 1 / n; }
function safe(n: number): string { try { return risky(n).toFixed(3); } catch (e) { if (e instanceof RangeError) return 'range:' + e.message; throw e; } }
for (const n of [4, -1, 0]) { try { console.log(safe(n)); } catch (e) { console.log('escaped', e); } }
function wrap(): string { try { throw 1; } catch (e) { try { throw (e as number) + 1; } catch (e2) { return `inner ${e2} outer ${e}`; } } }
console.log(wrap());
let attempts = 0;
function flaky(): string { attempts++; if (attempts < 3) throw new Error('fail#' + attempts); return 'ok after ' + attempts; }
let result = '';
for (let i = 0; i < 5 && !result; i++) { try { result = flaky(); } catch (e) { console.log('retry', (e as Error).message); } }
console.log(result);
