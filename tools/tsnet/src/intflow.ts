// Flow-sensitive integer ranges for one function body (abstract interpretation over the TS AST).
//
// For every `number` local the analysis computes the interval of values each assignment can store; a local whose
// assignments all store int32 values (never −0, NaN, a fraction or undefined) can be a C# `int`. Conditions refine
// ranges on each branch (`if (l >= n) break;` bounds `l` afterwards), loops iterate to a fixpoint (widening after a few
// rounds, then narrowing), so heap / binary-search / grid loops get proven bounds that a flow-insensitive pass misses.
//
// The same analysis, seeded with guard ranges at a statement ("speculative versioning": the emitter checks at run
// time that some locals hold small non-negative integers and runs an int-typed copy of the rest of the block, the
// original otherwise), proves what the int copy may use.
import ts from 'typescript';
import type { Compiler } from './compiler.ts';
import { type Range, I32_MIN, I32_MAX, fits32 } from './intinfer.ts';

const SK = ts.SyntaxKind;
const SAFE = 2 ** 53;
const INF = Infinity;
const MAX_ARR = 0x7FFFFFC7, MAX_STR = 0x3FFFFFDF;

/** Abstract value of a local: an integer interval, TOP (any JS number / not an exact integer), BOT (no value yet).
 *  `undef` marks a `let` read while it can still hold undefined. */
/** `real`: the interval holds non-integral values too (a quotient), so it bounds but does not prove an integer. */
interface AV { lo: number; hi: number; top: boolean; undef: boolean; real?: boolean }
const BOT: AV = { lo: INF, hi: -INF, top: false, undef: false };
const TOP: AV = { lo: -INF, hi: INF, top: true, undef: false };
const realRng = (lo: number, hi: number): AV => (lo > hi ? BOT : { lo, hi, top: false, undef: false, real: true });
const isBot = (a: AV) => !a.top && !a.undef && a.lo > a.hi;
const rng = (lo: number, hi: number): AV => (lo > hi ? BOT : { lo, hi, top: false, undef: false });
function join(a: AV, b: AV): AV {
  if (isBot(a)) return b;
  if (isBot(b)) return a;
  if (a.top || b.top) return { ...TOP, undef: a.undef || b.undef };
  return { lo: Math.min(a.lo, b.lo), hi: Math.max(a.hi, b.hi), top: false, undef: a.undef || b.undef, real: !!(a.real || b.real) };
}
const eqAV = (a: AV, b: AV) => a.lo === b.lo && a.hi === b.hi && a.top === b.top && a.undef === b.undef && !!a.real === !!b.real;
/** A (possibly unbounded) interval of values: not TOP, not undefined, not empty. Bounds stay valid bounds of the JS
 *  double value even past 2^53 (rounding is monotone), but only an exact range proves an exact integer. */
const isRange = (a: AV) => !a.top && !a.undef && a.lo <= a.hi;
/** An exact integer range (not TOP, not undefined, not empty, within ±2^53, integral). */
const exact = (a: AV) => isRange(a) && !a.real && a.lo >= -SAFE && a.hi <= SAFE;
/** ToInt32 of a value in this interval when it stays an int32 interval: integers in range, or a non-negative real
 *  below 2^31 (truncation = floor, never −0). */
const asI32 = (a: AV): AV | null => (exact(a) && a.lo >= I32_MIN && a.hi <= I32_MAX ? a
  : isRange(a) && a.real && a.lo >= 0 && a.hi < 2 ** 31 ? rng(Math.floor(a.lo), Math.floor(a.hi)) : null);
const mul = (p: number, q: number) => (p === 0 || q === 0 ? 0 : p * q);
const toRange = (a: AV): Range | null => (exact(a) ? { lo: a.lo, hi: a.hi } : null);

/** Values of the candidates at one program point, as flat arrays (clone / join are the hot operations). Copy on
 *  write: a clone shares the arrays until either side writes (most branches change nothing). */
class EnvA {
  readonly ix: Map<ts.Symbol, number>; lo: Float64Array; hi: Float64Array; f: Uint8Array;
  private owned: boolean;
  constructor(ix: Map<ts.Symbol, number>, lo: Float64Array, hi: Float64Array, f: Uint8Array, owned = true) { this.ix = ix; this.lo = lo; this.hi = hi; this.f = f; this.owned = owned; }
  static empty(ix: Map<ts.Symbol, number>) { const n = ix.size; return new EnvA(ix, new Float64Array(n), new Float64Array(n), new Uint8Array(n)); }
  /** Make the arrays this env's own before writing them directly. */
  own(): this { if (!this.owned) { this.lo = this.lo.slice(); this.hi = this.hi.slice(); this.f = this.f.slice(); this.owned = true; } return this; }
  /** undefined: the local has no value yet on this path (its declaration has not run). */
  get(s: ts.Symbol): AV | undefined {
    const i = this.ix.get(s);
    if (i === undefined || !(this.f[i] & 1)) return undefined;
    return { lo: this.lo[i], hi: this.hi[i], top: !!(this.f[i] & 2), undef: !!(this.f[i] & 4), real: !!(this.f[i] & 8) };
  }
  set(s: ts.Symbol, v: AV) {
    const i = this.ix.get(s);
    if (i === undefined) return;
    const fl = 1 | (v.top ? 2 : 0) | (v.undef ? 4 : 0) | (v.real ? 8 : 0);
    if (this.lo[i] === v.lo && this.hi[i] === v.hi && this.f[i] === fl) return;
    this.own();
    this.lo[i] = v.lo; this.hi[i] = v.hi; this.f[i] = 1 | (v.top ? 2 : 0) | (v.undef ? 4 : 0) | (v.real ? 8 : 0);
  }
  clone() { this.owned = false; return new EnvA(this.ix, this.lo, this.hi, this.f, false); }
}
type Env = EnvA | null;   // null = unreachable
const clone = (e: Env): Env => (e ? e.clone() : null);
function joinEnv(a: Env, b: Env): Env {
  if (!a) return clone(b);
  if (!b) return clone(a);
  const r = a.clone();
  if (a.lo === b.lo && a.hi === b.hi && a.f === b.f) return r;   // the same shared state
  const n = r.f.length;
  for (let i = 0; i < n; i++) {
    const fb = b.f[i];
    if (!(fb & 1)) continue;
    const fa = r.f[i];
    let nlo: number, nhi: number, nf: number;
    if (!(fa & 1)) { nlo = b.lo[i]; nhi = b.hi[i]; nf = fb; }
    else {
      const top = (fa | fb) & 2, undef = (fa | fb) & 4, real = (fa | fb) & 8;
      if (top) { nlo = -INF; nhi = INF; nf = 1 | 2 | undef; }
      else {
        // empty intervals (lo > hi) are BOT
        nlo = r.lo[i]; nhi = r.hi[i];
        const aEmpty = nlo > nhi, bEmpty = b.lo[i] > b.hi[i];
        if (aEmpty) { nlo = b.lo[i]; nhi = b.hi[i]; }
        else if (!bEmpty) { if (b.lo[i] < nlo) nlo = b.lo[i]; if (b.hi[i] > nhi) nhi = b.hi[i]; }
        nf = 1 | undef | real;
      }
    }
    if (nlo === r.lo[i] && nhi === r.hi[i] && nf === r.f[i]) continue;
    r.own();
    r.lo[i] = nlo; r.hi[i] = nhi; r.f[i] = nf;
  }
  return r;
}
function eqEnv(a: Env, b: Env): boolean {
  if (!a || !b) return a === b;
  const n = a.f.length;
  for (let i = 0; i < n; i++) if (a.f[i] !== b.f[i] || a.lo[i] !== b.lo[i] || a.hi[i] !== b.hi[i]) return false;
  return true;
}

interface Target { node: ts.Node; label?: string; breaks: Env[]; conts: Env[]; isLoop: boolean }

export interface Guard { sym: ts.Symbol; lo: number; hi: number }
/** Guards that hold from statement `at` on (the speculative copy of the rest of its block). */
export interface GuardSet { at: ts.Statement; guards: Guard[] }

