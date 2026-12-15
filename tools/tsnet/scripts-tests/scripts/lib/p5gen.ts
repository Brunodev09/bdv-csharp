// Pure helpers of phase5_generators.ts (no engine imports: `node --import ../node/register.mjs node-expect.ts` prints
// the expected lines in Node).
// The boot-screen pattern of LATTICE-12: a typewriter driven by generator methods that yield wait times, `yield*`
// delegating to another method and using its return value, two-way generators (next(v)), throw / return.
interface Part { text: string; tone: string }
interface Line { parts: Part[]; shown: number; blink?: boolean }

export class Typer {
  lines: Line[] = [];
  private gen: Generator<number, void, unknown> | null = null;
  private wait = 0;
  frames = 0;

  constructor(private script: string[]) { this.gen = this.run(); }

  private push(parts: Part[], shown = Infinity): Line { const l: Line = { parts, shown }; this.lines.push(l); return l; }
  private *type(parts: Part[], cps = 120): Generator<number, Line, unknown> {
    const l = this.push(parts, 0);
    const len = parts.reduce((n, p) => n + p.text.length, 0);
    while (l.shown < len) { l.shown = Math.min(len, l.shown + Math.max(1, Math.round(cps / 60))); yield 1 / 60; }
    return l;
  }
  private *run(): Generator<number, void, unknown> {
    for (let i = 0; i < this.script.length; i++) {
      const line = yield* this.type([{ text: this.script[i], tone: i === 0 ? 'white' : 'fg' }], i === 0 ? 60 : 240);
      if (i === 0) line.blink = true;
      yield i === 0 ? 0.1 : 0.05;
    }
  }
  /** One frame of 1/60 s; false when the script is done. */
  step(): boolean {
    this.frames++;
    if (!this.gen) return false;
    this.wait -= 1 / 60;
    while (this.wait <= 0 && this.gen) {
      const r = this.gen.next();
      if (r.done) { this.gen = null; break; }
      this.wait += r.value;
    }
    return this.gen !== null;
  }
  text(): string { return this.lines.map(l => l.parts.map(p => p.text).join('').slice(0, l.shown) + (l.blink ? '_' : '')).join('/'); }
}

function* accumulator(): Generator<number, string, number | undefined> {
  let total = 0;
  while (true) { const v = yield total; if (v === undefined) return `final ${total}`; total += v; }
}
function* guarded(log: string[]): Generator<string, string, string> {
  try {
    const a = yield 'ready';
    try { log.push('got ' + a); yield 'working'; } catch (e) { log.push('caught ' + String(e)); yield 'recovered'; }
    yield 'more';
  } finally { log.push('finally'); }
  return 'end';
}
const objGen = { *pairs(n: number) { for (let i = 0; i < n; i++) yield [i, i * i] as const; } };
const gfx = function* (from: number) { let x = from; while (x > 0) x = (yield x) ?? x - 1; };

export function generatorLines(): string[] {
  const out: string[] = [];
  const acc = accumulator();
  out.push([acc.next().value, acc.next(5).value, acc.next(10).value, JSON.stringify(acc.next())].join(' '));
  const log: string[] = [];
  const g = guarded(log);
  out.push([g.next().value, g.next('job').value, g.throw('oops').value, g.next().value, JSON.stringify(g.return('stop')), JSON.stringify(g.next())].join(' ') + ' | ' + log.join(','));
  out.push([...objGen.pairs(4)].map(([a, b]) => `${a}:${b}`).join(' '));
  const c = gfx(5);
  out.push([c.next().value, c.next().value, c.next(2).value, c.next().value, c.next().done].join(' '));
  const t = new Typer(['BOOT', 'MEMORY OK', 'READY']);
  let frames = 0;
  while (t.step()) { frames++; if (frames === 3) out.push('frame 3: ' + t.text()); }
  out.push(`done after ${t.frames} frames: ${t.text()}`);
  return out;
}
