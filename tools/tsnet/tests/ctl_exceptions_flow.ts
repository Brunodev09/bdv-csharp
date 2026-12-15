// exceptions crossing function boundaries, finally in callbacks, error accumulation, stack-like unwinding
const trail: string[] = [];
function level3(n: number) { trail.push('l3-enter'); try { if (n > 1) throw new Error('deep ' + n); return n; } finally { trail.push('l3-finally'); } }
function level2(n: number) { trail.push('l2-enter'); try { return level3(n) * 10; } finally { trail.push('l2-finally'); } }
function level1(n: number) { try { return 'ok ' + level2(n); } catch (e) { return 'caught ' + (e as Error).message; } }
console.log(level1(1), '|', trail.join(','));
trail.length = 0;
console.log(level1(2), '|', trail.join(','));
const results = [1, 2, 3, 4].map(n => { try { if (n % 2) throw n; return 'even' + n; } catch (e) { return 'odd' + e; } finally { trail.push('fin' + n); } });
console.log(results.join(), trail.slice(-4).join());
const errors: string[] = [];
const tasks = [() => 1, () => { throw new TypeError('t2'); }, () => 3, () => { throw new Error('t4'); }];
const values = tasks.map((t, i) => { try { return t(); } catch (e) { errors.push(`${i}:${(e as Error).name}:${(e as Error).message}`); return -1; } });
console.log(values.join(), errors.join(' '));
function parse(s: string): number { const n = Number(s); if (Number.isNaN(n)) throw new SyntaxError(`not a number: "${s}"`); return n; }
let total = 0;
for (const s of ['1', 'x', '2.5', '', ' 3 ', 'NaN']) { try { total += parse(s); } catch (e) { console.log((e as Error).name, (e as Error).message); } }
console.log(total);
function cleanup(): string { const res: string[] = []; for (const r of ['a', 'b']) { try { res.push('use ' + r); if (r === 'b') return res.join(';'); } finally { res.push('close ' + r); } } return 'unreached'; }
console.log(cleanup());