/** Result of one analysis (the base one, or a speculative version seeded with guards at a statement). */
export class FlowResult {
  /** Join of all values stored into each candidate. */
  stored = new Map<ts.Symbol, AV>();
  /** Range of each evaluated expression (join over the visits of the final pass). */
  exprs = new Map<ts.Node, AV>();
  /** Candidates read while possibly undefined / assigned through destructuring or other unsupported forms. */
  poisoned = new Set<ts.Symbol>();
  /** Writes of cached fields (`this.f`) with their position: a field's int cache only needs the writes inside its
   *  speculative region to be int32. */
  fieldDefs: { sym: ts.Symbol; pos: number; v: AV }[] = [];
  fieldIntIn(s: ts.Symbol, start: number, end: number): boolean {
    let v = BOT;
    for (const d of this.fieldDefs) if (d.sym === s && d.pos >= start && d.pos < end) v = join(v, d.v);
    return isBot(v) || (exact(v) && v.lo >= I32_MIN && v.hi <= I32_MAX);
  }
  intVar(s: ts.Symbol): boolean {
    if (this.poisoned.has(s)) return false;
    const v = this.stored.get(s);
    return !!v && exact(v) && v.lo >= I32_MIN && v.hi <= I32_MAX;
  }
  range(n: ts.Node): Range | null { const v = this.exprs.get(n); return v ? toRange(v) : null; }
}

/** Per-function flow analysis. */
export class FlowInt {
  private c: Compiler;
  private checker: ts.TypeChecker;
  readonly fn: ts.Node;
  /** number locals declared in this function (not in nested functions). */
  readonly cands = new Set<ts.Symbol>();
  /** declaring statement of each candidate (for "declared inside a region"). */
  readonly declOf = new Map<ts.Symbol, ts.Node>();
  /** Number fields of `this` tracked like locals: in a "leaf" method (no calls into user code, no closures, no writes
   *  of that field through another reference) `this.f` only changes through this method's own writes. */
  readonly fieldSyms = new Set<ts.Symbol>();
  /** never-reassigned locals whose initializer cannot be an integer expression (no env slot). */
  readonly staticTop = new Set<ts.Symbol>();
  /** candidates assigned anywhere other than their declaration (incl. nested functions). */
  readonly reassigned = new Set<ts.Symbol>();
  private assignedInClosure = new Set<ts.Symbol>();
  /** every symbol assigned in this function (parameters included), outside declarations */
  private written = new Set<ts.Symbol>();
  private res!: FlowResult;
  private env: Env = null;
  /** candidate → slot in the environment arrays */
  private ix = new Map<ts.Symbol, number>();
  private targets: Target[] = [];
  private pendingLabel: string | undefined;
  private guardMap = new Map<ts.Statement, Guard[]>();
  private outer: (s: ts.Symbol) => AV | undefined;
  private recording = true;

  constructor(c: Compiler, fn: ts.Node, outer: (s: ts.Symbol) => AV | undefined) {
    this.c = c; this.checker = c.checker; this.fn = fn; this.outer = outer;
    this.collect();
  }

  private isNum(t: ts.Type): boolean { return !(t.flags & ts.TypeFlags.EnumLike) && !!(t.flags & (ts.TypeFlags.Number | ts.TypeFlags.NumberLiteral)); }
  // checker lookups are the expensive part of every pass: cache them per node
  private symCache = new Map<ts.Node, ts.Symbol | undefined>();
  private numCache = new Map<ts.Node, boolean>();
  private symAt(n: ts.Node): ts.Symbol | undefined {
    if (this.symCache.has(n)) return this.symCache.get(n);
    let s = this.checker.getSymbolAtLocation(n);
    if (s && s.flags & ts.SymbolFlags.Alias) { try { s = this.checker.getAliasedSymbol(s); } catch { } }
    this.symCache.set(n, s);
    return s;
  }
  private numAt(n: ts.Node): boolean {
    let v = this.numCache.get(n);
    if (v === undefined) { v = this.isNum(this.checker.getTypeAtLocation(n)); this.numCache.set(n, v); }
    return v;
  }

  private collect() {
    const fn = this.fn;
    const inNested = (n: ts.Node) => { for (let p = n.parent; p && p !== fn; p = p.parent) if (ts.isFunctionLike(p) || ts.isClassLike(p)) return true; return false; };
    const visit = (n: ts.Node) => {
      if (ts.isVariableDeclaration(n) && !inNested(n) && !this.c.isModuleLevel(n)) {
        const list = n.parent;
        const loopHead = ts.isVariableDeclarationList(list) && (ts.isForOfStatement(list.parent) || ts.isForInStatement(list.parent));
        const isVar = ts.isVariableDeclarationList(list) && !(list.flags & (ts.NodeFlags.Let | ts.NodeFlags.Const));
        const names: ts.Identifier[] = [];
        const coll = (b: ts.BindingName) => { if (ts.isIdentifier(b)) names.push(b); else for (const el of b.elements) if (!ts.isOmittedExpression(el)) coll(el.name); };
        coll(n.name);
        for (const id of names) {
          const s = this.checker.getSymbolAtLocation(id);
          if (!s || loopHead || isVar || !this.isNum(this.checker.getTypeOfSymbol(s))) continue;
          this.cands.add(s);
          this.declOf.set(s, n);
        }
      }
      ts.forEachChild(n, visit);
    };
    const body = ts.isSourceFile(fn) ? fn : (fn as ts.FunctionLikeDeclaration).body;
    if (body) visit(body);
    this.collectWrites(body);
    if (body && (ts.isMethodDeclaration(fn)) && fn.body) this.collectFields(fn);
    for (const sy of this.cands) {
      if (this.fieldSyms.has(sy)) continue;
      if (this.reassigned.has(sy)) continue;
      const d = this.declOf.get(sy) as ts.VariableDeclaration;
      if (!ts.isIdentifier(d.name) || !d.initializer || !mayBeInt(d.initializer)) this.staticTop.add(sy);
    }
  }
  private collectFields(fn: ts.MethodDeclaration) {
    const reads = new Set<ts.Symbol>();
    const otherWrites = new Set<string>();
    let leaf = true;
    const ints = this.c.ints;
    const typedRecv = (e: ts.Expression) => ints?.containerKind(e) === 'typed';
    const isThisField = (pa: ts.PropertyAccessExpression): ts.Symbol | undefined => {
      if (pa.expression.kind !== SK.ThisKeyword) return undefined;
      const ps = this.checker.getSymbolAtLocation(pa.name);
      const d = ps?.valueDeclaration;
      if (!ps || !d || !ts.isPropertyDeclaration(d) || !ts.isClassLike(d.parent)) return undefined;
      if (ts.getCombinedModifierFlags(d) & ts.ModifierFlags.Static) return undefined;
      if (this.c.isDefinable(ps)) return undefined;   // an Object.defineProperty target is a property (no ref, maybe an accessor)
      // a script field stored as another C# number type (`Count: int`, an exported float): not a double slot
      if (this.c.scriptMode && this.c.fieldStorageCt(d, { k: 'double' }).k !== 'double') return undefined;
      return this.isNum(this.checker.getTypeOfSymbol(ps)) ? ps : undefined;
    };
    const visit = (n: ts.Node) => {
      if (!leaf) return;
      if (n !== fn && (ts.isFunctionLike(n) || ts.isClassLike(n))) { leaf = false; return; }
      if (ts.isCallExpression(n)) {
        const ce = skipP(n.expression);
        const mathCall = ts.isPropertyAccessExpression(ce) && ts.isIdentifier(ce.expression) && ce.expression.text === 'Math';
        const typedCall = ts.isPropertyAccessExpression(ce) && typedRecv(ce.expression) && ['set', 'fill', 'subarray', 'slice', 'indexOf', 'includes', 'copyWithin'].includes(ce.name.text);
        if (!mathCall && !typedCall) { leaf = false; return; }
      }
      if (ts.isNewExpression(n)) {
        const ce = n.expression;
        if (!ts.isIdentifier(ce) || !/^(Int8|Uint8|Uint8Clamped|Int16|Uint16|Int32|Uint32|Float32|Float64)Array$/.test(ce.text)) { leaf = false; return; }
      }
      if (ts.isPropertyAccessExpression(n)) {
        const ps = this.checker.getSymbolAtLocation(n.name);
        if (ps && ps.flags & ts.SymbolFlags.Accessor) { leaf = false; return; }
        const f = isThisField(n);
        if (f) reads.add(f);
        else {
          // a write of the same field name through another reference could alias `this`
          const gp = n.parent;
          if ((ts.isBinaryExpression(gp) && gp.left === n && gp.operatorToken.kind >= SK.FirstAssignment && gp.operatorToken.kind <= SK.LastAssignment)
            || ((ts.isPrefixUnaryExpression(gp) || ts.isPostfixUnaryExpression(gp)) && (gp.operator === SK.PlusPlusToken || gp.operator === SK.MinusMinusToken))) otherWrites.add(n.name.text);
        }
      }
      if (ts.isElementAccessExpression(n) && !typedRecv(n.expression) && ints?.containerKind(n.expression) !== 'arr') {
        // obj[key] on anything else may reach a field by name
        leaf = false; return;
      }
      if (ts.isDeleteExpression(n)) { leaf = false; return; }
      ts.forEachChild(n, visit);
    };
    visit(fn.body!);
    if (process.env.TSNET_SPLITLOG === '2') console.error(`[fields] ${(fn.name as ts.Identifier).text} leaf=${leaf} reads=${[...reads].map(r => r.name)} other=${[...otherWrites]}`);
    if (!leaf) return;
    for (const f of reads) {
      if (otherWrites.has(f.name)) continue;
      this.fieldSyms.add(f);
      this.cands.add(f);
      this.declOf.set(f, fn);
    }
  }

