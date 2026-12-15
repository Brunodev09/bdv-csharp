// return / break / continue inside finally (they override how the try completed), destructuring catch bindings
function f3(): string { try { return 'try'; } finally { return 'finally-wins'; } }
function f4(): string { try { throw new Error('lost'); } finally { return 'swallowed'; } }
const log: string[] = [];
function f5(n: number): number {
  try {
    if (n > 2) return n * 10;
    log.push('try-normal');
  } catch (e) {
    return -1;
  } finally {
    log.push('finally ' + n);
    if (n === 5) return 55;
  }
  return n;
}
console.log(f3(), f4(), f5(1), f5(3), f5(5), log.join(','));
function loop(): string {
  const out: string[] = [];
  for (let i = 0; i < 5; i++) {
    try {
      if (i === 1) continue;
      if (i === 3) break;
      out.push('a' + i);
    } finally {
      out.push('f' + i);
      if (i === 0) continue;
    }
    out.push('b' + i);
  }
  outer: for (const x of [1, 2, 3]) {
    for (const y of [1, 2]) {
      try { if (y === 2) continue outer; } finally { out.push(`${x}${y}`); if (x === 2) break outer; }
    }
  }
  return out.join(' ');
}
console.log(loop());
function rethrow(): string {
  try { try { throw new RangeError('inner'); } finally { log.push('cleanup'); } } catch (e) { return (e as Error).message; }
}
function catchBinding(): string {
  try { throw Object.assign(new Error('bad'), { code: 42 }); } catch ({ message, code }: any) { return `${message}/${code}`; }
}
console.log(rethrow(), catchBinding(), log.at(-1));
function* gen(): Generator<number, string, unknown> { try { yield 1; yield 2; } finally { return 'finally-return'; } }
const g = gen();
console.log(JSON.stringify(g.next()), JSON.stringify(g.return("r")), JSON.stringify(g.next()), [...gen()].join());
async function af(): Promise<string> { try { await Promise.resolve(); throw new Error('x'); } finally { return 'async-finally'; } }
af().then(v => console.log(v));
