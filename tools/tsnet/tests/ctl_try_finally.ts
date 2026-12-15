// try/catch/finally ordering, return inside try with finally, finally overriding return, nested try
const log: string[] = [];
function f1() { try { log.push('try'); return 'from-try'; } finally { log.push('finally'); } }
console.log(f1(), log.join('>'));
log.length = 0;
function f2(): string { try { throw new Error('boom'); } catch (e) { log.push('catch:' + (e as Error).message); return 'from-catch'; } finally { log.push('finally'); } }
console.log(f2(), log.join('>'));
function f4(): number { let x = 1; try { return x; } finally { x = 99; } }
console.log(f4());
log.length = 0;
function f5() {
  for (let i = 0; i < 3; i++) {
    try { if (i === 1) continue; if (i === 2) break; log.push('body' + i); } finally { log.push('fin' + i); }
  }
  return log.join(' ');
}
console.log(f5());
log.length = 0;
try {
  try { log.push('inner-try'); throw new Error('inner'); }
  catch (e) { log.push('inner-catch'); throw new Error('rethrown:' + (e as Error).message); }
  finally { log.push('inner-finally'); }
} catch (e) { log.push('outer-catch:' + (e as Error).message); } finally { log.push('outer-finally'); }
console.log(log.join(' > '));
function f6(): string { try { try { return 'a'; } finally { log.push('f6-inner'); } } finally { log.push('f6-outer'); } }
log.length = 0;
console.log(f6(), log.join());
let counter = 0;
function f7() { try { counter++; return counter; } finally { counter += 10; } }
console.log(f7(), counter);
function f8() { try { return; } finally { log.push('f8'); } }
console.log(f8(), log.includes('f8'));
try { log.length = 0; } catch { console.log('unreached'); } finally { console.log('optional catch binding ok'); }