  private collectWrites(body: ts.Node | undefined) {
    const fn = this.fn;
    const inNested = (n: ts.Node) => { for (let p = n.parent; p && p !== fn; p = p.parent) if (ts.isFunctionLike(p) || ts.isClassLike(p)) return true; return false; };
    // writes other than the declaration
    const markTarget = (e: ts.Node, nested: boolean) => {
      for (const s of targetSyms(e, this.checker)) { this.written.add(s); if (this.cands.has(s)) { this.reassigned.add(s); if (nested) this.assignedInClosure.add(s); } }
    };
    const w = (n: ts.Node) => {
      if (ts.isBinaryExpression(n) && n.operatorToken.kind >= SK.FirstAssignment && n.operatorToken.kind <= SK.LastAssignment) markTarget(n.left, inNested(n));
      else if ((ts.isPrefixUnaryExpression(n) || ts.isPostfixUnaryExpression(n)) && (n.operator === SK.PlusPlusToken || n.operator === SK.MinusMinusToken)) markTarget(n.operand, inNested(n));
      else if ((ts.isForOfStatement(n) || ts.isForInStatement(n)) && !ts.isVariableDeclarationList(n.initializer)) markTarget(n.initializer, inNested(n));
      ts.forEachChild(n, w);
    };
    if (body) w(body);
  }

  /** Base analysis (no guards). */
  analyze(): FlowResult { return this.run([]); }
  /** Speculative analysis: from each set's statement on, its guarded locals hold integers in their ranges. */
  analyzeGuarded(sets: GuardSet[]): FlowResult {
    // the same guard sets are often asked twice (a split's probe, then the nested split itself)
    const key = sets.map(g => `${g.at.pos}:${g.guards.map(x => `${symId(x.sym)}@${x.lo}-${x.hi}`).join(',')}`).join(';');
    let r = this.guardedCache.get(key);
    if (!r) { const t0 = performance.now(); r = this.run(sets); this.guardedCache.set(key, r); if (process.env.TSNET_FLOWSTAT) { guardedStat.n++; guardedStat.ms += performance.now() - t0; } }
    else if (process.env.TSNET_FLOWSTAT) guardedStat.hits++;
    return r;
  }
  private guardedCache = new Map<string, FlowResult>();

  private run(sets: GuardSet[]): FlowResult {
    this.res = new FlowResult();
    for (const s of this.assignedInClosure) this.res.poisoned.add(s);
    this.guardMap = new Map(sets.map(g => [g.at, g.guards]));
    this.guardOuter = new Map();
    if (!this.ix.size && this.cands.size) {
      // only locals that can hold an integer get a slot; the others read TOP (or their guard value)
      for (const c of this.cands) if (!this.staticTop.has(c)) this.ix.set(c, this.ix.size);
    }
    this.env = EnvA.empty(this.ix);
    for (const f of this.fieldSyms) if (this.ix.has(f)) this.env.set(f, TOP);
    this.targets = [];
    const fn = this.fn;
    if (ts.isSourceFile(fn)) { for (const st of fn.statements) if (!ts.isFunctionDeclaration(st) && !ts.isClassDeclaration(st)) this.stmt(st); }
    else {
      const body = (fn as ts.FunctionLikeDeclaration).body;
      if (body) { if (ts.isBlock(body)) this.stmt(body); else this.ev(body); }
    }
    return this.res;
  }

  private memos = new Map<string, Map<ts.Node, unknown>>();
  private memo<T>(kind: string, n: ts.Node, f: () => T): T {
    let m = this.memos.get(kind);
    if (!m) this.memos.set(kind, m = new Map());
    if (m.has(n)) return m.get(n) as T;
    const v = f();
    m.set(n, v);
    return v;
  }

  // ── values ──────────────────────────────────────────────────────────────────────────────────

  private read(s: ts.Symbol): AV {
    if (this.cands.has(s)) {
      if (this.res.poisoned.has(s)) return TOP;
      if (!this.ix.has(s)) return this.guardOuter.get(s) ?? TOP;
      const v = this.env?.get(s);
      if (!v) return TOP;   // read before its declaration ran (closures, hoisting): unknown
      if (v.undef) { this.res.poisoned.add(s); return TOP; }
      return v;
    }
    const g = this.guardOuter.get(s);
    if (g) return g;
    const o = this.outer(s);
    if (o) return o;
    const k = this.c.ints?.constInt(s);
    if (k !== undefined) return rng(k, k);
    return TOP;
  }
  private write(s: ts.Symbol, v: AV, at?: ts.Node) {
    if (!this.cands.has(s)) return;
    if (this.env && this.ix.has(s)) this.env.set(s, v);
    if (this.recording) {
      this.res.stored.set(s, join(this.res.stored.get(s) ?? BOT, v));
      if (this.fieldSyms.has(s)) this.res.fieldDefs.push({ sym: s, pos: at ? at.pos : -1, v });
    }
  }
  private note(n: ts.Node, v: AV): AV {
    if (this.recording && this.env) this.res.exprs.set(n, join(this.res.exprs.get(n) ?? BOT, v));
    return v;
  }

  // ── expressions ─────────────────────────────────────────────────────────────────────────────

  private ev(e: ts.Expression): AV {
    if (!this.env) return BOT;
    return this.note(e, this.ev0(e));
  }
  private ev0(e: ts.Expression): AV {
    switch (e.kind) {
      case SK.NumericLiteral: { const v = Number(e.getText().replace(/_/g, '')); return Number.isInteger(v) && Math.abs(v) <= SAFE ? rng(v, v) : TOP; }
      case SK.ParenthesizedExpression: return this.ev((e as ts.ParenthesizedExpression).expression);
      case SK.NonNullExpression: return this.ev((e as ts.NonNullExpression).expression);
      case SK.SatisfiesExpression: return this.ev((e as ts.SatisfiesExpression).expression);
      case SK.AsExpression: case SK.TypeAssertionExpression: {
        const x = e as ts.AsExpression;
        const v = this.ev(x.expression);
        return x.type.kind === SK.NumberKeyword ? v : TOP;
      }
      case SK.Identifier: { const s = this.symAt(e); return s ? this.read(s) : TOP; }
      case SK.PrefixUnaryExpression: {
        const p = e as ts.PrefixUnaryExpression;
        switch (p.operator) {
          case SK.MinusToken: {
            if (ts.isNumericLiteral(p.operand)) { const v = -Number(p.operand.getText().replace(/_/g, '')); this.ev(p.operand); return Number.isInteger(v) && v !== 0 && Math.abs(v) <= SAFE ? rng(v, v) : TOP; }
            const a = this.ev(p.operand);
            return exact(a) && (a.lo > 0 || a.hi < 0) ? rng(-a.hi, -a.lo) : TOP;
          }
          case SK.PlusToken: { const a = this.ev(p.operand); return this.numAt(p.operand) ? a : TOP; }
          case SK.TildeToken: this.ev(p.operand); return rng(I32_MIN, I32_MAX);
          case SK.ExclamationToken: this.cond(p.operand); return TOP;
          case SK.PlusPlusToken: case SK.MinusMinusToken: return this.update(p.operand, p.operator === SK.PlusPlusToken ? 1 : -1, true);
        }
        this.ev(p.operand);
        return TOP;
      }
      case SK.PostfixUnaryExpression: {
        const p = e as ts.PostfixUnaryExpression;
        return this.update(p.operand, p.operator === SK.PlusPlusToken ? 1 : -1, false);
      }
      case SK.BinaryExpression: return this.binary(e as ts.BinaryExpression);
      case SK.ConditionalExpression: {
        const c = e as ts.ConditionalExpression;
        const [t, f] = this.branch(c.condition);
        this.env = t; const a = this.ev(c.whenTrue); const et = this.env;
        this.env = f; const b = this.ev(c.whenFalse); const ef = this.env;
        this.env = joinEnv(et, ef);
        return join(et ? a : BOT, ef ? b : BOT);
      }
      case SK.PropertyAccessExpression: {
        const pa = e as ts.PropertyAccessExpression;
        if (this.fieldSyms.size && pa.expression.kind === SK.ThisKeyword) { const fs = this.symAt(pa.name); if (fs && this.fieldSyms.has(fs)) return this.read(fs); }
        this.ev(pa.expression);
        if (pa.name.text === 'length' && !pa.questionDotToken) {
          const k = this.memo('ck', pa.expression, () => this.c.ints?.containerKind(pa.expression) ?? null);
          if (k === 'arr' || k === 'typed') return rng(0, MAX_ARR);
          if (k === 'string') return rng(0, MAX_STR);
        }
        return TOP;
      }
      case SK.ElementAccessExpression: {
        const ea = e as ts.ElementAccessExpression;
        this.ev(ea.expression);
        const i = this.ev(ea.argumentExpression);
        // an element of a constant integer table (module const array literal, never mutated)
        const tbl = this.memo('ca', ea.expression, () => this.c.ints?.constArray(ea.expression) ?? null);
        if (tbl && exact(i) && i.lo >= 0 && i.hi < tbl.len && !ea.questionDotToken) return rng(tbl.lo, tbl.hi);
        return TOP;
      }
      case SK.CallExpression: return this.call(e as ts.CallExpression);
      case SK.ArrowFunction: case SK.FunctionExpression: case SK.ClassExpression: return TOP;   // analysed on their own
      default: {
        ts.forEachChild(e, ch => { if (ts.isExpression(ch)) this.ev(ch); else this.walkOther(ch); });
        return TOP;
      }
    }
  }
  /** Children that are not expressions (object literal members, template spans…): evaluate their expressions. */
  private walkOther(n: ts.Node) {
    if (ts.isFunctionLike(n) || ts.isClassLike(n)) return;
    ts.forEachChild(n, ch => { if (ts.isExpression(ch)) this.ev(ch); else this.walkOther(ch); });
  }

  private targetSym(e: ts.Expression): ts.Symbol | undefined {
    let x = e;
    while (ts.isParenthesizedExpression(x) || ts.isNonNullExpression(x)) x = x.expression;
    if (ts.isPropertyAccessExpression(x) && x.expression.kind === SK.ThisKeyword && this.fieldSyms.size) {
      const fs = this.symAt(x.name);
      return fs && this.fieldSyms.has(fs) ? fs : undefined;
    }
    if (!ts.isIdentifier(x)) return undefined;
    const s = this.symAt(x);
    return s && this.cands.has(s) ? s : undefined;
  }

  private update(target: ts.Expression, d: number, prefix: boolean): AV {
    const s = this.targetSym(target);
    if (!s) { this.ev(target); return TOP; }
    const cur = this.read(s);
    const nv = isRange(cur) ? (cur.real ? realRng : rng)(cur.lo + d, cur.hi + d) : TOP;
    this.write(s, nv, target);
    this.note(target, prefix ? nv : cur);
    return prefix ? nv : cur;
  }

  /** + - * % on intervals (bounds may be infinite: they remain valid bounds, exactness is checked by the caller). */
  private arith(op: ts.SyntaxKind, a: AV, b: AV): AV {
    if (!isRange(a) || !isRange(b)) return TOP;
    // a real (fractional) operand keeps the result real: bounds stay valid, integrality does not
    const mk = a.real || b.real ? realRng : rng;
    switch (op) {
      case SK.PlusToken: return mk(a.lo + b.lo, a.hi + b.hi);
      case SK.MinusToken: return mk(a.lo - b.hi, a.hi - b.lo);
      case SK.AsteriskToken: {
        if ((a.lo <= 0 && a.hi >= 0 && b.lo < 0) || (b.lo <= 0 && b.hi >= 0 && a.lo < 0)) return TOP;   // −0
        const ps = [mul(a.lo, b.lo), mul(a.lo, b.hi), mul(a.hi, b.lo), mul(a.hi, b.hi)];
        return mk(Math.min(...ps), Math.max(...ps));
      }
      case SK.PercentToken: {
        if (a.real || b.real) return TOP;
        if (a.lo < 0 || (b.lo <= 0 && b.hi >= 0)) return TOP;
        const m = Math.max(Math.abs(b.lo), Math.abs(b.hi)) - 1;
        return rng(0, Math.min(a.hi, m));
      }
    }
    return TOP;
  }
  private bit(op: ts.SyntaxKind, a: AV, b: AV, bNode: ts.Expression): AV {
    const A = asI32(a), B = asI32(b);
    switch (op) {
      case SK.AmpersandToken:
        if (B && B.lo >= 0) return rng(0, A && A.lo >= 0 ? Math.min(A.hi, B.hi) : B.hi);
        if (A && A.lo >= 0) return rng(0, A.hi);
        break;
      case SK.BarToken: case SK.CaretToken:
        if (B && B.lo === 0 && B.hi === 0 && A) return A;
        if (A && B && A.lo >= 0 && B.lo >= 0) { const m = Math.max(A.hi, B.hi); let p = 1; while (p <= m) p *= 2; return rng(0, Math.min(p - 1, I32_MAX)); }
        break;
      case SK.GreaterThanGreaterThanToken: {
        const k = litInt(bNode);
        if (A && k !== null && k >= 0 && k < 32) return rng(A.lo >> k, A.hi >> k);
        break;
      }
      case SK.GreaterThanGreaterThanGreaterThanToken: {
        const k = litInt(bNode);
        if (A && A.lo >= 0 && k !== null && k >= 0 && k < 32) return rng(A.lo >>> k, A.hi >>> k);
        if (k !== null && k >= 1 && k < 32) return rng(0, 2 ** (32 - k) - 1);
        return rng(0, 4294967295);
      }
    }
    return rng(I32_MIN, I32_MAX);
  }

  /** `q * d` where `q = (x / d) | 0` (or Math.floor / Math.trunc of `x / d`) with integers x ≥ 0, d ≥ 1 and neither q
   * nor d ever reassigned (grid code: `cy = (i / w) | 0` … `cy * w + x`): 0 ≤ q·d ≤ x, an exact integer. */
  private quotientProduct(qn: ts.Expression, dn: ts.Expression): AV | null {
    const q = skipP(qn), d = skipP(dn);
    if (!ts.isIdentifier(q) || !ts.isIdentifier(d)) return null;
    const qs = this.symAt(q), ds = this.symAt(d);
    const isParam = (s: ts.Symbol) => !!s.valueDeclaration && ts.isParameter(s.valueDeclaration) && s.valueDeclaration.parent === this.fn;
    if (!qs || !ds || !this.cands.has(qs) || this.reassigned.has(qs) || this.fieldSyms.has(qs) || this.fieldSyms.has(ds)) return null;
    if (!(this.cands.has(ds) || isParam(ds)) || this.written.has(ds)) return null;
    const decl = this.declOf.get(qs);
    if (!decl || !ts.isVariableDeclaration(decl) || !ts.isIdentifier(decl.name) || !decl.initializer) return null;
    const init = skipP(decl.initializer);
    let div: ts.Expression | null = null, wraps = false;
    if (ts.isBinaryExpression(init) && init.operatorToken.kind === SK.BarToken && litInt(init.right) === 0) { div = skipP(init.left); wraps = true; }
    else if (ts.isCallExpression(init) && init.arguments.length === 1 && !ts.isSpreadElement(init.arguments[0])) {
      const m = this.c.ints?.mathFn(init);
      if (m === 'floor' || m === 'trunc') div = skipP(init.arguments[0]);
    }
    if (!div || !ts.isBinaryExpression(div) || div.operatorToken.kind !== SK.SlashToken) return null;
    const dd = skipP(div.right);
    if (!ts.isIdentifier(dd) || this.symAt(dd) !== ds) return null;
    // the operand ranges recorded where q was defined
    const xr = this.res.exprs.get(div.left), dr = this.res.exprs.get(div.right);
    if (!xr || !dr || !exact(xr) || !exact(dr) || xr.lo < 0 || dr.lo < 1) return null;
    if (wraps && xr.hi > I32_MAX) return null;   // `| 0` of a quotient past 2^31 wraps
    return rng(0, xr.hi);
  }

  private binary(b: ts.BinaryExpression): AV {
    const op = b.operatorToken.kind;
    switch (op) {
      case SK.AmpersandAmpersandToken: case SK.BarBarToken: case SK.QuestionQuestionToken: {
        const isNum = this.numAt(b.left) && this.numAt(b.right);
        let aV: AV, envShort: Env, envLong: Env;
        if (op === SK.QuestionQuestionToken) {
          aV = this.ev(b.left);
          envShort = clone(this.env); envLong = clone(this.env);
        } else {
          const [t, f] = this.branch(b.left);
          aV = this.res.exprs.get(b.left) ?? TOP;
          envShort = op === SK.AmpersandAmpersandToken ? f : t;
          envLong = op === SK.AmpersandAmpersandToken ? t : f;
        }
        this.env = envLong;
        const bV = this.ev(b.right);
        const after = this.env;
        this.env = joinEnv(envShort, after);
        return isNum ? join(envShort ? aV : BOT, after ? bV : BOT) : TOP;
      }
      case SK.CommaToken: this.ev(b.left); return this.ev(b.right);
      case SK.EqualsToken: {
        const s = this.targetSym(b.left);
        const l = skipP(b.left);
        if (!s && (ts.isArrayLiteralExpression(l) || ts.isObjectLiteralExpression(l))) {
          const v = this.ev(b.right);
          this.havocPattern(l);
          return v;
        }
        if (!s) { this.evTarget(b.left); return this.ev(b.right); }
        const v = this.ev(b.right);
        this.write(s, v, b);
        this.note(b.left, v);
        return v;
      }
      case SK.PlusToken: case SK.MinusToken: case SK.AsteriskToken: case SK.PercentToken: {
        const r = this.arith(op, this.ev(b.left), this.ev(b.right));
        if (op === SK.AsteriskToken && !(exact(r) && r.lo >= I32_MIN && r.hi <= I32_MAX)) return this.quotientProduct(b.left, b.right) ?? this.quotientProduct(b.right, b.left) ?? r;
        return r;
      }
      case SK.SlashToken: {
        const a = this.ev(b.left), c = this.ev(b.right);
        // integers a ≥ 0, b ≥ 1: a non-negative quotient (never −0, NaN or ±∞)
        if (exact(a) && exact(c) && a.lo >= 0 && c.lo >= 1) return realRng(a.lo / c.hi, a.hi / c.lo);
        return TOP;
      }
      case SK.AsteriskAsteriskToken: this.ev(b.left); this.ev(b.right); return TOP;
      case SK.BarToken: case SK.AmpersandToken: case SK.CaretToken: case SK.LessThanLessThanToken: case SK.GreaterThanGreaterThanToken: case SK.GreaterThanGreaterThanGreaterThanToken: {
        const a = this.ev(b.left), c = this.ev(b.right);
        return this.bit(op, a, c, b.right);
      }
      case SK.LessThanToken: case SK.GreaterThanToken: case SK.LessThanEqualsToken: case SK.GreaterThanEqualsToken:
      case SK.EqualsEqualsEqualsToken: case SK.ExclamationEqualsEqualsToken: case SK.EqualsEqualsToken: case SK.ExclamationEqualsToken:
      case SK.InstanceOfKeyword: case SK.InKeyword:
        this.ev(b.left); this.ev(b.right); return TOP;
    }
    if (op >= SK.FirstCompoundAssignment && op <= SK.LastCompoundAssignment) {
      const s = this.targetSym(b.left);
      if (!s) { this.evTarget(b.left); this.ev(b.right); return TOP; }
      const cur = this.read(s);
      let nv: AV;
      if (op === SK.BarBarEqualsToken || op === SK.AmpersandAmpersandEqualsToken || op === SK.QuestionQuestionEqualsToken) {
        const before = clone(this.env);
        const r = this.ev(b.right);
        this.env = joinEnv(before, this.env);
        nv = join(cur, r);
      } else {
        const r = this.ev(b.right);
        const map: Record<number, ts.SyntaxKind> = {
          [SK.PlusEqualsToken]: SK.PlusToken, [SK.MinusEqualsToken]: SK.MinusToken, [SK.AsteriskEqualsToken]: SK.AsteriskToken, [SK.PercentEqualsToken]: SK.PercentToken,
          [SK.BarEqualsToken]: SK.BarToken, [SK.AmpersandEqualsToken]: SK.AmpersandToken, [SK.CaretEqualsToken]: SK.CaretToken,
          [SK.LessThanLessThanEqualsToken]: SK.LessThanLessThanToken, [SK.GreaterThanGreaterThanEqualsToken]: SK.GreaterThanGreaterThanToken, [SK.GreaterThanGreaterThanGreaterThanEqualsToken]: SK.GreaterThanGreaterThanGreaterThanToken,
        };
        const bop = map[op];
        if (bop === SK.PlusToken || bop === SK.MinusToken || bop === SK.AsteriskToken || bop === SK.PercentToken) nv = this.arith(bop, cur, r);
        else if (bop !== undefined) nv = this.bit(bop, cur, r, b.right);
        else nv = TOP;
      }
      this.write(s, nv, b);
      this.note(b.left, nv);
      return nv;
    }
    this.ev(b.left); this.ev(b.right);
    return TOP;
  }
  /** Evaluate the sub-expressions of an assignment target (`a[i++] = …`). */
  private evTarget(t: ts.Expression) {
    const x = skipP(t);
    if (ts.isElementAccessExpression(x)) { this.ev(x.expression); this.ev(x.argumentExpression); }
    else if (ts.isPropertyAccessExpression(x)) this.ev(x.expression);
  }
  private havocPattern(p: ts.Node) {
    const v = (n: ts.Node) => {
      if (ts.isIdentifier(n)) { const s = this.symAt(n); if (s && this.cands.has(s)) { this.res.poisoned.add(s); this.write(s, TOP); } return; }
      if (ts.isShorthandPropertyAssignment(n)) { const s = this.checker.getShorthandAssignmentValueSymbol(n); if (s && this.cands.has(s)) { this.res.poisoned.add(s); this.write(s, TOP); } if (n.objectAssignmentInitializer) this.ev(n.objectAssignmentInitializer); return; }
      if (ts.isPropertyAssignment(n)) { v(n.initializer); return; }
      if (ts.isBinaryExpression(n) && n.operatorToken.kind === SK.EqualsToken) { v(n.left); this.ev(n.right); return; }
      if (ts.isElementAccessExpression(n) || ts.isPropertyAccessExpression(n)) { this.evTarget(n); return; }
      ts.forEachChild(n, v);
    };
    v(p);
  }

  private call(c: ts.CallExpression): AV {
    this.ev(c.expression);
    const args = c.arguments.map(a => (ts.isSpreadElement(a) ? (this.ev(a.expression), TOP) : this.ev(a)));
    const ints = this.c.ints;
    if (!ints || c.arguments.some(a => ts.isSpreadElement(a))) return TOP;
    const m = this.memo('mf', c, () => ints.mathFn(c));
    if (m) {
      switch (m) {
        case 'imul': return rng(I32_MIN, I32_MAX);
        case 'clz32': return rng(0, 32);
        case 'abs': { const a = args[0]; if (!a || !exact(a)) return TOP; return a.lo >= 0 ? a : a.hi <= 0 ? rng(-a.hi, -a.lo) : rng(0, Math.max(-a.lo, a.hi)); }
        case 'floor': case 'ceil': case 'round': case 'trunc': {
          const a = args[0];
          if (a && exact(a)) return a;
          // a non-negative quotient: floor/trunc/round/ceil give integers ≥ +0
          if (a && isRange(a) && a.real && a.lo >= 0 && a.hi <= SAFE) {
            const f = m === 'ceil' ? Math.ceil : m === 'round' ? Math.round : Math.floor;
            return rng(f(a.lo), f(a.hi));
          }
          return TOP;
        }
        case 'min': case 'max': {
          if (!args.length || args.some(a => !exact(a))) return TOP;
          return m === 'min' ? rng(Math.min(...args.map(a => a.lo)), Math.min(...args.map(a => a.hi))) : rng(Math.max(...args.map(a => a.lo)), Math.max(...args.map(a => a.hi)));
        }
      }
      return TOP;
    }
    const ce = skipP(c.expression);
    if (ts.isPropertyAccessExpression(ce) && !ce.questionDotToken && !(c.flags & ts.NodeFlags.OptionalChain)) {
      const k = this.memo('ck', ce.expression, () => ints.containerKind(ce.expression));
      const n = ce.name.text;
      if (k === 'arr' && (n === 'indexOf' || n === 'lastIndexOf' || n === 'findIndex' || n === 'findLastIndex')) return rng(-1, MAX_ARR - 1);
      if (k === 'string' && (n === 'indexOf' || n === 'lastIndexOf' || n === 'search')) return rng(-1, MAX_STR - 1);
    }
    return TOP;
  }

  // ── conditions ──────────────────────────────────────────────────────────────────────────────

  /** Evaluate a condition; returns the environments where it is true / false. */
  private branch(e: ts.Expression): [Env, Env] {
    const x = skipP(e);
    if (ts.isPrefixUnaryExpression(x) && x.operator === SK.ExclamationToken) { const [t, f] = this.branch(x.operand); this.note(e, TOP); return [f, t]; }
    if (ts.isBinaryExpression(x) && (x.operatorToken.kind === SK.AmpersandAmpersandToken || x.operatorToken.kind === SK.BarBarToken)) {
      const and = x.operatorToken.kind === SK.AmpersandAmpersandToken;
      const [lt, lf] = this.branch(x.left);
      this.env = and ? lt : lf;
      const [rt, rf] = this.env ? this.branch(x.right) : [null, null];
      this.note(e, TOP);
      return and ? [rt, joinEnv(lf, rf)] : [joinEnv(lt, rt), rf];
    }
    if (ts.isBinaryExpression(x)) {
      const op = x.operatorToken.kind;
      if (op === SK.LessThanToken || op === SK.LessThanEqualsToken || op === SK.GreaterThanToken || op === SK.GreaterThanEqualsToken
        || op === SK.EqualsEqualsEqualsToken || op === SK.ExclamationEqualsEqualsToken || op === SK.EqualsEqualsToken || op === SK.ExclamationEqualsToken) {
        const a = this.ev(x.left), b = this.ev(x.right);
        this.note(e, TOP);
        const t = clone(this.env), f = clone(this.env);
        const ls = this.targetSym(x.left), rs = this.targetSym(x.right);
        return [this.refine(t, op, ls, a, rs, b), this.refine(f, negate(op), ls, a, rs, b)];
      }
    }
    this.ev(e);
    return [clone(this.env), clone(this.env)];
  }
  private cond(e: ts.Expression) { const [t, f] = this.branch(e); this.env = joinEnv(t, f); }

  /** Refine `l op r` (l, r: the operands' values; ls / rs: the locals they are, if any). */
  private refine(env: Env, op: ts.SyntaxKind | null, ls: ts.Symbol | undefined, a: AV, rs: ts.Symbol | undefined, b: AV): Env {
    if (!env || op === null) return env;
    const cap = (s: ts.Symbol | undefined, v: AV, lo: number, hi: number): boolean => {
      if (!s || !isRange(v)) return true;
      // integer bounds only tighten an integer interval (a real one keeps its exact bounds)
      const nlo = Math.max(v.lo, v.real ? lo - 1 : lo), nhi = Math.min(v.hi, v.real ? hi + 1 : hi);
      if (nlo > nhi) return false;
      env.set(s, (v.real ? realRng : rng)(nlo, nhi));
      return true;
    };
    // a op b, with a, b exact or not: only bounds from the exact side refine the other
    let ok = true;
    // (a refined local is an integer: x < 2.5 means x ≤ 2)
    switch (op) {
      case SK.LessThanToken: if (isRange(b)) ok = cap(ls, a, -INF, Math.ceil(b.hi) - 1); if (ok && isRange(a)) ok = cap(rs, b, Math.floor(a.lo) + 1, INF); break;
      case SK.LessThanEqualsToken: if (isRange(b)) ok = cap(ls, a, -INF, Math.floor(b.hi)); if (ok && isRange(a)) ok = cap(rs, b, Math.ceil(a.lo), INF); break;
      case SK.GreaterThanToken: if (isRange(b)) ok = cap(ls, a, Math.floor(b.lo) + 1, INF); if (ok && isRange(a)) ok = cap(rs, b, -INF, Math.ceil(a.hi) - 1); break;
      case SK.GreaterThanEqualsToken: if (isRange(b)) ok = cap(ls, a, Math.ceil(b.lo), INF); if (ok && isRange(a)) ok = cap(rs, b, -INF, Math.floor(a.hi)); break;
      case SK.EqualsEqualsEqualsToken: case SK.EqualsEqualsToken:
        if (isRange(b)) ok = cap(ls, a, Math.ceil(b.lo), Math.floor(b.hi)); if (ok && isRange(a)) ok = cap(rs, b, Math.ceil(a.lo), Math.floor(a.hi)); break;
    }
    return ok ? env : null;
  }

  // ── statements ──────────────────────────────────────────────────────────────────────────────

  private stmt(s: ts.Statement) {
    if (!this.env) return;
    const gs = this.guardMap.get(s);
    if (gs) for (const g of gs) {
      // the speculative copy runs only when every guarded local holds an integer in its range
      const cur = this.read(g.sym);
      const lo = Math.max(g.lo, exact(cur) ? cur.lo : -INF), hi = Math.min(g.hi, exact(cur) ? cur.hi : INF);
      if (lo > hi) { this.env = null; return; }
      if (this.ix.has(g.sym)) this.env!.set(g.sym, rng(lo, hi));
      else this.guardOuter.set(g.sym, rng(lo, hi));
    }
    switch (s.kind) {
      case SK.Block: for (const x of (s as ts.Block).statements) { if (!ts.isFunctionDeclaration(x) && !ts.isClassDeclaration(x)) this.stmt(x); } return;
      case SK.VariableStatement: this.varList((s as ts.VariableStatement).declarationList); return;
      case SK.ExpressionStatement: this.ev((s as ts.ExpressionStatement).expression); return;
      case SK.IfStatement: {
        const i = s as ts.IfStatement;
        const [t, f] = this.branch(i.expression);
        this.env = t; this.stmt(i.thenStatement); const et = this.env;
        this.env = f; if (i.elseStatement) this.stmt(i.elseStatement); const ef = this.env;
        this.env = joinEnv(et, ef);
        return;
      }
      case SK.ReturnStatement: { const r = s as ts.ReturnStatement; if (r.expression) this.ev(r.expression); this.env = null; return; }
      case SK.ThrowStatement: this.ev((s as ts.ThrowStatement).expression); this.env = null; return;
      case SK.BreakStatement: case SK.ContinueStatement: {
        const bs = s as ts.BreakStatement;
        const lbl = bs.label?.text;
        const isBreak = s.kind === SK.BreakStatement;
        for (let k = this.targets.length - 1; k >= 0; k--) {
          const t = this.targets[k];
          const match = lbl ? t.label === lbl && (isBreak || t.isLoop)
            : isBreak ? t.isLoop || t.node.kind === SK.SwitchStatement : t.isLoop;
          if (!match) continue;
          (isBreak ? t.breaks : t.conts).push(clone(this.env));
          break;
        }
        this.env = null;
        return;
      }
      case SK.WhileStatement: { const w = s as ts.WhileStatement; this.loop(s, null, w.expression, w.statement, null, false); return; }
      case SK.DoStatement: { const d = s as ts.DoStatement; this.loop(s, null, d.expression, d.statement, null, true); return; }
      case SK.ForStatement: {
        const f = s as ts.ForStatement;
        if (f.initializer) { if (ts.isVariableDeclarationList(f.initializer)) this.varList(f.initializer); else this.ev(f.initializer); }
        this.loop(s, null, f.condition ?? null, f.statement, f.incrementor ?? null, false);
        return;
      }
      case SK.ForOfStatement: case SK.ForInStatement: {
        const f = s as ts.ForOfStatement;
        this.ev(f.expression);
        if (!ts.isVariableDeclarationList(f.initializer)) this.havocPattern(f.initializer);
        this.loop(s, null, null, f.statement, null, false, true);
        return;
      }
      case SK.LabeledStatement: {
        const l = s as ts.LabeledStatement;
        this.pendingLabel = l.label.text;
        if (isLoopStmt(l.statement)) { this.stmt(l.statement); return; }
        this.pendingLabel = undefined;
        const t: Target = { node: l, label: l.label.text, breaks: [], conts: [], isLoop: false };
        this.targets.push(t);
        this.stmt(l.statement);
        this.targets.pop();
        let out = this.env; for (const b of t.breaks) out = joinEnv(out, b);
        this.env = out;
        return;
      }
      case SK.SwitchStatement: {
        const sw = s as ts.SwitchStatement;
        this.ev(sw.expression);
        const entry = clone(this.env);
        const t: Target = { node: sw, label: this.takeLabel(), breaks: [], conts: [], isLoop: false };
        this.targets.push(t);
        let fall: Env = null, sawDefault = false;
        for (const cl of sw.caseBlock.clauses) {
          if (ts.isCaseClause(cl)) { this.env = clone(entry); this.ev(cl.expression); } else sawDefault = true;
          this.env = joinEnv(ts.isCaseClause(cl) ? this.env : clone(entry), fall);
          for (const st of cl.statements) this.stmt(st);
          fall = this.env;
        }
        this.targets.pop();
        let out = joinEnv(fall, sawDefault ? null : entry);
        for (const b of t.breaks) out = joinEnv(out, b);
        this.env = out;
        return;
      }
      case SK.TryStatement: {
        const tr = s as ts.TryStatement;
        const entry = clone(this.env);
        // a throw can leave the try block anywhere: the catch block starts from the entry state joined with the
        // final one, and every local assigned in the try block may hold any value it took there
        this.stmt(tr.tryBlock);
        const afterTry = this.env;
        let out = afterTry;
        if (tr.catchClause) {
          const ce = joinEnv(entry, afterTry);
          if (ce) for (const sy of assignedIn(tr.tryBlock, this)) ce.set(sy, TOP);
          this.env = ce;
          this.stmt(tr.catchClause.block);
          out = joinEnv(out, this.env);
        }
        if (tr.finallyBlock) {
          // a finally block also runs on break / continue / return paths this analysis does not thread through it
          for (const sy of assignedIn(tr.finallyBlock, this)) { this.res.poisoned.add(sy); }
          const fe = joinEnv(out, entry);
          if (fe) for (const sy of assignedIn(tr.tryBlock, this)) fe.set(sy, TOP);
          const normal = out;
          this.env = fe;
          this.stmt(tr.finallyBlock);
          // the finally block's effects apply to the normal exit
          this.env = normal ? this.env : null;
          return;
        }
        this.env = out;
        return;
      }
      case SK.EmptyStatement: case SK.FunctionDeclaration: case SK.ClassDeclaration: case SK.InterfaceDeclaration: case SK.TypeAliasDeclaration:
      case SK.EnumDeclaration: case SK.ImportDeclaration: case SK.ExportDeclaration: case SK.ExportAssignment: case SK.DebuggerStatement:
        return;
    }
    // anything else: evaluate nested expressions, give up on precision for what it assigns
    ts.forEachChild(s, ch => { if (ts.isExpression(ch)) this.ev(ch); });
    for (const sy of assignedIn(s, this)) this.write(sy, TOP);
  }
  private takeLabel() { const l = this.pendingLabel; this.pendingLabel = undefined; return l; }

  private varList(l: ts.VariableDeclarationList) {
    for (const d of l.declarations) {
      if (ts.isIdentifier(d.name)) {
        const s = this.symAt(d.name);
        const v = d.initializer ? this.ev(d.initializer) : { ...BOT, undef: true };
        if (s && this.cands.has(s)) {
          if (!d.initializer) { if (this.env) this.env.set(s, v); continue; }
          this.write(s, v);
          this.note(d.name, v);
        }
      } else {
        if (d.initializer) this.ev(d.initializer);
        // destructured locals: unknown numbers (guardable, never int on their own)
        const v = (b: ts.BindingName) => {
          if (ts.isIdentifier(b)) { const s = this.symAt(b); if (s && this.cands.has(s)) this.write(s, TOP); return; }
          for (const el of b.elements) if (!ts.isOmittedExpression(el)) { if (el.initializer) this.ev(el.initializer); v(el.name); }
        };
        v(d.name);
      }
    }
  }

  /** Loop fixpoint: widen after a few rounds, then narrow; the last pass records. */
  private loop(node: ts.Statement, _lbl: string | null, cond: ts.Expression | null, body: ts.Statement, inc: ts.Expression | null, doWhile: boolean, unknownIter = false) {
    const label = this.takeLabel();
    const entry = this.env;
    const outerRec = this.recording;
    let head: Env = clone(entry);
    const pass = (h: Env): { back: Env; exit: Env } => {
      this.env = clone(h);
      let exitEnv: Env = null;
      const t: Target = { node, label, breaks: [], conts: [], isLoop: true };
      if (!doWhile && cond) { const [ct, cf] = this.branch(cond); exitEnv = cf; this.env = ct; }
      if (unknownIter) exitEnv = clone(this.env);
      this.targets.push(t);
      this.stmt(body);
      this.targets.pop();
      let back = this.env;
      for (const c of t.conts) back = joinEnv(back, c);
      if (doWhile && cond) { this.env = back; if (this.env) { const [ct, cf] = this.branch(cond); exitEnv = joinEnv(exitEnv, cf); back = ct; } }
      else if (inc && back) { this.env = back; this.ev(inc); back = this.env; }
      let ex = exitEnv;
      for (const b of t.breaks) ex = joinEnv(ex, b);
      return { back, exit: ex };
    };
    // inside an enclosing loop's fixpoint rounds (not recording) a cheaper over-approximation is enough: widen at
    // once, no narrowing; the precise version runs in the enclosing loop's final (recording) pass
    const precise = outerRec;
    this.recording = false;
    let lastExit: Env = null, converged = false;
    for (let it = 0; it < 12; it++) {
      const r = pass(head);
      lastExit = r.exit;
      const nh = joinEnv(entry, r.back);
      if (it >= (precise ? 1 : 0) && nh && head) {
        // widening: bounds still moving go to ±∞
        nh.own();
        for (let i = 0; i < nh.f.length; i++) {
          if (!(nh.f[i] & 1) || !(head.f[i] & 1) || (nh.f[i] & 6) || (head.f[i] & 6) || nh.lo[i] > nh.hi[i] || head.lo[i] > head.hi[i]) continue;
          if (nh.lo[i] < head.lo[i]) nh.lo[i] = -INF;
          if (nh.hi[i] > head.hi[i]) nh.hi[i] = INF;
        }
      }
      if (eqEnv(nh, head)) { converged = true; break; }
      head = nh;
      lastExit = null;
    }
    if (!converged && head) {
      // no fixpoint within the budget: give up on every slot (TOP is always a post-fixpoint)
      head.own();
      for (let i = 0; i < head.f.length; i++) if (head.f[i] & 1) { head.lo[i] = -INF; head.hi[i] = INF; head.f[i] |= 2; }
      lastExit = null;
    }
    if (!precise && head) {
      // converged: the last round's exit is the loop's exit
      this.recording = outerRec;
      if (lastExit === null) { const r = pass(head); lastExit = r.exit; }
      this.env = lastExit;
      return;
    }
    // narrowing: a couple of plain rounds from the post-fixpoint
    for (let k = 0; k < 2; k++) {
      const r = pass(head);
      const nh = joinEnv(entry, r.back);
      if (eqEnv(nh, head)) break;
      // keep it a post-fixpoint: only tighten bounds that were widened to ±∞
      if (nh && head) head.own();
      if (nh && head) for (let i = 0; i < nh.f.length; i++) {
        if (!(nh.f[i] & 1) || !(head.f[i] & 1) || (nh.f[i] & 6) || nh.lo[i] > nh.hi[i]) continue;
        if (head.lo[i] === -INF || head.hi[i] === INF || (head.f[i] & 2)) { head.lo[i] = nh.lo[i]; head.hi[i] = nh.hi[i]; head.f[i] = nh.f[i]; }
      }
    }
    this.recording = outerRec;
    const final = pass(head);
    this.env = final.exit;
  }

  /** Guarded values of locals declared outside this function (nested lambdas inside a speculative region). */
  guardOuter = new Map<ts.Symbol, AV>();
}

/** Could this initializer be an integer expression (cheap syntactic pre-filter)? */
function mayBeInt(e: ts.Expression): boolean {
  const x = skipP(e);
  switch (x.kind) {
    case SK.NumericLiteral: return Number.isInteger(Number(x.getText().replace(/_/g, '')));
    case SK.Identifier: case SK.ElementAccessExpression: return true;
    case SK.PrefixUnaryExpression: { const p = x as ts.PrefixUnaryExpression; return p.operator === SK.TildeToken || p.operator === SK.PlusPlusToken || p.operator === SK.MinusMinusToken || ((p.operator === SK.MinusToken || p.operator === SK.PlusToken) && mayBeInt(p.operand)); }
    case SK.PostfixUnaryExpression: return true;
    case SK.ConditionalExpression: { const c = x as ts.ConditionalExpression; return mayBeInt(c.whenTrue) && mayBeInt(c.whenFalse); }
    case SK.AsExpression: return (x as ts.AsExpression).type.kind === SK.NumberKeyword && mayBeInt((x as ts.AsExpression).expression);
    case SK.PropertyAccessExpression: return (x as ts.PropertyAccessExpression).name.text === 'length';
    case SK.BinaryExpression: {
      const b = x as ts.BinaryExpression, op = b.operatorToken.kind;
      if (op === SK.PlusToken || op === SK.MinusToken || op === SK.AsteriskToken || op === SK.PercentToken || op === SK.BarBarToken || op === SK.AmpersandAmpersandToken || op === SK.QuestionQuestionToken) return mayBeInt(b.left) && mayBeInt(b.right);
      if (op === SK.BarToken || op === SK.AmpersandToken || op === SK.CaretToken || op === SK.LessThanLessThanToken || op === SK.GreaterThanGreaterThanToken || op === SK.GreaterThanGreaterThanGreaterThanToken) return true;
      if (op === SK.CommaToken) return mayBeInt(b.right);
      if (op === SK.EqualsToken) return mayBeInt(b.right);
      return false;
    }
    case SK.CallExpression: {
      const ce = skipP((x as ts.CallExpression).expression);
      if (!ts.isPropertyAccessExpression(ce)) return false;
      const n = ce.name.text;
      if (ts.isIdentifier(ce.expression) && ce.expression.text === 'Math') return ['abs', 'min', 'max', 'floor', 'ceil', 'round', 'trunc', 'imul', 'clz32'].includes(n);
      return n === 'indexOf' || n === 'lastIndexOf' || n === 'findIndex' || n === 'findLastIndex' || n === 'search';
    }
  }
  return false;
}

function negate(op: ts.SyntaxKind): ts.SyntaxKind | null {
  switch (op) {
    case SK.LessThanToken: return SK.GreaterThanEqualsToken;
    case SK.LessThanEqualsToken: return SK.GreaterThanToken;
    case SK.GreaterThanToken: return SK.LessThanEqualsToken;
    case SK.GreaterThanEqualsToken: return SK.LessThanToken;
    case SK.ExclamationEqualsEqualsToken: case SK.ExclamationEqualsToken: return SK.EqualsEqualsEqualsToken;
    default: return null;
  }
}
function isLoopStmt(s: ts.Statement) { return ts.isForStatement(s) || ts.isForOfStatement(s) || ts.isForInStatement(s) || ts.isWhileStatement(s) || ts.isDoStatement(s); }
export const guardedStat = { n: 0, hits: 0, ms: 0 };
const symIds = new WeakMap<ts.Symbol, number>();
let nextSymId = 0;
function symId(s: ts.Symbol): number { let i = symIds.get(s); if (i === undefined) symIds.set(s, i = ++nextSymId); return i; }

function skipP(e: ts.Expression): ts.Expression { let x = e; while (ts.isParenthesizedExpression(x) || ts.isNonNullExpression(x)) x = x.expression; return x; }
function litInt(e: ts.Expression): number | null {
  const x = skipP(e);
  if (ts.isNumericLiteral(x)) { const v = Number(x.getText().replace(/_/g, '')); return Number.isInteger(v) ? v : null; }
  return null;
}
/** The variables an assignment target writes: an identifier, or the identifiers of a destructuring pattern (not
 *  the object / index of `a.b = …` / `a[i] = …`). */
export function targetSyms(e: ts.Node, checker: ts.TypeChecker): ts.Symbol[] {
  const out: ts.Symbol[] = [];
  const v = (x: ts.Node) => {
    if (ts.isIdentifier(x)) { const s = checker.getSymbolAtLocation(x); if (s) out.push(s); return; }
    if (ts.isParenthesizedExpression(x) || ts.isNonNullExpression(x) || ts.isAsExpression(x) || ts.isTypeAssertionExpression(x) || ts.isSatisfiesExpression(x)) { v(x.expression); return; }
    if (ts.isArrayLiteralExpression(x)) { for (const el of x.elements) v(el); return; }
    if (ts.isSpreadElement(x) || ts.isSpreadAssignment(x)) { v(x.expression); return; }
    if (ts.isObjectLiteralExpression(x)) { for (const p of x.properties) v(p); return; }
    if (ts.isShorthandPropertyAssignment(x)) { const s = checker.getShorthandAssignmentValueSymbol(x); if (s) out.push(s); return; }
    if (ts.isPropertyAssignment(x)) { v(x.initializer); return; }
    if (ts.isBinaryExpression(x) && x.operatorToken.kind === SK.EqualsToken) { v(x.left); return; }   // [a = 1] = …
    if (ts.isVariableDeclarationList(x)) { for (const d of x.declarations) v(d.name); return; }
    if (ts.isObjectBindingPattern(x) || ts.isArrayBindingPattern(x)) { for (const el of x.elements) if (!ts.isOmittedExpression(el)) v(el.name); return; }
    // a.b = … / a[i] = …: no local is written
  };
  v(e);
  return out;
}
/** Candidates assigned somewhere inside `n`. */
function assignedIn(n: ts.Node, f: FlowInt): ts.Symbol[] {
  const out = new Set<ts.Symbol>();
  const checker = (f as any).checker as ts.TypeChecker;
  const mark = (e: ts.Node) => { for (const s of targetSyms(e, checker)) if (f.cands.has(s)) out.add(s); };
  const w = (x: ts.Node) => {
    if (ts.isBinaryExpression(x) && x.operatorToken.kind >= SK.FirstAssignment && x.operatorToken.kind <= SK.LastAssignment) mark(x.left);
    else if ((ts.isPrefixUnaryExpression(x) || ts.isPostfixUnaryExpression(x)) && (x.operator === SK.PlusPlusToken || x.operator === SK.MinusMinusToken)) mark(x.operand);
    else if (ts.isVariableDeclaration(x)) mark(x.name);
    ts.forEachChild(x, w);
  };
  w(n);
  return [...out];
}

export { fits32 };
