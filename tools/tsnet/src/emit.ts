// Statement / expression emission for one C# member body (function, method, constructor, module init).
import ts from 'typescript';
import path from 'node:path';
import {
  type CT, type UT, DOUBLE, BOOL, STRING, VOID, OBJ, INT, NULLT, nullable, isValueType, unNull, ctKey, ctEq, ctText, ctSubst, utTok, isNumeric, containsTp,
} from './model.ts';
import { csId, csStr, csNum, csInterpText, Writer } from './util.ts';
import type { Compiler } from './compiler.ts';
import { globFiles } from './compiler.ts';
import { Builtins } from './builtins.ts';
import { ClrEmit } from './clremit.ts';
import { originOf, clrDictVal } from './clr.ts';
import { isTopScope, isRuntimeNamespace, inNamespace } from './ns.ts';
import { isFnValue, thisParam, objMethod, aliasedArgs, yieldInFinallyScope, argumentsLocal } from './decls.ts';
import { fits32, csDouble, type Range } from './intinfer.ts';
/** Engine classes a TS `{ value }` object can be (its shape's class derives from it — ClrEmit.markBase). */
const STRUCTURAL_UNIFORM = new Set(['BdvEngine.Three.Uniform']);
import type { FlowResult, Guard, GuardSet } from './intflow.ts';

export interface E {
  c: string; t: CT; jsnull?: boolean; dynProp?: boolean; slot?: { obj: string; key: string }; mayUndef?: boolean; genericFn?: string[];
  /** engine binding (clremit.ts): the assignable C# target of a member read, when it differs from `c` / is writable */
  lv?: string;
  /** an engine class / static class used as a value (statics, `new`, `instanceof`) */
  clrType?: CT;
  /** `EngineClass.prototype`: member reads give the member's default value (three's prototype defaults). */
  clrProto?: string;
  /** an engine method group (called by ClrEmit.callMethod) */
  clrMethod?: { owner: string; name: string; recv: string | null; recvT?: CT };
  /** a value read from a C# `dynamic` member (a JS bag such as userData): members are read dynamically */
  clrDyn?: boolean;
  dynSlot?: { obj: string; key: string };
  /** `lv` is a replaceable-method slot of this delegate type: assignments store undefined as JsSlot's marker */
  slotT?: CT;
  /** a read-only engine member (assigning it is an engine gap) */
  clrRo?: string;
  /** `dyn as string` (a TS assertion, which never converts): the dynamic value itself, used where the result is consumed
   *  dynamically again (`(o.ramp as RampName) ?? 'wood'` passed on as a `RampName | number[]`) */
  dynOrig?: string;
  /** `e as Enemy` where e is an Entity (a class downcast — JS never checks it): the value keeps its own class (t), and
   *  members only the subclass declares are read through a type test (`e is Enemy t ? t.ko : JsDyn.Get(e, "ko")`) */
  softAs?: CT;
  /** the type of the `lv` target when it differs from `t` (a type-tested read is nullable, the member is not) */
  lvT?: CT;
  /** an engine member written through an adapter (mesh.material = Material | Material[]) */
  matSet?: (v: string) => string;
  /** a namespace of bdv.d.ts used as a value (`Gui` in `Gui.Button`): the member access resolves the symbol */
  bdvNs?: ts.Symbol;
  /** the value is read from a C# property (or a method's result), not a variable: a struct read this way is a copy, so a
   *  member written through it is written back (`this.Position.X = 1`, ClrEmit / FnEmitter.lvalue) */
  propRead?: { recv: string; recvT: CT | null; member: string };
  /** a graceful engine gap (docs/TSNET.md §12): its `JsGapSite` and V8 text; called, it goes through `JsGaps.CallMethod`
   *  on `recv` (object-typed receiver code) by `name`, or `JsGaps.Call` of the value */
  gap?: { site: string; text: string; recv?: string; name?: string };
  /** a member the program adds to a library object (augmentation / an interface extending it): called, a missing one throws
   *  V8's `TypeError: <v8> is not a function` (JsDyn.CallMethodAs) */
  v8?: string;
}

interface Frame {
  ret: CT;                 // C# return type of the body (for async: the promise's T)
  isAsync: boolean;
  isGen: boolean;
  genIt?: string;              // generator with return values: the JsIterator variable holding them
  co?: string;                 // a coroutine generator (JsGenCo): the variable its yields await
  srcRet?: CT;                 // override with another return type than the base: the value's own type (converted to ret)
  thisRef: string | null;  // C# expression for JS `this`
  thisCt: CT | null;
  node: ts.Node;
}

interface Jump { kind: 'loop' | 'switch' | 'label'; label?: string; brk?: string; cont?: string; csSwitch?: boolean; usedBrk?: boolean; usedCont?: boolean; }

const SK = ts.SyntaxKind;
/** C# number types other than double / int (engine members: float positions, long frame counters…). */
const CLR_NUMERIC = new Set(['float', 'long', 'ulong', 'uint', 'short', 'ushort', 'byte', 'sbyte', 'decimal']);
/** Node kinds that may be emitted as C# int when IntInfer gives them an int32 range. */
/** Typed arrays with element moves / int stores (`Move`, `SetI`). */
const TYPED_STORE = new Set(['Float32Array', 'Float64Array', 'Uint16Array', 'Uint32Array', 'Int32Array', 'Int16Array', 'Uint8Array', 'Uint8ClampedArray', 'Int8Array'].map(n => 'BdvEngine.Three.' + n));
const INT_KINDS = new Set([SK.BinaryExpression, SK.PrefixUnaryExpression, SK.ConditionalExpression, SK.PropertyAccessExpression, SK.CallExpression, SK.ParenthesizedExpression]);

/** Is this property access only read (not assigned, updated, deleted or a destructuring target)? */
function plainRead(n: ts.Expression): boolean {
  let x: ts.Node = n;
  while (ts.isParenthesizedExpression(x.parent) || ts.isNonNullExpression(x.parent) || ((ts.isAsExpression(x.parent) || ts.isTypeAssertionExpression(x.parent) || ts.isSatisfiesExpression(x.parent)) && x.parent.expression === x)) x = x.parent;
  const p = x.parent;
  if (ts.isBinaryExpression(p) && p.left === x && p.operatorToken.kind >= ts.SyntaxKind.FirstAssignment && p.operatorToken.kind <= ts.SyntaxKind.LastAssignment) return false;
  if ((ts.isPrefixUnaryExpression(p) || ts.isPostfixUnaryExpression(p)) && (p.operator === ts.SyntaxKind.PlusPlusToken || p.operator === ts.SyntaxKind.MinusMinusToken)) return false;
  if (ts.isDeleteExpression(p)) return false;
  if ((ts.isForOfStatement(p) || ts.isForInStatement(p)) && p.initializer === x) return false;
  if (ts.isArrayLiteralExpression(p) || ts.isSpreadElement(p) || ts.isPropertyAssignment(p) || ts.isShorthandPropertyAssignment(p) || ts.isSpreadAssignment(p)) {
    // an element of a literal that may itself be a destructuring target
    for (let q: ts.Node = p; q; q = q.parent) {
      if (ts.isBinaryExpression(q) && q.operatorToken.kind === ts.SyntaxKind.EqualsToken) return !isWithin(q.left, x);
      if (ts.isForOfStatement(q) || ts.isForInStatement(q)) return !isWithin(q.initializer, x);
      if (!(ts.isArrayLiteralExpression(q) || ts.isObjectLiteralExpression(q) || ts.isSpreadElement(q) || ts.isPropertyAssignment(q) || ts.isShorthandPropertyAssignment(q) || ts.isSpreadAssignment(q) || ts.isParenthesizedExpression(q))) return true;
    }
  }
  return true;
}
function isWithin(outer: ts.Node, inner: ts.Node): boolean { return inner.pos >= outer.pos && inner.end <= outer.end && inner.getSourceFile() === outer.getSourceFile(); }

/** Is the value of this expression discarded (an expression statement, a for-loop initializer / incrementor, the left of a comma)? */
function valueUnused(n: ts.Expression): boolean {
  let x: ts.Node = n;
  while (ts.isParenthesizedExpression(x.parent)) x = x.parent;
  const p = x.parent;
  if (ts.isExpressionStatement(p)) return true;
  if (ts.isForStatement(p) && (p.initializer === x || p.incrementor === x)) return true;
  if (ts.isBinaryExpression(p) && p.operatorToken.kind === ts.SyntaxKind.CommaToken && p.left === x) return true;
  return false;
}

export class FnEmitter {
  c: Compiler;
  checker: ts.TypeChecker;
  names = new Map<ts.Symbol, string>();
  used = new Set<string>();
  tmpN = 0;
  frames: Frame[] = [];
  jumps: Jump[] = [];
  sf: ts.SourceFile;
  b: Builtins;
  clr: ClrEmit;
  /** Locals whose C# storage type differs from the declared TS type (params re-declared etc.). */
  ctOverride = new Map<ts.Symbol, CT>();
  pendingLabel: string | null = null;

  constructor(c: Compiler, sf: ts.SourceFile, thisRef: string | null, thisCt: CT | null, ret: CT, node: ts.Node) {
    this.c = c; this.checker = c.checker; this.sf = sf;
    this.frames.push({ ret, isAsync: false, isGen: false, thisRef, thisCt, node });
    this.b = new Builtins(this);
    this.clr = new ClrEmit(this);
    for (const r of ['value', 'args', 'default', '_']) this.used.add(r);
  }

  get frame() { return this.frames[this.frames.length - 1]; }
  ct(t: ts.Type) { return this.c.ct(t); }
  typeAt(n: ts.Node) { return this.c.typeAt(n); }
  tmp(base = 't') { return `__${base}${++this.tmpN}`; }

  /** Allocate a unique C# local name for a TS symbol. */
  declare(sym: ts.Symbol | undefined, base: string): string {
    let n = csId(base);
    // a local named like a namespace segment (`windows` next to namespace …ui.hud.windows) would hide nothing but
    // makes `windows.cur` bind to the namespace
    if (this.c.nsSegmentNames().has(n)) n = n + '_';
    if (this.used.has(n) || n === '_') {
      let k = 1;
      while (this.used.has(n + '_' + k)) k++;
      n = n + '_' + k;
    }
    this.used.add(n);
    if (sym) this.names.set(sym, n);
    return n;
  }

  symOf(node: ts.Node): ts.Symbol | undefined {
    let s = this.checker.getSymbolAtLocation(node);
    if (s && s.flags & ts.SymbolFlags.Alias) { try { s = this.checker.getAliasedSymbol(s); } catch { } }
    return s;
  }
  /** Symbol of a declaration's name. */
  declSym(decl: ts.NamedDeclaration): ts.Symbol | undefined {
    if (ts.isParameter(decl) && decl.name && ts.isIdentifier(decl.name) && ts.isParameterPropertyDeclaration(decl, decl.parent)) {
      const pair = this.checker.getSymbolsOfParameterPropertyDeclaration(decl, decl.name.text);
      if (pair.length) return pair[0];
    }
    return decl.name ? this.checker.getSymbolAtLocation(decl.name) : undefined;
  }

  /** --trace-calls: a marker for loops (entry), so a hang inside a call-free loop is located. */
  traceLoop(w: Writer, node: ts.Node) {
    if (!this.c.opts.traceCalls) return;
    const sf = node.getSourceFile();
    const ln = sf.getLineAndCharacterOfPosition(node.getStart(sf)).line + 1;
    w.line(`JsTrace.Enter(${csStr(`${path.relative(this.c.rootDir, sf.fileName)}:${ln} loop`)});`);
  }

  line(w: Writer, node: ts.Node) {
    if (this.c.opts.noLines) return;
    const sf = node.getSourceFile();
    let pos: number;
    try { pos = node.getStart(sf); } catch { return; }
    const ln = sf.getLineAndCharacterOfPosition(pos).line + 1;
    w.raw(`#line ${ln} ${csStr(path.resolve(sf.fileName))}`);
  }

  // ════════════════════════════════════════════════════════════════════════════════════════════
  //  conversions
  // ════════════════════════════════════════════════════════════════════════════════════════════

  conv(e: E, to: CT, node?: ts.Node | null, tsSrc?: ts.Type, fresh = false): string {
    const f = e.t;
    if (to.k === 'void') return e.c;
    if (to.k === 'obj' && e.dynOrig !== undefined) return e.dynOrig;
    if (f.k === 'ext' && f.name === '__enum') {
      // an enum object used as a value: its JS object (name → value, value → name)
      const obj = `${e.c}.__object`;
      return to.k === 'obj' ? obj : `JsDyn.Coerce<${ctText(to)}>(${obj})`;
    }
    if (f.k === 'ext' && f.name === '__class' && to.k === 'obj' && e.c.startsWith('\u0001C') && !e.c.includes('<')) {
      // a class used as a value: its System.Type (`new C(…)` / `instanceof` / statics / `C.name` through it: JsDyn)
      return `((object)typeof(${e.c}))`;
    }
    if (f.k === 'ext' && (f.name === '__class' || f.name === '__module')) {
      this.c.error(f.name === '__class' ? 'a class used as a value (constructor reference) is not supported here (generic classes)' : 'a module namespace used as a value', node ?? null);
      return 'null';
    }
    if (ctEq(f, to)) return e.c;
    // a void call used as a value (console.log(f()), const x = voidFn()): run it, yield undefined
    // (a variable holding a void call's result — `const cave5 = build(k)` — is just undefined)
    if (f.k === 'void' && /^@?[A-Za-z_][\w.]*$/.test(e.c.trim())) return to.k === 'obj' ? 'null' : this.defaultNull(to);
    if (f.k === 'void') return to.k === 'obj' ? `Js.VoidCall(() => ${e.c})` : `Js.VoidThen<${ctText(to)}>(() => ${e.c}, ${this.defaultNull(to)})`;
    if (f.k === 'null') {
      if (to.k === 'obj' && e.jsnull) return 'JsNull.Value';
      if (to.k === 'double') return 'double.NaN';
      if (to.k === 'bool') return 'false';
      if (to.k === 'int') return '0';
      if (to.k === 'nullable') return `((${ctText(to)})null)`;
      if (to.k === 'tp') return `default(${to.name})`;
      if (to.k === 'void') return 'null';
      if (to.k === 'obj' && tsSrc && this.c.types.nullKind(tsSrc) === 'null') return 'JsNull.Value';
      return `((${ctText(to)})null)`;
    }
    if (to.k === 'obj') {
      if (f.k === 'fn') return `((object)(${e.c}))`;
      if (f.k === 'int') return `((object)(double)(${e.c}))`;
      // an engine number / enum as a JS value: a JS number (double), like every number the program sees
      if (f.k === 'clr' && f.value && (CLR_NUMERIC.has(f.name) || this.clr.api.types.get(f.name)?.kind === 'enum')) return `((object)${this.numOfE(e, node as ts.Expression)})`;
      if (tsSrc && f.k !== 'nullable' && !isValueType(f) && this.c.types.nullKind(tsSrc) === 'null') return `JsNull.Of(${e.c})`;
      return isValueType(f) || f.k === 'nullable' || f.k === 'tp' ? `((object)(${e.c}))` : e.c;
    }
    if (f.k === 'obj') {
      if (to.k === 'null') return e.c;
      // a dynamic value seen as an object shape needs the shape's interface (views share the backing object's state)
      if (to.k === 'user' && to.ut.kind === 'iface') to.ut.forceIface = true;
      // a dynamic slot read as a typed object/collection: convert once and store the typed value back, so later
      // reads (dynamic or typed) share one instance instead of copies
      if (e.slot && (to.k === 'arr' || to.k === 'rec' || to.k === 'map' || to.k === 'set' || (to.k === 'user' && to.ut.kind !== 'class')))
        return `JsDyn.GetAs<${ctText(to)}>(${e.slot.obj}, ${e.slot.key})`;
      // an object that may live on elsewhere seen as an object shape (or a type parameter's): the object itself (a live
      // view), not a copy
      if (((to.k === 'user' && to.ut.kind === 'iface') || to.k === 'tp') && !freshDyn(e.c)) return `JsDyn.View<${ctText(to)}>(${e.c})`;
      return `JsDyn.Coerce<${ctText(to)}>(${e.c})`;
    }
    if (f.k === 'nullable' && ctEq(f.t, to)) {
      if (to.k === 'double') return `(${e.c} ?? double.NaN)`;
      if (to.k === 'bool') return `(${e.c} ?? false)`;
      return `(${e.c}).GetValueOrDefault()`;
    }
    if (to.k === 'nullable' && ctEq(to.t, f)) return `((${ctText(to)})(${e.c}))`;
    if (to.k === 'nullable' && f.k === 'nullable') return `((${ctText(to)})(${this.conv({ c: `(${e.c}).Value`, t: f.t }, to.t, node)}))`;
    if (to.k === 'nullable') return `((${ctText(to)})(${this.conv(e, to.t, node)}))`;
    if (f.k === 'nullable') return this.conv({ c: this.conv(e, f.t, node), t: f.t }, to, node);
    if (f.k === 'clr' || to.k === 'clr' || (f.k === 'ext' && f.name.startsWith('__clr'))) {
      const r = this.clr.conv(e, to, node);
      if (r !== null) return r;
    }
    if (f.k === 'int' && to.k === 'double') return `((double)(${e.c}))`;
    if (f.k === 'double' && to.k === 'int') return `((int)(${e.c}))`;
    if (to.k === 'tp' || f.k === 'tp') {
      if (to.k === 'tp' && f.k === 'tp' && to.name === f.name) return e.c;
      // T → string / number (a `K extends string | number` key used as a property key): JS conversion, not a cast
      if (f.k === 'tp' && (to.k === 'string' || to.k === 'double' || to.k === 'bool')) return `JsDyn.Coerce<${ctText(to)}>((object)(${e.c}))`;
      // T narrowed to a container (Array.isArray(v) on a T): the runtime value may hold other element types
      if (f.k === 'tp' && (to.k === 'arr' || to.k === 'rec' || to.k === 'map' || to.k === 'set')) return `JsDyn.Coerce<${ctText(to)}>((object)(${e.c}))`;
      // a value seen as a type parameter's type (`return d as T`, d a plain object kept in saved data), or a T's value seen as
      // another type: JS never fails there — the value passes as itself when it is one (`v is T`), a plain object becomes a
      // live view of the asserted shape (the call sites' shapes are made viewable: Compiler.noteTpArg), a number converts.
      // A C# cast would throw.
      return `JsDyn.${freshDyn(e.c) ? 'Coerce' : 'View'}<${ctText(to)}>((object)(${e.c}))`;
    }
    if (f.k === 'user' && to.k === 'user') return this.convUser(e, f, to, node);
    // a TS object of `{ value: x }` shapes used as a record of three uniforms: those shapes become engine Uniforms
    if (f.k === 'user' && (to.k === 'rec' || to.k === 'map') && unNull(to.k === 'rec' ? to.t : to.val).k === 'clr') {
      const el = unNull(to.k === 'rec' ? to.t : to.val) as { k: 'clr'; name: string; args: CT[] };
      for (const m of this.c.types.members(f.ut)) { const mt = unNull(m.t); if (mt.k === 'user') this.clr.markBase(mt, el); }
    }
    if (f.k === 'arr' && to.k === 'arr') {
      if (!fresh) this.c.deviation(`array element type conversion ${this.desc(f)} → ${this.desc(to)} is a typed copy (JS aliases it: its pushes / splices / sorts reach the original, element writes by index and later changes of the original do not)`, node ?? null);
      const p = this.tmp('x');
      return `JsArrayConv.Cast<${ctText(f.t)}, ${ctText(to.t)}>(${e.c}, (${ctText(f.t)} ${p}) => ${this.conv({ c: p, t: f.t }, to.t, node)})`;
    }
    if (f.k === 'fn' && to.k === 'fn' && e.genericFn) {
      // a generic function used as a value: instantiate it from the target function type (C# needs the type arguments)
      const m = new Map<string, CT>();
      const unify = (a: CT, b: CT) => {
        if (a.k === 'tp' && e.genericFn!.includes(a.name)) { if (!m.has(a.name)) m.set(a.name, b); return; }
        if ((a.k === 'arr' || a.k === 'set' || a.k === 'iter' || a.k === 'promise' || a.k === 'nullable') && a.k === b.k) unify(a.t, (b as any).t);
        if (a.k === 'fn' && b.k === 'fn') { a.params.forEach((p, i) => b.params[i] && unify(p, b.params[i])); unify(a.ret, b.ret); }
      };
      f.params.forEach((p, i) => to.params[i] && unify(p, to.params[i]));
      unify(f.ret, to.ret);
      const inst = ctSubst(f, m) as typeof f;
      return this.conv({ c: `${e.c}<${e.genericFn.map(n => ctText(m.get(n) ?? OBJ)).join(', ')}>`, t: inst }, to, node);
    }
    if (f.k === 'fn' && to.k === 'fn') return this.adaptFn(e, f, to, node);
    if (f.k === 'ext' && to.k === 'ext' && f.name === 'JsIterResult' && to.name === 'JsIterResult') return `${paren(e.c)}.Cast<${ctText((to as any).args?.[0] ?? OBJ)}>()`;
    if (f.k === 'ext' && to.k === 'ext') return `((${ctText(to)})(${e.c}))`;
    if (to.k === 'string' && f.k !== 'string') return this.toStr(e);
    if (f.k === 'user' && to.k === 'ext' || f.k === 'ext' && to.k === 'user') return `((${ctText(to)})(object)(${e.c}))`;
    if ((f.k === 'rec' && to.k === 'rec') || (f.k === 'map' && to.k === 'map') || (f.k === 'set' && to.k === 'set') || (f.k === 'promise' && to.k === 'promise') || (f.k === 'iter' && to.k === 'iter')) {
      return `JsDyn.Coerce<${ctText(to)}>(${e.c})`;
    }
    if (f.k === 'arr' && to.k === 'iter') return `JsIterator.From(${e.c})`;
    // an iterator object written as a shape (`{ next() { … } }` without an Iterator<T> type): adapted
    if ((f.k === 'user' || f.k === 'obj') && to.k === 'iter') return `JsIterator.FromAny<${ctText(to.t)}>(${this.conv(e, OBJ)})`;
    if (to.k === 'ext' && to.name === 'IJsNumArray' && (f.k === 'arr' || f.k === 'ext')) return `((IJsNumArray)(${e.c}))`;
    if (f.k === 'set' && to.k === 'iter') return `JsIterator.From(${e.c})`;
    if (f.k === 'map' && to.k === 'iter') return `JsIterator.From(${this.iterOf(e, node ?? null as any, to.t)})`;
    if (to.k === 'bool') return this.truthy(e);
    if (to.k === 'double' && (f.k === 'bool' || f.k === 'string')) return `Js.ToNumber(${e.c})`;
    // a record of any values seen as an object shape (`b.data as FData`, b.data a Record<string, any> kept in the state):
    // the record itself, live — writes through the shape reach it (and its save)
    if (f.k === 'rec' && to.k === 'user' && to.ut.kind === 'iface' && unNull(f.t).k === 'obj' && !freshDyn(e.c)) {
      to.ut.forceIface = true;
      return `JsDyn.View<${ctText(to)}>((object)(${e.c}))`;
    }
    if (to.k === 'user' && to.ut.kind === 'iface') this.noteLiteralFactory(to.ut);
    return `JsDyn.Coerce<${ctText(to)}>((object)(${e.c}))`;
  }

  noteLiteralFactory(ut: UT) { ut.litUsed = true; }
  /** `JsObj.Gone(o, "k")` for a member read `o.k` of an object shape whose receiver is a plain name / member chain (evaluated
   *  again), else null: is the member absent from the object (never written)? */
  goneTest(n: ts.Expression): string | null {
    const x = skipParens(n);
    if (!ts.isPropertyAccessExpression(x) || !ts.isIdentifier(x.name)) return null;
    let r: ts.Expression = x.expression;
    while (ts.isPropertyAccessExpression(r) || ts.isParenthesizedExpression(r) || ts.isNonNullExpression(r)) r = ts.isPropertyAccessExpression(r) ? r.expression : r.expression;
    if (!ts.isIdentifier(r) && r.kind !== SK.ThisKeyword) return null;
    const ot = this.ex(x.expression);
    if (ot.t.k !== 'user' || ot.t.ut.kind === 'class') return null;
    return `JsObj.Gone((object)${paren(ot.c)}, ${csStr(x.name.text)})`;
  }
  /** Can the expression's value be null / undefined (its TypeScript type includes them)? */
  mayBeNullish(e: ts.Expression): boolean {
    const t = this.typeAt(e);
    const nul = ts.TypeFlags.Null | ts.TypeFlags.Undefined | ts.TypeFlags.Void;
    return !!(t.flags & nul) || (t.isUnion() && t.types.some(x => !!(x.flags & nul)));
  }

  convUser(e: E, f: { k: 'user'; ut: UT; args: CT[] }, to: { k: 'user'; ut: UT; args: CT[] }, node?: ts.Node | null): string {
    const tm = this.c.types;
    if (f.ut === to.ut) {
      // same generic type with different args
      if (f.args.length && !f.args.every((a, i) => ctEq(a, to.args[i]))) return `((${ctText(to)})(object)(${e.c}))`;
      return e.c;
    }
    // a base class value that TS knows is one of a union's classes (a generic call widened to the base, csTypeArg)
    if (to.ut.kind === 'union' && f.ut.kind === 'class' && to.ut.unionOf?.length && to.ut.unionOf.every(u => tm.isSubclass(u, f.ut))) return `((${ctText(to)})(object)(${e.c}))`;
    // upcast: subclass → base class, or implemented interface
    if (to.ut.kind === 'class') {
      if (tm.isSubclass(f.ut, to.ut)) return e.c;
      return `((${ctText(to)})(${e.c}))`;   // downcast (narrowing)
    }
    if (tm.implementsUt(f.ut, to.ut)) return `((${ctText(to)})(${e.c}))`;
    // narrowing: interface/union → constituent — unless the source type is itself assignable to the target (two
    // structurally compatible shapes, e.g. option bags of optional members): then it is a structural assignment
    const assignable = !f.ut.typeParams.length && !to.ut.typeParams.length && f.ut.kind !== 'union' && (this.checker as any).isTypeAssignableTo(f.ut.tsType, to.ut.tsType);
    if (tm.implementsUt(to.ut, f.ut)) {
      // a union narrowed to an interface member: the value may be any object of that shape (a class instance that
      // never declared the interface) — the object itself when it implements it, else a view
      if (!assignable && f.ut.kind === 'union' && to.ut.kind === 'iface') { to.ut.forceIface = true; return `JsDyn.Coerce<${ctText(to)}>((object)(${e.c}))`; }
      if (!assignable && f.ut.kind === 'iface' && to.ut.kind === 'iface' && !f.ut.typeParams.length && !to.ut.typeParams.length) {
        // an object made as I used as a sub-interface S of I (`w.fx.spawn(o) as VP`, VP extends Particle, the code then
        // sets VP's extra members): I's object classes implement S too, with fields for S's extra members
        (f.ut.downcastTo ??= new Set()).add(to.ut);
        to.ut.forceIface = true;
        return `JsDyn.Coerce<${ctText(to)}>((object)(${e.c}))`;
      }
      if (!assignable) return `((${ctText(to)})(${e.c}))`;
      // mutually assignable shapes (an edge would make an interface cycle): the object itself when it already is one,
      // else a view sharing its state
      to.ut.forceIface = true;
      return `JsDyn.Coerce<${ctText(to)}>((object)(${e.c}))`;
    }
    // structural assignment: f must implement to
    tm.addEdge(f.ut, to.ut, to.args);
    return `((${ctText(to)})(${e.c}))`;
  }

  /** Adapt a delegate to another delegate shape (arity / parameter / return types). */
  adaptFn(e: E, f: { k: 'fn'; params: CT[]; ret: CT }, to: { k: 'fn'; params: CT[]; ret: CT }, node?: ts.Node | null): string {
    const ps = to.params.map((p, i) => this.tmp('a'));
    const args = f.params.map((p, i) => {
      if ((f as any).rest && (to as any).rest && i === f.params.length - 1 && i === to.params.length - 1) {
        // rest to rest: the array converts as a whole (its elements)
        return this.conv({ c: ps[i], t: to.params[i] }, p, node);
      }
      if ((f as any).rest && i === f.params.length - 1 && p.k === 'arr') {
        // pack the remaining target params into the rest array
        const extra = to.params.slice(i).map((tp, j) => this.conv({ c: ps[i + j], t: tp }, (p as any).t, node));
        return `JsArray<${ctText((p as any).t)}>.Of(${extra.join(', ')})`;
      }
      const ri = to.params.length - 1;
      if ((to as any).rest && !((f as any).rest && i === f.params.length - 1) && ri >= 0 && i >= ri && to.params[ri].k === 'arr') {
        // a fixed-arity function where the target passes a rest array (`safe(cb)`, `<A extends any[]>(fn: (...a: A) => void)`):
        // its parameters from the rest position on read the array's elements (missing ones are undefined)
        const et = (to.params[ri] as any).t as CT, k = i - ri;
        return this.conv({ c: `(${ps[ri]} != null && ${ps[ri]}.Count > ${k} ? ${ps[ri]}[${k}] : ${this.defaultOf(et)})`, t: et }, p, node);
      }
      return i < to.params.length ? this.conv({ c: ps[i], t: to.params[i] }, p, node) : (isValueType(p) ? `default(${ctText(p)})` : 'null');
    });
    const fv = this.tmp('f');
    const call = `${fv}(${args.join(', ')})`;
    const decl = to.params.map((p, i) => `${ctText(p)} ${ps[i]}`).join(', ');
    let body: string;
    if (to.ret.k === 'void') body = f.ret.k === 'void' ? call : `{ _ = ${call}; }`;
    else if (f.ret.k === 'void') body = `{ ${call}; return ${this.defaultOf(to.ret)}; }`;
    else body = this.conv({ c: call, t: f.ret }, to.ret, node);
    // a method reference (`sig.Connect(this.OnHit)`): the same adapter for the same method of the same object, so a later
    // `sig.Disconnect(this.OnHit)` finds the connection (delegate equality)
    let src: ts.Node | null | undefined = node;
    while (src && (ts.isParenthesizedExpression(src) || ts.isAsExpression(src) || ts.isNonNullExpression(src))) src = (src as any).expression;
    if (src && ts.isPropertyAccessExpression(src) && this.symOf(src.name)?.declarations?.some(d => ts.isMethodDeclaration(d))) {
      const g = this.tmp('g');
      return `global::BdvEngine.Js.JsDelegates.Adapt<${ctText(f)}, ${ctText(to)}>((${ctText(f)})(${e.c}), static ${g} => (${ctText(to)})((${decl}) => ${body.split(fv + '(').join(g + '(')}))`;
    }
    return `(((${ctText(f)})(${e.c})) is var ${fv} && ${fv} != null ? global::BdvEngine.Js.JsExpando.Share((${ctText(to)})((${decl}) => ${body}), ${fv}) : null)`;
  }

  defaultOf(t: CT): string {
    if (t.k === 'double') return 'double.NaN';
    if (t.k === 'bool') return 'false';
    if (isValueType(t)) return `default(${ctText(t)})`;
    if (t.k === 'tp') return `default(${t.name})`;
    return 'null';
  }

  desc(t: CT) { return ctText(t).replace(/\u0001[TLC](\d+)\u0002/g, (_, id) => this.c.types.byId.get(+id)?.name ?? 'U' + id); }

  /** JS truthiness of an emitted expression. */
  truthy(e: E): string {
    switch (e.t.k) {
      case 'bool': return e.c;
      case 'double': case 'string': case 'nullable': case 'obj': return `Js.Truthy(${e.c})`;
      case 'int': return `(${e.c} != 0)`;
      case 'null': return 'false';
      case 'tp': return `Js.Truthy((object)(${e.c}))`;
      case 'clr': return e.t.value ? (/^(float|long|ulong|uint|short|ushort|byte|sbyte|decimal)$/.test(e.t.name) ? `(${e.c} != 0)` : 'true') : `(${e.c} != null)`;
      default: return `(${e.c} != null)`;
    }
  }

  /** JS String(x) of an emitted expression (template literals, string +). */
  toStr(e: E, tsType?: ts.Type): string {
    const nk = tsType ? this.c.types.nullKind(tsType) : 'undef';
    switch (e.t.k) {
      case 'string': return nk === 'none' && !e.mayUndef ? e.c : nk === 'null' ? `(${e.c} ?? "null")` : `(${e.c} ?? "undefined")`;
      case 'double': case 'bool': return `Js.ToStr(${e.c})`;
      case 'int': return `Js.ToStr((double)(${e.c}))`;
      case 'nullable': return nk === 'null' ? `Js.ToStrNull((object)(${e.c}))` : `Js.ToStr(${e.c})`;
      case 'null': return nk === 'null' ? '"null"' : '"undefined"';
      default: return nk === 'null' ? `Js.ToStrNull((object)(${e.c}))` : `Js.ToStr((object)(${e.c}))`;
    }
  }

  // ════════════════════════════════════════════════════════════════════════════════════════════
  //  expressions
  // ════════════════════════════════════════════════════════════════════════════════════════════

  /** Emit converted to the narrowed TS type at the node. */
  exN(node: ts.Expression): E {
    const e = this.ex(node);
    const want = this.ct(this.typeAt(node));
    if (want.k === 'void' || ctEq(want, e.t)) return e;
    // keep nullable storage when the narrowed type is the same but non-null (conv inserts ?? NaN)
    return { c: this.conv(e, want, node), t: want };
  }

  /** Emit converted to `want` (context-sensitive nodes are created directly as `want`). */
  exAs(node: ts.Expression, want: CT, tsWant?: ts.Type): string {
    if (want.k === 'int') { const s = this.intOf(node); if (s !== null) return s; }
    const inner = skipParens(node);
    switch (inner.kind) {
      case SK.ObjectLiteralExpression: return this.conv(this.objLit(inner as ts.ObjectLiteralExpression, want), want, node);
      case SK.ArrayLiteralExpression: return this.conv(this.arrLit(inner as ts.ArrayLiteralExpression, want), want, node);
      case SK.ArrowFunction: case SK.FunctionExpression: return this.conv(this.lambda(inner as ts.ArrowFunction, want), want, node);
      case SK.NullKeyword: return this.conv({ c: 'null', t: NULLT, jsnull: true }, want, node, tsWant);
      case SK.NewExpression: {
        // `x = new Map()` without type arguments: create the collection with the target's element types
        const ne = inner as ts.NewExpression;
        if (!ne.typeArguments && (want.k === 'map' || want.k === 'set' || want.k === 'arr' || want.k === 'promise')) {
          const bi = this.b.newBuiltin(ne, want);
          if (bi && ctEq(bi.t, want)) return bi.c;
        }
        break;
      }
      case SK.ConditionalExpression: {
        const ce = inner as ts.ConditionalExpression;
        return `(${this.cond(ce.condition)} ? ${this.castTo(this.exAs(ce.whenTrue, want, tsWant), want)} : ${this.castTo(this.exAs(ce.whenFalse, want, tsWant), want)})`;
      }
      case SK.Identifier: {
        if ((inner as ts.Identifier).text === 'undefined' && this.isUndefinedSym(inner)) return this.conv({ c: 'null', t: NULLT }, want, node, tsWant);
        // a variable narrowed to `never` (`typeof c === 'number' ? hex(c) : c` with c: number): the branch cannot run, and
        // its declared type need not convert to the target (number → CanvasStyle): the target's default stands in
        const vs = this.typeAt(inner).flags & ts.TypeFlags.Never ? this.checker.getSymbolAtLocation(inner) : undefined;
        if (vs && !(this.checker.getTypeOfSymbol(vs).flags & ts.TypeFlags.Never))
          return isValueType(want) ? this.defaultOf(want) : want.k === 'tp' ? `default(${want.name})` : `((${ctText(want)})null)`;
        break;
      }
      case SK.ElementAccessExpression: {
        // a T element read where undefined must survive (boxed `T | undefined`): missing → undefined, not default(T)
        const ea = inner as ts.ElementAccessExpression;
        if (want.k === 'obj' && !(ea.flags & ts.NodeFlags.OptionalChain)) {
          const ot = unNull(this.ct(this.typeAt(ea.expression)));
          if (ot.k === 'arr' && ot.t.k === 'tp') return `${paren(this.ex(ea.expression).c)}.getAny(${this.exAs(ea.argumentExpression, DOUBLE)})`;
        }
        // a number / boolean slot of a record or an array read where undefined can arrive (`mats.get(key, tints[key])` into
        // `tint?: number | Color`, an `any` / `unknown` / `T | undefined` target): a missing key is undefined, not NaN / false
        if ((want.k === 'obj' || want.k === 'nullable') && !(ea.flags & ts.NodeFlags.OptionalChain) && !ea.questionDotToken) {
          const ot = unNull(this.ct(this.typeAt(ea.expression)));
          if ((ot.k === 'rec' || ot.k === 'arr') && (ot.t.k === 'double' || ot.t.k === 'bool')) {
            const e = this.elemAccess(ea, true);
            if (e.t.k === 'nullable') return this.conv(e, want, node, tsWant);
          }
        }
        break;
      }
      case SK.BinaryExpression: {
        const be = inner as ts.BinaryExpression;
        if (be.operatorToken.kind === SK.QuestionQuestionToken || be.operatorToken.kind === SK.BarBarToken || be.operatorToken.kind === SK.AmpersandAmpersandToken)
          return this.conv(this.logical(be, want), want, node, tsWant);
        break;
      }
    }
    const e = this.ex(node);
    return this.conv(e, want, node, tsWant ?? this.typeAt(node));
  }

  castTo(code: string, t: CT): string {
    if (code === 'null') return isValueType(t) ? this.defaultOf(t) : t.k === 'tp' ? `default(${t.name})` : `((${ctText(t)})null)`;
    return `((${ctText(t)})(${code}))`;
  }

  /** Emit as a JS boolean condition. */
  cond(node: ts.Expression): string {
    const inner = skipParens(node);
    if (ts.isBinaryExpression(inner)) {
      const op = inner.operatorToken.kind;
      if (op === SK.AmpersandAmpersandToken) return `(${this.cond(inner.left)} && ${this.cond(inner.right)})`;
      if (op === SK.BarBarToken) return `(${this.cond(inner.left)} || ${this.cond(inner.right)})`;
    }
    if (ts.isPrefixUnaryExpression(inner) && inner.operator === SK.ExclamationToken) return `(!${this.cond(inner.operand)})`;
    const e = this.ex(node);
    return this.truthy(e);
  }

  isUndefinedSym(node: ts.Node): boolean {
    const s = this.checker.getSymbolAtLocation(node);
    return !s || this.checker.isUndefinedSymbol(s) || (s.name === 'undefined' && (!s.declarations || s.declarations.length === 0 || this.c.types.isLibSymbol(s)));
  }

  ex(node: ts.Expression): E {
    const sub = this.subst.get(node);
    if (sub) return sub;
    this.c.currentNode = node;
    if (this.c.ints && INT_KINDS.has(node.kind)) {
      const r = this.intRange(node);
      if (fits32(r)) { const ie = this.intEx(node); if (ie) return ie; }
    }
    switch (node.kind) {
      case SK.NumericLiteral: return { c: csNum(Number(node.getText().replace(/_/g, ''))), t: DOUBLE };
      case SK.StringLiteral: case SK.NoSubstitutionTemplateLiteral: return { c: csStr((node as ts.StringLiteral).text), t: STRING };
      case SK.TrueKeyword: return { c: 'true', t: BOOL };
      case SK.FalseKeyword: return { c: 'false', t: BOOL };
      case SK.NullKeyword: return { c: 'null', t: NULLT, jsnull: true };
      case SK.TemplateExpression: return this.template(node as ts.TemplateExpression);
      case SK.Identifier: return this.ident(node as ts.Identifier);
      case SK.ThisKeyword: return this.thisExpr(node);
      case SK.ParenthesizedExpression: { const e = this.ex((node as ts.ParenthesizedExpression).expression); return { c: `(${e.c})`, t: e.t, dynOrig: e.dynOrig, softAs: e.softAs }; }
      case SK.AsExpression: case SK.TypeAssertionExpression: {
        const inner = (node as ts.AsExpression).expression;
        const to = this.ct(this.typeAt(node));
        if (ts.isAsExpression(node) && ts.isTypeReferenceNode(node.type) && node.type.typeName.getText() === 'const') return this.ex(inner);
        if (to.k === 'void') return this.ex(inner);
        const core = skipParens(inner);
        // an assertion to a type parameter (`(state.modules[k] ??= init()) as T` too): the shapes it is instantiated with must
        // be viewable, so a plain object asserted to one is a live view of it (see below)
        if (to.k === 'tp') this.c.noteAssertedTp(this.typeAt(node));
        if (ts.isBinaryExpression(core) && (core.operatorToken.kind === SK.QuestionQuestionEqualsToken || core.operatorToken.kind === SK.BarBarEqualsToken) && to.k !== 'obj') {
          const lv0 = this.ct(this.typeAt(core.left));
          if (lv0.k === 'obj') {
            // (o.k ??= {}) as T on an untyped slot: initialise with a T, and keep ONE typed instance in the slot
            // (a value stored there by other code is converted once and written back)
            const slot = this.slotOf(core.left);
            if (slot && (to.k === 'user' || to.k === 'rec' || to.k === 'arr' || to.k === 'map' || to.k === 'set')) {
              const init = this.conv({ c: this.exAs(core.right, to), t: to }, OBJ);
              const fn = core.operatorToken.kind === SK.QuestionQuestionEqualsToken ? 'InitAs' : 'InitFalsyAs';
              return { c: `JsDyn.${fn}<${ctText(to)}>(${slot.obj}, ${slot.key}, () => ${init})`, t: to };
            }
            return this.compound(core, to);
          }
        }
        // `{ add: … } as unknown as SomeClass`: an instance of the class's duck subclass over the object
        if (to.k === 'user' && to.ut.kind === 'class' && this.c.duckLiteral(node as ts.AsExpression)) {
          const lit = this.c.duckLiteral(node as ts.AsExpression)!;
          return { c: `${utTok(to.ut, 'C')}.__Duck.__Make(${this.exAs(lit, OBJ)})`, t: to };
        }
        if ((ts.isObjectLiteralExpression(core) || ts.isArrayLiteralExpression(core)) && to.k !== 'obj') return { c: this.exAs(core, to), t: to };
        // `THREE.ShaderChunk as unknown as Record<string, string>`: the engine dictionary itself (reads and writes reach it)
        if (to.k === 'rec' && this.c.engineDictSoftCast(node as ts.Expression)) {
          let x: ts.Expression = core;
          while ((ts.isAsExpression(x) || ts.isTypeAssertionExpression(x) || ts.isParenthesizedExpression(x)) && (ts.isParenthesizedExpression(x) || this.ct(this.typeAt(x)).k === 'obj')) x = (x as any).expression;
          return this.ex(x);
        }
        // (the same for an engine dictionary TS types structurally — `THREE.UniformsLib.fog as Record<string, { value: any }>`,
        // whose engine member is a Uniforms: the dictionary itself, so Object.assign writes the engine's uniforms)
        if (to.k === 'rec' && (ts.isAsExpression(core) || ts.isTypeAssertionExpression(core))) {
          let x: ts.Expression = core.expression;
          while ((ts.isAsExpression(x) || ts.isTypeAssertionExpression(x) || ts.isParenthesizedExpression(x)) && (ts.isParenthesizedExpression(x) || this.ct(this.typeAt(x)).k === 'obj')) x = (x as any).expression;
          if (ts.isPropertyAccessExpression(x) || ts.isIdentifier(x)) {
            const xe = this.ex(x);
            const xt = unNull(xe.t);
            const dv = xt.k === 'clr' ? clrDictVal(this.c.clrApi(), xt) : null;
            const tv = unNull(to.t);
            if (dv && (ctKey(dv) === ctKey(to.t) || (unNull(dv).k === 'clr' && (tv.k === 'user' || tv.k === 'obj')))) return xe;
          }
        }
        // `engineObj as unknown as { game: Game }`: from the engine value itself (a structural view), not via a dynamic cast
        if (to.k === 'user' && (ts.isAsExpression(core) || ts.isTypeAssertionExpression(core))) {
          let x: ts.Expression = core;
          while ((ts.isAsExpression(x) || ts.isTypeAssertionExpression(x) || ts.isParenthesizedExpression(x)) && (ts.isParenthesizedExpression(x) || this.ct(this.typeAt(x)).k === 'obj')) x = (x as any).expression;
          if (x !== core) {
            const xe = this.ex(x);
            if (unNull(xe.t).k === 'clr') return { c: this.conv(xe, to, node), t: to };
          }
        }
        // `o as unknown as THREE.MeshBasicMaterial` on an engine object (a type test follows: `.isMeshBasicMaterial ? … : null`):
        // the engine value itself, like a direct `o as Mesh` (members only the target has are read with a type test)
        if (to.k === 'clr' && (ts.isAsExpression(core) || ts.isTypeAssertionExpression(core))) {
          let x: ts.Expression = core;
          while ((ts.isAsExpression(x) || ts.isTypeAssertionExpression(x) || ts.isParenthesizedExpression(x)) && (ts.isParenthesizedExpression(x) || this.ct(this.typeAt(x)).k === 'obj')) x = (x as any).expression;
          if (x !== core) {
            const xe = this.ex(x);
            const xt = unNull(xe.t);
            if (xt.k === 'clr' && !(xt as any).value && !(to as any).value && this.clr.fullOf(xt) && this.clr.fullOf(to)) return xe;
          }
        }
        // `x as SomeClass` / `x as unknown as SomeClass` where x is a typed object that may not be that class (a union, an
        // interface, another class): the assertion is a no-op in JS. Read a member through x's own type when it has it
        // (`(adder as BB).add(…)`), and hand x on to a union / interface parameter (`new Xf(kit as unknown as BB)`)
        if (to.k === 'user' && to.ut.kind === 'class') {
          let xn: ts.Expression = inner;
          while (ts.isParenthesizedExpression(xn) || ((ts.isAsExpression(xn) || ts.isTypeAssertionExpression(xn)) && this.ct(this.typeAt(xn)).k === 'obj')) xn = (xn as any).expression;
          const xt = unNull(this.ct(this.typeAt(xn)));
          if (xt.k === 'user' && xt.ut.kind === 'class' && xt.ut !== to.ut && !this.c.types.isSubclass(xt.ut, to.ut) && !xt.ut.typeParams.length && !to.ut.typeParams.length) {
            // a downcast (or a cast to a sibling class: `(a as Citizen).st` on an Actor that is a Creature, a duck test): the
            // value stays what it is (members the target class adds are read through a type test)
            const xe = this.ex(xn);
            if (unNull(xe.t).k === 'user') return { c: xe.c, t: xe.t, softAs: to };
          }
          if (xt.k === 'user' && xt.ut !== to.ut && !(xt.ut.kind === 'class' && this.c.types.isSubclass(xt.ut, to.ut))) {
            let p: ts.Node = node.parent;
            while (ts.isParenthesizedExpression(p)) p = p.parent;
            if (ts.isPropertyAccessExpression(p) && xt.ut.kind !== 'class' && this.c.memberOf(xt, this.typeAt(xn), p.name.text, p)) return this.ex(xn);
            if ((ts.isCallExpression(p) || ts.isNewExpression(p)) && (p.arguments ?? []).some(a => skipParens(a) === skipParens(node as ts.Expression))) {
              const sig = this.checker.getResolvedSignature(p);
              const i = (p.arguments ?? []).findIndex(a => skipParens(a) === skipParens(node as ts.Expression));
              const pt = sig && sig.parameters[i] ? unNull(this.ct(this.checker.getTypeOfSymbol(sig.parameters[i]))) : null;
              if (pt && pt.k === 'user' && (pt.ut.kind === 'union' || pt.ut.kind === 'iface')) return this.ex(xn);
            }
          }
        }
        const e = this.ex(inner);
        // `o as THREE.Mesh` on an engine object: no runtime check in JS — keep the value as it is (members the object
        // has are read directly; Mesh-only members cast where they are used, after the code's own isMesh test)
        if (to.k === 'clr' && unNull(e.t).k === 'clr' && this.clr.isDowncast(unNull(e.t), to)) return e;
        if (e.t.k === 'obj' && to.k !== 'obj') {
          this.c.fallback('type assertion from any/unknown (runtime coercion)', node, 0);
          // the value may be a class instance (`scene as unknown as { hero: HeroLike }`): seen through a live view, never a
          // copy — the shape (and the shapes of its members) must stay interfaces so views exist
          const tu = unNull(to);
          if (tu.k === 'user' && tu.ut.kind === 'iface') this.forceViewable(tu.ut);
        }
        // `(xs as number[]).push(…)` on an unknown[]: a converted copy would lose the mutation — act on the original
        const et = unNull(e.t);
        if (et.k === 'arr' && to.k === 'arr' && !ctEq(et.t, to.t) && et.t.k === 'obj') {
          let p: ts.Node = node.parent;
          while (ts.isParenthesizedExpression(p)) p = p.parent;
          if (ts.isPropertyAccessExpression(p)) return e;
        }
        // `(hooks[k] as Fn[]).push(fn)` on a dynamic value: it may be an array of another element type (a typed array of
        // delegates read through a generic key) — the members act on the original (a converted copy would lose them)
        if (et.k === 'obj' && to.k === 'arr' && !isValueType(to.t) && this.dynArrayAlias(node as ts.Expression)) return e;
        const prim = to.k === 'string' || to.k === 'double' || to.k === 'bool' || (to.k === 'nullable' && isValueType(to.t));
        // an assertion to a type parameter: the shapes it is instantiated with must be viewable (a plain object asserted to one
        // is then a live view — writes through it reach the object, as in JS — not a copy)
        if (to.k === 'tp') this.c.noteAssertedTp(this.typeAt(node));
        return { c: this.convAssert(e, to, node, inner), t: to, dynOrig: e.t.k === 'obj' && prim ? e.c : undefined };
      }
      case SK.SatisfiesExpression: return this.ex((node as ts.SatisfiesExpression).expression);
      case SK.NonNullExpression: {
        const e = this.ex((node as ts.NonNullExpression).expression);
        const to = this.ct(this.typeAt(node));
        return { c: this.conv(e, to, node), t: to };
      }
      case SK.PrefixUnaryExpression: return this.prefix(node as ts.PrefixUnaryExpression);
      case SK.PostfixUnaryExpression: return this.postfix(node as ts.PostfixUnaryExpression);
      case SK.BinaryExpression: return this.binary(node as ts.BinaryExpression);
      case SK.ConditionalExpression: {
        const ce = node as ts.ConditionalExpression;
        const R = this.resultCt(node);
        return { c: `(${this.cond(ce.condition)} ? ${this.castTo(this.exAs(ce.whenTrue, R), R)} : ${this.castTo(this.exAs(ce.whenFalse, R), R)})`, t: R };
      }
      case SK.ArrowFunction: case SK.FunctionExpression: return this.lambda(node as ts.ArrowFunction, null);
      case SK.ObjectLiteralExpression: return this.objLit(node as ts.ObjectLiteralExpression, null);
      case SK.ArrayLiteralExpression: return this.arrLit(node as ts.ArrayLiteralExpression, null);
      case SK.PropertyAccessExpression: return this.propAccess(node as ts.PropertyAccessExpression);
      case SK.ElementAccessExpression: return this.elemAccess(node as ts.ElementAccessExpression, false);
      case SK.CallExpression: return this.call(node as ts.CallExpression);
      case SK.NewExpression: return this.newExpr(node as ts.NewExpression);
      case SK.TypeOfExpression: return this.typeOf(node as ts.TypeOfExpression);
      case SK.VoidExpression: {
        const e = this.ex((node as ts.VoidExpression).expression);
        if (e.t.k === 'void') return { c: `Js.VoidCall(() => ${e.c})`, t: NULLT };
        return { c: `Js.Comma<object>(${this.conv(e, OBJ)}, null)`, t: NULLT };
      }
      case SK.DeleteExpression: return this.deleteExpr(node as ts.DeleteExpression);
      case SK.AwaitExpression: return this.awaitExpr(node as ts.AwaitExpression);
      case SK.RegularExpressionLiteral: {
        const txt = node.getText();
        const last = txt.lastIndexOf('/');
        return { c: `JsRegExp.Literal(${csStr(txt.slice(1, last))}, ${csStr(txt.slice(last + 1))})`, t: { k: 'ext', name: 'JsRegExp' } };
      }
      case SK.YieldExpression: return this.yieldExpr(node as ts.YieldExpression);
      case SK.SpreadElement: this.c.error('spread in this position is not supported', node); return { c: 'null', t: OBJ };
      case SK.ClassExpression: {
        const ce = node as ts.ClassExpression;
        if (this.c.mixins.isMixin(ce)) return this.mixinValue(ce);
        const ut = this.c.types.utForDeclared((ce as any).symbol as ts.Symbol);
        if (ut && ts.isVariableDeclaration(ce.parent) && this.c.isAliasDeclaration(ce.parent) && !ut.typeParams.length) return { c: utTok(ut, 'C'), t: { k: 'ext', name: '__class', args: [] } };
        return this.nestedClassExpr(ce);
      }
      case SK.TaggedTemplateExpression: return this.taggedTemplate(node as ts.TaggedTemplateExpression);
      case SK.SuperKeyword: return { c: 'base', t: this.frame.thisCt ?? OBJ };
      case SK.MetaProperty: {
        const mp = node as ts.MetaProperty;
        if (mp.keywordToken === SK.NewKeyword) {
          // new.target: in a constructor, the class being constructed (a subclass when reached through super()); in any
          // other function, undefined (compiled functions are not called with `new`)
          for (let i = this.frames.length - 1; i >= 0; i--) {
            const fn = this.frames[i].node;
            if (fn && ts.isArrowFunction(fn)) continue;
            if (fn && ts.isConstructorDeclaration(fn)) return { c: `JsDyn.ConstructorOf(${this.frames[i].thisRef ?? 'this'})`, t: OBJ };
            break;
          }
          return { c: 'null', t: OBJ };
        }
        // import.meta as a value: an object of its known members
        return { c: `JsObject.Of("url", global::BdvEngine.Js.JsWeb.ModuleUrl(${csStr(path.relative(this.c.opts.webRoot ?? this.c.rootDir, this.sf.fileName).replace(/\\/g, '/'))}), "env", (object)global::${this.c.nsOfScriptsProgram()}.__Program.Env)`, t: OBJ };
      }
      case SK.OmittedExpression: return { c: 'null', t: NULLT };
      case SK.CommaListExpression: break;
    }
    this.c.error(`unsupported expression kind ${SK[node.kind]}`, node);
    return { c: 'default', t: OBJ };
  }

  /** tag`a${x}b`: the tag receives a JsTemplateStrings (cooked + raw) and the substitutions. */
  taggedTemplate(node: ts.TaggedTemplateExpression): E {
    const tpl = node.template;
    const cooked: string[] = [], raw: string[] = [], vals: ts.Expression[] = [];
    const rawOf = (lit: ts.TemplateLiteralLikeNode) => (lit as any).rawText ?? lit.text;
    if (ts.isNoSubstitutionTemplateLiteral(tpl)) { cooked.push(tpl.text); raw.push(rawOf(tpl)); }
    else {
      cooked.push(tpl.head.text); raw.push(rawOf(tpl.head));
      for (const sp of tpl.templateSpans) { vals.push(sp.expression); cooked.push(sp.literal.text); raw.push(rawOf(sp.literal)); }
    }
    const strs = `new JsTemplateStrings(new string[] { ${cooked.map(csStr).join(', ')} }, new string[] { ${raw.map(csStr).join(', ')} })`;
    const tag = skipParens(node.tag);
    if (ts.isPropertyAccessExpression(tag) && ts.isIdentifier(tag.expression) && tag.expression.text === 'String' && tag.name.text === 'raw') {
      return { c: `JsStr.raw(${strs}${vals.map(v => ', ' + this.toStr(this.ex(v), this.typeAt(v))).join('')})`, t: STRING };
    }
    const sig = this.checker.getResolvedSignature(node);
    const decl = sig?.declaration;
    const retCt = this.ct(this.typeAt(node));
    const fe = this.ex(node.tag);
    if (!sig || fe.t.k !== 'fn') { this.c.error('unsupported tag function', node); return { c: 'null', t: retCt }; }
    const ft = fe.t;
    const parts: string[] = [strs];
    for (let i = 1; i < ft.params.length; i++) {
      const p = ft.params[i];
      const isRest = sig.parameters[i] && this.isRestParam(sig.parameters[i]);
      if (isRest && p.k === 'arr') { parts.push(this.restPack(vals.slice(i - 1), p)); break; }
      parts.push(i - 1 < vals.length ? this.exAs(vals[i - 1], p) : this.defaultNull(p));
    }
    return { c: `${paren(fe.c)}(${parts.join(', ')})`, t: ft.ret.k === 'void' ? VOID : ft.ret };
  }

  /** `x as T`: like conv, but from dynamic it is a coercion, and between unrelated user types a cast. */
  convAssert(e: E, to: CT, node: ts.Node, inner: ts.Node): string {
    if (e.t.k === 'user' && to.k === 'user') return this.convUser(e, e.t, to, node);
    return this.conv(e, to, node, this.typeAt(inner));
  }

  resultCt(node: ts.Expression): CT { return this.ct(this.typeAt(node)); }

  template(node: ts.TemplateExpression): E {
    let s = '$"' + csInterpText(node.head.text);
    const parts: string[] = [csStr(node.head.text)];
    let multiline = false;
    for (const sp of node.templateSpans) {
      const e = this.exMaybe(sp.expression);
      const v = this.toStr(e, this.typeAt(sp.expression));
      if (v.includes('\n')) multiline = true;   // a block lambda (with #line directives) cannot sit in an interpolation hole
      s += '{(' + v + ')}';
      s += csInterpText(sp.literal.text);
      parts.push('(' + v + ')', csStr(sp.literal.text));
    }
    if (multiline) return { c: `string.Concat(new string[] {\n${parts.join(',\n')}\n})`, t: STRING };
    return { c: s + '"', t: STRING };
  }

  /** A shape a dynamic value is asserted to: an interface (so a class instance gets a live `_View`), and so are the shapes
   * of its members (the view reads them by name and asserts them in turn). */
  forceViewable(ut: UT, seen = new Set<UT>()) {
    if (seen.has(ut) || ut.kind !== 'iface' || ut.typeParams.length) return;
    seen.add(ut);
    ut.forceIface = true;
    for (const m of this.c.types.members(ut)) {
      const mt = unNull(m.t);
      if (mt.k === 'user' && mt.ut.kind === 'iface') this.forceViewable(mt.ut, seen);
    }
  }

  /** `dyn as T[]` used where JS would act on the very array: a member of it (`(x as T[]).push(…)`), or the initializer of a
   * const local (`const a = x as T[]; a.splice(i, 1)`, see varDecl) whose element type is a function or dynamic. */
  dynArrayAlias(node: ts.Expression): boolean {
    let p: ts.Node = node.parent;
    while (ts.isParenthesizedExpression(p)) p = p.parent;
    if (ts.isPropertyAccessExpression(p) && p.name.text !== 'length') return true;
    if (ts.isVariableDeclaration(p) && p.initializer && skipParens(p.initializer) === skipParens(node) && ts.isIdentifier(p.name)
      && ts.getCombinedNodeFlags(p) & ts.NodeFlags.Const) {
      const to = this.ct(this.typeAt(node));
      return to.k === 'arr' && (to.t.k === 'fn' || to.t.k === 'obj');
    }
    return false;
  }

  thisExpr(node: ts.Node): E {
    const f = this.frame;
    if (f.thisRef === '__this') return { c: '__this', t: OBJ };   // a static method's class (static this polymorphism)
    if (!f.thisRef) {
      // module code (or a function without a receiver): undefined, like strict-mode JS
      return { c: 'null', t: OBJ };
    }
    if (!f.thisCt && f.thisRef.startsWith('\u0001C')) {
      // `this` in a static member / static block: the class itself (statics through it, `new this()`, the class as a value)
      const fn = this.frames.find(x => ts.isMethodDeclaration(x.node) || ts.isAccessor(x.node))?.node;
      if (fn && ts.isClassLike(fn.parent)) {
        const cs = fn.parent.name ? this.checker.getSymbolAtLocation(fn.parent.name) : undefined;
        const ut = cs ? this.c.types.utForDeclared(cs) : null;
        // (a static method of a class with subclasses gets the class it was called on: thisRef '__this', see polyStatic;
        // static accessors keep the declaring class)
        void ut;
      }
      return { c: f.thisRef, t: { k: 'ext', name: '__class', args: [] } };
    }
    return { c: f.thisRef, t: f.thisCt ?? this.ct(this.typeAt(node)) };
  }

  // ── identifiers ─────────────────────────────────────────────────────────────────────────────

  ident(id: ts.Identifier): E {
    const text = id.text;
    const asset = this.assetImport(id);
    if (asset) return asset;
    let sym = this.symOf(id);
    const alias = this.c.valueAlias(sym);
    if (alias?.kind === 'class') return this.ex(alias.init);
    if (alias?.kind === 'math') {
      // `const { PI } = Math`: a constant is its value; a function must be called
      const k = /^(PI|E|LN2|LN10|LOG2E|LOG10E|SQRT1_2|SQRT2)$/.test(alias.name) ? this.b.staticProp('Math', alias.name, id) : null;
      if (k) return k;
      this.c.error(`Math.${alias.name} destructured from Math and used as a value is not supported (call it)`, id); return { c: 'null', t: OBJ };
    }
    if (text === 'globalThis' && !sym?.declarations?.length) return this.clr.domGlobal('window', id);
    // `self` in a Worker script: the worker scope
    if (text === 'self' && this.c.workerModules.has(this.sf) && sym && this.c.types.isLibSymbol(sym)) return { c: 'global::BdvEngine.WebAudio.JsWorkerScope.Current', t: { k: 'clr', name: 'BdvEngine.WebAudio.JsWorkerScope', args: [] } };
    if (id.parent && ts.isShorthandPropertyAssignment(id.parent) && id.parent.name === id) {
      sym = this.checker.getShorthandAssignmentValueSymbol(id.parent);
      if (sym && sym.flags & ts.SymbolFlags.Alias) { try { sym = this.checker.getAliasedSymbol(sym); } catch { } }
    }
    if (!sym || (this.c.types.isLibSymbol(sym) && !(sym.flags & (ts.SymbolFlags.Class | ts.SymbolFlags.Function | ts.SymbolFlags.Variable)))) {
      if (text === 'undefined') return { c: 'null', t: NULLT };
    }
    if (text === 'undefined' && this.isUndefinedSym(id)) return { c: 'null', t: NULLT };
    // `arguments`: the enclosing non-arrow function's (its frame's argumentsVar, set up by signatureParts / lambda)
    if (text === 'arguments' && (!sym || !sym.declarations?.length)) {
      for (let i = this.frames.length - 1; i >= 0; i--) {
        const f = this.frames[i] as any;
        if (f.node && ts.isArrowFunction(f.node)) continue;
        if (f.argumentsVar) return { c: f.argumentsVar, t: { k: 'arr', t: OBJ } };
        break;
      }
      this.c.error('`arguments` outside a function', id);
      return { c: 'null', t: OBJ };
    }
    if (sym && this.c.types.isLibSymbol(sym)) {
      if (text === 'NaN') return { c: 'double.NaN', t: DOUBLE };
      if (text === 'Infinity') return { c: 'double.PositiveInfinity', t: DOUBLE };
      const g = this.b.globalValue(text, id);
      if (g) return g;
      if (text === 'Function' && id.parent && ts.isCallExpression(id.parent) && id.parent.expression === id) {
        this.c.error(`'Function(…)' (a function built from source text at run time) is not supported: tsnet compiles ahead of time`, id);
        return { c: 'null', t: OBJ };
      }
      if (text === 'eval') {
        // source text run at run time needs a JS interpreter; tsnet compiles ahead of time
        this.c.error('eval (running source text at run time) is not supported: tsnet compiles ahead of time', id);
        return { c: 'null', t: OBJ };
      }
      if (['Math', 'JSON', 'console', 'Reflect', 'Atomics', 'Intl', 'Object', 'Array', 'Promise', 'Symbol'].includes(text)) {
        // graceful gap (docs/TSNET.md §12): undefined (its members read / called at run time throw JS's TypeError)
        const site = this.c.gap(`the built-in '${text}' used as a value is not supported`, id, { kind: 'builtin', member: text, text });
        return site ? { c: `global::BdvEngine.Js.JsGaps.Undefined(${site})`, t: OBJ, gap: { site, text } } : { c: 'null', t: OBJ };
      }
      // a typed-array constructor as a value (`grow(a, Float32Array)`, `new C(n)` with `C: new (n: number) => T`): its
      // System.Type, which JsDyn.Construct builds (JsTyped.New) and typeof reads as "function"
      if (/^(Float32|Float64|Int8|Int16|Int32|Uint8|Uint16|Uint32|Uint8Clamped)Array$/.test(text)) return { c: `typeof(global::BdvEngine.Three.${text})`, t: { k: 'ext', name: 'System.Type' } };
      const lv = this.clr.libValue(sym, id);
      if (lv) return lv;
      return this.c.fallback(`global '${text}'`, id, { c: 'null', t: OBJ });
    }
    if (!sym) { this.c.error(`unresolved identifier '${text}'`, id); return { c: csId(text), t: OBJ }; }
    return this.symRef(sym, id);
  }

  /** An import binding of an asset module: `import url from './a.png'` / `'./a.txt?url'` (its page URL),
   * `'./x.css?raw'` (text), `import data from './d.json'` / `import { k } from './d.json'` (the parsed value). */
  assetImport(id: ts.Identifier): E | null {
    const raw = id.parent && ts.isShorthandPropertyAssignment(id.parent) && id.parent.name === id
      ? this.checker.getShorthandAssignmentValueSymbol(id.parent) : this.checker.getSymbolAtLocation(id);
    if (!raw || !(raw.flags & ts.SymbolFlags.Alias)) return null;
    const d = raw.declarations?.[0];
    if (!d) return null;
    const imp = ts.isImportClause(d) ? d.parent : ts.isNamespaceImport(d) ? d.parent.parent : ts.isImportSpecifier(d) ? d.parent.parent.parent : null;
    if (!imp || !ts.isImportDeclaration(imp) || !ts.isStringLiteral(imp.moduleSpecifier)) return null;
    const a = this.c.assetOf(imp.moduleSpecifier.text, imp.getSourceFile().fileName);
    if (!a) return null;
    const imported = ts.isImportSpecifier(d) ? (d.propertyName ?? d.name).text : ts.isNamespaceImport(d) ? null : 'default';
    return this.c.assetValue(a, imported);
  }

  /** Reference to a resolved (non-lib) symbol. */
  symRef(sym: ts.Symbol, at: ts.Node): E {
    for (let i = this.versions.length - 1; i >= 0; i--) { const sh = this.versions[i].shadows.get(sym); if (sh) return { c: sh, t: INT }; }
    const local = this.names.get(sym);
    const decl = sym.valueDeclaration ?? sym.declarations?.[0];
    if (local === undefined && this.c.types.isLibSymbol(sym)) {
      const lv = this.clr.libValue(sym, at);
      if (lv) return lv;
    }
    if (local !== undefined) {
      const t = this.ctOverride.get(sym) ?? (this.isIntVar(sym) ? INT : this.localCt(sym, decl));
      const softAs = this.softLocals.get(sym);
      return softAs ? { c: local, t, softAs } : { c: local, t };
    }
    if (!decl) { this.c.error(`no declaration for '${sym.name}'`, at); return { c: csId(sym.name), t: OBJ }; }
    {
      // a local of an enclosing function, used inside a class nested in it: its environment, through the class value
      const cap = this.c.nested.envOf(sym);
      const around = cap ? this.c.nested.classAround(at) : null;
      if (cap && around && around.envs.includes(cap.env)) return { c: `${around.cv}.${cap.env.local}.${cap.field}`, t: cap.ct };
      const nc = sym.flags & ts.SymbolFlags.Class ? this.c.nested.ofSymbol(sym) : null;
      if (nc && this.c.nested.inside(nc, at)) return { c: nc.cv, t: { k: 'ext', name: nc.cvClass } };
    }
    if (sym.flags & ts.SymbolFlags.Class) {
      const ut = this.c.types.utForDeclared(sym);
      return { c: ut ? utTok(ut, 'C') : csId(sym.name), t: { k: 'ext', name: '__class', args: [] } };
    }
    if (sym.flags & ts.SymbolFlags.Enum) return { c: this.c.enumRef(sym), t: { k: 'ext', name: '__enum' } };
    // a member named inside its enum's initializers (`enum E { X = f(), Y = X + 10 }`)
    if (sym.flags & ts.SymbolFlags.EnumMember && ts.isEnumMember(decl) && ts.isEnumDeclaration(decl.parent)) {
      const es = this.checker.getSymbolAtLocation(decl.parent.name);
      if (es) return this.c.enumMember(es, sym.name, at);
    }
    if (sym.flags & ts.SymbolFlags.ValueModule && ts.isModuleDeclaration(decl) && isRuntimeNamespace(decl) && !(sym.flags & (ts.SymbolFlags.Class | ts.SymbolFlags.Function | ts.SymbolFlags.Enum))) {
      // a namespace used as a value: an object of its exported members (read now)
      const parts: string[] = [];
      const exps = this.checker.getExportsOfModule(sym).filter(x => x.valueDeclaration)
        .sort((a, b) => a.valueDeclaration!.getSourceFile() === b.valueDeclaration!.getSourceFile() ? a.valueDeclaration!.pos - b.valueDeclaration!.pos : 0);
      for (const ex of exps) {
        const xd = ex.valueDeclaration;
        if (!xd || !(ex.flags & ts.SymbolFlags.Value)) continue;
        const v = this.symRef(ex, at);
        parts.push(`${csStr(ex.name)}, ${this.conv(v, OBJ)}`);
      }
      return { c: `JsObject.Of(${parts.join(', ')})`, t: OBJ };
    }
    if (sym.flags & (ts.SymbolFlags.ValueModule | ts.SymbolFlags.NamespaceModule) && ts.isSourceFile(decl)) {
      this.c.fallback('module namespace object used as a value', at, 0);
      this.c.nsValueModules.add(decl as ts.SourceFile);
      return { c: `JsModuleRef.Of(typeof(${this.c.modClass(decl as ts.SourceFile)}))`, t: OBJ };
    }
    if (ts.isNamespaceImport(decl)) {
      // the module object used as a value (soft links: `const ns = mod as unknown as Record<string, unknown>`)
      const msym = this.checker.getSymbolAtLocation((decl.parent.parent as ts.ImportDeclaration).moduleSpecifier);
      const msf = msym?.valueDeclaration;
      this.c.fallback('module namespace object used as a value', at, 0);
      if (msf && ts.isSourceFile(msf)) { this.c.nsValueModules.add(msf); return { c: `JsModuleRef.Of(typeof(${this.c.modClass(msf)}))`, t: OBJ }; }
      return { c: 'null', t: OBJ };
    }
    if (this.c.isModuleLevel(decl)) {
      const sf = decl.getSourceFile();
      const name = this.c.moduleMemberName(sym);
      const fd = ts.isFunctionDeclaration(decl) ? decl : ts.isVariableDeclaration(decl) && this.c.isStaticArrow(decl) ? skipParens(decl.initializer!) as ts.ArrowFunction : null;
      const gen = fd && fd.typeParameters?.length ? this.c.csTypeParamIndices(fd).map(i => csId(fd.typeParameters![i].name.text)) : undefined;
      return { c: `${this.c.modClass(sf)}.${name}`, t: this.c.moduleMemberCt(sym), genericFn: gen && gen.length ? gen : undefined };
    }
    // a hoisted local not yet declared (function declaration / var) — declare its name now
    if (ts.isFunctionDeclaration(decl) || ts.isVariableDeclaration(decl) || ts.isParameter(decl) || ts.isBindingElement(decl)) {
      const n = this.declare(sym, sym.name);
      return { c: n, t: this.isIntVar(sym) ? INT : this.localCt(sym, decl) };
    }
    this.c.error(`cannot resolve '${sym.name}'`, at);
    return { c: csId(sym.name), t: OBJ };
  }

  /** C# storage type of a local: an override (re-declared parameters), int for proven int32 locals, else its TS type. */
  symCt(sym: ts.Symbol): CT {
    return this.ctOverride.get(sym) ?? (this.isIntVar(sym) ? INT : this.localCt(sym, sym.valueDeclaration ?? sym.declarations?.[0]));
  }
  /** Is this number local an int (FlowInt of its declaring function)? */
  /** The int local caching `this.f` in the speculative copy being emitted, if any. */
  fieldShadow(node: ts.Expression): string | null {
    let x = node;
    while (ts.isParenthesizedExpression(x) || ts.isNonNullExpression(x)) x = x.expression;
    if (!ts.isPropertyAccessExpression(x) || x.expression.kind !== SK.ThisKeyword || !this.versions.length) return null;
    const ps = this.checker.getSymbolAtLocation(x.name);
    if (!ps) return null;
    for (let i = this.versions.length - 1; i >= 0; i--) { const sh = this.versions[i].shadows.get(ps); if (sh) return sh; }
    return null;
  }
  /** `this.f` as a C# field (bypassing the shadow). */
  fieldRef(node: ts.Expression): string {
    let x = node;
    while (ts.isParenthesizedExpression(x) || ts.isNonNullExpression(x)) x = x.expression;
    return this.propAccessCore(x as ts.PropertyAccessExpression, { c: this.frame.thisRef ?? 'this', t: this.frame.thisCt ?? OBJ }).c;
  }

  /** Speculative integer copies being emitted (innermost last). */
  versions: { fn: ts.Node; res: FlowResult; start: number; end: number; shadows: Map<ts.Symbol, string>; sets: GuardSet[] }[] = [];
  /** > 0 while emitting the fallback copy of a versioned region (no further versioning there). */
  inFallback = 0;
  private versionFor(fn: ts.Node, pos: number, end: number) {
    for (let i = this.versions.length - 1; i >= 0; i--) { const v = this.versions[i]; if (v.fn === fn && pos >= v.start && end <= v.end) return v; }
    return null;
  }
  isIntVar(sym: ts.Symbol): boolean {
    if (!this.c.ints) return false;
    if (this.c.nested.envOf(sym)) return false;   // (kept in an environment object: a field of its TS type)
    let fi = this.c.symFlow.get(sym);
    if (!fi) {
      // analyse the declaring function first (the decision must not depend on emission order)
      const d = sym.valueDeclaration;
      if (!d || !ts.isVariableDeclaration(d) && !ts.isBindingElement(d)) return false;
      let fn: ts.Node = d.parent;
      while (fn && !ts.isFunctionLike(fn) && !ts.isSourceFile(fn)) fn = fn.parent;
      if (!fn) return false;
      this.c.flow(fn);
      fi = this.c.symFlow.get(sym);
      if (!fi) return false;
    }
    const d = fi.declOf.get(sym);
    const v = d && this.versions.length ? this.versionFor(fi.fn, d.pos, d.end) : null;
    return (v ? v.res : this.c.flow(fi.fn)!.base).intVar(sym);
  }
  /** Integer range of an expression (FlowInt of the function it is in, or of the speculative copy), or null. */
  intRange(node: ts.Node): Range | null {
    let fn: ts.Node = node.parent;
    while (fn && !ts.isFunctionLike(fn) && !ts.isSourceFile(fn)) fn = fn.parent;
    if (!fn) return null;
    const v = this.versions.length ? this.versionFor(fn, node.pos, node.end) : null;
    if (v) return v.res.range(node);
    const f = this.c.flow(fn);
    return f ? f.base.range(node) : null;
  }

  // ── integer expressions (IntInfer ranges) ───────────────────────────────────────────────────

  /** C# int code for an expression whose range is int32, or null (the caller emits it as a double). */
  intOf(node: ts.Expression): string | null {
    if (!this.c.ints || !fits32(this.intRange(node))) return null;
    const e = this.intEx(node) ?? this.ex(node);
    if (e.t.k === 'int') return e.c;
    return `((int)(${this.numOfE(e, node)}))`;   // exact: the value is an int32 integer
  }
  /** ToInt32 of an operand (bitwise operators): int code directly when it is an int, else Js.ToInt32. */
  i32(node: ts.Expression): string {
    const s = this.intOf(node) ?? this.intDiv(node);
    if (s !== null) return s;
    const e = this.ex(node);
    if (e.t.k === 'int') return e.c;
    return `Js.ToInt32(${this.numOfE(e, node)})`;
  }
  /** `a / b` truncated (ToInt32 / Math.floor / Math.trunc) with int a ≥ 0 and b ≥ 1: C# integer division. */
  intDiv(node: ts.Expression): string | null {
    const x = skipParens(node);
    if (!ts.isBinaryExpression(x) || x.operatorToken.kind !== SK.SlashToken) return null;
    const ra = this.intRange(x.left), rb = this.intRange(x.right);
    if (!fits32(ra) || !fits32(rb) || ra.lo < 0 || rb.lo < 1) return null;
    return `(${this.intOf(x.left)} / ${this.intOf(x.right)})`;
  }
  /** An int32-ranged expression with C# int arithmetic (null: not one of the shapes handled here). */
  intEx(node: ts.Expression): E | null {
    let n = node;
    while (ts.isParenthesizedExpression(n)) n = n.expression;
    switch (n.kind) {
      case SK.NumericLiteral: { const v = Number(n.getText().replace(/_/g, '')); return { c: v === -2147483648 ? 'int.MinValue' : String(v), t: INT }; }
      case SK.Identifier: {
        let sym = this.symOf(n);
        const k = sym ? this.c.ints!.constInt(sym) : undefined;
        if (k !== undefined) return { c: k === -2147483648 ? 'int.MinValue' : k < 0 ? `(${k})` : String(k), t: INT };   // module const with an integer literal value
        return null;
      }
      case SK.PrefixUnaryExpression: {
        const p = n as ts.PrefixUnaryExpression;
        if (p.operator === SK.MinusToken) {
          if (ts.isNumericLiteral(p.operand)) { const v = -Number(p.operand.getText().replace(/_/g, '')); return { c: v === -2147483648 ? 'int.MinValue' : `(${v})`, t: INT }; }
          const a = this.intOf(p.operand);
          return a === null ? null : { c: `(-${paren(a)})`, t: INT };
        }
        if (p.operator === SK.PlusToken) { const a = this.intOf(p.operand); return a === null ? null : { c: a, t: INT }; }
        return null;
      }
      case SK.BinaryExpression: {
        const b = n as ts.BinaryExpression;
        const op = b.operatorToken.kind;
        const sym = op === SK.PlusToken ? '+' : op === SK.MinusToken ? '-' : op === SK.AsteriskToken ? '*' : op === SK.PercentToken ? '%' : null;
        if (!sym) return null;
        const a = this.intOf(b.left);
        if (a === null) return null;
        const c = this.intOf(b.right);
        if (c === null) return null;   // (operands are side-effect free reads here: an int-ranged operand is never re-emitted)
        return { c: `(${a} ${sym} ${c})`, t: INT };
      }
      case SK.ConditionalExpression: {
        const ce = n as ts.ConditionalExpression;
        if (!fits32(this.intRange(ce.whenTrue)) || !fits32(this.intRange(ce.whenFalse))) return null;
        return { c: `(${this.cond(ce.condition)} ? ${this.intOf(ce.whenTrue)} : ${this.intOf(ce.whenFalse)})`, t: INT };
      }
      case SK.PropertyAccessExpression: {
        const pa = n as ts.PropertyAccessExpression;
        if (pa.flags & ts.NodeFlags.OptionalChain || this.needsChain(pa)) return null;
        const k = this.c.ints!.containerKind(pa.expression);
        if (!k) return null;
        const ot = unNull(this.ct(this.typeAt(pa.expression)));
        const o = paren(this.conv(this.exSub(pa.expression), ot, pa.expression));
        if (k === 'arr' && ot.k === 'arr') return { c: `${o}.Count`, t: INT };
        if (k === 'string' && ot.k === 'string') return { c: `${o}.Length`, t: INT };
        if (k === 'typed' && ot.k === 'ext' && ot.name.startsWith('BdvEngine.Three.')) return { c: `${o}.length`, t: INT };
        return null;
      }
      case SK.ElementAccessExpression: {
        // an element of a constant integer table at an in-range int index: read the table's constant data (no JsArray,
        // no double; a span over the assembly's static data — the index is proven in range, so no undefined case)
        const ea = n as ts.ElementAccessExpression;
        if (ea.questionDotToken || ea.flags & ts.NodeFlags.OptionalChain) return null;
        const tbl = this.c.ints!.constArray(ea.expression);
        const ir = this.intRange(ea.argumentExpression);
        if (!tbl || !ir || ir.lo < 0 || ir.hi >= tbl.len || tbl.len > 4096) return null;
        const i = this.intOf(ea.argumentExpression);
        if (i === null) return null;
        return { c: `((System.ReadOnlySpan<int>)new int[] { ${tbl.vals.join(', ')} })[${i}]`, t: INT };
      }
      case SK.CallExpression: {
        const call = n as ts.CallExpression;
        const m = this.c.ints!.mathFn(call);
        if (!m || call.arguments.some(a => ts.isSpreadElement(a))) return null;
        const args = call.arguments;
        switch (m) {
          case 'imul': if (args.length < 2) return null; return { c: `unchecked(${this.i32(args[0])} * ${this.i32(args[1])})`, t: INT };
          case 'clz32': if (args.length < 1) return null; return { c: `System.Numerics.BitOperations.LeadingZeroCount(unchecked((uint)${paren(this.i32(args[0]))}))`, t: INT };
          case 'abs': case 'floor': case 'ceil': case 'round': case 'trunc': {
            if (args.length < 1 || args.slice(1).length) return null;
            if (m === 'floor' || m === 'trunc') { const q = this.intDiv(args[0]); if (q !== null) return { c: q, t: INT }; }
            const a = this.intOf(args[0]);
            if (a === null) return null;
            return { c: m === 'abs' ? `System.Math.Abs(${a})` : a, t: INT };
          }
          case 'min': case 'max': {
            if (args.length === 0) return null;
            const xs = args.map(a => this.intOf(a));
            if (xs.some(x => x === null)) return null;
            let c = xs[0]!;
            for (const x of xs.slice(1)) c = `System.Math.${m === 'min' ? 'Min' : 'Max'}(${c}, ${x})`;
            return { c, t: INT };
          }
        }
        return null;
      }
    }
    return null;
  }

  localCt(sym: ts.Symbol, decl: ts.Node | undefined): CT {
    if (decl && ts.isFunctionDeclaration(decl)) {
      const sig = this.checker.getSignatureFromDeclaration(decl);
      return sig ? this.c.types.sigCt(sig) : OBJ;
    }
    const t = this.ct(this.checker.getTypeOfSymbol(sym));
    if (t.k === 'obj' && decl && this.c.truthyOnlyLocal(sym, decl)) return BOOL;
    // script projects: `const t = new Out<float>()` / `let s: Signal<int>`: the C# type arguments the numeric aliases name
    if (this.c.scriptMode && decl && ts.isVariableDeclaration(decl) && unNull(t).k === 'clr' && (unNull(t) as any).args.length) {
      const u = unNull(t) as Extract<CT, { k: 'clr' }>;
      const tn = decl.type && ts.isTypeReferenceNode(decl.type) ? decl.type : null;
      const ini = decl.initializer && ts.isNewExpression(skipParens(decl.initializer)) ? skipParens(decl.initializer) as ts.NewExpression : null;
      const targs = tn?.typeArguments ?? ini?.typeArguments;
      const r = targs ? aliasedArgs(this.c, targs, u.args) : null;
      if (r) return t.k === 'nullable' ? nullable({ ...u, args: r }) : { ...u, args: r };
    }
    return t;
  }

  // ── property access ─────────────────────────────────────────────────────────────────────────

  propAccess(node: ts.PropertyAccessExpression): E {
    if (this.needsChain(node)) return this.optChain(node);
    return this.propAccessCore(node, null);
  }

  /** Root of the optional chain this node belongs to (the expression before the `?.`). */
  chainBase(n: ts.Expression): ts.Expression | null {
    let cur: ts.Expression = n;
    while ((ts.isPropertyAccessExpression(cur) || ts.isElementAccessExpression(cur) || ts.isCallExpression(cur) || ts.isNonNullExpression(cur)) && (cur.flags & ts.NodeFlags.OptionalChain)) {
      if ((cur as any).questionDotToken) return (cur as any).expression;
      cur = (cur as any).expression;
    }
    return null;
  }
  needsChain(n: ts.Expression): boolean {
    if (!(n.flags & ts.NodeFlags.OptionalChain)) return false;
    const b = this.chainBase(n);
    return !!b && !this.subst.has(b) && !this.noChain.has(b);
  }

  /** Is this node inside an optional chain (a?.b.c — the .c part)? */
  inOptChain(node: ts.Node): boolean { return !!(node.flags & ts.NodeFlags.OptionalChain); }

  importGlob(node: ts.CallExpression): E {
    const g = this.c.globOf(node, this.sf);
    if (!g) { this.c.error('import.meta.glob needs string literal patterns', node); return { c: 'null', t: OBJ }; }
    if (g.query) { this.c.error(`import.meta.glob with query '${g.query}' is not supported`, node); return { c: 'null', t: OBJ }; }
    const parts: string[] = [];
    g.files.forEach((f, i) => {
      const rel = path.relative(this.c.rootDir, f);
      // `import: 'name'` reads that export of the namespace (`.then(m => m[name])` for lazy globs)
      const pick = (m: string) => g.importKey ? `JsDyn.Get(${m}, ${csStr(g.importKey)})` : m;
      const v = g.eager ? `(object)${pick(`global::${this.c.nsOfScriptsProgram()}.__Program.ImportNow(${csStr(rel)})`)}`
        : g.importKey ? `(object)(System.Func<JsPromise<object>>)(() => global::${this.c.nsOfScriptsProgram()}.__Program.Import(${csStr(rel)}).then<object>((System.Func<object, object>)(m => ${pick('m')})))`
        : `(object)(System.Func<JsPromise<object>>)(() => global::${this.c.nsOfScriptsProgram()}.__Program.Import(${csStr(rel)}))`;
      parts.push(`.__set(${csStr(g.keys[i])}, ${v})`);
    });
    return { c: `new JsRecord<object>()${parts.join('')}`, t: { k: 'rec', t: OBJ } };
  }

  propAccessCore(node: ts.PropertyAccessExpression, objOverride: E | null): E {
    const name = node.name.text;
    const objNode = node.expression;
    if (ts.isMetaProperty(objNode) && objNode.keywordToken === SK.ImportKeyword) {
      if (name === 'url') return { c: `global::BdvEngine.Js.JsWeb.ModuleUrl(${csStr(path.relative(this.c.opts.webRoot ?? this.c.rootDir, this.sf.fileName).replace(/\\/g, '/'))})`, t: STRING };
      if (name === 'env') return { c: `global::${this.c.nsOfScriptsProgram()}.__Program.Env`, t: OBJ };
      if (name === 'hot') return { c: 'null', t: OBJ };
      this.c.error(`import.meta.${name} is not supported`, node);
      return { c: 'null', t: OBJ };
    }
    if (!objOverride && objNode.kind === SK.ThisKeyword && this.versions.length) {
      const sh = this.fieldShadow(node);
      if (sh) return { c: sh, t: INT };
    }
    if (!objOverride) {
      // `C.prototype.m` (a method reached through the prototype): the current function of the class-wide slot
      const pp = this.c.protoClassOf(node);
      const ut = pp ? this.c.types.utForDeclared(pp.cls) : null;
      if (pp && ut) {
        const b = csId(pp.name).replace(/^@/, '');
        return { c: `(${utTok(ut, 'C')}.__proto_${b} ?? ${utTok(ut, 'C')}.__proto_orig_${b})`, t: this.c.protoFnCt(pp.cls, pp.name) };
      }
    }
    if (name === 'name' && ts.isPropertyAccessExpression(objNode) && objNode.name.text === 'constructor' && !objOverride) {
      return { c: `JsDyn.ConstructorName(${this.exAs(objNode.expression, OBJ)})`, t: STRING };
    }
    // `NS.member` of a runtime namespace (also merged into a class / function / enum): the module-level member (ns.ts)
    if (!objOverride) {
      const ms = this.symOf(node.name);
      const md = ms?.valueDeclaration ?? ms?.declarations?.[0];
      if (ms && md && inNamespace(md) && (ts.isVariableDeclaration(md) || ts.isFunctionDeclaration(md) || ts.isClassDeclaration(md) || ts.isEnumDeclaration(md) || ts.isModuleDeclaration(md)))
        return this.symRef(ms, node);
    }
    // `C.prototype` / `Object.prototype` …: the prototype object standing for the class (JsProto: identity, constructor)
    if (name === 'prototype' && !objOverride) {
      const ps = this.symOf(objNode);
      if (ps && ps.flags & ts.SymbolFlags.Class && !this.c.types.isLibSymbol(ps)) {
        const nc = this.c.nested.ofSymbol(ps);
        const ut = this.c.types.utForDeclared(ps);
        if (nc || ut) return { c: `global::BdvEngine.Js.JsProto.Of(${nc ? this.conv(this.ex(objNode), OBJ) : `typeof(${utTok(ut!, 'C')}${ut!.typeParams.length ? '<' + ut!.typeParams.map(() => ',').join('').slice(1) + '>' : ''})`})`, t: OBJ };
      }
      if (ps && this.c.types.isLibSymbol(ps) && ts.isIdentifier(objNode)) {
        const builtin: Record<string, string> = { Object: 'ObjectProto', Array: 'ArrayProto', Function: 'FunctionProto', String: 'StringProto', Number: 'NumberProto', Boolean: 'BooleanProto' };
        if (builtin[objNode.text]) return { c: `global::BdvEngine.Js.JsProto.${builtin[objNode.text]}`, t: OBJ };
        if (['Map', 'Set', 'Date', 'RegExp', 'Promise', 'Error', 'TypeError', 'RangeError', 'SyntaxError', 'ReferenceError'].includes(objNode.text))
          return { c: `global::BdvEngine.Js.JsProto.Of(global::BdvEngine.Js.JsBuiltinCtor.${objNode.text})`, t: OBJ };
      }
    }
    if (name === 'constructor' && !objOverride) {
      // `x.constructor` (Object.prototype's): the value's runtime class, for `new (x.constructor as any)(n)`
      return { c: `JsDyn.ConstructorOf(${this.exAs(objNode, OBJ)})`, t: OBJ };
    }
    if (objNode.kind === SK.SuperKeyword) {
      const pt = this.ct(this.typeAt(node));
      // super.m() of a method instances may replace: the prototype's implementation (never the instance's own slot)
      const ps = this.symOf(node.name);
      if (ps && (this.c.reassignedMethods().has(ps) || this.c.stubRooted(ps))) return { c: `base.__orig_${this.memberName(this.typeAt(objNode), name).replace(/^@/, '')}`, t: pt };
      return { c: `base.${this.memberName(this.typeAt(objNode), name)}`, t: pt };
    }
    // `this.x` inside a static member: a static of the class (not when `this` is the class the method was called on)
    if (!objOverride && objNode.kind === SK.ThisKeyword && this.frame.thisRef !== '__this') {
      const psym = this.symOf(node.name);
      const vd = psym?.valueDeclaration;
      if (vd && ts.isClassElement(vd) && ts.getCombinedModifierFlags(vd as ts.Declaration) & ts.ModifierFlags.Static && vd.parent && ts.isClassLike(vd.parent) && vd.parent.name) {
        const csym = this.checker.getSymbolAtLocation(vd.parent.name);
        const ut = csym ? this.c.types.utForDeclared(csym) : null;
        const nc = ut ? this.c.nested.info(ut.decl as ts.Node) : null;
        if (nc) {
          // `this.x` in a static member of a nested class: `this` is the class value
          const t = ts.isMethodDeclaration(vd) ? this.c.types.sigCt(this.checker.getSignatureFromDeclaration(vd)!) : this.ct(this.checker.getTypeOfSymbol(psym!));
          return { c: `${nc.cv}.${this.c.staticName(psym!)}`, t, lv: `${nc.cv}.${this.c.staticName(psym!)}` };
        }
        if (ut && !ts.isGetAccessorDeclaration(vd) && !ts.isSetAccessorDeclaration(vd)) {
          const t = ts.isMethodDeclaration(vd) ? this.c.types.sigCt(this.checker.getSignatureFromDeclaration(vd)!) : this.ct(this.checker.getTypeOfSymbol(psym!));
          return { c: `${utTok(ut, 'C')}.${this.c.staticName(psym!)}`, t };
        }
      }
    }
    // module namespace / enum / class statics resolved through the property symbol
    if (!objOverride) {
      const psym = this.symOf(node.name);
      const objSym = this.symOf(objNode);
      if (psym && objSym) {
        const od = objSym.declarations?.[0];
        const jsonModule = od && ts.isSourceFile(od) && od.fileName.endsWith('.json');   // an imported JSON value, not a namespace
        if (od && !jsonModule && (ts.isNamespaceImport(od) || ts.isSourceFile(od) || (objSym.flags & ts.SymbolFlags.ValueModule))) {
          return this.symRef(psym, node);
        }
        // a variable holding a module namespace object (`import('./m').then(m => m.f())`, `const ns = await import(…)`): the
        // module has been evaluated (the import resolved) and its exports are live bindings — the static member
        if (ts.isIdentifier(objNode) && this.isModuleNamespaceValue(objNode)) {
          return this.symRef(psym, node);
        }
        if (objSym.flags & ts.SymbolFlags.Enum && !this.c.types.isLibSymbol(objSym)) return this.c.enumMember(objSym, name, node);
        const ns = this.c.nsObject(objSym);
        if (ns) {
          const p = ns.members.get(name);
          const where = `${this.c.modClass(ns.decl.getSourceFile())}.${ns.csName}.${csId(name)}`;
          if (p && isFnValue(p)) {
            const fn = (ts.isMethodDeclaration(p) ? p : skipParens((p as ts.PropertyAssignment).initializer)) as ts.FunctionLikeDeclaration;
            const sig = this.checker.getSignatureFromDeclaration(fn);
            return { c: where, t: sig ? this.c.types.sigCt(sig) : OBJ };
          }
          const t = this.ct(this.checker.getTypeOfSymbol(psym));
          return { c: where, t: t.k === 'void' || t.k === 'null' ? OBJ : t };
        }
        if (objSym.flags & ts.SymbolFlags.Class && !this.c.types.isLibSymbol(objSym) && ts.isIdentifier(objNode) && name === 'name' && !(psym.valueDeclaration && ts.isClassElement(psym.valueDeclaration))) {
          return { c: csStr(objSym.name), t: STRING };
        }
        if (objSym.flags & ts.SymbolFlags.Class && !this.c.types.isLibSymbol(objSym) && ts.isIdentifier(objNode) && this.c.nested.ofSymbol(objSym)) {
          // a static member of a nested class: a member of that evaluation's class value
          const decl = psym.valueDeclaration;
          const t = decl && (ts.isMethodDeclaration(decl)) ? this.c.types.sigCt(this.checker.getSignatureFromDeclaration(decl)!) : this.ct(this.checker.getTypeOfSymbol(psym));
          const cv = this.ex(objNode).c;
          return { c: `${cv}.${this.c.staticName(psym)}`, t, lv: `${cv}.${this.c.staticName(psym)}` };
        }
        if (objSym.flags & ts.SymbolFlags.Class && !this.c.types.isLibSymbol(objSym) && (ts.isIdentifier(objNode))) {
          // static member
          const ut = this.c.types.utForDeclared(objSym);
          const decl = psym.valueDeclaration;
          const t = decl && (ts.isMethodDeclaration(decl)) ? this.c.types.sigCt(this.checker.getSignatureFromDeclaration(decl)!) : this.ct(this.checker.getTypeOfSymbol(psym));
          // a static of a base class read through a subclass that may own it (some code assigns it through a subclass)
          const owner = decl?.parent;
          if (ut && decl && ts.isPropertyDeclaration(decl) && owner && ts.isClassLike(owner) && !objSym.declarations?.includes(owner as ts.Declaration) && this.c.subclassStaticWrites().has(psym) && owner.name) {
            const a = this.c.types.utForDeclared(this.checker.getSymbolAtLocation(owner.name)!);
            if (a) return { c: `JsStatics.Get<${ctText(t)}>(typeof(${utTok(ut, 'C')}), typeof(${utTok(a, 'C')}), ${csStr(name)}, ${utTok(a, 'C')}.${this.c.staticName(psym)})`, t };
          }
          return { c: `${ut ? utTok(ut, 'C') : csId(objSym.name)}.${this.c.staticName(psym)}`, t };
        }
      }
      if (objSym && this.c.types.isLibSymbol(objSym) && ts.isIdentifier(objNode)) {
        const g = this.b.staticProp(objNode.text, name, node);
        if (g) return g;
      }
    }
    const objT = this.typeAt(objNode);
    let o = objOverride ?? this.ex(objNode);
    // a callable object's own members (`c.desc`, `memo.stats()`): properties beside the delegate
    if (unNull(o.t).k === 'fn' && !['call', 'apply', 'bind', 'toString', 'name', 'length'].includes(name) && this.checker.getPropertyOfType(this.c.nonNullable(objT), name)) o = { c: `((object)${paren(o.c)})`, t: OBJ };
    if (o.bdvNs) {
      // `Gui.Button` (a namespace of bdv.d.ts): the class / enum it names
      const ps = this.symOf(node.name);
      const v = ps ? this.clr.libValue(ps, node) : null;
      if (v) return v;
      return this.clr.gapUndefined(`${o.bdvNs.name}.${name}`, node, 'global', `${o.bdvNs.name}.${name}`);
    }
    let ot = this.ct(objT);
    if (o.softAs && o.softAs.k === 'user' && unNull(o.t).k === 'user') {
      const from = unNull(o.t) as { k: 'user'; ut: UT; args: CT[] };
      const fm = this.c.memberOf(from, from.ut.tsType, name, node);
      if (fm) return { c: `${paren(o.c)}.${fm.cs}`, t: fm.t };
      const sm = this.c.memberOf(o.softAs, objT, name, node);
      const ov = this.tmp('so'), tv = this.tmp('st');
      const key = csStr(name);
      if (!sm || sm.method) {
        // a subclass method (or a member TS does not know): called / read by name on the object itself
        return { c: `JsDyn.Get((object)${paren(o.c)}, ${key})`, t: OBJ, dynProp: true, slot: { obj: `(object)${paren(o.c)}`, key } };
      }
      const S = ctText(o.softAs);
      const read = `((object)${paren(o.c)} is var ${ov} && ${ov} is ${S} ${tv} ? ${this.castTo(`${tv}.${sm.cs}`, sm.t)} : ${this.castTo(`JsDyn.Coerce<${ctText(sm.t)}>(JsDyn.Get(${ov}, ${key}))`, sm.t)})`;
      return { c: read, t: sm.t, dynProp: true, slot: { obj: `(object)${paren(o.c)}`, key } };
    }
    if (o.t.k === 'ext' && o.t.name === '__module') return this.symRef(this.symOf(node.name)!, node);
    // an engine number (a float member) used with JS number members (`x.toFixed(2)`): as a JS number
    if (unNull(o.t).k === 'clr' && o.t.k !== 'nullable' && CLR_NUMERIC.has((o.t as any).name) && ot.k === 'double') {
      const bp = this.b.prop({ c: this.numOfE(o, objNode), t: DOUBLE }, DOUBLE, objT, name, node);
      if (bp) return bp;
    }
    if (o.softAs && o.softAs.k === 'clr' && unNull(o.t).k === 'clr' && !o.clrType && !this.clr.hasMember(unNull(o.t), name)) {
      // an engine object held as a base class but declared as another engine class (softClrField): a member the base
      // lacks is the declared class's when the object is one, else read by name (JS reads what the object has)
      const S = ctText(o.softAs);
      const ov = this.tmp('so'), tv = this.tmp('st');
      const viaS = this.clr.get({ c: tv, t: o.softAs }, null, name, node);
      if (viaS.clrMethod) return viaS.c ? { ...viaS, c: viaS.c.replace(tv, `((${S})(object)${paren(o.c)})`), clrMethod: { ...viaS.clrMethod, recv: `((${S})(object)${paren(o.c)})` } } : viaS;
      const rt = viaS.t;
      return { c: `((object)${paren(o.c)} is var ${ov} && ${ov} is ${S} ${tv} ? ${viaS.c} : JsDyn.Coerce<${ctText(rt)}>(JsDyn.Get(${ov}, ${csStr(name)})))`, t: rt };
    }
    // (a union of typed arrays — the engine's abstract TypedArray: `.buffer` / `.byteLength` / … as on each typed array)
    if (!o.clrType && unNull(o.t).k === 'clr' && (unNull(o.t) as { name: string }).name === 'BdvEngine.Three.TypedArray') {
      const tp = this.b.prop(o, unNull(o.t), objT, name, node);
      if (tp) return tp;
    }
    if (o.clrType || o.clrProto || unNull(o.t).k === 'clr') return this.clr.get(o, objOverride ? null : objNode, name, node);
    if (o.clrDyn) {
      const oc = this.conv(o, OBJ);
      return { c: `JsDyn.Get(${oc}, ${csStr(name)})`, t: OBJ, dynProp: true, slot: { obj: oc, key: csStr(name) }, clrDyn: true };
    }
    if ((ot.k === 'promise' || ot.k === 'arr' || ot.k === 'map' || ot.k === 'set') && this.c.types.isBuiltinExtra(objT, name)) {
      // a member a user interface adds to the built-in it extends (types.builtinBase): an expando property of the object
      this.c.fallback('member a user interface adds to a built-in', node, 0);
      const ob = `(object)${paren(o.c)}`;
      const rt = this.ct(this.typeAt(node));
      if (rt.k === 'double' || rt.k === 'string' || rt.k === 'bool') return { c: `JsDyn.Coerce<${ctText(rt)}>(JsDyn.Get(${ob}, ${csStr(name)}))`, t: rt, dynProp: true, slot: { obj: ob, key: csStr(name) } };
      return { c: `JsDyn.Get(${ob}, ${csStr(name)})`, t: OBJ, dynProp: true, slot: { obj: ob, key: csStr(name) }, v8: v8Text(node) };
    }
    const bp = this.b.prop(o, ot, objT, name, node);
    if (bp) return bp;
    if (ot.k === 'tp') {
      const con = this.checker.getBaseConstraintOfType(objT);
      const cct = con ? this.ct(con) : OBJ;
      // the C# constraint (null when the TS constraint is one builtins satisfy: members are then read dynamically)
      const csCon = objT.flags & ts.TypeFlags.TypeParameter ? this.c.types.constraintOf(objT as ts.TypeParameter) : null;
      if (cct.k === 'user' && csCon) {
        cct.ut.forceIface = true;
        const m = this.c.memberOf(cct, con!, name, node);
        // a method other code replaces, on a receiver typed by a type parameter constrained to a class
        // (`withHaze<T extends FireFx>(f: T)`: `f.update = …`, `f.update.bind(f)`): the slot / current implementation
        const ps = this.symOf(node.name);
        if (m && m.t.k === 'fn' && cct.ut.kind === 'class' && ps && this.c.reassignedMethods().has(ps) && !this.c.isOptionalStub(ps)) {
          let p: ts.Node = node.parent;
          while (ts.isParenthesizedExpression(p)) p = p.parent;
          if (!(ts.isCallExpression(p) && skipParens(p.expression) === skipParens(node))) {
            const b = m.cs.replace(/^@/, '');
            const r = paren(o.c);
            return { c: `global::BdvEngine.Js.JsSlot.Read(${r}.__slot_${b}, (${ctText(m.t)})${r}.__orig_${b})`, t: m.t, lv: `${r}.__slot_${b}`, slotT: m.t };
          }
        }
        if (m) return { c: `${paren(o.c)}.${m.cs}`, t: m.t };
      }
      const bp2 = con && cct.k !== 'user' ? this.b.prop(o, unNull(cct), con, name, node) : null;
      if (bp2) return bp2;
    }
    // `(u as SomeClass).m` where u is a union whose interface has m: through the union (see the AsExpression case)
    let objTm = objT;
    { const ue = unNull(o.t);
      let inner: ts.Expression = objNode;
      while (ts.isParenthesizedExpression(inner)) inner = inner.expression;
      if (ot.k === 'user' && ot.ut.kind === 'class' && ue.k === 'user' && (ue.ut.kind === 'union' || ue.ut.kind === 'iface') && (ts.isAsExpression(inner) || ts.isTypeAssertionExpression(inner))) {
        const ut0 = this.typeAt(inner.expression);
        if (this.c.memberOf(ue, ut0, name, node)) { ot = ue; objTm = ut0; }
      } }
    if (ot.k === 'user' && ot.ut.kind === 'class') {
      // a member a script class inherits from its engine base class (`this.Position`, `this.AddToGroup(…)`): the engine
      // binding, with the object seen as that engine class
      const ps = this.symOf(node.name);
      const pd = ps?.declarations?.[0];
      const og = pd ? originOf(this.c, pd) : null;
      // (three / lib.dom too: a TS class extending THREE.ShaderMaterial reads `this.uniforms` — a `dynamic` engine member
      // DYNAMIC_HINTS types — through the engine binding, not as the TS-declared shape)
      let cb: CT | undefined;
      for (let u: UT | undefined = ot.ut; u && !cb; u = u.baseClass?.ut) cb = u.clrBase;
      // (methods too — `this.setMatrixAt(i, m)` in a class extending InstancedMesh picks the engine overload, int index —
      // and three's methods the engine holds as delegate fields: `s.onBeforeRender = () => …`)
      const engineHas = !!cb && this.clr.hasMember(cb, name);
      // (a `declare` redeclaration of an engine member — `declare uniforms: SpriteUniforms` — is the engine member)
      const declOnly = engineHas && !!ps?.declarations?.length && ps.declarations.every(d => originOf(this.c, d) !== 'user' || (ts.isPropertyDeclaration(d) && !!d.modifiers?.some(x => x.kind === SK.DeclareKeyword)));
      if (pd && (og === 'bdv' || ((og === 'three' || og === 'dom' || declOnly) && engineHas && (declOnly || !ps!.declarations!.some(d => originOf(this.c, d) === 'user'))))) {
        if (cb && og === 'bdv') return this.clr.get({ c: this.conv(o, ot, objNode), t: cb }, null, name, node);
        if (cb) {
          // (a generic engine base, `class Sprite extends THREE.Mesh<PlaneGeometry, SpriteMaterial>`: the engine member is
          // a Material; the TS type says it holds this program's SpriteMaterial — the same object, cast)
          const r = this.clr.get({ c: this.conv(o, ot, objNode), t: cb }, null, name, node);
          const want = this.ct(this.typeAt(node));
          if (want.k === 'user' && want.ut.kind === 'class' && unNull(r.t).k === 'clr' && this.clr.userDerives(want, unNull(r.t)))
            return { ...r, c: `((${ctText(want)})${paren(r.c)})`, t: want };
          return r;
        }
      }
    }
    if (ot.k === 'user' && ot.ut.kind === 'union') {
      // a member a union of TS classes inherits from their common engine class (types.members skips it): the engine
      // binding on the object cast to that class
      const ucb = this.c.types.unionClrBase(ot.ut);
      const ps = ucb ? this.symOf(node.name) : undefined;
      if (ucb && ps && (this.c.types.isLibSymbol(ps) || this.c.types.isAugmentedMember(ps))) return this.clr.get({ c: `((${ctText(ucb)})(object)${paren(this.conv(o, ot, objNode))})`, t: ucb }, null, name, node);
    }
    if (ot.k === 'user') {
      const oc = this.conv(o, ot, objNode);
      const m = this.c.memberOf(ot, objTm, name, node);
      if (m && m.t.k === 'fn' && ot.ut.kind === 'class') {
        // a method other code replaces: as a value it is the current implementation; assignments go to the slot
        const ps = this.symOf(node.name);
        let p: ts.Node = node.parent;
        while (ts.isParenthesizedExpression(p)) p = p.parent;
        const isCallee = ts.isCallExpression(p) && skipParens(p.expression) === skipParens(node);
        // (`e.dispose?.()` of an optional method: the callee value is tested first — the slot, or a subclass's method)
        if (ps && this.c.isOptionalStub(ps) && (!isCallee || !!(p as ts.CallExpression).questionDotToken)) {
          // an optional method assigned at run time: the slot (undefined until set)
          const r = paren(oc);
          return { c: `global::BdvEngine.Js.JsSlot.Read(${r}.__slot_${m.cs.replace(/^@/, '')}, ${r}.__pv_${m.cs.replace(/^@/, '')})`, t: nullable(m.t), lv: `${r}.__slot_${m.cs.replace(/^@/, '')}`, slotT: m.t };
        }
        if (ps && this.c.reassignedMethods().has(ps) && !isCallee) {
          const b = m.cs.replace(/^@/, '');
          const r = paren(oc);
          return { c: `global::BdvEngine.Js.JsSlot.Read(${r}.__slot_${b}, (${ctText(m.t)})${r}.__orig_${b})`, t: m.t, lv: `${r}.__slot_${b}`, slotT: m.t };
        }
      }
      if (m) {
        // (a field stored as a common engine base — softClrField: read as the declared engine class, softly)
        const soft = this.c.softClrField(this.symOf(node.name));
        if (soft) return { c: `${paren(oc)}.${m.cs}`, t: m.t, softAs: soft.as };
        return { c: `${paren(oc)}.${m.cs}`, t: m.t };
      }
      if (this.checker.getIndexInfoOfType(this.c.nonNullable(objT), ts.IndexKind.String)) {
        // a member reached through the interface's index signature ([k: string]: unknown)
        ot.ut.hasIndex = true;
        this.c.fallback('index-signature member of an interface', node, 0);
        return { c: `JsDyn.Get((object)${paren(oc)}, ${csStr(name)})`, t: OBJ, dynProp: true, slot: { obj: `(object)${paren(oc)}`, key: csStr(name) } };
      }
      if (ot.ut.kind === 'class' && this.checker.getPropertyOfType(this.c.nonNullable(objT), name)) {
        // a member the class lacks, declared by the rest of an intersection (`(e as Entity & { points?: number }).points`):
        // read on the instance at run time — a subclass's field, a patched method or an expando property
        this.c.fallback('member of a class intersection', node, 0);
        const ob = `(object)${paren(oc)}`;
        const rt = this.ct(this.typeAt(node));
        if (rt.k === 'double' || rt.k === 'string' || rt.k === 'bool') return { c: `JsDyn.Coerce<${ctText(rt)}>(JsDyn.Get(${ob}, ${csStr(name)}))`, t: rt, dynProp: true, slot: { obj: ob, key: csStr(name) } };
        return { c: `JsDyn.Get(${ob}, ${csStr(name)})`, t: OBJ, dynProp: true, slot: { obj: ob, key: csStr(name) } };
      }
    }
    if (ot.k === 'rec') {
      const rc = paren(this.conv(o, ot));
      // a read of a literal key: an inline cache remembers the slot where the key was found last time
      const read = !objOverride && !this.c.opts.noPool && plainRead(node) ? `${rc}.GetIC(${csStr(name)}, ref ${this.c.addIc()})` : `${rc}[${csStr(name)}]`;
      return { c: read, t: ot.t, slot: ot.t.k === 'obj' ? { obj: rc, key: csStr(name) } : undefined };
    }
    if (ot.k === 'obj' || o.t.k === 'obj') {
      this.c.fallback('property access on a dynamic value', node, 0);
      const oc = this.conv(o, OBJ);
      const read = !objOverride && !this.c.opts.noPool && plainRead(node) ? `JsDyn.GetIC(${oc}, ${csStr(name)}, ref ${this.c.addIc()})` : `JsDyn.Get(${oc}, ${csStr(name)})`;
      return { c: read, t: OBJ, slot: { obj: oc, key: csStr(name) } };
    }
    if (ot.k === 'tp') {
      // a type parameter without a C# constraint (`T extends { length: number }` satisfied by strings / arrays)
      this.c.fallback('member of an unconstrained type parameter', node, 0);
      const oc = this.conv(o, OBJ);
      const rt = this.ct(this.typeAt(node));
      if (rt.k === 'double' || rt.k === 'string' || rt.k === 'bool') return { c: `JsDyn.Coerce<${ctText(rt)}>(JsDyn.Get(${oc}, ${csStr(name)}))`, t: rt };
      return { c: `JsDyn.Get(${oc}, ${csStr(name)})`, t: OBJ, dynProp: true, slot: { obj: oc, key: csStr(name) } };
    }
    // graceful gap (docs/TSNET.md §12): a member of a built-in value the runtime lacks — read dynamically (an expando the
    // code stored, else undefined), written as an expando, called by name at run time (else TypeError when it runs)
    const oc = `(object)${paren(this.conv(o, OBJ, objNode))}`;
    const g = this.clr.gapGet(`unsupported property access '.${name}' on ${this.desc(ot)}`, node, oc, name, `${this.desc(ot)}.${name}`, 'builtin');
    if (g) return g;
    return { c: `${o.c}.${csId(name)}`, t: this.ct(this.typeAt(node)) };
  }

  memberName(t: ts.Type, name: string): string {
    const ct = this.ct(t);
    if (ct.k === 'user') { const m = this.c.memberOf(ct, t, name, null); if (m) return m.cs; }
    return csId(name);
  }

  // ── optional chains: a?.b.c(d)?.[e] ────────────────────────────────────────────────────────
  /** Collect the chain root and links of an optional chain, emit as nested `x is {} t ? … : default`. */
  /** Chain bases known to be defined (a declared, non-optional method called with `?.()`). */
  noChain = new Set<ts.Node>();
  /** Function expressions whose `this` is bound to a receiver (`obj.m = function () { this… }`): the C# expression + type. */
  boundThis = new Map<ts.Node, { ref: string; ct: CT }>();
  /** Const locals holding a class downcast (`const en = e as Enemy`): the subclass their members are read as. */
  softLocals = new Map<ts.Symbol, CT>();
  /** `o.m?.()` where m is a declared, non-optional method (it always exists): the chain base `o.m`, else null. */
  definedMethodBase(node: ts.Expression): ts.PropertyAccessExpression | null {
    const cb = this.chainBase(node);
    if (!cb || !ts.isCallExpression(node) || skipParens(node.expression) !== cb || !ts.isPropertyAccessExpression(cb)) return null;
    // (`a?.m?.()`: the receiver itself is optional — the chain must short-circuit on it, so the general path)
    if (cb.flags & ts.NodeFlags.OptionalChain) return null;
    const ps = this.symOf(cb.name);
    if (!ps || ps.flags & ts.SymbolFlags.Optional || !ps.declarations?.length || this.c.reassignedMethods().has(ps)) return null;
    return ps.declarations.every(d => ts.isMethodSignature(d) || (ts.isMethodDeclaration(d) && !!d.body)) ? cb : null;
  }
  /** `x.m?.(…)` / `a?.x.m?.(…)` of a built-in / library method (`map.values?.()`, `p?.catch?.(…)`): the method always exists on
   *  a non-null receiver — only the receiver's own `?.` short-circuits. The callee, or null. */
  libMethodOpt(node: ts.Expression): ts.PropertyAccessExpression | null {
    if (!ts.isCallExpression(node) || !node.questionDotToken) return null;
    const cb = skipParens(node.expression);
    if (!ts.isPropertyAccessExpression(cb)) return null;
    const ps = this.symOf(cb.name);
    if (!ps || ps.flags & ts.SymbolFlags.Optional || !ps.declarations?.length) return null;
    return ps.declarations.every(d => (ts.isMethodSignature(d) || ts.isMethodDeclaration(d)) && d.getSourceFile().isDeclarationFile) && this.c.types.isLibSymbol(ps) ? cb : null;
  }
  optChain(node: ts.Expression): E {
    const cb = this.definedMethodBase(node);
    if (cb) { this.noChain.add(cb); try { return this.ex(node); } finally { this.noChain.delete(cb); } }
    const lm = this.libMethodOpt(node);
    if (lm) {
      this.noChain.add(lm);
      try {
        if (!(lm.flags & ts.NodeFlags.OptionalChain) || !this.chainBase(lm)) return this.ex(node);
        const R = this.resultCt(node);
        const res = this.optChainRec(node, this.chainBase(lm)!);
        if (R.k === 'void') return { c: `(${res})`, t: OBJ };
        return { c: res, t: nullable(R) };
      } finally { this.noChain.delete(lm); }
    }
    const R = this.resultCt(node);
    const res = this.optChainRec(node);
    if (R.k === 'void') return { c: `(${res})`, t: OBJ };
    return { c: res, t: nullable(R) };
  }

  /** Returns code for the whole chain whose value type is nullable(R). */
  private optChainRec(node: ts.Expression, baseOverride?: ts.Expression): string {
    const baseNode = baseOverride ?? this.chainBase(node)!;
    const base = this.ex(baseNode);
    if (base.t.k === 'ext' && base.t.name === '__clrmethod') {
      // an engine method called optionally (`o.dispose?.()` on an Object3D, typed `Object3D & { dispose?(): void }`;
      // `el.requestFullscreen?.().catch(…)` further down a chain): it always exists — a plain call
      const call = this.withSubst(baseNode, base, () => this.ex(node));
      const R0 = this.resultCt(node);
      if (R0.k === 'void') return `Js.VoidCall(() => ${call.c})`;
      return this.castTo(this.conv(call, nullable(R0), node), nullable(R0));
    }
    const bt = this.typeAt(baseNode);
    const bct = this.ct(this.c.nonNullable(bt));
    const tv = this.tmp('o');
    const inner0: CT = base.t.k === 'nullable' ? base.t.t : base.t;
    // a dynamic base may hold JS null as JsNull.Value (`(x as any)?.k` with x: T | null): nullish too
    const pattern = base.t.k === 'nullable' ? `${base.c} is ${ctText(base.t.t)} ${tv}` : base.t.k === 'obj' ? `${base.c} is {} ${tv} && (object)${tv} is not JsNull` : `${base.c} is {} ${tv}`;
    const tvE: E = { c: tv, t: inner0 };
    const sub: E = bct.k === 'void' || bct.k === 'obj' ? tvE : { c: this.conv(tvE, bct, baseNode), t: bct };
    // the chain's value is nullable anyway: a missing element of a value-type array/record reads as undefined (null)
    const inner = this.withSubst(baseNode, sub, () => ts.isElementAccessExpression(node) ? this.elemAccess(node, true)
      : (ts.isPropertyAccessExpression(node) && this.recPropMaybe(node, null)) || this.ex(node));
    const R = this.resultCt(node);
    const Rn = R.k === 'void' ? R : nullable(R);
    if (R.k === 'void') return `${pattern} ? Js.VoidCall(() => ${inner.c}) : null`;
    const whole = this.conv(inner, Rn, node);
    return `(${pattern} ? ${this.castTo(whole, Rn)} : ${this.defaultNull(Rn)})`;
  }
  private stripOpt(n: ts.Expression): ts.Expression { return n; }
  defaultNull(t: CT): string { return t.k === 'nullable' ? `((${ctText(t)})null)` : isValueType(t) ? this.defaultOf(t) : t.k === 'tp' ? `default(${t.name})` : 'null'; }

  /** Substitution of an expression node by pre-emitted code (used by optional chains / destructuring). */
  subst = new Map<ts.Node, E>();
  withSubst<T>(node: ts.Node, e: E, f: () => T): T {
    this.subst.set(node, e);
    const saved = this.chainBreak;
    this.chainBreak = node;
    try { return f(); } finally { this.subst.delete(node); this.chainBreak = saved; }
  }
  chainBreak: ts.Node | null = null;

  // ── element access ─────────────────────────────────────────────────────────────────────────

  elemAccess(node: ts.ElementAccessExpression, nullableRead: boolean): E {
    if (this.needsChain(node)) return this.optChain(node);
    const objNode = node.expression;
    const objT = this.typeAt(objNode);
    const ot = this.ct(objT);
    const arg = node.argumentExpression;
    // literal key on an object type → property access
    if (ts.isStringLiteralLike(arg) && (ot.k === 'user')) {
      const m = this.c.memberOf(ot, objT, arg.text, node);
      if (m) return { c: `${paren(this.conv(this.exSub(objNode), ot))}.${m.cs}`, t: m.t };
    }
    // enum reverse mapping E[x]
    const osym = this.symOf(objNode);
    // an engine enum (bdv.d.ts): E[value] → the member's name (undefined for no member)
    if (osym && osym.flags & ts.SymbolFlags.Enum && this.c.types.isLibSymbol(osym) && !ts.isStringLiteralLike(arg)) {
      const et = this.c.types.bdvEnum(this.checker.getDeclaredTypeOfSymbol(osym));
      if (et && et.k === 'clr') return { c: `global::System.Enum.GetName(typeof(${ctText(et)}), (int)${paren(this.exAs(arg, DOUBLE))})`, t: STRING };
    }
    if (osym && osym.flags & ts.SymbolFlags.Enum && !this.c.types.isLibSymbol(osym)) {
      const k = this.ex(arg);
      if (ts.isStringLiteralLike(arg)) return this.c.enumMember(osym, arg.text, node);
      const kt = unNull(k.t);
      if (kt.k === 'double' || kt.k === 'int') return { c: `${this.c.enumRef(osym)}.__name(${this.conv(k, DOUBLE)})`, t: STRING };
      // a value stored as the enum's C# twin (an exported script field, script projects) or another engine number
      if (kt.k === 'clr' && kt.value && this.ct(this.typeAt(arg)).k === 'double') return { c: `${this.c.enumRef(osym)}.__name(${this.numOfE(k, arg)})`, t: STRING };
      // E[name] with a computed name (or a dynamic key): look it up on the enum object (both directions)
      const rt = this.ct(this.typeAt(node));
      const get = `JsDyn.Get((object)${this.c.enumRef(osym)}.__object, ${this.conv(k, OBJ)})`;
      if (rt.k === 'double' || rt.k === 'string' || rt.k === 'bool') return { c: `JsDyn.Coerce<${ctText(rt)}>(${get})`, t: rt };
      return { c: get, t: OBJ };
    }
    const o = this.exSub(objNode);
    if (unNull(o.t).k === 'clr') {
      const r = this.clr.elem(o, objNode, arg, nullableRead);
      if (r) return r;
    }
    if (o.clrDyn) {
      const k = this.ex(arg);
      return { c: `JsDyn.Get(${this.conv(o, OBJ)}, ${k.t.k === 'double' ? k.c : this.conv(k, OBJ)})`, t: OBJ, clrDyn: true };
    }
    switch (ot.k) {
      case 'arr': {
        // an element of a constant number table at an in-range int index: the table's constant data
        const tbl = !nullableRead && ot.t.k === 'double' && this.c.ints && !node.questionDotToken ? this.c.ints.constNumArray(objNode) : null;
        if (tbl && tbl.len <= 4096) {
          const ir = this.intRange(arg);
          if (ir && ir.lo >= 0 && ir.hi < tbl.len) {
            const i = this.intOf(arg);
            if (i !== null) return tbl.ints ? { c: `((double)((System.ReadOnlySpan<int>)new int[] { ${tbl.vals.join(', ')} })[${i}])`, t: DOUBLE }
              : { c: `((System.ReadOnlySpan<double>)new double[] { ${tbl.vals.map(csDouble).join(', ')} })[${i}]`, t: DOUBLE };
          }
        }
        const at = this.typeAt(arg);
        const ie = this.ct(at).k === 'string' ? null : this.ex(arg);
        const iv = ie ? (ie.t.k === 'int' ? ie.c : this.conv(ie, DOUBLE, arg, at)) : this.exAs(arg, STRING);
        // tuple element with a literal index: precise type
        const elT = this.ct(this.typeAt(node));
        if (nullableRead && isValueType(ot.t)) return { c: `${paren(this.conv(o, ot))}.getN(${iv})`, t: nullable(ot.t) };
        const code = `${paren(this.conv(o, ot))}[${iv}]`;
        // (assignable: `wire[2] = 'blue'` stores into the object-typed slot)
        if (!ctEq(elT, ot.t) && ot.t.k === 'obj' && ts.isNumericLiteral(arg)) return { c: this.conv({ c: code, t: ot.t }, elT, node), t: elT, lv: code, lvT: OBJ };
        return { c: code, t: ot.t };
      }
      case 'string': {
        const iv = this.exAs(arg, DOUBLE);
        return { c: `JsStr.at(${this.conv(o, STRING)}, ${iv})`, t: STRING };
      }
      case 'rec': {
        // `(obj as Record<K, V>)[k]` on a typed object, a T's value or a dynamic one: read the object itself (a converted copy
        // would not see its later writes — assignments write the object, see the assignment target)
        let oe: ts.Expression = objNode;
        while (ts.isParenthesizedExpression(oe)) oe = oe.expression;
        if ((ts.isAsExpression(oe) || ts.isTypeAssertionExpression(oe)) && ['user', 'tp', 'obj'].includes(unNull(this.ct(this.typeAt(oe.expression))).k)) {
          const k = this.ex(arg);
          const get: E = { c: `JsDyn.Get(${this.exAs(oe.expression, OBJ)}, ${k.t.k === 'double' ? k.c : this.conv(k, OBJ)})`, t: OBJ };
          return ot.t.k === 'obj' ? get : { c: this.conv(get, ot.t, node), t: ot.t };
        }
        const kt = this.ct(this.typeAt(arg));
        const kv = kt.k === 'double' ? this.exAs(arg, DOUBLE) : this.strKey(arg);
        if (nullableRead && isValueType(ot.t)) return { c: `${paren(this.conv(o, ot))}.getN(${kv})`, t: nullable(ot.t) };
        const rc = paren(this.conv(o, ot));
        return { c: `${rc}[${kv}]`, t: ot.t, slot: ot.t.k === 'obj' && kt.k !== 'double' ? { obj: rc, key: kv } : undefined };
      }
      case 'ext':
        if (ot.name.startsWith('BdvEngine.Three.')) {
          const ie = this.ex(arg);
          // `ta[i] ?? x`, `ta[i] === undefined`: out of range / non-integral reads are undefined, not NaN
          if (nullableRead) return { c: `JsTyped.getN(${paren(o.c)}, ${this.conv(ie, DOUBLE, arg, this.typeAt(arg))})`, t: nullable(DOUBLE) };
          if (ie.t.k === 'int') return { c: `${paren(o.c)}[unchecked((uint)${paren(ie.c)})]`, t: DOUBLE };   // JS semantics: negative → out of range
          return { c: `${paren(o.c)}[${this.conv(ie, DOUBLE, arg, this.typeAt(arg))}]`, t: DOUBLE };
        }
        if (ot.name === 'IJsNumArray') return { c: `${paren(o.c)}[${this.exAs(arg, DOUBLE)}]`, t: DOUBLE };
        break;
      case 'user': {
        const kt = this.ct(this.typeAt(arg));
        this.c.fallback('computed property access on an object type', node, 0);
        const kv = kt.k === 'double' ? this.exAs(arg, DOUBLE) : this.strKey(arg);
        return { c: `JsDyn.Get((object)(${o.c}), ${kv})`, t: OBJ };
      }
    }
    this.c.fallback('element access on a dynamic value', node, 0);
    const k = this.ex(arg);
    return { c: `JsDyn.Get(${this.conv(o, OBJ)}, ${k.t.k === 'double' ? k.c : this.conv(k, OBJ)})`, t: OBJ };
  }

  /** ex() honouring optional-chain substitutions. */
  exSub(node: ts.Expression): E {
    const s = this.subst.get(node);
    if (s) return s;
    return this.ex(node);
  }

  // ── calls ──────────────────────────────────────────────────────────────────────────────────

  call(node: ts.CallExpression): E {
    if (this.needsChain(node)) return this.optChain(node);
    const callee = node.expression;
    if (callee.kind === SK.SuperKeyword) { this.c.error('super(...) must be the first statement of a constructor', node); return { c: '', t: VOID }; }
    if (callee.kind === SK.ImportKeyword) {
      // import('./x'): evaluate the module on demand (compiled into the program) → its namespace object
      const a0 = node.arguments[0];
      const target = a0 && ts.isStringLiteralLike(a0) ? this.c.resolveModule(a0.text, this.sf.fileName) : null;
      if (!target) { this.c.error('dynamic import() needs a string literal naming a project module', node); return { c: 'null', t: OBJ }; }
      return { c: `global::${this.c.nsOfScriptsProgram()}.__Program.Import(${csStr(path.relative(this.c.rootDir, target.fileName))})`, t: { k: 'promise', t: OBJ } };
    }
    // import.meta.glob('./views/*.ts' [, { eager: true }]): a record of module path → loader (or module)
    if (ts.isPropertyAccessExpression(callee) && ts.isMetaProperty(callee.expression) && callee.name.text === 'glob') return this.importGlob(node);
    const sig = this.checker.getResolvedSignature(node);
    const retT = this.typeAt(node);
    const retCt = this.ct(retT);
    // `sqrt(x)` after `const { sqrt } = Math`: Math.sqrt(x)
    if (ts.isIdentifier(callee)) {
      const al = this.c.valueAlias(this.symOf(callee));
      if (al?.kind === 'math') {
        const r = this.b.staticCall('Math', al.name, node, retCt);
        if (r) return r;
      }
    }
    // builtins
    const bi = this.b.call(node, sig ?? null, retCt);
    if (bi) return bi;
    // x[Symbol.iterator]() — a fresh iterator over an iterable (an iterator returns itself)
    if (ts.isElementAccessExpression(callee) && callee.argumentExpression.getText() === 'Symbol.iterator' && node.arguments.length === 0) {
      const o = this.ex(callee.expression);
      const ot = unNull(o.t);
      if (ot.k === 'iter') return o;
      const el = retCt.k === 'iter' ? retCt.t : OBJ;
      return { c: `JsIterator.From(${this.iterOf(o, callee.expression, el)})`, t: { k: 'iter', t: el } };
    }
    if (ts.isPropertyAccessExpression(callee) || ts.isElementAccessExpression(callee)) {
      // `f().m?.()` / `(await import('./x')).f?.()`: the optional chain already read the member (its base is the callee);
      // an impure receiver must not run again — call the value read (compiled functions never read a dynamic `this`)
      const sc = this.subst.get(callee);
      // (also when the callee's own receiver is optional — `a?.m?.()`: the member value the chain read is the function)
      if (sc && (!this.pureExpr(callee.expression) || (callee.flags & ts.NodeFlags.OptionalChain && sc.t.k === 'fn'))) {
        if (sc.t.k === 'fn') return this.delegateCall(sc, sc.t, node, sig);
        if (sc.t.k === 'obj') {
          this.c.fallback('call of a dynamic value', node, 0);
          return { c: `JsDyn.Call(${sc.c}${node.arguments.map(a => ', ' + this.exAs(a, OBJ)).join('')})`, t: OBJ };
        }
        this.c.error('optional call of this member on a computed receiver is not supported', node);
      }
      // method call on a value
      const fe = ts.isPropertyAccessExpression(callee) ? this.propAccessCoreSub(callee) : this.elemAccess(callee, false);
      return this.invoke(fe, node, sig, retCt);
    }
    const fe = this.exSub(callee);
    return this.invoke(fe, node, sig, retCt);
  }

  propAccessCoreSub(callee: ts.PropertyAccessExpression): E {
    const s = this.subst.get(callee.expression);
    if (s) return this.propAccessCore(callee, s);
    if (callee.questionDotToken && !s) return this.optChain(callee);
    return this.propAccessCore(callee, null);
  }

  /** Invoke an emitted callee with the call's arguments converted to the signature's parameter types. */
  invoke(fe: E, node: ts.CallExpression, sig: ts.Signature | undefined, retCt: CT): E {
    if (fe.clrMethod) return this.clr.callMethod(fe, node);
    const decl = sig?.declaration;
    // a declared function / method called directly needs no delegate type (one with > 16 parameters has none: its
    // value type is dynamic, but the call is a plain C# call)
    // (not a member read dynamically: that value is called as a value)
    const direct = !!decl && (ts.isFunctionDeclaration(decl) || ts.isMethodDeclaration(decl)) && !!(decl as ts.FunctionLikeDeclaration).body && this.calleeIsDecl(node.expression, decl)
      && !fe.slot && !fe.dynSlot;
    // a value of a type parameter constrained to a function type (`once<T extends (...a: any[]) => any>(fn: T)`, `fn(...a)`):
    // T is a C# generic (any delegate) — called dynamically, the result converted to what the call returns
    if (fe.t.k === 'tp' && !direct && this.checker.getSignaturesOfType(this.checker.getApparentType(this.c.nonNullable(this.typeAt(node.expression))), ts.SignatureKind.Call).length) {
      const dc = this.invoke({ c: `((object)${paren(fe.c)})`, t: OBJ }, node, sig, retCt);
      return retCt.k === 'void' || retCt.k === 'obj' ? dc : { c: this.conv(dc, retCt, node), t: retCt };
    }
    if (fe.t.k === 'obj' && !direct) {
      this.c.fallback('call of a dynamic value', node, 0);
      let args = this.dynArgs(node.arguments);
      // a graceful engine gap (docs/TSNET.md §12): the method found at run time by name, else JS's TypeError when the call runs
      if (fe.gap) {
        // (`o.m?.()`: no call when o has no m)
        if (fe.gap.recv && fe.gap.name) return { c: `global::BdvEngine.Js.JsGaps.${node.questionDotToken ? 'CallMethodOpt' : 'CallMethod'}(${fe.gap.site}, ${fe.gap.recv}, ${csStr(fe.gap.name)}${args.map(a => ', ' + a).join('')})`, t: OBJ };
        return { c: `global::BdvEngine.Js.JsGaps.CallValue(${fe.gap.site}, ${fe.c}${args.map(a => ', ' + a).join('')})`, t: OBJ };
      }
      if (ts.isPropertyAccessExpression(node.expression) && !this.isFnProp(node.expression)) {
        const recv = this.ex(node.expression.expression);
        if (fe.v8) return { c: node.questionDotToken ? `JsDyn.CallMethodOpt(${this.conv(recv, OBJ)}, ${csStr(node.expression.name.text)}${args.map(a => ', ' + a).join('')})`
          : `JsDyn.CallMethodAs(${csStr(fe.v8)}, ${this.conv(recv, OBJ)}, ${csStr(node.expression.name.text)}${args.map(a => ', ' + a).join('')})`, t: OBJ };
        return { c: `JsDyn.CallMethod(${this.conv(recv, OBJ)}, ${csStr(node.expression.name.text)}${args.map(a => ', ' + a).join('')})`, t: OBJ };
      }
      return { c: `JsDyn.Call(${fe.c}${args.map(a => ', ' + a).join('')})`, t: OBJ };
    }
    let args: string;
    let ret: CT = retCt;
    if (decl && (ts.isFunctionDeclaration(decl) || ts.isMethodDeclaration(decl) || ts.isMethodSignature(decl) || this.isMethodLikeArrow(decl)) && !this.isDelegateCall(fe, decl) && this.calleeIsDecl(node.expression, decl)) {
      const subst = this.typeArgMap(decl, sig!);
      // a generic method of a generic class: the receiver's type arguments name the class's type parameters
      const callee = skipParens(node.expression);
      if (ts.isPropertyAccessExpression(callee) && decl.parent && ts.isClassLike(decl.parent) && decl.parent.typeParameters?.length) {
        const rt = unNull(this.ct(this.typeAt(callee.expression)));
        if (rt.k === 'user' && rt.args.length) rt.ut.typeParams.forEach((n, i) => { if (!subst.has(n) && rt.args[i]) subst.set(n, rt.args[i]); });
      }
      args = this.args(node.arguments, sig!, decl, subst);
      // an override emitted with its base method's C# parameters (decls.method): the arguments convert to those
      const ovp = ts.isMethodDeclaration(decl) && !node.arguments.some(a => ts.isSpreadElement(a)) && !decl.parameters.some(p => p.dotDotDotToken) ? this.c.csOverrideParams(decl) : null;
      if (ovp) args = ovp.map((pt, i) => i < node.arguments.length ? this.exAs(node.arguments[i], pt) : this.defaultNull(pt)).join(', ');
      const ctr = this.c.declReturnCt(decl, sig!, node, subst);
      if (ctr) ret = ctr;
      else {
        // an override emitted with its base method's C# signature (decls.method): the call returns the base's type
        const bret = this.overrideBaseReturn(decl);
        if (bret) ret = bret;
      }
      const targs = this.typeArgs(decl, sig!, node);
      // a `function f(this: T, …)` called plainly: `this` is undefined
      if (ts.isFunctionDeclaration(decl) && thisParam(decl)) args = 'default' + (args ? ', ' + args : '');
      // a static method whose `this` is the class it is called on: that class
      if (ts.isMethodDeclaration(decl) && this.c.polyStatic(decl)) {
        const callee = skipParens(node.expression);
        const recv = ts.isPropertyAccessExpression(callee) ? skipParens(callee.expression) : null;
        let rs = recv && ts.isIdentifier(recv) ? this.symOf(recv) : undefined;
        if (rs && rs.flags & ts.SymbolFlags.Alias) { try { rs = this.checker.getAliasedSymbol(rs); } catch { } }
        const rut = rs && rs.flags & ts.SymbolFlags.Class ? this.c.types.utForDeclared(rs) : null;
        const cls = rut ? `typeof(${utTok(rut, 'C')})` : recv && recv.kind === SK.ThisKeyword && this.frame.thisRef === '__this' ? '__this'
          : `typeof(${utTok(this.c.types.utForDeclared(this.checker.getSymbolAtLocation((decl.parent as ts.ClassDeclaration).name!)!)!, 'C')})`;
        args = cls + (args ? ', ' + args : '');
      }
      return { c: `${calleeText(fe.c, false)}${targs}(${args})`, t: ret };
    }
    // delegate call
    if (fe.t.k === 'fn') return this.delegateCall(fe, fe.t, node, sig);
    if (fe.t.k === 'ext' && fe.t.name === '__class') { this.c.error('calling a class without new', node); return { c: 'null', t: OBJ }; }
    // graceful gap (docs/TSNET.md §12): called as a JS value at run time (TypeError when it is not a function)
    const site = this.c.gap(`cannot call a value of type ${this.desc(fe.t)}`, node, { kind: 'call', member: this.desc(fe.t), text: v8Text(node.expression) });
    if (site) return { c: `global::BdvEngine.Js.JsGaps.Call(${site}, ${this.conv(fe, OBJ, node.expression)}${this.dynArgs(node.arguments).map(a => ', ' + a).join('')})`, t: OBJ };
    return { c: `${fe.c}()`, t: retCt };
  }

  /** Call arguments as dynamic values (`object`); spreads (`obj.set(...xyz)`) make one argument array built from the parts
   *  (the params array of JsDyn.CallMethod / Call, JsGaps.CallMethod / Construct). */
  dynArgs(argNodes: readonly ts.Expression[]): string[] {
    const args = argNodes.map(a => ts.isSpreadElement(a) ? '' : this.exAs(a, OBJ));
    if (argNodes.some(a => ts.isSpreadElement(a)))
      return [`JsArgs.Build(${argNodes.map((a, i) => ts.isSpreadElement(a)
        ? `global::BdvEngine.Js.JsClr.ToArray<object>(${this.iterOf(this.ex(a.expression), a.expression, OBJ)})`
        : `new object[] { ${args[i]} }`).join(', ')})`];
    return args;
  }

  /** The C# return type of a class method that overrides a base method with another return type (it is emitted with
   * the base's signature), else null. */
  overrideBaseReturn(decl: ts.SignatureDeclaration): CT | null {
    if (!ts.isMethodDeclaration(decl) || !decl.parent || !ts.isClassLike(decl.parent) || !decl.parent.name || decl.modifiers?.some(m => m.kind === SK.StaticKeyword || m.kind === SK.AsyncKeyword) || decl.asteriskToken) return null;
    const cs = this.checker.getSymbolAtLocation(decl.parent.name);
    const cut = cs ? this.c.types.utForDeclared(cs) : null;
    if (!cut || cut.typeParams.length) return null;
    const bm = this.c.baseMethod(cut, this.c.memberKeyName(decl.name));
    if (!bm || bm.ut.typeParams.length) return null;
    const bsig = this.checker.getSignatureFromDeclaration(bm.decl), osig = this.checker.getSignatureFromDeclaration(decl);
    if (!bsig || !osig) return null;
    const bret = this.ct(this.checker.getReturnTypeOfSignature(bsig)), oret = this.ct(this.checker.getReturnTypeOfSignature(osig));
    return ctEq(bret, oret) || bret.k === 'void' ? null : bret;
  }

  /** An expression whose type is a (non-JSON) module namespace object, `typeof import('./m')`. */
  isModuleNamespaceValue(e: ts.Expression): boolean {
    const ty = this.checker.getTypeAtLocation(e);
    const d = ty.symbol?.declarations?.[0];
    return !!d && ts.isSourceFile(d) && !d.fileName.endsWith('.json') && !!(ty.symbol.flags & ts.SymbolFlags.ValueModule);
  }

  delegateCall(fe: E, ft: Extract<CT, { k: 'fn' }>, node: ts.CallExpression, sig: ts.Signature | undefined): E {
    const parts: string[] = [];
    const sp = node.arguments;
    if (sp.some(a => ts.isSpreadElement(a))) {
      // spreads into a function value (`at(...xyL(px, py), 4)`, `rock(...p)`): the arguments as one JS array, each
      // parameter reads its position (missing → undefined: defaults apply), a rest parameter takes the tail
      let pk = 'new JsArray<object>()';
      for (const x of sp) pk += ts.isSpreadElement(x) ? `.__addAll(${this.iterOf(this.ex(x.expression), x.expression, OBJ)})` : `.__add(${this.exAs(x, OBJ)})`;
      const tv = this.tmp('sp');
      for (let i = 0; i < ft.params.length; i++) {
        const p = ft.params[i];
        const arr = i === 0 ? `JsArgs.Bind(${pk}, out var ${tv})` : tv;
        const isRest = sig && sig.parameters[i] && this.isRestParam(sig.parameters[i]);
        if (isRest && p.k === 'arr') { parts.push(this.conv({ c: `${arr}.slice(${i}d)`, t: { k: 'arr', t: OBJ } }, p, node, undefined, true)); break; }
        parts.push(this.conv({ c: `${arr}[${i}d]`, t: OBJ }, p, node));
      }
      return { c: `${calleeText(fe.c)}(${parts.join(', ')})`, t: ft.ret.k === 'void' ? VOID : ft.ret };
    }
    for (let i = 0; i < ft.params.length; i++) {
      const p = ft.params[i];
      const isRest = sig && sig.parameters[i] && this.isRestParam(sig.parameters[i]);
      if (isRest && p.k === 'arr') { parts.push(this.restPack(sp.slice(i), p)); break; }
      if (i < sp.length) parts.push(this.exAs(sp[i], p));
      else parts.push(this.defaultNull(p));
    }
    return { c: `${calleeText(fe.c)}(${parts.join(', ')})`, t: ft.ret.k === 'void' ? VOID : ft.ret };
  }

  /** No side effects when evaluated again: a variable, `this`, or a property path of them. */
  pureExpr(e: ts.Expression): boolean {
    const x = skipParens(e);
    if (ts.isIdentifier(x) || x.kind === SK.ThisKeyword) return true;
    if (ts.isNonNullExpression(x) || ts.isAsExpression(x) || ts.isSatisfiesExpression(x)) return this.pureExpr(x.expression);
    if (ts.isPropertyAccessExpression(x)) return !x.questionDotToken && this.pureExpr(x.expression);
    return false;
  }

  /** Does the callee expression name the declaration itself (not a variable holding it)? */
  calleeIsDecl(callee: ts.Expression, decl: ts.Declaration): boolean {
    let c = callee;
    while (ts.isParenthesizedExpression(c) || ts.isNonNullExpression(c)) c = c.expression;
    const nameNode = ts.isPropertyAccessExpression(c) ? c.name : ts.isIdentifier(c) ? c : null;
    if (!nameNode) return false;
    const sym = this.symOf(nameNode);
    if (!sym) return false;
    const ds = sym.declarations ?? [];
    if (ds.includes(decl as any)) return true;
    for (const d of ds) {
      if ((ts.isVariableDeclaration(d) || ts.isPropertyAssignment(d)) && d.initializer && (skipParens(d.initializer) as ts.Node) === decl) return true;
    }
    return false;
  }

  /** C# generic arguments of a call by type-parameter name (for declared → C# parameter / return types). */
  typeArgMap(decl: ts.SignatureDeclaration, sig: ts.Signature): Map<string, CT> {
    const m = new Map<string, CT>();
    const tps = decl.typeParameters;
    if (!tps?.length) return m;
    const targs = this.checker.getTypeArgumentsForResolvedSignature?.(sig) ?? [];
    // a `void` type argument is `object` in C# (typeArgs): `safe<T>(fn: () => T)` with T = void takes a Func<object>
    for (const i of this.c.csTypeParamIndices(decl)) if (targs[i]) { const a = this.csTypeArg(tps[i], targs[i]); m.set(csId(tps[i].name.text), a.k === 'void' ? OBJ : a); }
    return m;
  }
  /** The C# type argument for a TS one: the TS type's CT, except a union of classes passed where the type parameter is
   *  constrained to a base class they all derive from (`addMinion(c ? new Exploder() : new Kamikaze())`, `T extends
   *  Entity`): the union interface cannot satisfy `where T : Entity`, the base class does (the values are the objects). */
  csTypeArg(tp: ts.TypeParameterDeclaration, targ: ts.Type): CT {
    const a = this.ct(targ);
    // (`any` inferred where the type parameter has a C# constraint — `defineFoe({ make: () => new RedFly() as any })`
    // with `T extends Foe` — is the constraint)
    if (a.k === 'obj' && targ.flags & ts.TypeFlags.Any) {
      const con = this.c.types.constraintOf(this.checker.getTypeAtLocation(tp) as ts.TypeParameter);
      if (con) return con;
    }
    if (a.k !== 'user' || a.ut.kind !== 'union' || !a.ut.unionOf?.length) return a;
    const con = this.c.types.constraintOf(this.checker.getTypeAtLocation(tp) as ts.TypeParameter);
    if (!con || con.k !== 'user' || con.ut.kind !== 'class') return a;
    return a.ut.unionOf.every(u => this.c.types.isSubclass(u, con.ut)) ? con : a;
  }

  /** An arrow emitted as a C# method (module-level `const f = () => …`) or generic local function. */
  isMethodLikeArrow(decl: ts.Declaration): boolean {
    if (!(ts.isArrowFunction(decl) || ts.isFunctionExpression(decl))) return false;
    let p: ts.Node = decl.parent;
    while (ts.isParenthesizedExpression(p)) p = p.parent;
    if (ts.isPropertyAssignment(p) && ts.isObjectLiteralExpression(p.parent)) {
      let v: ts.Node = p.parent.parent;
      while (ts.isParenthesizedExpression(v) || ts.isAsExpression(v) || ts.isSatisfiesExpression(v)) v = v.parent;
      return ts.isVariableDeclaration(v) && !!this.c.nsObject(this.declSym(v));
    }
    if (!ts.isVariableDeclaration(p)) return false;
    if (this.c.isModuleLevel(p) && this.c.isStaticArrow(p)) return true;
    return this.isLocalFnArrow(p);
  }

  isFnProp(pa: ts.PropertyAccessExpression): boolean {
    const s = this.symOf(pa.name);
    const d = s?.valueDeclaration;
    return !!d && (ts.isPropertyDeclaration(d) || ts.isPropertySignature(d) || ts.isParameter(d));
  }
  isDelegateCall(fe: E, decl: ts.Declaration): boolean {
    // interface method signatures implemented as delegate properties (optional methods)
    if (ts.isMethodSignature(decl) && decl.questionToken) return true;
    return false;
  }
  isRestParam(p: ts.Symbol): boolean {
    const d = p.valueDeclaration;
    return !!d && ts.isParameter(d) && !!d.dotDotDotToken;
  }

  /** Explicit C# type arguments for a call of a generic user function/method. */
  typeArgs(decl: ts.SignatureDeclaration, sig: ts.Signature, node: ts.Node): string {
    const tps = decl.typeParameters;
    if (!tps || tps.length === 0) return '';
    const keep = this.c.csTypeParamIndices(decl);
    if (keep.length === 0) return '';
    const targs = this.checker.getTypeArgumentsForResolvedSignature?.(sig) ?? [];
    for (const i of keep) {
      const con = this.c.types.constraintOf(this.checker.getTypeAtLocation(tps[i]) as ts.TypeParameter);
      const a = targs[i] ? this.csTypeArg(tps[i], targs[i]) : null;
      if (con && con.k === 'user' && a && a.k === 'user' && a.ut !== con.ut) this.c.types.addEdge(a.ut, con.ut);
      if (a) this.c.noteTpArg(tps[i], a, targs[i]);
    }
    const parts = keep.map(i => { const a = targs[i] ? this.csTypeArg(tps[i], targs[i]) : OBJ; return ctText(a.k === 'void' ? OBJ : a); });
    return '<' + parts.join(', ') + '>';
  }

  /** Arguments for a user function/method declaration. */
  args(argNodes: readonly ts.Expression[], sig: ts.Signature, decl: ts.SignatureDeclaration, subst?: Map<string, CT>): string {
    return this.argList(argNodes, sig, decl, subst).join(', ');
  }

  /** A shape value passed where a union of primitives and object types is expected (`p.poly(pts, skin)` with
   * `paint: Col | Shade`, skin = `{ ramp }`): the parameter is dynamic, so record the structural edge to the object
   * constituent it satisfies — the shape's class then implements that interface and narrowing (`isShade(p)` → `p.ramp`)
   * finds it directly instead of materialising a copy per access. */
  noteUnionFlow(arg: ts.Expression, dstT: ts.Type) {
    const d = this.c.nonNullable(dstT);
    if (!d.isUnion() || !d.types.some(m => m.flags & (ts.TypeFlags.NumberLike | ts.TypeFlags.StringLike | ts.TypeFlags.BooleanLike))) return;
    const srcT = this.typeAt(arg);
    const st = unNull(this.ct(srcT));
    if (st.k !== 'user' || st.ut.typeParams.length || st.ut.kind === 'union') return;
    for (const m of d.types) {
      if (!(m.flags & ts.TypeFlags.Object)) continue;
      const mt = this.ct(m);
      if (mt.k !== 'user' || mt.ut.kind !== 'iface' || mt.ut === st.ut || mt.ut.typeParams.length) continue;
      if (!(this.checker as any).isTypeAssignableTo(srcT, m)) continue;
      const tm = this.c.types;
      if (tm.implementsUt(st.ut, mt.ut) || tm.implementsUt(mt.ut, st.ut)) continue;
      tm.addEdge(st.ut, mt.ut, mt.args);
    }
  }

  argList(argNodes: readonly ts.Expression[], sig: ts.Signature, decl: ts.SignatureDeclaration, subst?: Map<string, CT>): string[] {
    const params = decl.parameters;
    argNodes.forEach((a, i) => { const ps = sig.parameters[i]; if (ps && !ts.isSpreadElement(a)) this.noteUnionFlow(a, this.checker.getTypeOfSymbol(ps)); });
    // parameters typed by the engine object every caller passes (see Compiler.enginePlainParams)
    const plain = ts.isFunctionDeclaration(decl) && decl.name ? (() => { const fs = this.checker.getSymbolAtLocation(decl.name!); return fs ? this.c.enginePlainParams().get(fs) : undefined; })() : undefined;
    const declTypeOf = (i: number): CT | null => {
      if (plain?.[i]) return plain[i]!;
      if (!subst || !decl.typeParameters?.length) return null;
      const p = params[i];
      const ps = p && this.checker.getSymbolAtLocation(p.name);
      if (!ps || !ts.isIdentifier(p.name)) return null;
      // the C# parameter type (optional → nullable) before substitution: `x?: T` is a `T x` parameter, T = double
      return ctSubst(this.c.paramCsCt(p, this.ct(this.checker.getTypeOfSymbol(ps))), subst);
    };
    // flatten tuple spreads into positional items (bound once with JsArgs.Bind)
    type Item = { node: ts.Expression } | { spread: E; tv: string; k: number; at: ts.Expression; elT: CT; restFrom?: boolean };
    const items: Item[] = [];
    const restIdx = params.findIndex(p => !!p.dotDotDotToken);
    for (let ai = 0; ai < argNodes.length; ai++) {
      const a = argNodes[ai];
      if (ts.isSpreadElement(a) && (restIdx < 0 || items.length < restIdx)) {
        const st = this.typeAt(a.expression);
        let n = this.checker.isTupleType(st) ? this.checker.getTypeArguments(st as ts.TypeReference).length : -1;
        // a variadic tuple ([number, ...number[]]): its fixed part binds positionally, the rest feeds the rest parameter
        const flags: readonly ts.ElementFlags[] = n >= 0 ? ((st as ts.TypeReference).target as ts.TupleType).elementFlags ?? [] : [];
        const restAt = flags.findIndex(f => f & (ts.ElementFlags.Rest | ts.ElementFlags.Variadic));
        if (restAt >= 0) n = restAt;
        // (a fixed-length tuple reaching past the fixed parameters into the rest parameter — `pre(...[1, 2, 3, 4])` with
        // `pre(a, ...rest)` — is packed like a spread of unknown length)
        if (n >= 0 && restAt < 0 && restIdx >= 0 && items.length + n > restIdx) n = -1;
        if (n < 0) {
          // a spread of unknown length reaching non-rest parameters (`h(sel, ...kids, last)` with `h(sel, props?, ...kids)`):
          // every argument from here on is packed into one array; the parameters read their positions from it (missing →
          // undefined, so defaults apply), the rest parameter takes the tail
          let pk = 'new JsArray<object>()';
          for (const x of argNodes.slice(ai)) pk += ts.isSpreadElement(x) ? `.__addAll(${this.iterOf(this.ex(x.expression), x.expression, OBJ)})` : `.__add(${this.exAs(x, OBJ)})`;
          const pse: E = { c: pk, t: { k: 'arr', t: OBJ } };
          const ptv = this.tmp('sp');
          const base = items.length, end = restIdx >= 0 ? restIdx : params.length;
          for (let k = 0; base + k < end; k++) items.push({ spread: pse, tv: ptv, k, at: a, elT: OBJ, maybe: true } as any);
          if (restIdx >= 0) items.push({ spread: pse, tv: ptv, k: restIdx - base, at: a, elT: OBJ, restFrom: true });
          break;
        }
        let se = this.ex(a.expression);
        if (se.t.k !== 'arr') {
          // a union value narrowed to the tuple (stored as object): as a JS array of the tuple's element type
          const ets = this.checker.getTypeArguments(st as ts.TypeReference).map(t => this.ct(t));
          const et = ets.length && ets.every(t => ctEq(t, ets[0])) ? ets[0] : OBJ;
          se = { c: this.conv(se, { k: 'arr', t: et }, a.expression), t: { k: 'arr', t: et } };
        }
        const tv = this.tmp('sp');
        const elT = se.t.k === 'arr' ? se.t.t : OBJ;
        for (let k = 0; k < n; k++) items.push({ spread: se, tv, k, at: a, elT });
        if (restAt >= 0 && restIdx >= 0) {
          // elements between the fixed part and the rest parameter may be missing (→ parameter defaults)
          const base = items.length - n;
          for (let k = n; base + k < restIdx; k++) items.push({ spread: se, tv, k, at: a, elT, maybe: true } as any);
          items.push({ spread: se, tv, k: restIdx - base, at: a, elT, restFrom: true });
        }
        continue;
      }
      items.push({ node: a });
    }
    const pieces: (string | null)[] = [];
    let lastProvided = -1;
    for (let i = 0; i < params.length; i++) {
      const p = params[i];
      const psym = sig.parameters[i];
      if (p.dotDotDotToken) {
        const pt = declTypeOf(i) ?? (psym ? this.ct(this.checker.getTypeOfSymbol(psym)) : { k: 'arr', t: OBJ } as CT);
        const rf = items[i] && 'restFrom' in items[i] && (items[i] as any).restFrom ? items[i] as { spread: E; tv: string; k: number; at: ts.Expression; elT: CT } : null;
        if (rf) {
          // the tail of a variadic tuple spread: slice it off the bound array
          const src = rf.k === 0 ? `JsArgs.Bind(${rf.spread.c}, out var ${rf.tv})` : rf.tv;
          const at: CT = pt.k === 'arr' ? pt : { k: 'arr', t: OBJ };
          pieces.push(this.conv({ c: `${src}.slice(${rf.k}d)`, t: { k: 'arr', t: rf.elT } }, at, rf.at, undefined, true));
          lastProvided = i;
          break;
        }
        const restNodes = items.slice(i).map(it => 'node' in it ? it.node : null).filter(Boolean) as ts.Expression[];
        pieces.push(this.restPack(restNodes, pt.k === 'arr' ? pt : { k: 'arr', t: OBJ }));
        lastProvided = i;
        break;
      }
      if (i >= items.length) { pieces.push(null); continue; }
      const dt = declTypeOf(i);
      let pt = dt ?? (psym ? this.ct(this.checker.getTypeOfSymbol(psym)) : OBJ);
      if (!dt) pt = this.c.paramCsCt(p, pt);
      const it = items[i];
      if ('spread' in it) {
        if ((it as any).maybe) {
          const arr = it.k === 0 ? `JsArgs.Bind(${it.spread.c}, out var ${it.tv})` : it.tv;
          const read: E = isValueType(it.elT) ? { c: `${arr}.getN(${it.k}d)`, t: nullable(it.elT) } : { c: `${arr}[${it.k}d]`, t: it.elT };
          pieces.push(this.conv(read, pt, it.at));
          lastProvided = i;
          continue;
        }
        const src = it.k === 0 ? `JsArgs.Bind(${it.spread.c}, out var ${it.tv})[0d]` : `${it.tv}[${it.k}d]`;
        pieces.push(this.conv({ c: src, t: it.elT }, pt, it.at));
      } else {
        const a = it.node;
        const isUndef = ts.isIdentifier(a) && a.text === 'undefined' && this.isUndefinedSym(a);
        pieces.push(isUndef ? this.defaultNull(pt) : this.exAs(a, pt, psym ? this.checker.getTypeOfSymbol(psym) : undefined));
      }
      lastProvided = i;
    }
    // a required parameter whose instantiated type is void (`emit(v: T)` with T = void) may be omitted in TS
    for (let i = lastProvided + 1; i < params.length; i++) {
      const p = params[i];
      if (p.dotDotDotToken || p.questionToken || p.initializer) continue;
      const psym = sig.parameters[i];
      if (psym && (this.checker.getTypeOfSymbol(psym).flags & ts.TypeFlags.Void)) lastProvided = i;
    }
    const out: string[] = [];
    for (let i = 0; i <= lastProvided; i++) {
      const p = params[i];
      if (pieces[i] === null) {
        let pt = sig.parameters[i] ? this.ct(this.checker.getTypeOfSymbol(sig.parameters[i])) : OBJ;
        pt = this.c.paramCsCt(p, pt);
        out.push(this.defaultNull(pt));
      } else out.push(pieces[i]!);
    }
    return out;
  }

  restPack(nodes: readonly ts.Expression[], at: { k: 'arr'; t: CT } | CT): string {
    const el = (at as any).t as CT;
    if (nodes.length === 1 && ts.isSpreadElement(nodes[0])) {
      const s = this.ex(nodes[0].expression);
      return `new JsArray<${ctText(el)}>(${this.iterOf(s, nodes[0].expression, el)})`;
    }
    if (nodes.some(n => ts.isSpreadElement(n))) {
      let s = `new JsArray<${ctText(el)}>()`;
      for (const n of nodes) {
        if (ts.isSpreadElement(n)) s += `.__addAll(${this.iterOf(this.ex(n.expression), n.expression, el)})`;
        else s += `.__add(${this.exAs(n, el)})`;
      }
      return s;
    }
    return `JsArray<${ctText(el)}>.Of(${nodes.map(n => this.exAs(n, el)).join(', ')})`;
  }

  /** An emitted iterable as IEnumerable<el>. */
  /** Element type of a user class instance that is iterable (`[Symbol.iterator]`), else null. */
  userIterEl(t: CT): CT | null {
    if (t.k !== 'user') return null;
    let el = this.c.types.iterableElement(t.ut);
    if (el && t.ut.typeParams.length && t.args.length) el = ctSubst(el, new Map(t.ut.typeParams.map((n, i) => [n, t.args[i] ?? OBJ])));
    return el;
  }

  iterOf(e: E, node: ts.Expression, el: CT): string {
    const t = e.t;
    const ue = this.userIterEl(unNull(t));
    if (ue) {
      if (ctEq(ue, el)) return e.c;
      const p = this.tmp('x');
      return `System.Linq.Enumerable.Select(${e.c}, (${ctText(ue)} ${p}) => ${this.conv({ c: p, t: ue }, el, node)})`;
    }
    if (t.k === 'arr' || t.k === 'set' || t.k === 'iter') {
      if (ctEq(t.t, el)) return e.c;
      const p = this.tmp('x');
      return `System.Linq.Enumerable.Select(${e.c}, (${ctText(t.t)} ${p}) => ${this.conv({ c: p, t: t.t }, el, node)})`;
    }
    if (t.k === 'string') return `JsStr.Iterate(${e.c})`;
    if (t.k === 'clr') {
      const ce = this.clr.iterable(t);
      if (ce) {
        const src = ce.live(e.c);
        if (ctEq(ce.el, el)) return src;
        const p = this.tmp('x');
        return `System.Linq.Enumerable.Select(${src}, (${ctText(ce.el)} ${p}) => ${this.conv({ c: p, t: ce.el }, el, node)})`;
      }
    }
    if (t.k === 'map') {
      const p = this.tmp('kv');
      return `System.Linq.Enumerable.Select(${e.c}, ${p} => JsArray<${ctText(el.k === 'arr' ? el.t : OBJ)}>.Of(${this.conv({ c: p + '.Key', t: t.key }, el.k === 'arr' ? el.t : OBJ)}, ${this.conv({ c: p + '.Value', t: t.val }, el.k === 'arr' ? el.t : OBJ)}))`;
    }
    return `System.Linq.Enumerable.Select(JsDyn.Iterate(${this.conv(e, OBJ)}), __x => JsDyn.Coerce<${ctText(el)}>(__x))`;
  }

  /** `new C(args)` for a user class named by `id` with `node`'s arguments (its constructor's, or the nearest base's), or null. */
  newUserClass(id: ts.Identifier, node: ts.NewExpression): string | null {
    if (!ts.isIdentifier(id)) return null;
    const sym = this.symOf(id);
    if (!sym || !(sym.flags & ts.SymbolFlags.Class) || this.c.types.isLibSymbol(sym)) return null;
    const cls0 = sym.valueDeclaration;
    if (!cls0 || !ts.isClassLike(cls0) || cls0.typeParameters?.length) return null;
    const it = this.ct(this.checker.getDeclaredTypeOfSymbol(sym));
    if (it.k !== 'user' || it.ut.kind !== 'class' || it.ut.abstract) return null;
    let decl: ts.ConstructorDeclaration | undefined;
    for (let cls: ts.ClassLikeDeclaration | undefined = cls0; cls && !decl;) {
      decl = cls.members.find(ts.isConstructorDeclaration);
      if (decl) break;
      const be = cls.heritageClauses?.find(h => h.token === SK.ExtendsKeyword)?.types[0]?.expression;
      const bs = be ? this.symOf(be) : undefined;
      cls = bs?.valueDeclaration && ts.isClassLike(bs.valueDeclaration) ? bs.valueDeclaration : undefined;
    }
    const sig = decl ? this.checker.getSignatureFromDeclaration(decl) : undefined;
    const args = decl && sig ? this.args(node.arguments ?? [], sig, decl) : (node.arguments ?? []).map(a => this.exN(a).c).join(', ');
    return `new ${ctText(it)}(${args})`;
  }

  newExpr(node: ts.NewExpression): E {
    const t = this.typeAt(node);
    const ct = this.ct(t);
    const cal = skipParens(node.expression);
    if (ts.isConditionalExpression(cal) && ts.isIdentifier(skipParens(cal.whenTrue)) && ts.isIdentifier(skipParens(cal.whenFalse))) {
      // new (c ? A : B)(args): construct one of two classes
      const mk = (id: ts.Expression) => {
        const fake = ts.factory.createNewExpression(id, undefined, node.arguments);
        (fake as any).parent = node.parent; (fake as any).pos = node.pos; (fake as any).end = node.end;
        return fake;
      };
      void mk;
      // user classes: `new` of the chosen class (each branch evaluates the arguments; only one branch runs)
      const ua = this.newUserClass(skipParens(cal.whenTrue) as ts.Identifier, node), ub = this.newUserClass(skipParens(cal.whenFalse) as ts.Identifier, node);
      if (ua && ub) {
        const rt = ct.k === 'user' || ct.k === 'clr' ? ct : OBJ;
        return { c: `(${this.cond(cal.condition)} ? (${ctText(rt)})${ua} : (${ctText(rt)})${ub})`, t: rt };
      }
      // built-ins (typed arrays …)
      const a = this.b.newBuiltinNamed((skipParens(cal.whenTrue) as ts.Identifier).text, node, ct);
      const b = this.b.newBuiltinNamed((skipParens(cal.whenFalse) as ts.Identifier).text, node, ct);
      if (a && b) return { c: `(${this.cond(cal.condition)} ? (${ctText(ct)})${paren(a.c)} : (${ctText(ct)})${paren(b.c)})`, t: ct };
    }
    {
      // a class only known as a value (a constructor-typed variable, parameter, record entry: `new SCREENS[k](a)`,
      // `new C(n)` with `C: new (n: string) => T`): constructed at run time from its System.Type
      let cs = ts.isIdentifier(cal) || ts.isPropertyAccessExpression(cal) ? this.symOf(cal) : undefined;
      if (cs && cs.flags & ts.SymbolFlags.Alias) { try { cs = this.checker.getAliasedSymbol(cs); } catch { } }
      const isClassRef = !!cs && (!!(cs.flags & ts.SymbolFlags.Class) || this.c.valueAlias(cs)?.kind === 'class');
      const libCtor = !!cs && (this.c.types.isLibSymbol(cs) || !!cs.declarations?.some(d => d.getSourceFile().isDeclarationFile));   // Proxy, engine / web globals
      if (!isClassRef && !libCtor && (ct.k === 'user' || ct.k === 'tp' || ct.k === 'clr' || ct.k === 'ext') && this.checker.getSignaturesOfType(this.c.nonNullable(this.typeAt(cal)), ts.SignatureKind.Construct).length) {
        const args = (node.arguments ?? []).map(a => this.exAs(a, OBJ));
        return { c: `JsDyn.Coerce<${ctText(ct)}>(JsDyn.Construct(${this.exAs(cal, OBJ)}${args.length ? ', ' + args.join(', ') : ''}))`, t: ct };
      }
    }
    if (ct.k === 'clr') return this.clr.newObj(ct, node);
    const bi = this.b.newBuiltin(node, ct);
    if (bi) return bi;
    const dynVar = ts.isIdentifier(cal) && (() => { const vs = this.symOf(cal); return !!vs && !!(vs.flags & (ts.SymbolFlags.Variable | ts.SymbolFlags.FunctionScopedVariable | ts.SymbolFlags.Property)) && !(vs.flags & ts.SymbolFlags.Class) && !this.c.types.isLibSymbol(vs) && !this.c.valueAlias(vs); })();
    if (ct.k === 'obj' && (!ts.isIdentifier(cal) || dynVar)) {
      // `new (ctorValue as any)(…)`, `const AC = (window as any).AudioContext; new AC(…)`: a class only known at run time
      this.c.fallback('new of a dynamic constructor value', node, 0);
      const args = (node.arguments ?? []).map(a => this.exAs(a, OBJ));
      return { c: `JsDyn.Construct(${this.exAs(cal, OBJ)}${args.length ? ', ' + args.join(', ') : ''})`, t: OBJ };
    }
    if (ct.k === 'user' && ct.ut.kind === 'class') {
      const sig = this.checker.getResolvedSignature(node);
      const decl = sig?.declaration;
      let args = '';
      // a TS class whose constructor is its engine base class's (decls: forwarding constructors): the engine's overload
      const ecb = decl && ct.ut.clrBase && !ct.ut.baseClass && originOf(this.c, decl) !== 'user' ? this.clr.fullOf(ct.ut.clrBase) : null;
      const viaClr = ecb ? this.clr.baseArgs(ecb, this.clr.classify(node.arguments ?? []), node) : null;
      if (viaClr !== null) args = viaClr;
      else if (decl && ts.isConstructorDeclaration(decl)) args = this.args(node.arguments ?? [], sig!, decl);
      else if (node.arguments && node.arguments.length) {
        // implicit constructor inherited from a base: use the base constructor's declaration
        const d = sig?.declaration;
        if (d && (ts.isConstructorDeclaration(d))) args = this.args(node.arguments, sig!, d);
        else args = node.arguments.map(a => this.exN(a).c).join(', ');
      }
      if (ct.ut.abstract) this.c.error('cannot instantiate an abstract class', node);
      const nc = this.c.nested.info(ct.ut.decl as ts.Node);
      if (nc) { const cv = this.exAs(cal, { k: 'ext', name: nc.cvClass }); return { c: `new ${ctText(ct)}(${cv}${args ? ', ' + args : ''})`, t: ct }; }
      return { c: `new ${ctText(ct)}(${args})`, t: ct };
    }
    // graceful gap (docs/TSNET.md §12): constructed at run time from the constructor value (TypeError when it is not one)
    const site = this.c.gap(`unsupported 'new' of ${this.desc(ct)}`, node, { kind: 'new', member: this.desc(ct), text: v8Text(node.expression) });
    if (site) return { c: `global::BdvEngine.Js.JsGaps.Construct(${site}, ${this.exAs(node.expression, OBJ)}${this.dynArgs(node.arguments ?? []).map(a => ', ' + a).join('')})`, t: OBJ };
    return { c: 'null', t: OBJ };
  }

  // ── operators ──────────────────────────────────────────────────────────────────────────────

  prefix(node: ts.PrefixUnaryExpression): E {
    const op = node.operator;
    switch (op) {
      case SK.ExclamationToken: return { c: `(!${this.cond(node.operand)})`, t: BOOL };
      case SK.MinusToken: {
        if (ts.isNumericLiteral(node.operand)) return { c: csNum(-Number(node.operand.getText().replace(/_/g, ''))), t: DOUBLE };
        return { c: `(-${paren(this.numOf(node.operand))})`, t: DOUBLE };
      }
      case SK.PlusToken: return { c: this.numOf(node.operand), t: DOUBLE };
      case SK.TildeToken: return { c: `(~${this.i32(node.operand)})`, t: INT };
      case SK.PlusPlusToken: case SK.MinusMinusToken: {
        const fsh = this.fieldShadow(node.operand);
        if (fsh) return { c: `Js.Store(ref ${this.fieldRef(node.operand)}, ${op === SK.PlusPlusToken ? '++' : '--'}${fsh})`, t: INT };
        const lv = this.lvalue(node.operand);
        const o = op === SK.PlusPlusToken ? '++' : '--';
        if (lv.dyn) return { c: lv.dynUpdate!(op === SK.PlusPlusToken ? 1 : -1, true), t: DOUBLE };
        if (lv.structSet) return { c: lv.structSet(op === SK.PlusPlusToken ? '+' : '-', null), t: lv.t };
        return { c: `(${o}${lv.c})`, t: lv.t.k === 'nullable' ? lv.t : lv.t.k === 'int' ? INT : DOUBLE };
      }
    }
    this.c.error('unsupported prefix operator', node);
    return { c: 'default', t: OBJ };
  }

  postfix(node: ts.PostfixUnaryExpression): E {
    const fsh = this.fieldShadow(node.operand);
    if (fsh) return node.operator === SK.PlusPlusToken
      ? { c: `(Js.Store(ref ${this.fieldRef(node.operand)}, ++${fsh}) - 1)`, t: INT }
      : { c: `(Js.Store(ref ${this.fieldRef(node.operand)}, --${fsh}) + 1)`, t: INT };
    const lv = this.lvalue(node.operand);
    const o = node.operator === SK.PlusPlusToken ? '++' : '--';
    if (lv.dyn) return { c: lv.dynUpdate!(node.operator === SK.PlusPlusToken ? 1 : -1, false), t: DOUBLE };
    if (lv.structSet) return { c: `(${lv.structSet(node.operator === SK.PlusPlusToken ? '+' : '-', null)} ${node.operator === SK.PlusPlusToken ? '-' : '+'} 1)`, t: DOUBLE };
    return { c: `(${lv.c}${o})`, t: lv.t.k === 'nullable' ? lv.t : lv.t.k === 'int' ? INT : DOUBLE };
  }

  /** Operand as a JS number (ToNumber). */
  numOf(node: ts.Expression): string {
    return this.numOfE(this.ex(node), node);
  }
  /** An already emitted operand as a JS number. */
  numOfE(e: E, node: ts.Expression): string {
    switch (e.t.k) {
      case 'double': return e.c;
      case 'int': return `((double)(${e.c}))`;
      case 'clr':
        // an engine number (float, long…) or enum: widened, never boxed
        if (CLR_NUMERIC.has(e.t.name)) return `((double)(${e.c}))`;
        if (e.t.value && this.clr.api.types.get(e.t.name)?.kind === 'enum') return `((double)(int)(${e.c}))`;
        return `Js.ToNumber(${this.conv(e, OBJ)})`;
      case 'nullable': return node && this.ct(this.typeAt(node)).k === 'double' ? `(${e.c} ?? double.NaN)` : `Js.ToNumber(${e.c})`;
      case 'bool': case 'string': return `Js.ToNumber(${e.c})`;
      case 'null': return e.jsnull ? '0d' : 'double.NaN';   // Number(null) = 0, Number(undefined) = NaN
      default: return `Js.ToNumber(${this.conv(e, OBJ)})`;
    }
  }

  binary(node: ts.BinaryExpression): E {
    const op = node.operatorToken.kind;
    const L = node.left, Rn = node.right;
    switch (op) {
      case SK.EqualsToken: return this.assign(node);
      case SK.PlusEqualsToken: case SK.MinusEqualsToken: case SK.AsteriskEqualsToken: case SK.SlashEqualsToken: case SK.PercentEqualsToken:
      case SK.AsteriskAsteriskEqualsToken: case SK.AmpersandEqualsToken: case SK.BarEqualsToken: case SK.CaretEqualsToken:
      case SK.LessThanLessThanEqualsToken: case SK.GreaterThanGreaterThanEqualsToken: case SK.GreaterThanGreaterThanGreaterThanEqualsToken:
      case SK.QuestionQuestionEqualsToken: case SK.BarBarEqualsToken: case SK.AmpersandAmpersandEqualsToken:
        return this.compound(node);
      case SK.CommaToken: {
        const a = this.ex(L);
        const b = this.ex(Rn);
        if (a.t.k === 'void') return { c: `Js.Comma(Js.VoidCall(() => ${a.c}), ${b.c})`, t: b.t };
        return { c: `Js.Comma(${this.conv(a, OBJ)}, ${b.c})`, t: b.t };
      }
      case SK.AmpersandAmpersandToken: case SK.BarBarToken: case SK.QuestionQuestionToken:
        return this.logical(node, null);
      case SK.EqualsEqualsEqualsToken: case SK.ExclamationEqualsEqualsToken: case SK.EqualsEqualsToken: case SK.ExclamationEqualsToken:
        return this.equality(node);
      case SK.LessThanToken: case SK.GreaterThanToken: case SK.LessThanEqualsToken: case SK.GreaterThanEqualsToken:
        return this.relational(node);
      case SK.PlusToken: return this.plus(node);
      case SK.MinusToken: return { c: `(${this.numOf(L)} - ${this.numOf(Rn)})`, t: DOUBLE };
      case SK.AsteriskToken: return { c: `(${this.numOf(L)} * ${this.numOf(Rn)})`, t: DOUBLE };
      case SK.SlashToken: return { c: `(${this.numOf(L)} / ${this.numOf(Rn)})`, t: DOUBLE };
      case SK.PercentToken: return { c: `Js.Mod(${this.numOf(L)}, ${this.numOf(Rn)})`, t: DOUBLE };
      case SK.AsteriskAsteriskToken: return { c: `global::BdvEngine.Three.JsMath.pow(${this.numOf(L)}, ${this.numOf(Rn)})`, t: DOUBLE };
      // bitwise operators: ToInt32 operands, int32 results (C# masks shift counts by 31 like JS)
      case SK.AmpersandToken: return this.bitop('&', L, Rn);
      case SK.BarToken: return this.bitop('|', L, Rn);
      case SK.CaretToken: return this.bitop('^', L, Rn);
      case SK.LessThanLessThanToken: return this.bitop('<<', L, Rn);
      case SK.GreaterThanGreaterThanToken: return this.bitop('>>', L, Rn);
      case SK.GreaterThanGreaterThanGreaterThanToken: {
        const a = this.i32(L), b = this.i32(Rn);
        const r = this.intRange(node);
        if (fits32(r)) return { c: `((int)(unchecked((uint)${paren(a)}) >> ${paren(b)}))`, t: INT };
        return { c: `((double)(unchecked((uint)${paren(a)}) >> ${paren(b)}))`, t: DOUBLE };
      }
      case SK.InstanceOfKeyword: return this.instanceOf(node);
      case SK.InKeyword: return this.inExpr(node);
    }
    this.c.error(`unsupported binary operator ${SK[op]}`, node);
    return { c: 'default', t: OBJ };
  }

  /** A number operand: int code when its range is int32 (literals included), else the normal emission. */
  exNumOperand(node: ts.Expression): E {
    const s = this.intOf(node);
    return s !== null ? { c: s, t: INT } : this.ex(node);
  }

  bitop(op: string, L: ts.Expression, R: ts.Expression): E {
    const a = this.i32(L), b = this.i32(R);
    return { c: `(${paren(a)} ${op} ${paren(b)})`, t: INT };
  }

  /** An operand of string `+`: objects go through ToPrimitive (valueOf first), unlike template literals. */
  plusStr(e: E, tsType: ts.Type): string {
    const t = unNull(e.t);
    if (t.k === 'user' && t.ut.kind === 'class') return `Js.ToStr(Js.ToPrimitive((object)(${e.c})))`;
    return this.toStr(e, tsType);
  }

  plus(node: ts.BinaryExpression): E {
    const lt = this.ct(this.typeAt(node.left)), rt = this.ct(this.typeAt(node.right));
    const resT = this.ct(this.typeAt(node));
    if (resT.k === 'string' || lt.k === 'string' || rt.k === 'string') {
      // flatten left-nested string concatenation
      const parts: string[] = [];
      const collect = (n: ts.Expression) => {
        const inner = skipParens(n);
        if (ts.isBinaryExpression(inner) && inner.operatorToken.kind === SK.PlusToken && this.ct(this.typeAt(inner)).k === 'string'
          && (this.ct(this.typeAt(inner.left)).k === 'string')) {
          collect(inner.left); parts.push(this.plusStr(this.ex(inner.right), this.typeAt(inner.right)));
          return;
        }
        parts.push(this.plusStr(this.ex(n), this.typeAt(n)));
      };
      if (lt.k === 'string') collect(node.left); else parts.push(this.plusStr(this.ex(node.left), this.typeAt(node.left)));
      parts.push(this.plusStr(this.ex(node.right), this.typeAt(node.right)));
      return { c: `string.Concat(${parts.join(', ')})`, t: STRING };
    }
    if (isNum(lt) && isNum(rt)) return { c: `(${this.numOf(node.left)} + ${this.numOf(node.right)})`, t: DOUBLE };
    if (resT.k === 'double' && (unNull(lt).k === 'double' || unNull(lt).k === 'bool') && (unNull(rt).k === 'double' || unNull(rt).k === 'bool'))
      return { c: `(${this.numOf(node.left)} + ${this.numOf(node.right)})`, t: DOUBLE };
    this.c.fallback("'+' on dynamic operands", node, 0);
    return { c: `JsDyn.Add(${this.exAs(node.left, OBJ)}, ${this.exAs(node.right, OBJ)})`, t: OBJ };
  }

  relational(node: ts.BinaryExpression): E {
    const op = node.operatorToken.getText();
    const lt = this.ct(this.typeAt(node.left)), rt = this.ct(this.typeAt(node.right));
    if (lt.k === 'string' && rt.k === 'string') return { c: `(string.CompareOrdinal(${this.exAs(node.left, STRING)}, ${this.exAs(node.right, STRING)}) ${op} 0)`, t: BOOL };
    if (isNumLike(lt) && isNumLike(rt)) {
      const a = this.exNumOperand(node.left), b = this.exNumOperand(node.right);
      if (a.t.k === 'int' && b.t.k === 'int') return { c: `(${a.c} ${op} ${b.c})`, t: BOOL };
      return { c: `(${this.numOfE(a, node.left)} ${op} ${this.numOfE(b, node.right)})`, t: BOOL };
    }
    const fn = { '<': 'Lt', '>': 'Gt', '<=': 'Le', '>=': 'Ge' }[op as '<'];
    this.c.fallback('relational comparison on dynamic operands', node, 0);
    return { c: `JsDyn.${fn}(${this.exAs(node.left, OBJ)}, ${this.exAs(node.right, OBJ)})`, t: BOOL };
  }

  equality(node: ts.BinaryExpression): E {
    const op = node.operatorToken.kind;
    const neg = op === SK.ExclamationEqualsEqualsToken || op === SK.ExclamationEqualsToken;
    const loose = op === SK.EqualsEqualsToken || op === SK.ExclamationEqualsToken;
    const isNullish = (n: ts.Expression) => { const i = skipParens(n); return i.kind === SK.NullKeyword || (ts.isIdentifier(i) && i.text === 'undefined' && this.isUndefinedSym(i)) || ts.isVoidExpression(i); };
    const ln = isNullish(node.left), rn = isNullish(node.right);
    if (ln || rn) {
      const other = ln ? node.right : node.left;
      if (ln && rn) return { c: neg ? 'false' : 'true', t: BOOL };
      const e = this.exMaybe(other);
      let test: string;
      if (e.t.k === 'double' || e.t.k === 'bool' || e.t.k === 'int') test = 'false';
      else if (e.t.k === 'obj' && !loose) {
        // strict: null !== undefined in dynamic land (C# null is undefined, JsNull.Value is null)
        const isNull = skipParens(ln ? node.left : node.right).kind === SK.NullKeyword;
        test = isNull ? `(${e.c} is JsNull)` : `(${e.c} == null)`;
      }
      else if (e.t.k === 'obj') test = `JsDyn.IsNullish(${e.c})`;
      else if (e.t.k === 'tp') test = `(${e.c} == null)`;
      else test = `(${e.c} == null)`;
      if (e.t.k === 'double') {
        // a number is never null; but a missing array element / undefined number reads NaN, so `x === undefined`
        // on a double tests NaN (documented deviation: a real NaN also compares equal to undefined)
        const isNullLit = skipParens(ln ? node.left : node.right).kind === SK.NullKeyword;
        if (isNullLit && !loose) return { c: neg ? '(true)' : '(false)', t: BOOL };
        return { c: neg ? `(!double.IsNaN(${e.c}))` : `double.IsNaN(${e.c})`, t: BOOL };
      }
      if (e.t.k === 'bool') return { c: neg ? '(true)' : '(false)', t: BOOL };
      return { c: neg ? `(!${test})` : test, t: BOOL };
    }
    {
      // `m.autoCast[id] === false` on a Record<string, boolean> / boolean[] slot that may be missing: the nullable read —
      // a missing key is undefined, never false (the typed read's default is false; Delvehold's auto-skill skipped every skill)
      const boolLit = (n: ts.Expression) => { const i = skipParens(n); return i.kind === SK.TrueKeyword || i.kind === SK.FalseKeyword; };
      const lb = boolLit(node.left), rb = boolLit(node.right);
      if (lb !== rb) {
        const other = lb ? node.right : node.left;
        if (unNull(this.ct(this.typeAt(other))).k === 'bool' && (ts.isElementAccessExpression(skipParens(other)) || ts.isPropertyAccessExpression(skipParens(other)))) {
          const e = this.exMaybe(other);
          if (e.t.k === 'nullable') return { c: `(${e.c} ${neg ? '!=' : '=='} ${skipParens(lb ? node.left : node.right).kind === SK.TrueKeyword})`, t: BOOL };
        }
      }
    }
    const lt = this.ct(this.typeAt(node.left)), rt = this.ct(this.typeAt(node.right));
    const numBoth = isNum(unNull(lt)) && isNum(unNull(rt)) && lt.k !== 'nullable' && rt.k !== 'nullable';
    const a = numBoth ? this.exNumOperand(node.left) : this.ex(node.left), b = numBoth ? this.exNumOperand(node.right) : this.ex(node.right);
    const eqop = neg ? '!=' : '==';
    const lu = unNull(lt), ru = unNull(rt);
    if (a.t.k === 'int' && b.t.k === 'int') return { c: `(${a.c} ${eqop} ${b.c})`, t: BOOL };
    if ((lu.k === 'double' && ru.k === 'double') || (lu.k === 'bool' && ru.k === 'bool')) {
      // nullable on either side: C# lifted == is JS-correct (null == null, null != 1)
      const ac = lt.k === 'nullable' || a.t.k === 'nullable' ? this.conv(a, lt) : this.conv(a, lu);
      const bc = rt.k === 'nullable' || b.t.k === 'nullable' ? this.conv(b, rt) : this.conv(b, ru);
      return { c: `(${ac} ${eqop} ${bc})`, t: BOOL };
    }
    if (lu.k === 'string' && ru.k === 'string') return { c: `(${this.conv(a, STRING)} ${eqop} ${this.conv(b, STRING)})`, t: BOOL };
    const refLike = (t: CT) => t.k === 'user' || t.k === 'arr' || t.k === 'map' || t.k === 'set' || t.k === 'rec' || t.k === 'fn' || t.k === 'ext' || t.k === 'promise' || t.k === 'iter';
    if (refLike(lt) && refLike(rt)) return { c: `${neg ? '!' : ''}ReferenceEquals(${a.c}, ${b.c})`, t: BOOL };
    // mixed / dynamic
    if (lt.k === 'obj' || rt.k === 'obj' || lt.k === 'tp' || rt.k === 'tp' || lu.k !== ru.k) {
      if (lu.k !== ru.k && lt.k !== 'obj' && rt.k !== 'obj' && !loose) {
        // different static kinds never strictly equal (number vs string)
        if (lu.k !== 'tp' && ru.k !== 'tp') return { c: neg ? '(true)' : '(false)', t: BOOL };
      }
      const fn = loose ? 'Js.LooseEquals' : 'Js.StrictEquals';
      return { c: `${neg ? '!' : ''}${fn}(${this.conv(a, OBJ, node.left, this.typeAt(node.left))}, ${this.conv(b, OBJ, node.right, this.typeAt(node.right))})`, t: BOOL };
    }
    return { c: `(${a.c} ${eqop} ${b.c})`, t: BOOL };
  }

  /** Emit an operand whose "missing" state matters (?? / === undefined): value-type element reads become nullable. */
  exMaybe(node: ts.Expression): E {
    let inner = skipParens(node);
    while (ts.isAsExpression(inner) || ts.isNonNullExpression(inner)) {
      const to = this.ct(this.typeAt(inner));
      const sub = this.ct(this.typeAt((inner as ts.AsExpression).expression));
      if (!ctEq(unNull(to), unNull(sub))) break;   // a real conversion: emit normally
      inner = skipParens((inner as ts.AsExpression).expression);
    }
    if (ts.isElementAccessExpression(inner) && !inner.questionDotToken && !this.inOptChain(inner)) return this.elemAccess(inner, true);
    if (ts.isPropertyAccessExpression(inner) && !this.inOptChain(inner)) {
      const pr = this.recPropMaybe(inner, null);
      if (pr) return pr;
    }
    // `a ?? b` whose b may be missing at run time (`rec[k] ?? rec2[k]`, TS types both `number`): the whole may be
    // undefined too — keep it nullable so an outer `?? c` still applies
    if (ts.isBinaryExpression(inner) && inner.operatorToken.kind === SK.QuestionQuestionToken) {
      const b = this.exMaybe(inner.right);
      if (b.t.k === 'nullable' && isValueType(b.t.t)) {
        const a = this.exMaybe(inner.left);
        if (a.t.k === 'nullable' || ctEq(a.t, b.t.t)) return { c: `((${ctText(b.t)})(${this.conv(a, b.t, inner.left)}) ?? ${b.c})`, t: b.t };
      }
    }
    return this.ex(node);
  }

  /** `rec.key` on a value-type Record read null-aware (`rec.getN("key")`), or null when not such an access. */
  recPropMaybe(n: ts.PropertyAccessExpression, objOverride: E | null): E | null {
    const ot = this.ct(this.typeAt(n.expression));
    if (ot.k !== 'rec' || !isValueType(ot.t)) return null;
    const o = objOverride ?? this.exSub(n.expression);
    return { c: `${paren(this.conv(o, ot))}.getN(${csStr(n.name.text)})`, t: nullable(ot.t) };
  }

  /** A member read (`o.k`, `o[k]`): where a `number` can be missing at run time despite its type (a literal, JSON or
   * code with type errors left it out) — `??` / `??=` then treat its NaN as undefined. Locals keep JS's NaN semantics. */
  isMemberRead(n: ts.Expression): boolean {
    let x = n;
    while (ts.isParenthesizedExpression(x) || ts.isNonNullExpression(x) || ts.isAsExpression(x)) x = x.expression;
    return ts.isPropertyAccessExpression(x) || ts.isElementAccessExpression(x);
  }

  logical(node: ts.BinaryExpression, want: CT | null): E {
    const op = node.operatorToken.kind;
    let R = want ?? this.resultCt(node);
    if (op === SK.QuestionQuestionToken && !want) {
      // `rec.missing ?? 'x'` on a Record<string, number>: TS types it number, JS can yield the string
      const rt = unNull(this.ct(this.typeAt(node.right)));
      const ur = unNull(R);
      if ((ur.k === 'double' || ur.k === 'string' || ur.k === 'bool') && (rt.k === 'double' || rt.k === 'string' || rt.k === 'bool') && rt.k !== ur.k) R = OBJ;
    }
    if (op === SK.QuestionQuestionToken) {
      let a = this.exMaybe(node.left);
      if (R.k === 'obj' && a.dynOrig !== undefined) a = { c: a.dynOrig, t: OBJ };
      // a `number` that is missing at run time (a type hole: a literal / JSON without it) reads as NaN — like `=== undefined`
      if (a.t.k === 'double' && this.isMemberRead(node.left)) { const tq = this.tmp('n'); return { c: `(${a.c} is var ${tq} && !double.IsNaN(${tq}) ? ${this.castTo(this.conv({ c: tq, t: DOUBLE }, R, node.left), R)} : ${this.castTo(this.exAs(node.right, R), R)})`, t: R }; }
      if (a.t.k === 'bool' || a.t.k === 'int') return { c: this.conv(a, R, node.left), t: R };   // never nullish
      const tv = this.tmp('n');
      if (a.t.k === 'obj') {
        const tvo: E = { c: tv, t: OBJ };
        return { c: `(${a.c} is var ${tv} && !JsDyn.IsNullish(${tv}) ? ${this.castTo(this.conv(tvo, R, node.left), R)} : ${this.castTo(this.exAs(node.right, R), R)})`, t: R };
      }
      // a is nullable/ref: (a is {} t ? conv(t) : b)
      const at = a.t.k === 'nullable' ? a.t.t : a.t;
      const pat = a.t.k === 'nullable' ? `${ctText(at)} ${tv}` : `{} ${tv}`;
      return { c: `(${a.c} is ${pat} ? ${this.castTo(this.conv({ c: tv, t: at }, R, node.left), R)} : ${this.castTo(this.exAs(node.right, R), R)})`, t: R };
    }
    const isAnd = op === SK.AmpersandAmpersandToken;
    if (R.k === 'bool') {
      const lt = this.ct(this.typeAt(node.left)), rt = this.ct(this.typeAt(node.right));
      if (lt.k === 'bool' && rt.k === 'bool') return { c: `(${this.exAs(node.left, BOOL)} ${isAnd ? '&&' : '||'} ${this.exAs(node.right, BOOL)})`, t: BOOL };
      // consumed as a C# bool (its truthiness — a truthy-only local, a boolean context): truthy(a && b) = truthy(a) && truthy(b)
      if (want && want.k === 'bool') return { c: this.cond(node), t: BOOL };
    }
    const a = this.ex(node.left);
    const tv = this.tmp('l');
    const tvE: E = { c: tv, t: a.t };
    const truth = this.truthy(tvE);
    // `obj && x`: an object is falsy only when null / undefined, so the left value only ever reaches the result as null
    const objLeft = isAnd && (a.t.k === 'user' || a.t.k === 'clr' || a.t.k === 'arr' || a.t.k === 'map' || a.t.k === 'set' || a.t.k === 'fn' || a.t.k === 'rec')
      && R.k !== 'obj';
    const aConv = objLeft ? `default(${ctText(R)})` : this.conv(tvE, R, node.left);
    const bConv = this.exAs(node.right, R);
    if (isAnd) return { c: `(${a.c} is var ${tv} && !${paren(truth)} ? ${this.castTo(aConv, R)} : ${this.castTo(bConv, R)})`, t: R };
    return { c: `(${a.c} is var ${tv} && ${truth} ? ${this.castTo(aConv, R)} : ${this.castTo(bConv, R)})`, t: R };
  }

  instanceOf(node: ts.BinaryExpression): E {
    const o = this.ex(node.left);
    const rsym = this.symOf(node.right);
    if (rsym && rsym.flags & ts.SymbolFlags.Class && !this.c.types.isLibSymbol(rsym)) {
      const ut = this.c.types.utForDeclared(rsym)!;
      const nc = this.c.nested.info(ut.decl as ts.Node);
      if (nc) {
        const x = this.tmp('n');
        if (ut.typeParams.length) return { c: `(${this.conv(o, OBJ)} is global::BdvEngine.Js.IJsNestedInstance ${x} && ${x}.__jsClass == ${this.ex(node.right).c})`, t: BOOL };
        return { c: `(${this.conv(o, OBJ)} is ${utTok(ut, 'C')} ${x} && ${x}.${nc.cv} == ${this.ex(node.right).c})`, t: BOOL };
      }
      const args = ut.typeParams.map(() => 'object');
      // `static [Symbol.hasInstance](x)` on the class (or a base class): instanceof calls it
      for (let cu: UT | undefined = ut; cu; cu = cu.baseClass?.ut) {
        const hm = (cu.decl as ts.ClassDeclaration | undefined)?.members?.find(m => ts.isMethodDeclaration(m) && !!m.modifiers?.some(x => x.kind === SK.StaticKeyword) && !!m.body && !!m.name && ts.isComputedPropertyName(m.name) && m.name.expression.getText() === "Symbol.hasInstance") as ts.MethodDeclaration | undefined;
        if (hm) {
          const hs = this.checker.getSymbolAtLocation(hm.name)!;
          return { c: `Js.Truthy((object)${utTok(cu, 'C')}.${this.c.staticName(hs)}(${this.conv(o, OBJ)}))`, t: BOOL };
        }
      }
      // (an object literal used as the class — its duck subclass — is not an instance)
      // ((object): a value of an unrelated sealed class is never an instance — C# rejects that pattern at compile time)
      if (this.c.isDuck(ut)) return { c: `((object)(${this.conv(o, OBJ)}) is ${utTok(ut, 'C')} and not global::BdvEngine.Js.IJsDuck)`, t: BOOL };
      return { c: `((object)(${this.conv(o, OBJ)}) is ${utTok(ut, 'C')}${args.length ? '<' + args.join(', ') + '>' : ''})`, t: BOOL };
    }
    if (rsym && this.c.types.isLibSymbol(rsym)) {
      const lv = this.clr.libValue(rsym, node.right);
      if (lv && lv.clrType) {
        const ty = ctText(lv.clrType);
        // the engine's SVG elements derive from HTMLElement (a TS `as HTMLElement` on one must hold); JS says they are not
        if (/^(global::)?BdvEngine\.Dom\.HTMLElement$/.test(ty)) return { c: `(${this.conv(o, OBJ)} is ${ty} and not global::BdvEngine.Dom.SVGElement)`, t: BOOL };
        return { c: `(${this.conv(o, OBJ)} is ${ty})`, t: BOOL };
      }
      const map: Record<string, string> = { Error: 'JsError', TypeError: 'JsError.TypeError', RangeError: 'JsError.RangeError', SyntaxError: 'JsError.SyntaxError', Array: 'IJsArray', Map: 'BdvEngine.Three.JsMap', Set: 'BdvEngine.Three.JsSet', Date: 'JsDate', RegExp: 'JsRegExp', Promise: 'IJsPromise', Object: 'object',
        Float32Array: 'BdvEngine.Three.Float32Array', Float64Array: 'BdvEngine.Three.Float64Array', Int8Array: 'BdvEngine.Three.Int8Array', Int16Array: 'BdvEngine.Three.Int16Array', Int32Array: 'BdvEngine.Three.Int32Array',
        Uint8Array: 'BdvEngine.Three.Uint8Array', Uint16Array: 'BdvEngine.Three.Uint16Array', Uint32Array: 'BdvEngine.Three.Uint32Array', Uint8ClampedArray: 'BdvEngine.Three.Uint8ClampedArray' };
      const t = map[rsym.name];
      if (rsym.name === 'Object') return { c: `JsDyn.IsObjectValue(${this.conv(o, OBJ)})`, t: BOOL };
      if (t) {
        if (rsym.name === 'Map' || rsym.name === 'Set') return { c: `JsDyn.IsGeneric(${this.conv(o, OBJ)}, typeof(${t}<${rsym.name === 'Map' ? ',' : ''}>))`, t: BOOL };
        return { c: `(${this.conv(o, OBJ)} is ${t})`, t: BOOL };
      }
    }
    if (!rsym || !(rsym.flags & ts.SymbolFlags.Class)) {
      // a class held in a value (`x instanceof C` with `C: new (…) => T`)
      return { c: `JsDyn.InstanceOf(${this.conv(o, OBJ)}, ${this.exAs(node.right, OBJ)})`, t: BOOL };
    }
    this.c.error('unsupported instanceof target', node.right);
    return { c: 'false', t: BOOL };
  }

  inExpr(node: ts.BinaryExpression): E {
    if (ts.isPrivateIdentifier(node.left)) {
      // `#x in o` brand check: is o an instance of the class declaring #x
      let cls: ts.Node | undefined = node.left;
      while (cls && !ts.isClassLike(cls)) cls = cls.parent;
      const csym = cls && (cls as ts.ClassDeclaration).name ? this.checker.getSymbolAtLocation((cls as ts.ClassDeclaration).name!) : undefined;
      const ut = csym ? this.c.types.utForDeclared(csym) : null;
      if (ut) return { c: `(${this.exAs(node.right, OBJ)} is ${utTok(ut, 'C')}${ut.typeParams.length ? '<' + ut.typeParams.map(() => 'object').join(', ') + '>' : ''})`, t: BOOL };
    }
    const ot = this.ct(this.typeAt(node.right));
    const o = this.ex(node.right);
    if (ts.isStringLiteralLike(node.left) && ['toString', 'valueOf', 'hasOwnProperty', 'constructor', 'isPrototypeOf', 'propertyIsEnumerable', 'toLocaleString'].includes(node.left.text))
      return { c: `Js.Comma(${this.conv(o, OBJ)}, true)`, t: BOOL };   // inherited from Object.prototype
    const k = this.ex(node.left);
    if (ot.k === 'rec') return { c: `${paren(this.conv(o, ot))}.has(${k.t.k === 'double' ? this.conv(k, DOUBLE) : this.isSymbolKey(node.left) ? `global::BdvEngine.Js.JsSymbol.KeyOf(${this.conv(k, OBJ)})` : this.conv(k, STRING)})`, t: BOOL };
    if (ot.k === 'arr' && ts.isStringLiteralLike(node.left) && !/^(0|[1-9]\d*)$/.test(node.left.text)) {
      // 'length' in arr, 'push' in arr: members of every array
      const has = !!this.checker.getPropertyOfType(this.c.nonNullable(this.typeAt(node.right)), node.left.text);
      return { c: `Js.Comma(${this.conv(o, OBJ)}, ${has})`, t: BOOL };
    }
    if (ot.k === 'arr') return { c: `${paren(this.conv(o, ot))}.hasIndex(${this.conv(k, DOUBLE)})`, t: BOOL };
    if (ot.k === 'user' && ts.isStringLiteralLike(node.left) && ot.ut.kind !== 'union') {
      // a class always has its non-optional members (fields, methods, accessors — the latter on the prototype)
      const prop = this.checker.getPropertyOfType(this.c.nonNullable(this.typeAt(node.right)), node.left.text);
      if (ot.ut.kind === 'class' && prop && !(prop.flags & ts.SymbolFlags.Optional)) return { c: `Js.Comma(${this.conv(o, OBJ)}, true)`, t: BOOL };
      return { c: `JsDyn.Has((object)(${o.c}), ${csStr(node.left.text)})`, t: BOOL };
    }
    if (ot.k === 'user' && ts.isStringLiteralLike(node.left)) {
      // narrowing test on a union: does the runtime object have this member?
      const name = node.left.text;
      const cands = this.c.unionMembersHaving(ot.ut, name);
      if (cands) return { c: `(${cands.map(u => `${paren(o.c)} is ${utTok(u, 'ref')}`).join(' || ')} || JsDyn.Has((object)(${o.c}), ${csStr(name)}))`, t: BOOL };
    }
    this.c.fallback("'in' operator on an object type", node, 0);
    return { c: `JsDyn.Has(${this.conv(o, OBJ)}, ${this.conv(k, OBJ)})`, t: BOOL };
  }

  typeOf(node: ts.TypeOfExpression): E {
    {
      let x: ts.Expression = node.expression;
      while (ts.isParenthesizedExpression(x)) x = x.expression;
      if (ts.isPropertyAccessExpression(x) && ['next', 'return', 'throw'].includes(x.name.text)) {
        let o: ts.Expression = x.expression;
        while (ts.isParenthesizedExpression(o) || ts.isAsExpression(o)) o = (o as any).expression;
        const ot = unNull(this.ct(this.typeAt(x.expression)));
        if (ot.k === 'iter') return { c: `(JsDyn.IsGeneric(${this.exAs(o, OBJ)}, typeof(JsIterator<>)) ? "function" : "undefined")`, t: STRING };
      }
    }
    {
      // `typeof (e as DinoHazard).dinoHazard === 'function'` (a type guard): the member of the object itself — the assertion
      // does not give it the member (a view of the asserted interface always would)
      const x = skipParens(node.expression);
      if (ts.isPropertyAccessExpression(x)) {
        let o: ts.Expression = x.expression; let soft = false;
        while (ts.isParenthesizedExpression(o) || ts.isAsExpression(o) || ts.isTypeAssertionExpression(o) || ts.isNonNullExpression(o)) { if (!ts.isParenthesizedExpression(o)) soft = true; o = o.expression; }
        if (soft && !x.questionDotToken) return { c: `Js.TypeOf(JsDyn.Get(${this.exAs(o, OBJ)}, ${csStr(x.name.text)}))`, t: STRING };
      }
    }
    const sym = ts.isIdentifier(node.expression) || ts.isPropertyAccessExpression(node.expression) ? this.symOf(ts.isIdentifier(node.expression) ? node.expression : node.expression.name) : undefined;
    const d = sym?.valueDeclaration;
    if (d && (ts.isFunctionDeclaration(d) || (ts.isMethodDeclaration(d) && !this.c.isOptionalStub(sym)) || (ts.isVariableDeclaration(d) && this.c.isModuleLevel(d) && this.c.isStaticArrow(d)))) return { c: '"function"', t: STRING };
    if (sym && sym.flags & ts.SymbolFlags.Class) return { c: '"function"', t: STRING };
    // `typeof (x as unknown as T)`: the assertion does not change the runtime value — look through it
    let inner: ts.Expression = node.expression;
    while (ts.isParenthesizedExpression(inner) || ts.isAsExpression(inner) || ts.isTypeAssertionExpression(inner)) inner = inner.expression;
    if (inner !== node.expression && !ts.isParenthesizedExpression(node.expression) || (inner !== node.expression && ts.isParenthesizedExpression(node.expression) && skipParens(node.expression) !== inner)) {
      return { c: `Js.TypeOf(${this.exAs(inner, OBJ)})`, t: STRING };
    }
    const e = this.exMaybe(node.expression);
    switch (e.t.k) {
      case 'double': case 'int': return { c: `Js.Comma(${this.conv(e, OBJ)}, "number")`.replace(/^Js\.Comma\(([A-Za-z_][A-Za-z0-9_.]*), "number"\)$/, '"number"'), t: STRING };
      case 'string': return { c: `(${e.c} == null ? "undefined" : "string")`, t: STRING };
      case 'bool': return { c: '"boolean"', t: STRING };
      case 'nullable': return { c: `(${e.c} == null ? "undefined" : ${csStr(e.t.t.k === 'bool' ? 'boolean' : 'number')})`, t: STRING };
      case 'fn': return { c: `(${e.c} == null ? "undefined" : "function")`, t: STRING };
      case 'null': return { c: '"undefined"', t: STRING };
      case 'obj': case 'tp': return { c: `Js.TypeOf(${this.conv(e, OBJ)})`, t: STRING };
      default:
        // a class as a value (an engine constructor held as its System.Type: `typeof window.AudioContext`)
        if (e.t.k === 'ext' && (e.t.name === '__clrtype' || e.t.name === 'System.Type')) return { c: `(${e.c} == null ? "undefined" : "function")`, t: STRING };
        return { c: `Js.TypeOf((object)(${e.c}))`, t: STRING };
    }
  }

  deleteExpr(node: ts.DeleteExpression): E {
    const target = skipParens(node.expression);
    if (ts.isElementAccessExpression(target)) {
      const ot0 = this.ct(this.typeAt(target.expression));
      const o = this.ex(target.expression);
      const ot = o.clrDyn || unNull(o.t).k === 'clr' ? OBJ : ot0;
      if (ot.k === 'rec') {
        const kt = this.ct(this.typeAt(target.argumentExpression));
        return { c: `${paren(o.c)}.delete(${kt.k === 'double' ? this.exAs(target.argumentExpression, DOUBLE) : this.strKey(target.argumentExpression)})`, t: BOOL };
      }
      this.c.fallback('delete on a non-record', node, 0);
      return { c: `JsDyn.Delete(${this.conv(o, OBJ)}, Js.ToStr(${this.exAs(target.argumentExpression, OBJ)}))`, t: BOOL };
    }
    if (ts.isPropertyAccessExpression(target)) {
      {
        // `delete (e as unknown as { draw?: unknown }).draw` on a class instance: the object itself (assertions are soft) —
        // a replaced method's own function is dropped (the prototype's shows again), anything else goes dynamic
        let inner: ts.Expression = target.expression;
        while (ts.isParenthesizedExpression(inner) || ts.isAsExpression(inner) || ts.isTypeAssertionExpression(inner) || ts.isNonNullExpression(inner)) inner = inner.expression;
        const it = unNull(this.ct(this.typeAt(inner)));
        if (inner !== target.expression && it.k === 'user' && it.ut.kind === 'class') {
          const ps = this.checker.getPropertyOfType(this.c.nonNullable(this.typeAt(inner)), target.name.text);
          const m = ps && this.c.reassignedMethods().has(ps) ? this.c.memberOf(it, this.typeAt(inner), target.name.text, node) : null;
          const io = this.ex(inner);
          if (m) return { c: `Js.Comma<bool>((${paren(this.conv(io, it))}.__slot_${m.cs.replace(/^@/, '')} = null), true)`, t: BOOL };
          if (!ps) return { c: `JsDyn.Delete(${this.conv(io, OBJ)}, ${csStr(target.name.text)})`, t: BOOL };
        }
      }
      const ot0 = this.ct(this.typeAt(target.expression));
      const o = this.ex(target.expression);
      const ot = o.clrDyn || unNull(o.t).k === 'clr' ? OBJ : ot0;
      if (ot.k === 'rec') return { c: `${paren(o.c)}.delete(${csStr(target.name.text)})`, t: BOOL };
      if (ot.k === 'user') {
        const m = this.c.memberOf(ot, this.typeAt(target.expression), target.name.text, node);
        if (m) return { c: `Js.Comma<bool>((${paren(this.conv(o, ot))}.${m.cs} = ${this.defaultNull(m.t)}), true)`, t: BOOL };
      }
      return { c: `JsDyn.Delete(${this.conv(o, OBJ)}, ${csStr(target.name.text)})`, t: BOOL };
    }
    this.c.error('unsupported delete target', node);
    return { c: 'true', t: BOOL };
  }

  /** JS adopts any object with a `then` method (a thenable); tsnet only adopts real promises — refuse the rest. */
  /** Can this (non-promise) value be a thenable — an object with a `then` method? (`await` / Promise.resolve adopt it) */
  isThenable(x: ts.Expression): boolean {
    const t = this.typeAt(x);
    for (const m of t.isUnion() ? t.types : [t]) {
      if (this.ct(m).k === 'promise') continue;
      if (m.getProperty('then')) return true;
    }
    return false;
  }

  awaitExpr(node: ts.AwaitExpression): E {
    const t = this.ct(this.typeAt(node));
    let e = this.ex(node.expression);
    const ut = unNull(e.t);
    if (ut.k === 'clr' && ut.name === 'System.Threading.Tasks.Task') {
      const pt: CT = { k: 'promise', t: ut.args[0] ?? OBJ };
      e = { c: this.conv(e, pt, node), t: pt };
    }
    if (!this.frame.isAsync) this.c.error('await outside an async function (top-level await is not supported)', node);
    if (e.t.k === 'promise') {
      // `await f()` where f returns `void | Promise<void>` (or an optional promise): undefined is awaited like JS (one tick)
      const tt = this.typeAt(node.expression);
      const maybeNot = tt.isUnion() && tt.types.some(m => m.flags & (ts.TypeFlags.Void | ts.TypeFlags.Undefined | ts.TypeFlags.Null) || this.ct(m).k !== 'promise');
      if (maybeNot) return { c: `(await (${e.c} ?? JsPromise.Resolve<${ctText(e.t.t)}>(default(${ctText(e.t.t)}))))`, t: e.t.t };
      return { c: `(await ${e.c})`, t: e.t.t };
    }
    // a thenable: adopted through its then(resolve, reject) (NewPromiseResolveThenableJob)
    if (this.isThenable(node.expression)) { const rt = t.k === 'void' ? OBJ : t; return { c: `(await JsPromise<${ctText(rt)}>.FromAny(${this.conv(e, OBJ)}))`, t: rt }; }
    // await of a non-promise: resolve then await (one microtask, like JS)
    return { c: `(await JsPromise.Resolve<${ctText(t.k === 'void' ? OBJ : t)}>(${this.conv(e, t.k === 'void' ? OBJ : t)}))`, t: t.k === 'void' ? OBJ : t };
  }

  // ── assignment ─────────────────────────────────────────────────────────────────────────────

  /** Null-aware read of a value-type array / record element (`arr.getN(i)`), or null when not such an element. */
  maybeRead(node: ts.Expression): string | null {
    let n = skipParens(node);
    while (ts.isNonNullExpression(n)) n = n.expression;
    if (ts.isElementAccessExpression(n)) {
      const e = this.elemAccess(n, true);
      return e.t.k === 'nullable' ? e.c : null;
    }
    if (ts.isPropertyAccessExpression(n)) {
      const ot = this.ct(this.typeAt(n.expression));
      if (ot.k === 'rec' && isValueType(ot.t)) return `${paren(this.exAs(n.expression, ot))}.getN(${csStr(n.name.text)})`;
    }
    return null;
  }

  /** An untyped storage slot (`rec[k]` of a Record<string, any>, or a property of an any-typed object). */
  slotOf(node: ts.Expression): { obj: string; key: string } | null {
    let n = skipParens(node);
    while (ts.isNonNullExpression(n)) n = n.expression;
    if (!ts.isPropertyAccessExpression(n) && !ts.isElementAccessExpression(n)) return null;
    if (n.flags & ts.NodeFlags.OptionalChain) return null;
    const ot = this.ct(this.typeAt(n.expression));
    const key = ts.isPropertyAccessExpression(n) ? csStr(n.name.text) : this.keyExpr(n.argumentExpression);
    if (ot.k === 'rec' && ot.t.k === 'obj') return { obj: `(object)${paren(this.ex(n.expression).c)}`, key };
    if (ot.k === 'obj') return { obj: this.exAs(n.expression, OBJ), key };
    return null;
  }

  /** An assignable target. */
  lvalue(node: ts.Expression): { c: string; t: CT; dyn?: boolean; dynSet?: (v: string) => string; dynUpdate?: (delta: number, prefix: boolean) => string; dynInit?: (v: string, falsy: boolean) => string; structSet?: (op: string, rhs: ts.Expression | null) => string } {
    let n = skipParens(node);
    // `(x as T) = v`, `x! = v`: the assignment targets x
    while (ts.isNonNullExpression(n) || ts.isParenthesizedExpression(n) || ts.isAsExpression(n) || ts.isTypeAssertionExpression(n) || ts.isSatisfiesExpression(n)) n = n.expression;
    if (ts.isIdentifier(n)) {
      const e = this.ident(n);
      return { c: e.c, t: e.t };
    }
    if (ts.isPropertyAccessExpression(n)) {
      {
        // `Sub.x = v` where x is a static of a base class: JS gives Sub its own property (the base keeps its value) — kept
        // in JsStatics (C# statics are shared); `this.x = v` in a static method called through a subclass goes through
        // the class value at run time (JsDyn)
        let cs = ts.isIdentifier(n.expression) ? this.symOf(n.expression) : undefined;
        if (cs && cs.flags & ts.SymbolFlags.Alias) { try { cs = this.checker.getAliasedSymbol(cs); } catch { } }
        const ps = this.symOf(n.name);
        const owner = ps?.valueDeclaration?.parent;
        if (cs && cs.flags & ts.SymbolFlags.Class && ps && ps.valueDeclaration && ts.isClassLike(owner!) && ts.getCombinedModifierFlags(ps.valueDeclaration) & ts.ModifierFlags.Static
            && !(ps.flags & ts.SymbolFlags.Accessor) && !cs.declarations?.includes(owner as ts.Declaration) && !this.c.nested.ofSymbol(cs)) {
          const x = this.c.types.utForDeclared(cs), a = (owner as ts.ClassLikeDeclaration).name ? this.c.types.utForDeclared(this.checker.getSymbolAtLocation((owner as ts.ClassLikeDeclaration).name!)!) : null;
          if (x && a) {
            const t = this.ct(this.checker.getTypeOfSymbol(ps));
            const read = `JsStatics.Get<${ctText(t)}>(typeof(${utTok(x, 'C')}), typeof(${utTok(a, 'C')}), ${csStr(n.name.text)}, ${utTok(a, 'C')}.${this.c.staticName(ps)})`;
            const tx = `typeof(${utTok(x, 'C')})`, key = csStr(n.name.text);
            return {
              c: read, t: OBJ, dyn: true,
              dynSet: (v) => `JsStatics.Set<${ctText(t)}>(${tx}, ${key}, JsDyn.Coerce<${ctText(t)}>(${v}))`,
              dynUpdate: (d, pre) => `Js.Comma(JsStatics.Set<${ctText(t)}>(${tx}, ${key}, JsDyn.Coerce<${ctText(t)}>(JsDyn.ToNumber(${read}) + ${d})), ${pre ? `JsDyn.ToNumber(${read})` : `JsDyn.ToNumber(${read}) - ${d}`})`,
              dynInit: (v, falsy) => `(${falsy ? `Js.Truthy(${read})` : `${read} != null`} ? (object)${read} : JsStatics.Set<${ctText(t)}>(${tx}, ${key}, JsDyn.Coerce<${ctText(t)}>(${v})))`,
            };
          }
        }
      }
      const ot = this.ct(this.typeAt(n.expression));
      const wb = this.structWriteBack(n, ot);
      if (wb) return wb;
      const e = this.propAccessCore(n, null);
      // (only when the assigned value may be undefined / null: a function stays a typed store)
      const par = n.parent && ts.isParenthesizedExpression(n.parent) ? n.parent.parent : n.parent;
      const rhs = par && ts.isBinaryExpression(par) && skipParens(par.left) === n ? par.right : null;
      const rty = rhs ? this.typeAt(rhs) : null;
      const UN = ts.TypeFlags.Undefined | ts.TypeFlags.Null | ts.TypeFlags.Any | ts.TypeFlags.Unknown | ts.TypeFlags.Void;
      const mayUndef = !rty || !!(rty.flags & UN) || (rty.isUnion() && rty.types.some(x => !!(x.flags & UN)));
      if (e.lv !== undefined && e.slotT && mayUndef) {
        // a replaceable method's slot: `o.m = undefined` hides the prototype's method (JsSlot), `o.m = f` replaces it
        const D = ctText(unNull(e.slotT));
        const lv = e.lv;
        return {
          c: e.c, t: OBJ, dyn: true,
          dynSet: (v) => `${lv} = global::BdvEngine.Js.JsSlot.Set<${D}>(${v})`,
          dynUpdate: () => `throw new JsError.TypeError("tsnet: arithmetic on a method")`,
          dynInit: (v, falsy) => `(${falsy ? `Js.Truthy(${e.c})` : `${e.c} != null`} ? (object)${e.c} : (${lv} = global::BdvEngine.Js.JsSlot.Set<${D}>(${v})))`,
        };
      }
      if (e.lv !== undefined) return { c: e.lv, t: e.lvT ?? e.t };
      if (e.matSet) {
        const gapThrow = (msg: string) => { const site = this.c.gap(msg, node, { kind: 'member', member: 'Mesh.material' }); return site ? `global::BdvEngine.Js.JsGaps.Throw<object>(${site}, ${csStr('tsnet: ' + msg)})` : 'null'; };
        return { c: e.c, t: OBJ, dyn: true, dynSet: e.matSet, dynUpdate: () => gapThrow('compound assignment of mesh.material'), dynInit: () => gapThrow('??= on mesh.material') };
      }
      if (e.clrRo) {
        // graceful gap (docs/TSNET.md §12): the write is evaluated and dropped (sloppy-mode JS on a non-writable property)
        const site = this.c.gap(`${e.clrRo} is read-only in the engine`, node, { kind: 'readonly', member: e.clrRo, text: v8Text(node) });
        if (!site) return { c: '_', t: e.t };
        const rd = this.conv(e, OBJ, node);
        return {
          c: e.c, t: OBJ, dyn: true,
          dynSet: (v) => `global::BdvEngine.Js.JsGaps.IgnoredWrite(${site}, ${v})`,
          dynUpdate: (d, pre) => `global::BdvEngine.Js.JsGaps.IgnoredWrite(${site}, JsDyn.ToNumber(${rd}) + ${pre ? d : 0})`,
          dynInit: (v) => `global::BdvEngine.Js.JsGaps.IgnoredWrite(${site}, (object)(${v}))`,
        };
      }
      if ((e.t.k === 'obj' && (ot.k === 'obj' || unNull(ot).k === 'fn' || e.dynProp || ((e.slot || e.dynSlot) && /^\s*(global::BdvEngine\.Js\.)?JsDyn\.Get(IC)?\(/.test(e.c)))) || (e.dynProp && e.slot && e.t.k !== 'obj')) {
        // (a typed dynamic read — a class intersection's extra number member — is written back dynamically too; so is a
        // member read dynamically off a dynamic engine value: `u.uSway.value.y = 1`)
        const sl = e.slot ?? e.dynSlot;
        const o = (e.clrDyn || e.t.k !== 'obj' || ot.k !== 'obj') && sl ? sl.obj : this.exAs(n.expression, OBJ);
        const key = csStr(n.name.text);
        return {
          c: e.c, t: OBJ, dyn: true,
          dynSet: (v) => `JsDyn.Set(${o}, ${key}, ${v})`,
          dynUpdate: (d, pre) => `JsDyn.Update(${o}, ${key}, ${d}, ${pre})`,
          dynInit: (v, falsy) => `JsDyn.${falsy ? 'InitFalsy' : 'InitNullish'}(${o}, ${key}, () => ${v})`,
        };
      }
      if (e.t.k === 'obj' && unNull(ot).k === 'rec') {
        // a `Record<string, any>` member: plain stores, read-modify-write (`d.sub++`, `d.n += 2`) through JsDyn
        const o = this.exAs(n.expression, OBJ);
        const key = csStr(n.name.text);
        return {
          c: e.c, t: OBJ, dyn: true,
          dynSet: (v) => `${e.c} = ${v}`,
          dynUpdate: (d, pre) => `JsDyn.Update(${o}, ${key}, ${d}, ${pre})`,
          dynInit: (v, falsy) => `JsDyn.${falsy ? 'InitFalsy' : 'InitNullish'}(${o}, ${key}, () => ${v})`,
        };
      }
      return { c: e.c, t: e.t };
    }
    if (ts.isElementAccessExpression(n)) {
      let ot = this.ct(this.typeAt(n.expression));
      // `(obj as Record<K, V>)[k] = v` on a typed object, a T's value (`revive<T>(target: T, …)`) or a dynamic one: write
      // the object itself (a converted copy would drop it)
      let oe: ts.Expression = n.expression;
      while (ts.isParenthesizedExpression(oe)) oe = oe.expression;
      if ((ts.isAsExpression(oe) || ts.isTypeAssertionExpression(oe)) && ot.k === 'rec') {
        const it = unNull(this.ct(this.typeAt(oe.expression)));
        if (it.k === 'user' || it.k === 'tp' || it.k === 'obj') ot = OBJ;
      }
      if (ot.k === 'obj' || ot.k === 'tp' || (ot.k === 'user' && !ts.isStringLiteralLike(n.argumentExpression))) {
        const o = (ts.isAsExpression(oe) || ts.isTypeAssertionExpression(oe)) && ot.k === 'obj' ? this.exAs(oe.expression, OBJ) : this.exAs(n.expression, OBJ);
        const k = this.ex(n.argumentExpression);
        const key = k.t.k === 'double' ? k.c : this.conv(k, OBJ);
        return {
          c: `JsDyn.Get(${o}, ${key})`, t: OBJ, dyn: true,
          dynSet: (v) => `JsDyn.Set(${o}, ${key}, ${v})`,
          dynUpdate: (d, pre) => `JsDyn.Update(${o}, ${key}, ${d}, ${pre})`,
          dynInit: (v, falsy) => `JsDyn.${falsy ? 'InitFalsy' : 'InitNullish'}(${o}, ${key}, () => ${v})`,
        };
      }
      const e = this.elemAccess(n, false);
      if (e.lv !== undefined) return { c: e.lv, t: e.lvT ?? e.t };
      if (e.t.k === 'obj' && unNull(ot).k === 'rec' && !/^JsDyn\.Get\(/.test(e.c)) {
        // `rec[k]++` on a `Record<string, any>`: read-modify-write through JsDyn (the key evaluated once)
        const o = this.exAs(n.expression, OBJ);
        const k = this.ex(n.argumentExpression);
        const key = k.t.k === 'double' ? k.c : this.conv(k, OBJ);
        return {
          c: e.c, t: OBJ, dyn: true,
          dynSet: (v) => `${e.c} = ${v}`,
          dynUpdate: (d, pre) => `JsDyn.Update(${o}, ${key}, ${d}, ${pre})`,
          dynInit: (v, falsy) => `JsDyn.${falsy ? 'InitFalsy' : 'InitNullish'}(${o}, ${key}, () => ${v})`,
        };
      }
      if (/^JsDyn\.Get\(/.test(e.c)) {
        // an engine object written by a computed key (`euler[axis] = v`, `obj.userData[k] = v`): by name at run time
        const o = this.exAs(n.expression, OBJ);
        const k = this.ex(n.argumentExpression);
        const key = k.t.k === 'double' ? k.c : this.conv(k, OBJ);
        return {
          c: `JsDyn.Get(${o}, ${key})`, t: OBJ, dyn: true,
          dynSet: (v) => `JsDyn.Set(${o}, ${key}, ${v})`,
          dynUpdate: (d, pre) => `JsDyn.Update(${o}, ${key}, ${d}, ${pre})`,
          dynInit: (v, falsy) => `JsDyn.${falsy ? 'InitFalsy' : 'InitNullish'}(${o}, ${key}, () => ${v})`,
        };
      }
      return { c: e.c, t: e.t };
    }
    this.c.error('unsupported assignment target', node);
    return { c: '_', t: OBJ };
  }

  /** `o.P.F` where P is a property (C# or a TS accessor) holding a struct (`this.Position.X`): C# would modify a copy
   * (CS1612), JS modifies the object — so the struct is read, changed and written back (JsStruct.Set with static lambdas).
   * `structSet(op, rhs)` emits `F op= rhs` (`=` / an arithmetic operator; rhs null = ±1 for ++ / --). */
  structWriteBack(n: ts.PropertyAccessExpression, ot: CT): { c: string; t: CT; structSet: (op: string, rhs: ts.Expression | null) => string } | null {
    const st = unNull(ot);
    if (st.k !== 'clr' || !st.value || this.clr.api.types.get(this.clr.fullOf(st) ?? '')?.kind !== 'struct') return null;
    const inner = skipParens(n.expression);
    if (!ts.isPropertyAccessExpression(inner)) {
      if (ts.isCallExpression(inner)) { this.c.error(`'${n.name.text}' of a struct returned by a call is a copy: store the value in a local, change it, then use the local`, n); return { c: '_', t: OBJ, structSet: () => 'default' }; }
      return null;
    }
    const ie = this.ex(inner);
    if (!ie.propRead) return null;
    const S = ctText(st);
    const me = this.clr.get({ c: '__s', t: st }, null, n.name.text, n);
    const fm = /^\(?__s\)?\.([A-Za-z_@][A-Za-z0-9_]*)$/.exec(me.c);
    if (!fm || me.lv === undefined) { this.c.error(`'${n.name.text}' of ${this.desc(st)} cannot be assigned`, n); return { c: '_', t: OBJ, structSet: () => 'default' }; }
    const F = fm[1];
    const ft = me.t;
    const member = ie.propRead.member;
    const recvT = ie.propRead.recvT;
    const read = `${paren(ie.c)}.${F}`;
    return {
      c: read, t: ft,
      structSet: (op, rhs) => {
        let V: CT, mut: string, val: string;
        if (op === '=') { V = ft; val = this.exAs(rhs!, ft); mut = `__s.${F} = __v`; }
        else {
          V = DOUBLE;
          val = rhs ? this.numOf(rhs) : '1d';
          mut = `__s.${F} = ${this.conv({ c: `${op === '%' ? 'Js.Mod(' : '('}(double)__s.${F}${op === '%' ? ', ' : ` ${op} `}__v)`, t: DOUBLE }, ft)}`;
        }
        const mutL = `static (ref ${S} __s, ${ctText(V)} __v) => ${mut}`;
        if (recvT === null) return `global::BdvEngine.Js.JsStruct.SetStatic<${S}, ${ctText(V)}>(static () => ${ie.propRead!.recv}.${member}, static (${S} __n) => ${ie.propRead!.recv}.${member} = __n, ${mutL}, ${val})`;
        const O = ctText(recvT);
        return `global::BdvEngine.Js.JsStruct.Set<${O}, ${S}, ${ctText(V)}>(${ie.propRead!.recv}, static (${O} __o) => __o.${member}, static (${O} __o, ${S} __n) => __o.${member} = __n, ${mutL}, ${val})`;
      },
    };
  }

  /** `engineObj.method = fn` (an own function shadowing an engine method: `o.raycast = () => {}`): the engine exposes
   * `methodOverride` for the methods scripts replace per object. */
  clrMethodOverride(L: ts.Expression, right: ts.Expression): E | null {
    if (!ts.isPropertyAccessExpression(L)) return null;
    const rt = unNull(this.ct(this.typeAt(L.expression)));
    if (rt.k !== 'clr') return null;
    const full = this.clr.fullOf(rt);
    if (!full || !this.clr.api.members(full, L.name.text).some(m => m.k === 'method' && !m.st)) return null;
    const ov = this.clr.api.members(full, L.name.text + 'Override').find(m => (m.k === 'field' || m.k === 'prop') && !m.st && !m.ro);
    if (!ov) return null;
    const t = this.clr.memberCt(ov);
    return { c: `(${paren(this.ex(L.expression).c)}.${L.name.text}Override = ${this.exAs(right, t)})`, t };
  }

  /** `obj.method = fnWithThis [as …]`: JS calls it as obj.method(…), so `this` is obj. */
  methodAssign(node: ts.BinaryExpression, L: ts.Expression): E | null {
    {
      // `C.prototype.m = function (this: C, …) {…}`: the class-wide slot (decls.protoPatch); `this` is the instance the
      // method is called on (JsThis), not the prototype
      const pp = this.c.protoClassOf(L);
      const ut = pp ? this.c.types.utForDeclared(pp.cls) : null;
      if (pp && ut) {
        const FnT = this.c.protoFnCt(pp.cls, pp.name);
        return { c: `(${utTok(ut, 'C')}.__proto_${csId(pp.name).replace(/^@/, '')} = ${this.exAs(node.right, FnT)})`, t: FnT };
      }
    }

      let r: ts.Expression = node.right;
      while (ts.isParenthesizedExpression(r) || ts.isAsExpression(r) || ts.isTypeAssertionExpression(r)) r = (r as any).expression;
      const rs = ts.isIdentifier(r) ? this.symOf(r) : undefined;
      const fd = rs?.valueDeclaration;
      if (fd && ts.isFunctionDeclaration(fd) && thisParam(fd) && ts.isPropertyAccessExpression(L)) {
        // `obj.method = fnWithThis`: JS calls it as obj.method(…), so `this` is obj
        const recv = this.ex(L.expression);
        const tv = this.tmp('rv');
        const lv = this.lvalue(L);
        const ft = unNull(lv.t);
        if (ft.k !== 'fn') { this.c.error('a function with a `this` parameter assigned to a non-function member', node); return { c: 'null', t: OBJ }; }
        const own = { ...(this.c.types.sigCt(this.checker.getSignatureFromDeclaration(fd)!) as { k: 'fn'; params: CT[]; ret: CT }) };
        const ep = this.c.engineCallbackParams().get(rs!);
        if (ep) own.params = own.params.map((p, i) => ep[i] && unNull(ep[i]).k === 'clr' && (p.k === 'user' || p.k === 'obj') ? unNull(ep[i]) : p);
        const ps = ft.params.map(() => this.tmp('a'));
        const thisT = this.ct(this.checker.getTypeAtLocation(thisParam(fd)!));
        const args = own.params.map((p, i) => i < ps.length ? this.conv({ c: ps[i], t: ft.params[i] }, p) : this.defaultNull(p));
        const call = `${this.symRef(rs!, r).c}(${[this.conv({ c: tv, t: recv.t }, thisT), ...args].join(', ')})`;
        const body = ft.ret.k === 'void' ? (own.ret.k === 'void' ? call : `{ _ = ${call}; }`) : this.conv({ c: call, t: own.ret }, ft.ret);
        const lam = `(${ctText(ft)})((${ft.params.map((p, i) => `${ctText(p)} ${ps[i]}`).join(', ')}) => ${body})`;
        return { c: `(${recv.c} is var ${tv} ? (${lv.c.replace(recv.c, tv)} = ${lam}) : null)`, t: lv.t };
      }
      // `obj.m = function (this: T, …) { … this … }`: JS calls it as obj.m(…), so `this` is obj — bound to the receiver
      // when the function is created (the receiver expression has no side effects, so the assignment can read it again)
      if (ts.isFunctionExpression(r) && !this.boundThis.has(r) && (thisParam(r) || this.usesThis(r.body))
        && (ts.isPropertyAccessExpression(L) || ts.isElementAccessExpression(L)) && pureRef(L.expression)) {
        const recv = this.ex(L.expression);
        const tv = this.tmp('rv');
        const tp = thisParam(r);
        const thisCt = tp ? this.ct(this.checker.getTypeAtLocation(tp)) : recv.t;
        this.boundThis.set(r, { ref: this.conv({ c: tv, t: recv.t }, thisCt), ct: thisCt });
        const a = this.assign(node);
        return { c: `(${recv.c} is var ${tv} ? ${a.c} : default)`, t: a.t };
      }
    return null;
  }

  assign(node: ts.BinaryExpression): E {
    const L = skipParens(node.left);
    if (ts.isArrayLiteralExpression(L) || ts.isObjectLiteralExpression(L)) return this.destructAssign(L, node.right);
    // `console.error = (...a) => { …; orig(...a); }`: later console.error(…) calls run the replacement
    if (ts.isPropertyAccessExpression(L) && ts.isIdentifier(L.expression) && L.expression.text === 'console' && !!this.symOf(L.expression) && this.c.types.isLibSymbol(this.symOf(L.expression)!)
        && ['log', 'error', 'warn', 'info', 'debug', 'trace'].includes(L.name.text)) {
      const ft: CT = { k: 'fn', params: [{ k: 'arr', t: OBJ }], ret: VOID, rest: true };
      return { c: `JsConsole.SetFn(${csStr(L.name.text)}, ${this.exAs(node.right, ft)})`, t: ft };
    }
    // `Math.random = seeded` (a game swapping in its own generator): every Math.random() call uses it
    if (ts.isPropertyAccessExpression(L) && L.name.text === 'random' && ts.isIdentifier(L.expression) && L.expression.text === 'Math' && !!this.symOf(L.expression) && this.c.types.isLibSymbol(this.symOf(L.expression)!))
      return { c: `(global::BdvEngine.Three.JsMath.RandomFn = ${this.exAs(node.right, { k: 'fn', params: [], ret: DOUBLE })})`, t: { k: 'fn', params: [], ret: DOUBLE } };
    const fsh = this.fieldShadow(node.left);
    if (fsh) return { c: `Js.Store(ref ${this.fieldRef(node.left)}, ${fsh} = ${this.exAs(node.right, INT)})`, t: INT };
    const tst = this.typedStore(L, node.right, valueUnused(node));
    if (tst) return tst;
    { const ma = this.methodAssign(node, L); if (ma) return ma; }
    { const mo = this.clrMethodOverride(L, node.right); if (mo) return mo; }
    const lv = this.lvalue(node.left);
    const tsL = this.typeAt(node.left);
    if (lv.dyn) return { c: lv.dynSet!(this.exAs(node.right, OBJ, tsL)), t: OBJ };
    if (lv.structSet) return { c: lv.structSet('=', node.right), t: lv.t };
    const v = this.exAs(node.right, lv.t, tsL);
    return { c: `(${lv.c} = ${v})`, t: lv.t };
  }

  /** `ta[i] = …` on a typed array at an int index, storing an int value (`SetI`: no double round trip, no ToInt32
   * slow path) or an element of a typed array of the same type at an int index (`Move`: the element as is). */
  typedStore(L: ts.Expression, R: ts.Expression, unused: boolean): E | null {
    if (!this.c.ints || !ts.isElementAccessExpression(L) || L.questionDotToken || L.flags & ts.NodeFlags.OptionalChain) return null;
    const typedName = (e: ts.Expression): string | null => {
      const t = unNull(this.ct(this.typeAt(e)));
      return t.k === 'ext' && TYPED_STORE.has(t.name) ? t.name : null;
    };
    const tn = typedName(L.expression);
    if (!tn || !fits32(this.intRange(L.argumentExpression))) return null;
    const r = skipParens(R);
    const srcIsTyped = ts.isElementAccessExpression(r) && !r.questionDotToken && !(r.flags & ts.NodeFlags.OptionalChain) && typedName(r.expression) === tn && fits32(this.intRange(r.argumentExpression));
    if (!srcIsTyped && !fits32(this.intRange(R))) return null;
    const o = paren(this.ex(L.expression).c);
    const i = this.intOf(L.argumentExpression)!;
    if (srcIsTyped) {
      const ra = r as ts.ElementAccessExpression;
      const src = this.ex(ra.expression).c;
      // the assignment's value is the element read: undefined when out of range (MoveN), NaN never observed (Move)
      return { c: `${o}.${unused ? 'Move' : 'MoveN'}(unchecked((uint)${paren(i)}), ${src}, unchecked((uint)${paren(this.intOf(ra.argumentExpression)!)}))`, t: unused ? DOUBLE : nullable(DOUBLE) };
    }
    return { c: `${o}.SetI(unchecked((uint)${paren(i)}), ${this.intOf(R)!})`, t: INT };
  }

  compound(node: ts.BinaryExpression, want: CT | null = null): E {
    const op = node.operatorToken.kind;
    const fsh = this.fieldShadow(node.left);
    if (fsh) {
      const cop: Record<number, string> = { [SK.PlusEqualsToken]: '+=', [SK.MinusEqualsToken]: '-=', [SK.AsteriskEqualsToken]: '*=', [SK.PercentEqualsToken]: '%=' };
      const bop: Record<number, string> = { [SK.BarEqualsToken]: '|=', [SK.AmpersandEqualsToken]: '&=', [SK.CaretEqualsToken]: '^=', [SK.LessThanLessThanEqualsToken]: '<<=', [SK.GreaterThanGreaterThanEqualsToken]: '>>=' };
      const rhs = cop[op] ? this.intOf(node.right) ?? `((int)(${this.numOf(node.right)}))` : bop[op] ? this.i32(node.right) : null;
      if (rhs !== null) return { c: `Js.Store(ref ${this.fieldRef(node.left)}, ${fsh} ${cop[op] ?? bop[op]} ${rhs})`, t: INT };
    }
    const lv = this.lvalue(node.left);
    const lt = unNull(lv.t);
    {
      const aop: Record<number, string> = { [SK.PlusEqualsToken]: '+', [SK.MinusEqualsToken]: '-', [SK.AsteriskEqualsToken]: '*', [SK.SlashEqualsToken]: '/', [SK.PercentEqualsToken]: '%' };
      if (lv.structSet) {
        if (aop[op] && (lt.k === 'double' || lt.k === 'int' || (lt.k === 'clr' && CLR_NUMERIC.has(lt.name)))) return { c: lv.structSet(aop[op], node.right), t: lv.t };
        this.c.error('this compound assignment of a struct member read through a property is not supported (assign the member)', node);
        return { c: 'default', t: OBJ };
      }
      // an engine number (float, long…): computed in double like JS, stored back converted (C# has no implicit narrowing)
      if (lt.k === 'clr' && CLR_NUMERIC.has(lt.name) && aop[op] && lv.t.k !== 'nullable') {
        const cur = this.numOfE({ c: lv.c, t: lt }, node.left);
        const r = aop[op] === '%' ? `Js.Mod(${cur}, ${this.numOf(node.right)})` : `(${cur} ${aop[op]} ${this.numOf(node.right)})`;
        return { c: `(${lv.c} = (${lt.name})${r})`, t: lv.t };
      }
    }
    if (lv.dyn) {
      const cur = lv.c;
      if (op === SK.QuestionQuestionEqualsToken || op === SK.BarBarEqualsToken) {
        // created value typed by the enclosing assertion when there is one: (o.k ??= {}) as Record<…>
        const v = want ? this.conv({ c: this.exAs(node.right, want), t: want }, OBJ) : this.exAs(node.right, OBJ);
        const r = lv.dynInit!(v, op === SK.BarBarEqualsToken);
        return want ? { c: this.conv({ c: r, t: OBJ }, want, node), t: want } : { c: r, t: OBJ };
      }
      const opName: Record<number, string> = { [SK.PlusEqualsToken]: 'Add', [SK.MinusEqualsToken]: 'Sub', [SK.AsteriskEqualsToken]: 'Mul', [SK.SlashEqualsToken]: 'Div', [SK.PercentEqualsToken]: 'Mod' };
      if (opName[op]) return { c: lv.dynSet!(`JsDyn.${opName[op]}(${cur}, ${this.exAs(node.right, OBJ)})`), t: OBJ };
      this.c.error('unsupported compound assignment on a dynamic value', node);
      return { c: 'null', t: OBJ };
    }
    if (lv.t.k === 'obj') {
      const opName: Record<number, string> = { [SK.PlusEqualsToken]: 'Add', [SK.MinusEqualsToken]: 'Sub', [SK.AsteriskEqualsToken]: 'Mul', [SK.SlashEqualsToken]: 'Div', [SK.PercentEqualsToken]: 'Mod' };
      if (opName[op]) { this.c.fallback('compound assignment on an any-typed value', node, 0); return { c: `(${lv.c} = JsDyn.${opName[op]}(${lv.c}, ${this.exAs(node.right, OBJ)}))`, t: OBJ }; }
    }
    if (lt.k === 'int') {
      // an int local: IntInfer proved the result stays an int32
      const cop: Record<number, string> = { [SK.PlusEqualsToken]: '+=', [SK.MinusEqualsToken]: '-=', [SK.AsteriskEqualsToken]: '*=', [SK.PercentEqualsToken]: '%=' };
      const bop: Record<number, string> = { [SK.BarEqualsToken]: '|=', [SK.AmpersandEqualsToken]: '&=', [SK.CaretEqualsToken]: '^=', [SK.LessThanLessThanEqualsToken]: '<<=', [SK.GreaterThanGreaterThanEqualsToken]: '>>=' };
      if (cop[op]) { const r = this.intOf(node.right) ?? `((int)(${this.numOf(node.right)}))`; return { c: `(${lv.c} ${cop[op]} ${r})`, t: INT }; }
      if (bop[op]) return { c: `(${lv.c} ${bop[op]} ${this.i32(node.right)})`, t: INT };
    }
    switch (op) {
      case SK.PlusEqualsToken:
        if (lt.k === 'string') return { c: `(${lv.c} += ${this.toStr(this.ex(node.right), this.typeAt(node.right))})`, t: STRING };
        if (lt.k === 'double') return { c: `(${lv.c} += ${this.numOf(node.right)})`, t: lv.t };
        break;
      case SK.MinusEqualsToken: return { c: `(${lv.c} -= ${this.numOf(node.right)})`, t: lv.t };
      case SK.AsteriskEqualsToken: return { c: `(${lv.c} *= ${this.numOf(node.right)})`, t: lv.t };
      case SK.SlashEqualsToken: return { c: `(${lv.c} /= ${this.numOf(node.right)})`, t: lv.t };
      case SK.PercentEqualsToken: return { c: `(${lv.c} %= ${this.numOf(node.right)})`, t: lv.t };
      case SK.AsteriskAsteriskEqualsToken: return { c: `(${lv.c} = global::BdvEngine.Three.JsMath.pow(${this.conv({ c: lv.c, t: lv.t }, DOUBLE)}, ${this.numOf(node.right)}))`, t: DOUBLE };
      case SK.AmpersandEqualsToken: return this.bitAssign(lv, 'BitAnd', node);
      case SK.BarEqualsToken: return this.bitAssign(lv, 'BitOr', node);
      case SK.CaretEqualsToken: return this.bitAssign(lv, 'BitXor', node);
      case SK.LessThanLessThanEqualsToken: return this.bitAssign(lv, 'Shl', node);
      case SK.GreaterThanGreaterThanEqualsToken: return this.bitAssign(lv, 'Shr', node);
      case SK.GreaterThanGreaterThanGreaterThanEqualsToken: return this.bitAssign(lv, 'Ushr', node);
      case SK.QuestionQuestionEqualsToken: {
        if (isValueType(lv.t)) {
          // a value-type element of an array / record: "missing" is undefined → assign
          const mb = this.maybeRead(node.left);
          if (mb) { const tv = this.tmp('q'); return { c: `(${mb} is ${ctText(lv.t)} ${tv} ? ${tv} : (${lv.c} = ${this.exAs(node.right, lv.t)}))`, t: lv.t }; }
          // a number member that may be missing (a literal / JSON / type hole left it out) reads as NaN: assign then
          if (lv.t.k === 'double' && this.isMemberRead(node.left)) return { c: `(double.IsNaN(${lv.c}) ? (${lv.c} = ${this.exAs(node.right, DOUBLE)}) : ${lv.c})`, t: DOUBLE };
          const gt = this.goneTest(node.left);
          if (gt) return { c: `(${gt} ? (${lv.c} = ${this.exAs(node.right, lv.t)}) : ${lv.c})`, t: lv.t };
          return { c: lv.c, t: lv.t };
        }
        if (lv.t.k === 'nullable' && this.mayBeNullish(node.right)) return { c: `(${lv.c} ??= ${this.exAs(node.right, lv.t)})`, t: lv.t };
        return { c: `(${lv.c} ??= ${this.exAs(node.right, lv.t.k === 'nullable' ? lv.t.t : lv.t)})`, t: lv.t.k === 'nullable' ? lv.t.t : lv.t };
      }
      case SK.BarBarEqualsToken: {
        const t = this.truthy({ c: lv.c, t: lv.t });
        return { c: `(${t} ? ${lv.c} : (${lv.c} = ${this.exAs(node.right, lv.t)}))`, t: lv.t };
      }
      case SK.AmpersandAmpersandEqualsToken: {
        const t = this.truthy({ c: lv.c, t: lv.t });
        return { c: `(!${paren(t)} ? ${lv.c} : (${lv.c} = ${this.exAs(node.right, lv.t)}))`, t: lv.t };
      }
    }
    this.c.error('unsupported compound assignment', node);
    return { c: lv.c, t: lv.t };
  }
  bitAssign(lv: { c: string; t: CT }, fn: string, node: ts.BinaryExpression): E {
    // NOTE: the target expression is evaluated twice (fine for locals / fields; flagged for complex targets)
    if (!/^[A-Za-z_@][A-Za-z0-9_.@]*$/.test(lv.c)) this.c.warn('compound bitwise assignment on a complex target evaluates it twice', node);
    return { c: `(${lv.c} = Js.${fn}(${this.conv({ c: lv.c, t: lv.t }, DOUBLE)}, ${this.numOf(node.right)}))`, t: DOUBLE };
  }

  destructAssign(pat: ts.ArrayLiteralExpression | ts.ObjectLiteralExpression, right: ts.Expression): E {
    // ([a, b] = [b, a]) and ({ x, y } = obj) as an expression: emit via a lambda-free sequence helper
    const src = this.ex(right);
    const tv = this.tmp('d');
    const assigns: string[] = [];
    const srcT = this.typeAt(right);
    if (ts.isArrayLiteralExpression(pat)) {
      pat.elements.forEach((el, i) => {
        if (ts.isOmittedExpression(el)) return;
        if (ts.isSpreadElement(el)) { this.c.error('rest element in destructuring assignment is not supported', el); return; }
        const target = ts.isBinaryExpression(el) && el.operatorToken.kind === SK.EqualsToken ? el.left : el;
        const lv = this.lvalue(target);
        const elT = src.t.k === 'arr' ? src.t.t : OBJ;
        let v = `${tv}[${i}d]`;
        assigns.push(`(${lv.c} = ${this.conv({ c: v, t: elT }, lv.t, el)})`);
      });
    } else {
      for (const p of pat.properties) {
        if (ts.isShorthandPropertyAssignment(p)) {
          const lv = this.lvalue(p.name);
          const m = src.t.k === 'user' ? this.c.memberOf(src.t, srcT, p.name.text, p) : null;
          if (m) assigns.push(`(${lv.c} = ${this.conv({ c: `${tv}.${m.cs}`, t: m.t }, lv.t, p)})`);
          else this.c.error('unsupported destructuring assignment', p);
        } else if (ts.isPropertyAssignment(p) && ts.isIdentifier(p.name)) {
          const lv = this.lvalue(p.initializer);
          const m = src.t.k === 'user' ? this.c.memberOf(src.t, srcT, p.name.text, p) : null;
          if (m) assigns.push(`(${lv.c} = ${this.conv({ c: `${tv}.${m.cs}`, t: m.t }, lv.t, p)})`);
          else this.c.error('unsupported destructuring assignment', p);
        } else this.c.error('unsupported destructuring assignment', p);
      }
    }
    let seq = tv;
    for (const a of [...assigns].reverse()) seq = `Js.Comma((object)${a}, ${seq})`;
    return { c: `(${src.c} is var ${tv} ? ${seq} : ${tv})`, t: src.t };
  }

  // ── literals ───────────────────────────────────────────────────────────────────────────────

  arrLit(node: ts.ArrayLiteralExpression, want: CT | null): E {
    let t = want && (want.k === 'arr') ? want : null;
    if (!t && want && want.k === 'obj') {
      // a dynamic context (a JSON-like union type): type the array by the contextual union's array member
      const ctx = this.checker.getContextualType(node);
      const ms = (ctx ? (ctx.isUnion() ? ctx.types : [ctx]) : []).filter(m => this.checker.isArrayType(m) || this.checker.isTupleType(m));
      // (the constituent the literal is: `[0.8, 0.8, 0.8]` for `C3 | C3[]` is the C3 tuple, not an array of C3)
      const nt = this.typeAt(node);
      const fit = ms.find(m => { try { return this.checker.isTypeAssignableTo(nt, m); } catch { return false; } });
      for (const m of fit ? [fit, ...ms] : ms) { const a = this.ct(m); if (a.k === 'arr') { t = a; break; } }
    }
    // (an array where an iterable is wanted — `taken: Iterable<string> = []` — has the iterable's element type)
    if (!t && want && want.k === 'iter' && want.t.k !== 'void') t = { k: 'arr', t: want.t };
    if (!t) {
      const nat = this.ct(this.typeAt(node));
      t = nat.k === 'arr' ? nat : (want && want.k === 'iter' ? { k: 'arr', t: want.t } as any : { k: 'arr', t: OBJ });
    }
    const el = (t as { k: 'arr'; t: CT }).t;
    const elText = ctText(el);
    if (node.elements.length === 0) return { c: `new JsArray<${elText}>()`, t: t! };
    // tuple contextual typing: element-wise TS types
    if (node.elements.some(e => ts.isSpreadElement(e))) {
      let s = `new JsArray<${elText}>()`;
      for (const e of node.elements) {
        if (ts.isSpreadElement(e)) s += `.__addAll(${this.iterOf(this.ex(e.expression), e.expression, el)})`;
        else s += `.__add(${this.exAs(e, el)})`;
      }
      return { c: s, t: t! };
    }
    return { c: `JsArray<${elText}>.Of(${node.elements.map(e => ts.isOmittedExpression(e) ? this.defaultNull(el) : this.exAs(e, el)).join(', ')})`, t: t! };
  }

  objLit(node: ts.ObjectLiteralExpression, want: CT | null): E {
    if (want && unNull(want).k === 'clr') return { c: this.clr.objToClr(node, unNull(want)), t: unNull(want) };
    let target: CT | null = want && (want.k === 'user' || want.k === 'rec' || want.k === 'obj') ? want : null;
    if (want && want.k === 'nullable') target = null;
    const natT = this.typeAt(node);
    if (!target || (target.k === 'user' && target.ut.kind !== 'iface')) {
      // contextual type: a union → pick the constituent this literal satisfies
      // (a literal spread into another literal has only its own keys: ignore the outer literal's contextual type)
      let sp: ts.Node = node.parent;
      while (ts.isParenthesizedExpression(sp)) sp = sp.parent;
      const ctxT = ts.isSpreadAssignment(sp) ? undefined : this.checker.getContextualType(node);
      let picked: ts.Type | null = null;
      if (ctxT) {
        const nn = this.c.nonNullable(ctxT);
        if (nn.isUnion()) {
          for (const m of nn.types) {
            if ((this.checker as any).isTypeAssignableTo(natT, m)) { picked = m; break; }
          }
        } else picked = nn;
      }
      const ct = picked ? this.ct(picked) : this.ct(natT);
      if (ct.k === 'user' && ct.ut.kind === 'union') {
        // literal for a union: use its own shape
        target = this.ct(natT);
      } else target = ct;
      if (target.k === 'user' && target.ut.kind === 'class') {
        // structural typing: the literal is a plain object that has the class's members — an instance of the class's
        // duck subclass over it (fields copied; methods call the literal's functions; instanceof is false)
        if (this.c.literalClass(node) && this.c.isDuck(target.ut)) return { c: `${utTok(target.ut, 'C')}.__Duck.__Make(${this.dynObjLit(node).c})`, t: target };
        this.c.error('object literal assigned to a generic, abstract or function-local class type (use new)', node); return { c: 'null', t: target };
      }
    }
    if (target.k === 'user' && target.ut.kind === 'union') target = this.ct(natT);
    // an array or string spread in (`{ ...[a, b], k }`): its index keys are only known at run time — a dynamic object
    if (target.k === 'user' && node.properties.some(p => ts.isSpreadAssignment(p) && this.c.types.arrayLikeSpread(p.expression))) return this.dynObjLit(node);
    if (target.k === 'clr') return { c: this.clr.objToClr(node, target), t: target };
    // `{ value: x }` in a dynamic context (`(mat.uniforms as any).uFoo = { value: 1 }`): its shape's class — an engine
    // Uniform (finalize), so three holds this very object
    if (target.k === 'obj' && node.properties.length === 1 && ts.isPropertyAssignment(node.properties[0]) && this.propName(node.properties[0].name) === 'value') {
      const nat = this.ct(natT);
      if (nat.k === 'user' && nat.ut.kind === 'iface') target = nat;
    }
    if (target.k === 'obj') return this.dynObjLit(node);
    if (target.k === 'rec') return this.recLit(node, target);
    // `{} as number` (a TS-legal assertion to a primitive / function type): at run time it is still an object
    if (target.k === 'double' || target.k === 'string' || target.k === 'bool' || target.k === 'fn' || (target.k === 'nullable' && unNull(target).k !== 'user')) return this.dynObjLit(node);
    if (target.k === 'tp') return this.genericSpreadLit(node, target);
    if (target.k === 'iter') return this.iterLit(node, target);
    if (target.k === 'ext' && target.name === 'JsIterResult') return this.iterResultLit(node, target);
    if (target.k !== 'user') { this.c.error(`object literal of type ${this.desc(target)}`, node); return { c: 'null', t: OBJ }; }
    return this.c.emitObjectLiteral(this, node, target);
  }

  /** A class expression evaluated at run time (nested.ts): a new class value. */
  nestedClassExpr(ce: ts.ClassExpression): E {
    const nc = this.c.nested.info(ce);
    if (!nc) { this.c.error('class expression', ce); return { c: 'null', t: OBJ }; }
    return { c: this.newClassValue(nc, ce), t: { k: 'ext', name: nc.cvClass } };
  }

  /** Environments this emitter made (`var __envK = new __EnvK();` at the start of a function body). */
  envMade = new Set<number>();
  /** Locals stored in an environment (declared by makeEnv; their declarations assign the field). */
  envDeclared = new Set<ts.Symbol>();
  /** The environment of function `fn` (nested.ts), made at the start of its body: captured parameters copied in, captured
   *  locals mapped to its fields. */
  makeEnv(fn: ts.Node, w: Writer) {
    const env = this.c.nested.env(fn);
    if (!env || this.envMade.has(env.id)) return;
    this.envMade.add(env.id);
    w.line(`var ${env.local} = new global::${env.ns}.${env.cls}();`);
    for (const [sym] of env.vars) {
      const r = this.c.nested.envOf(sym)!;
      const ref = `${env.local}.${r.field}`;
      const d = sym.valueDeclaration ?? sym.declarations![0];
      const prev = this.names.get(sym);
      if (prev !== undefined && (ts.isParameter(d) || ts.isBindingElement(d) || ts.isFunctionDeclaration(d))) {
        // a parameter (or a local function, as a delegate): its value goes into the environment
        w.line(`${ref} = ${ts.isFunctionDeclaration(d) ? `(${ctText(r.ct)})${prev}` : this.conv({ c: prev, t: this.ctOverride.get(sym) ?? this.localCt(sym, d) }, r.ct)};`);
      }
      this.names.set(sym, ref);
      this.ctOverride.set(sym, r.ct);
      this.envDeclared.add(sym);
    }
  }
  /** C# reference to an environment from here: the local that made it, else through the class value of the nested class
   *  around `node` (which keeps the environments of its enclosing functions). */
  envRef(env: import('./nested.ts').FnEnv, node: ts.Node): string {
    if (this.envMade.has(env.id)) return env.local;
    const around = this.c.nested.classAround(node);
    if (around && around.envs.includes(env)) return `${around.cv}.${env.local}`;
    this.c.error('internal: environment not reachable here', node);
    return 'null';
  }
  /** `new N__Class(environments…, base class value)`: one evaluation of a nested class. */
  newClassValue(nc: import('./nested.ts').NestedClass, node: ts.Node): string {
    const args = nc.envs.map(e => this.envRef(e, node));
    if (nc.baseNested) {
      const ext = nc.cls.heritageClauses!.find(h => h.token === SK.ExtendsKeyword)!.types[0].expression;
      args.push(this.exAs(ext, { k: 'ext', name: nc.baseNested.cvClass }));
    } else {
      const ext = nc.cls.heritageClauses?.find(h => h.token === SK.ExtendsKeyword)?.types[0].expression;
      let bs = ext ? this.symOf(ext) : undefined;
      if (bs && bs.flags & ts.SymbolFlags.Alias) { try { bs = this.checker.getAliasedSymbol(bs); } catch { } }
      if (ext && !(bs && (bs.flags & ts.SymbolFlags.Class || this.c.valueAlias(bs)?.kind === 'class')))
        this.c.error('a class extending a value only known at run time (a mixin of a class parameter) is not supported', ext);
    }
    return `new ${nc.cvClass}(${args.join(', ')})`;
  }
  /** A mixin class evaluated (`return class extends Base { … }`): the spec compiled for the class Base holds (mixins.ts). */
  mixinValue(cls: ts.ClassLikeDeclaration): E {
    const m = this.c.mixins.mixinOf(cls)!;
    const ext = cls.heritageClauses!.find(h => h.token === SK.ExtendsKeyword)!.types[0].expression;
    const pairs = this.c.mixins.specsOf(cls).map(sp => `typeof(${utTok(sp.base, 'C')}), typeof(${utTok(sp.ut, 'C')})`);
    void m;
    return { c: `global::BdvEngine.Js.JsMixins.Pick(${this.exAs(ext, OBJ)}, ${csStr(cls.name?.text ?? (ts.isFunctionDeclaration(m.fn) && m.fn.name ? m.fn.name.text : 'mixin'))}${pairs.length ? ', ' + pairs.join(', ') : ''})`, t: OBJ };
  }
  /** `class N { … }` inside a function: a new class value bound to N. */
  classValueDecl(s: ts.ClassDeclaration, w: Writer) {
    if (this.c.mixins.isMixin(s) && s.name) {
      this.line(w, s);
      const sym = this.checker.getSymbolAtLocation(s.name)!;
      const nm = this.declare(sym, s.name.text);
      this.ctOverride.set(sym, OBJ);
      w.line(`var ${nm} = ${this.mixinValue(s).c};`);
      return;
    }
    const nc = this.c.nested.info(s);
    if (!nc || !s.name) { this.c.error('anonymous class declaration', s); return; }
    this.line(w, s);
    const sym = this.checker.getSymbolAtLocation(s.name)!;
    const v = this.newClassValue(nc, s);
    if (this.envDeclared.has(sym)) { w.line(`${this.names.get(sym)} = ${v};`); return; }
    const nm = this.declare(sym, s.name.text);
    this.ctOverride.set(sym, { k: 'ext', name: nc.cvClass });
    w.line(`var ${nm} = ${v};`);
  }

  /** `{ ...o, k: v }` typed by a type parameter (`function omit<T>(o: T) { const r = { ...o }; … }`): a shallow copy of
   *  o's runtime object (the same generated class, or a plain object), then the other members in source order. */
  genericSpreadLit(node: ts.ObjectLiteralExpression, target: CT): E {
    let code = 'new JsObject()';
    let first = true;
    for (const p of node.properties) {
      if (ts.isSpreadAssignment(p)) {
        code = first ? `global::BdvEngine.Js.JsMaterialize.Copy(${this.exAs(p.expression, OBJ)})` : `JsObj.Assign(${code}, ${this.exAs(p.expression, OBJ)})`;
      } else if (ts.isPropertyAssignment(p) || ts.isShorthandPropertyAssignment(p)) {
        const key = ts.isComputedPropertyName(p.name) ? this.keyExpr(p.name.expression) : csStr(this.propName(p.name));
        const v = ts.isPropertyAssignment(p) ? this.exAs(p.initializer, OBJ) : this.conv(this.ident(p.name), OBJ, p);
        code = `global::BdvEngine.Js.JsMaterialize.With(${code}, ${ts.isComputedPropertyName(p.name) ? `JsKeys.Key((object)${key})` : key}, ${v})`;
      } else if (ts.isMethodDeclaration(p) && !this.usesThis(p.body!)) {
        const ft = this.ct(this.typeAt(p));
        code = `global::BdvEngine.Js.JsMaterialize.With(${code}, ${csStr(this.propName(p.name))}, (object)${this.lambda(p as any, ft).c})`;
      } else { this.c.error('object literal member with a type-parameter type (accessors, methods using this)', p); }
      first = false;
    }
    return { c: `JsDyn.Coerce<${ctText(target)}>(${code})`, t: target };
  }

  /** `for await (const x of src)`: an async iterator (an async generator, or a sync iterable whose values are awaited);
   *  leaving early awaits its return(). */
  forAwait(s: ts.ForOfStatement, w: Writer) {
    const label = this.takeLabel();
    const decl = s.initializer;
    const bindNode = ts.isVariableDeclarationList(decl) ? decl.declarations[0] : null;
    const elT = this.ct(bindNode ? this.typeAt(bindNode) : this.typeAt(decl));
    const T = elT.k === 'void' || elT.k === 'null' ? OBJ : elT;
    const ai = this.tmp('ai'), r = this.tmp('ar'), done = this.tmp('adone'), rp = this.tmp('arp');
    w.line(`var ${ai} = JsAsyncIter.Of<${ctText(T)}>(${this.exAs(s.expression, OBJ)});`);
    w.line(`bool ${done} = false;`);
    w.line('try');
    w.line('{');
    w.indent();
    const jump: Jump = { kind: 'loop', label: label ?? undefined, brk: this.tmp('brk'), cont: this.tmp('cont') };
    this.jumps.push(jump);
    w.line('while (true)');
    w.line('{');
    w.indent();
    w.line(`var ${r} = await ${ai}.NextAsync();`);
    w.line(`if (${r}.done) { ${done} = true; break; }`);
    const val: E = { c: `${r}.value`, t: T };
    if (bindNode && ts.isIdentifier(bindNode.name)) {
      const sym = this.declSym(bindNode);
      if (sym && this.envDeclared.has(sym)) w.line(`${this.names.get(sym)} = ${this.conv(val, this.symCt(sym))};`);
      else { const nm = this.declare(sym, bindNode.name.text); w.line(`${ctText(T)} ${nm} = ${val.c};`); }
    } else if (bindNode) {
      const out: string[] = [];
      this.bindPattern(bindNode.name, val, this.typeAt(bindNode), out);
      for (const l of out) w.line(l);
    } else {
      const lv = this.lvalue(decl as ts.Expression);
      w.line(`${lv.c} = ${this.conv(val, lv.t)};`);
    }
    this.body(s.statement, w);
    if (jump.usedCont) w.line(`${jump.cont}:;`);
    w.dedent();
    w.line('}');
    this.jumps.pop();
    w.dedent();
    w.line('}');
    w.line(`finally { if (!${done}) { var ${rp} = ${ai}.ReturnAsync(); if (${rp} != null) await ${rp}; } }`);
    if (jump.usedBrk) w.line(`${jump.brk}:;`);
  }

  /** An iterator object written by hand (`{ next: () => ({ value, done }), return() { … } }` as an `Iterator<T>`). */
  iterLit(node: ts.ObjectLiteralExpression, target: { k: 'iter'; t: CT }): E {
    const T = target.t.k === 'void' ? OBJ : target.t;
    const fnT: CT = { k: 'fn', params: [], ret: { k: 'ext', name: 'JsIterResult', args: [T] } };
    const member = (name: string) => node.properties.find(p => p.name && !ts.isComputedPropertyName(p.name) && this.propName(p.name) === name);
    const fnOf = (p: ts.ObjectLiteralElementLike): string | null => ts.isMethodDeclaration(p) ? this.lambda(p as any, fnT).c
      : ts.isPropertyAssignment(p) ? this.exAs(p.initializer, fnT) : ts.isShorthandPropertyAssignment(p) ? this.conv(this.ident(p.name), fnT, p) : null;
    const next = member('next');
    const nf = next ? fnOf(next) : null;
    if (!nf) { this.c.error('an iterator object needs a next() method', node); return { c: 'null', t: target }; }
    const ret = member('return');
    const rf = ret ? fnOf(ret) : null;
    return { c: `JsIterator.FromNext<${ctText(T)}>(${nf}${rf ? ', ' + rf : ''})`, t: { k: 'iter', t: T } };
  }

  /** `{ value, done }` written by hand (an iterator's next() result). */
  iterResultLit(node: ts.ObjectLiteralExpression, target: Extract<CT, { k: 'ext' }>): E {
    const T = target.args?.[0] ?? OBJ;
    const member = (name: string) => node.properties.find(p => p.name && !ts.isComputedPropertyName(p.name) && this.propName(p.name) === name);
    const valOf = (p: ts.ObjectLiteralElementLike | undefined, as: CT): string | null => !p ? null : ts.isPropertyAssignment(p) ? this.exAs(p.initializer, as) : ts.isShorthandPropertyAssignment(p) ? this.conv(this.ident(p.name), as, p) : null;
    const v = valOf(member('value'), OBJ) ?? 'null';
    const dp = member('done');
    const d = dp && ts.isPropertyAssignment(dp) ? this.cond(dp.initializer) : dp && ts.isShorthandPropertyAssignment(dp) ? this.truthy(this.ident(dp.name)) : 'false';
    return { c: `JsIterResult<${ctText(T)}>.Of(${v}, ${d})`, t: target };
  }

  dynObjLit(node: ts.ObjectLiteralExpression): E {
    this.c.fallback('object literal typed any/object (dynamic JsObject)', node, 0);
    // accessors (`get x() {…}` / `set x(v) {…}`) or methods using `this`: built step by step on a self variable
    const fnUsesThis = (p: ts.ObjectLiteralElementLike) => (ts.isMethodDeclaration(p) && !!p.body && this.usesThis(p.body))
      || (ts.isPropertyAssignment(p) && ts.isFunctionExpression(skipParens(p.initializer)) && this.usesThis(skipParens(p.initializer)));
    if (node.properties.some(p => ts.isGetAccessorDeclaration(p) || ts.isSetAccessorDeclaration(p) || fnUsesThis(p))) {
      const self = this.declare(undefined, '_self');
      const st: string[] = [`var ${self} = new JsObject();`];
      const fnOf = (p: ts.MethodDeclaration | ts.FunctionExpression | ts.AccessorDeclaration, ft: CT) =>
        objMethod(this.c, this, p as ts.MethodDeclaration, { name: '', cs: '', t: ft, optional: false, readonly: false }, self, OBJ);
      for (const p of node.properties) {
        const key = p.name && ts.isComputedPropertyName(p.name) ? this.keyExpr(p.name.expression) : p.name ? csStr(this.propName(p.name)) : '';
        if (ts.isPropertyAssignment(p)) {
          const init = skipParens(p.initializer);
          const v = ts.isFunctionExpression(init) && this.usesThis(init) ? `(object)${fnOf(init, this.ct(this.typeAt(init)))}` : this.exAs(p.initializer, OBJ);
          st.push(`${self}.__set(${key}, ${v});`);
        }
        else if (ts.isShorthandPropertyAssignment(p)) st.push(`${self}.__set(${key}, ${this.conv(this.ident(p.name), OBJ)});`);
        else if (ts.isSpreadAssignment(p)) st.push(`${self}.__assignAny((object)(${this.exAs(p.expression, OBJ)}));`);
        else if (ts.isMethodDeclaration(p)) st.push(`${self}.__set(${key}, (object)${fnOf(p, this.ct(this.typeAt(p)))});`);
        else if (ts.isGetAccessorDeclaration(p)) {
          const sig = this.checker.getSignatureFromDeclaration(p);
          const ret = sig ? this.ct(this.checker.getReturnTypeOfSignature(sig)) : OBJ;
          st.push(`${self}.__defineAccessor(${key}, (object)${fnOf(p, { k: 'fn', params: [], ret: ret.k === 'void' ? OBJ : ret })}, null);`);
        }
        else if (ts.isSetAccessorDeclaration(p)) {
          const pt = p.parameters[0] ? this.ct(this.typeAt(p.parameters[0])) : OBJ;
          st.push(`${self}.__defineAccessor(${key}, null, (object)${fnOf(p, { k: 'fn', params: [pt], ret: VOID })});`);
        }
        else this.c.error('unsupported member in a dynamic object literal', p);
      }
      st.push(`return ${self};`);
      return { c: `((System.Func<JsObject>)(() => { ${st.join(' ')} }))()`, t: OBJ };
    }
    // built in source order (spreads and computed keys interleave like JS)
    let s = 'new JsObject()';
    let plain = true;
    const parts: string[] = [];
    for (const p of node.properties) {
      const key = p.name && ts.isComputedPropertyName(p.name) ? this.keyExpr(p.name.expression) : p.name ? csStr(this.propName(p.name)) : '';
      if (ts.isPropertyAssignment(p)) { const v = this.exAs(p.initializer, OBJ); if (plain && !ts.isComputedPropertyName(p.name)) parts.push(`${key}, ${v}`); s += `.__set(${key}, ${v})`; if (ts.isComputedPropertyName(p.name)) plain = false; }
      else if (ts.isShorthandPropertyAssignment(p)) { const v = this.conv(this.ident(p.name), OBJ); parts.push(`${key}, ${v}`); s += `.__set(${key}, ${v})`; }
      else if (ts.isSpreadAssignment(p)) { s += `.__assignAny((object)(${this.exAs(p.expression, OBJ)}))`; plain = false; }
      else if (ts.isMethodDeclaration(p)) {
        const ft = this.ct(this.typeAt(p));
        if (ft.k !== 'fn' || this.usesThis(p.body!)) { this.c.error('unsupported method in a dynamic object literal (uses this / not a plain function)', p); continue; }
        s += `.__set(${key}, (object)${this.lambda(p as any, ft).c})`; plain = false;
      }
      else this.c.error('unsupported member in a dynamic object literal (accessors / generator methods)', p);
    }
    if (plain) return { c: `JsObject.Of(${parts.join(', ')})`, t: OBJ };
    return { c: `((JsObject)${s})`, t: OBJ };
  }

  recLit(node: ts.ObjectLiteralExpression, t: { k: 'rec'; t: CT }): E {
    const v = ctText(t.t);
    let s = `new JsRecord<${v}>()`;
    const sets: string[] = [];
    for (const p of node.properties) {
      if (ts.isPropertyAssignment(p)) {
        const key = ts.isComputedPropertyName(p.name) ? this.keyExpr(p.name.expression) : csStr(this.propName(p.name));
        sets.push(`.__set(${key}, ${this.exAs(p.initializer, t.t)})`);
      }
      else if (ts.isShorthandPropertyAssignment(p)) sets.push(`.__set(${csStr(p.name.text)}, ${this.conv(this.ident(p.name), t.t)})`);
      else if (ts.isMethodDeclaration(p)) sets.push(`.__set(${csStr(this.propName(p.name))}, ${this.conv(this.lambda(p as any, unNull(t.t)), t.t)})`);
      else if (ts.isSpreadAssignment(p)) {
        // `uniforms: { ...SHARED, uX: { value } }`: SHARED's `{ value }` objects become the material's uniforms themselves
        // (their shapes derive from the engine's Uniform, so writes to SHARED.uTime.value reach the shader)
        const tv = unNull(t.t);
        if (tv.k === 'clr' && STRUCTURAL_UNIFORM.has(tv.name)) {
          const st = this.c.nonNullable(this.typeAt(p.expression));
          for (const pr of this.checker.getPropertiesOfType(st)) {
            const mt = unNull(this.ct(this.checker.getTypeOfSymbol(pr)));
            if (mt.k === 'user') this.clr.markBase(mt, tv);
          }
        }
        const se = this.ex(p.expression);
        if (se.t.k === 'rec') sets.push(`.__assign(${this.conv(se, t)})`);
        else sets.push(`.__assignAny((object)(${se.c}))`);
      }
      else this.c.error('unsupported member in a record literal', p);
    }
    return { c: s + sets.join(''), t };
  }

  keyExpr(e: ts.Expression): string {
    if (this.isSymbolKey(e)) return this.symKey(e);
    const k = this.ex(e);
    return k.t.k === 'string' ? k.c : this.toStr(k);
  }
  /** Can this key expression be a symbol (`o[sym]`, `string | symbol`)? Its property key is then JsSymbol.KeyOf. */
  isSymbolKey(e: ts.Expression): boolean {
    const t = this.typeAt(e);
    const sym = (x: ts.Type) => !!(x.flags & (ts.TypeFlags.ESSymbolLike));
    return t.isUnion() ? t.types.some(sym) : sym(t);
  }
  symKey(e: ts.Expression): string { return `global::BdvEngine.Js.JsSymbol.KeyOf(${this.exAs(e, OBJ)})`; }
  /** A property key as a string: a symbol's key, else the string (numbers: their string form). */
  strKey(e: ts.Expression): string { return this.isSymbolKey(e) ? this.symKey(e) : this.exAs(e, STRING); }

  propName(n: ts.PropertyName): string {
    if (ts.isIdentifier(n) || ts.isStringLiteral(n) || ts.isNumericLiteral(n) || ts.isPrivateIdentifier(n)) return ts.isNumericLiteral(n) ? String(Number(n.text)) : n.text;
    if (ts.isComputedPropertyName(n) && ts.isStringLiteralLike(n.expression)) return n.expression.text;
    return n.getText();
  }

  // ── lambdas ────────────────────────────────────────────────────────────────────────────────

  lambda(node: ts.ArrowFunction | ts.FunctionExpression, want: CT | null): E {
    if (ts.isFunctionExpression(node) && node.name && !this.names.has(this.declSym(node)!)) {
      const fsym = this.declSym(node)!;
      if (this.refersTo(node.body!, fsym)) {
        // recursion through the expression's own name: bind the delegate in a box first
        const box = this.declare(undefined, '_self');
        this.names.set(fsym, `${box}.v`);
        const inner = this.lambda(node, want);
        this.ctOverride.set(fsym, inner.t);
        return { c: `(new JsBox<${ctText(inner.t)}>() is var ${box} ? (${box}.v = ${inner.c}) : null)`, t: inner.t };
      }
    }
    const sig = this.checker.getSignatureFromDeclaration(node);
    if (!sig) { this.c.error('cannot type this function', node); return { c: 'null', t: OBJ }; }
    const own = this.c.types.sigCt(sig) as { k: 'fn'; params: CT[]; ret: CT };
    let target: { k: 'fn'; params: CT[]; ret: CT; rest?: boolean } = own.k === 'fn' ? own : { k: 'fn', params: [], ret: OBJ };
    if (want && want.k === 'fn') {
      target = { k: 'fn', params: want.params.slice(), ret: want.ret, rest: want.rest };
      // a lambda with more params than the target delegate: extra params are undefined
    }
    const isAsync = !!node.modifiers?.some(m => m.kind === SK.AsyncKeyword);
    if (isAsync && target.ret.k === 'void' && own.k === 'fn' && own.ret.k === 'promise') {
      // an async function passed where a void callback is expected: call it and drop the promise
      const inner = this.lambda(node, { k: 'fn', params: target.params, ret: own.ret, rest: target.rest } as CT);
      const ps = target.params.map(() => this.tmp('a'));
      const fv = this.tmp('af');
      return { c: `(${inner.c} is var ${fv} ? (${ctText(target)})((${target.params.map((p, i) => `${ctText(p)} ${ps[i]}`).join(', ')}) => { _ = ${fv}(${ps.join(', ')}); }) : null)`, t: target };
    }
    if (isAsync && target.ret.k === 'obj') {
      // an async function where a function returning `unknown` (`() => Promise<unknown> | unknown`) is expected: it
      // returns its promise as that value
      const inner = this.lambda(node, { k: 'fn', params: target.params, ret: { k: 'promise', t: OBJ }, rest: target.rest } as CT);
      const ps = target.params.map(() => this.tmp('a'));
      const fv = this.tmp('af');
      return { c: `(${inner.c} is var ${fv} ? (${ctText(target)})((${target.params.map((p, i) => `${ctText(p)} ${ps[i]}`).join(', ')}) => (object)${fv}(${ps.join(', ')})) : null)`, t: target };
    }
    // `function* () {…}` as a value: a lambda that creates a coroutine generator (JsGenCo) over its body
    const isGen = !!(node as ts.FunctionExpression).asteriskToken;
    // a generic function value: its type parameters are erased to their constraints (Compiler.isErasedGenericFn)
    const usesThis = ts.isFunctionExpression(node) && this.usesThis(node.body);
    // `obj.m = function (this: T, …) { … this … }`: JS calls it as obj.m(…), so `this` is obj (bound by methodAssign)
    const bound = ts.isFunctionExpression(node) ? this.boundThis.get(node) : undefined;
    let thisRef = ts.isArrowFunction(node) ? this.frame.thisRef : bound ? bound.ref : null;
    let thisCt = ts.isArrowFunction(node) ? this.frame.thisCt : bound ? bound.ct : null;
    // `this` decided by the call: the receiver a DOM listener / a thisArg-taking method gives it (known here), else the
    // one its caller passes at run time (JsThis: o.f() on a dynamic object, f.call / apply / bind), else undefined
    let thisLine: string | null = null;
    let capture: { tv: string; expr: string } | null = null;
    if (usesThis && !bound) {
      this.thisCapture = null;
      const v = this.dynThis(node as ts.FunctionExpression);
      capture = this.thisCapture; this.thisCapture = null;
      thisRef = v.ref; thisCt = v.ct; thisLine = v.line;
    }
    // the `this: T` pseudo-parameter is not a parameter of the delegate
    const nodeParams = thisParam(node) ? node.parameters.slice(1) : node.parameters;
    let retInner = target.ret;
    if (isAsync) retInner = target.ret.k === 'promise' ? target.ret.t : OBJ;
    let genCo: string | undefined;
    if (isGen && isAsync) {
      const a0 = target.ret.k === 'ext' && (target.ret.name === 'JsAsyncGen' || target.ret.name === 'IJsAsyncIter') ? target.ret.args?.[0] : undefined;
      retInner = a0 && a0.k !== 'void' ? a0 : OBJ;
      target = { ...target, ret: { k: 'ext', name: 'JsAsyncGen', args: [retInner] } };
      genCo = this.declare(undefined, '_co');
    } else if (isGen) {
      if (target.ret.k !== 'iter') target = { ...target, ret: { k: 'iter', t: OBJ } };
      retInner = (target.ret as { k: 'iter'; t: CT }).t;
      if (retInner.k === 'void') { retInner = OBJ; target = { ...target, ret: { k: 'iter', t: OBJ } }; }
      genCo = this.declare(undefined, '_co');
    }
    this.frames.push({ ret: retInner, isAsync, isGen, co: genCo, thisRef, thisCt, node });
    const pre: string[] = thisLine ? [thisLine] : [];
    const ps: string[] = [];
    const argsAt = pre.length;
    let n = Math.max(target.params.length, 0);
    // a target with a rest parameter (`(...a: number[]) => R`) receiving plain parameters `(w, h) => …`:
    // the C# delegate takes the rest array; bind the lambda's parameters from it
    const restT = target.rest && target.params.length ? target.params[target.params.length - 1] : null;
    const ri = target.params.length - 1;
    const restBind = restT && restT.k === 'arr' && nodeParams.length > ri && !nodeParams[ri].dotDotDotToken;
    if (restBind) n = ri;
    for (let i = 0; i < n; i++) {
      const pt = target.params[i];
      const p = nodeParams[i];
      if (!p) { ps.push(`${ctText(pt)} ${this.declare(undefined, '_p' + i)}`); continue; }
      ps.push(this.lambdaParam(p, pt, pre));
    }
    if (restBind) {
      const ra = this.declare(undefined, '_rest');
      ps.push(`${ctText(restT!)} ${ra}`);
      const el = (restT as { k: 'arr'; t: CT }).t;
      for (let i = ri; i < nodeParams.length; i++) {
        const p = nodeParams[i];
        if (p.dotDotDotToken) { const nm = this.declare(this.declSym(p), (p.name as ts.Identifier).text); pre.push(`var ${nm} = ${ra}.slice(${i - ri}d);`); continue; }
        if (!ts.isIdentifier(p.name)) { this.c.error('destructuring parameter bound from a rest array', p); continue; }
        const pt = this.ct(this.checker.getTypeAtLocation(p));
        const nm = this.declare(this.declSym(p), p.name.text);
        const read: E = isValueType(el) ? { c: `${ra}.getN(${i - ri}d)`, t: nullable(el) } : { c: `${ra}[${i - ri}d]`, t: el };
        pre.push(`${ctText(pt)} ${nm} = ${p.initializer ? this.coalesce(read, p.initializer, pt) : read.t.k === 'nullable' && !isValueType(pt) ? this.conv(read, pt) : read.t.k === 'nullable' ? `(${read.c} ?? ${this.defaultNull(pt)})` : this.conv(read, pt)};`);
      }
      n = nodeParams.length;
    }
    if (nodeParams.length > n) {
      for (let i = n; i < nodeParams.length; i++) {
        const p = nodeParams[i];
        if (p.dotDotDotToken) { const nm = this.declare(this.declSym(p), (p.name as ts.Identifier).text); pre.push(`var ${nm} = new JsArray<${ctText(this.paramElem(p))}>();`); continue; }
        // extra params beyond the delegate's arity: always undefined
        if (ts.isIdentifier(p.name)) {
          const pt = this.ct(this.checker.getTypeAtLocation(p));
          const nm = this.declare(this.declSym(p), p.name.text);
          pre.push(`${ctText(pt)} ${nm} = ${p.initializer ? this.exAs(p.initializer, pt) : this.defaultNull(pt)};`);
        }
      }
    }
    // `arguments` in a function expression: its parameters as passed
    const av = argumentsLocal(this, node, ps);
    if (av) { pre.splice(argsAt, 0, av.line); (this.frame as any).argumentsVar = av.name; }
    if (!isGen && this.c.mayRecurse(node)) pre.unshift('JsStack.Check();');   // on a call-graph cycle (recursion.ts)
    let body: string;
    const asyncKw = isAsync && !isGen ? 'async ' : '';
    if (isGen && ts.isBlock(node.body)) {
      const w = new Writer();
      w.ind = 1;
      for (const s of pre) w.line(s);
      w.line(`var ${genCo} = new ${isAsync ? 'JsAsyncGen' : 'JsGenCo'}<${ctText(retInner)}>();`);
      w.line(`${genCo}.__Start(async () =>`);
      w.line('{');
      w.indent();
      this.block(node.body.statements, w);
      w.dedent();
      w.line('});');
      w.line(isAsync ? `return ${genCo};` : `return JsIterator.Co(${genCo});`);
      body = '{\n' + w.toString() + '\n}';
    } else if (ts.isBlock(node.body)) {
      const w = new Writer();
      w.ind = 1;
      for (const s of pre) w.line(s);
      this.block(node.body.statements, w);
      if (isAsync && retInner.k !== 'void') w.line('return default;');
      else if (!isAsync && target.ret.k !== 'void' && blockMayFallOff(node.body)) w.line(`return ${this.defaultNull(target.ret)};`);
      body = '{\n' + w.toString() + '\n}';
    } else {
      const e = node.body as ts.Expression;
      if (target.ret.k === 'void' && !isAsync) {
        const w = new Writer(); w.ind = 1;
        for (const s of pre) w.line(s);
        this.exprStatement(e, w);
        body = '{\n' + w.toString() + '\n}';
      } else if (this.ct(this.typeAt(e)).k === 'void' && !isAsync) {
        // `() => voidCall()` where a value is expected (boolean | void): call, then undefined
        const w = new Writer(); w.ind = 1;
        for (const s of pre) w.line(s);
        this.exprStatement(e, w);
        w.line(`return ${this.defaultNull(retInner)};`);
        body = '{\n' + w.toString() + '\n}';
      } else if (pre.length) {
        body = '{ ' + pre.join(' ') + ` return ${this.exAs(e, retInner)}; }`;
      } else if (isAsync && retInner.k === 'obj' && this.ct(this.typeAt(e)).k === 'void') {
        body = `{ ${this.ex(e).c}; return null; }`;
      } else body = this.exAs(e, retInner);
    }
    this.frames.pop();
    const delegate = target;
    // a rest function: a dynamic call (JsDyn.Call) packs the remaining arguments into its array
    if (delegate.rest && ps.length === delegate.params.length && ps.length) ps[ps.length - 1] = '[global::BdvEngine.Js.JsRest] ' + ps[ps.length - 1];
    if (capture) return { c: `(${capture.expr} is var ${capture.tv} | true ? (${ctText(delegate)})(${asyncKw}(${ps.join(', ')}) => ${body}) : null)`, t: delegate };
    return { c: `(${ctText(delegate)})(${asyncKw}(${ps.join(', ')}) => ${body})`, t: delegate };
  }

  paramElem(p: ts.ParameterDeclaration): CT {
    const t = this.ct(this.checker.getTypeAtLocation(p));
    return t.k === 'arr' ? t.t : OBJ;
  }

  /** The `this` of a function expression / declaration that reads a dynamic one: a local set on entry. */
  dynThis(fn: ts.FunctionExpression | ts.FunctionDeclaration): { ref: string; ct: CT | null; line: string } {
    // its type: a `this: T` parameter, else what TS infers for `this` in it (a DOM listener's element …)
    let tt: ts.Type | undefined;
    const tp = thisParam(fn);
    if (tp) tt = this.checker.getTypeAtLocation(tp);
    else {
      let first: ts.Node | undefined;
      const find = (x: ts.Node) => { if (first) return; if (x.kind === SK.ThisKeyword) { first = x; return; } if ((ts.isFunctionLike(x) && !ts.isArrowFunction(x)) || ts.isClassLike(x)) return; ts.forEachChild(x, find); };
      if (fn.body) ts.forEachChild(fn.body, find);
      if (first) tt = this.typeAt(first);
    }
    let ct: CT = tt ? this.ct(tt) : OBJ;
    if (ct.k === 'void' || ct.k === 'null' || isValueType(ct)) ct = OBJ;
    const name = this.declare(undefined, '_fthis');
    const recv = ts.isFunctionExpression(fn) ? this.staticThisOf(fn) : null;
    const src = recv ?? 'global::BdvEngine.Js.JsThis.Take()';
    const line = ct.k === 'obj' ? `object ${name} = ${src};` : `${ctText(ct)} ${name} = JsDyn.Coerce<${ctText(ct)}>(${src});`;
    return { ref: name, ct: ct.k === 'obj' ? OBJ : ct, line };
  }
  /** The receiver a call gives a function expression it takes, when the call shows it: `el.addEventListener(t, function…)`
   * (the element), `xs.forEach(function…, thisArg)` and the other thisArg-taking methods (thisArg) — as C# re-reading that
   * (side-effect free) expression, else null. */
  staticThisOf(fn: ts.FunctionExpression): string | null {
    let n: ts.Node = fn;
    while (ts.isParenthesizedExpression(n.parent)) n = n.parent;
    const call = n.parent;
    if (!call || !ts.isCallExpression(call) || !ts.isPropertyAccessExpression(call.expression)) return null;
    const idx = call.arguments.indexOf(n as ts.Expression);
    const name = call.expression.name.text;
    const simple = (x: ts.Expression): boolean => ts.isIdentifier(x) || x.kind === SK.ThisKeyword || (ts.isPropertyAccessExpression(x) && simple(x.expression)) || ts.isParenthesizedExpression(x) && simple(x.expression);
    if ((name === 'addEventListener' || name === 'removeEventListener') && idx === 1 && simple(call.expression.expression)) return `(object)(${this.exAs(call.expression.expression, OBJ)})`;
    if (['forEach', 'map', 'filter', 'some', 'every', 'find', 'findIndex', 'findLast', 'findLastIndex', 'flatMap'].includes(name) && idx === 0 && call.arguments.length >= 2) {
      if (simple(call.arguments[1])) return `(object)(${this.exAs(call.arguments[1], OBJ)})`;
      // (the compiled method call drops the thisArg: it is evaluated once, where the function is created — lambda())
      const tv = this.tmp('thisArg');
      this.thisCapture = { tv, expr: this.exAs(call.arguments[1], OBJ) };
      return tv;
    }
    return null;
  }
  /** staticThisOf → lambda(): a thisArg evaluated when the function expression is created. */
  thisCapture: { tv: string; expr: string } | null = null;

  usesThis(n: ts.Node): boolean {
    let found = false;
    const visit = (x: ts.Node) => {
      if (found) return;
      if (x.kind === SK.ThisKeyword) { found = true; return; }
      if (ts.isFunctionDeclaration(x) || ts.isFunctionExpression(x) || ts.isClassLike(x)) return;
      ts.forEachChild(x, visit);
    };
    ts.forEachChild(n, visit);
    return found;
  }

  /** A callback for a built-in that calls it and drops it (`xs.map(id => this.objects.get(id))`): when the arrow reads
   * `this` but captures no local, C# would allocate a delegate per evaluation — cache it in a per-instance field
   * instead (the function's identity is never observable there, and it only depends on `this`). */
  cachedThisLambda(arg: ts.Expression, code: string, t: CT): string {
    const fn = skipParens(arg);
    if (this.c.opts.noPool || !ts.isArrowFunction(fn) || t.k !== 'fn') return code;
    const f0 = this.frames[0];
    const m = f0.node;
    if (this.frame.thisRef !== 'this' || f0.thisRef !== 'this' || !f0.thisCt || f0.thisCt.k !== 'user' || f0.thisCt.ut.kind !== 'class') return code;
    if (!(ts.isMethodDeclaration(m) || ts.isGetAccessorDeclaration(m) || ts.isSetAccessorDeclaration(m)) || m.typeParameters?.length || m.modifiers?.some(x => x.kind === SK.StaticKeyword)) return code;
    if (this.versions.length || this.frames.some(f => f.isGen || f.isAsync) || fn.modifiers?.some(x => x.kind === SK.AsyncKeyword)) return code;
    if (!this.usesThis(fn) || !this.capturesNoLocal(fn)) return code;   // no `this` at all: C# caches the lambda itself
    for (const k of this.subst.keys()) if (k.getSourceFile() === fn.getSourceFile() && k.pos >= fn.pos && k.end <= fn.end) return code;
    const nm = `__cb${this.c.lambdaCacheId++}`;
    this.c.addClassExtra(f0.thisCt.ut.id, `private ${ctText(t)} ${nm};`);
    return `(this.${nm} ??= ${code})`;
  }

  /** Does the function reference no variable, parameter or function of an enclosing function (only its own,
   * module-level ones and `this`)? */
  private capturesNoLocal(fn: ts.ArrowFunction): boolean {
    const topLevel = (d: ts.Node): boolean => {
      if (ts.isVariableDeclaration(d)) return ts.isVariableDeclarationList(d.parent) && ts.isVariableStatement(d.parent.parent) && isTopScope(d.parent.parent.parent);
      if (ts.isBindingElement(d)) { let p: ts.Node = d; while (ts.isBindingElement(p) || ts.isObjectBindingPattern(p) || ts.isArrayBindingPattern(p)) p = p.parent; return topLevel(p); }
      if (ts.isFunctionDeclaration(d) || ts.isClassDeclaration(d) || ts.isEnumDeclaration(d)) return isTopScope(d.parent);
      if (ts.isParameter(d)) return false;
      return true;
    };
    let ok = true;
    const visit = (x: ts.Node) => {
      if (!ok) return;
      if (x.kind === SK.SuperKeyword) { ok = false; return; }
      if (ts.isIdentifier(x)) {
        if (x.text === 'arguments') { ok = false; return; }
        const s = ts.isShorthandPropertyAssignment(x.parent) && x.parent.name === x ? this.checker.getShorthandAssignmentValueSymbol(x.parent) : this.checker.getSymbolAtLocation(x);
        if (s && s.flags & (ts.SymbolFlags.Variable | ts.SymbolFlags.Function | ts.SymbolFlags.Class | ts.SymbolFlags.Enum)) {
          for (const d of s.declarations ?? []) {
            if (d.getSourceFile() === fn.getSourceFile() && d.pos >= fn.pos && d.end <= fn.end) continue;
            if (!topLevel(d)) { ok = false; return; }
          }
        }
      }
      ts.forEachChild(x, visit);
    };
    ts.forEachChild(fn, visit);
    return ok;
  }

  /** Declare one lambda / function parameter whose C# type is `pt`; destructuring and defaults go to `pre`. */
  lambdaParam(p: ts.ParameterDeclaration, pt: CT, pre: string[]): string {
    const own = this.ct(this.checker.getTypeAtLocation(p));
    if (ts.isIdentifier(p.name)) {
      const sym = this.declSym(p);
      if (p.initializer) {
        const raw = this.declare(undefined, '_' + p.name.text);
        const nm = this.declare(sym, p.name.text);
        const ownNN = unNull(own);
        pre.push(`${ctText(ownNN)} ${nm} = ${this.coalesce({ c: raw, t: pt }, p.initializer, ownNN)};`);
        if (sym) this.ctOverride.set(sym, ownNN);
        return `${ctText(pt)} ${raw}`;
      }
      if (own.k === 'obj' && unNull(pt).k === 'clr' && p.type) {
        // `(e: any) => e.buttons` given an engine event: the parameter is the engine object, the code reads it dynamically
        // (lib.dom's members of other event types — buttons, deltaY — are there at run time)
        const raw = this.declare(undefined, '_' + p.name.text);
        const nm = this.declare(sym, p.name.text);
        pre.push(`object ${nm} = ${raw};`);
        if (sym) this.ctOverride.set(sym, OBJ);
        return `${ctText(pt)} ${raw}`;
      }
      const nm = this.declare(sym, p.name.text);
      if (sym) this.ctOverride.set(sym, pt);
      return `${ctText(pt)} ${nm}`;
    }
    // destructuring parameter
    const raw = this.declare(undefined, '_p');
    this.bindPattern(p.name, { c: raw, t: pt }, this.checker.getTypeAtLocation(p), pre, p.initializer);
    return `${ctText(pt)} ${raw}`;
  }

  /** `raw ?? default` with JS default-parameter semantics (undefined → default). */
  coalesce(raw: E, init: ts.Expression, t: CT): string {
    if (raw.t.k === 'nullable' || !isValueType(raw.t)) {
      const inner = raw.t.k === 'nullable' ? raw.t.t : raw.t;
      if (!ctEq(inner, t) && !ctEq(raw.t, t)) {
        // present → convert the value; missing → the default in the target type
        const v = this.tmp('cv');
        const pat = isValueType(inner) ? `${ctText(inner)} ${v}` : `{} ${v}`;
        return `(${raw.c} is ${pat} ? ${this.castTo(this.conv({ c: v, t: inner }, t, init), t)} : ${this.castTo(this.exAs(init, t), t)})`;
      }
      return `(${raw.c} ?? ${this.exAs(init, t)})`;
    }
    return this.conv(raw, t);
  }

  /** Bind a destructuring pattern to a source value; emits declarations into `out`. */
  bindPattern(pat: ts.BindingName, src: E, srcTs: ts.Type, out: string[], init?: ts.Expression) {
    if (ts.isIdentifier(pat)) {
      const sym = this.checker.getSymbolAtLocation(pat);
      const t = this.ct(this.checker.getTypeOfSymbol(sym!));
      const nm = this.declare(sym, pat.text);
      out.push(`${ctText(t)} ${nm} = ${this.conv(src, t)};`);
      return;
    }
    const tv = this.declare(undefined, '_d');
    if (init) out.push(`var ${tv} = ${this.coalesce(src, init, unNull(src.t))};`);
    else out.push(`var ${tv} = ${src.c};`);
    const st = unNull(src.t);
    const tvE: E = { c: tv, t: init ? unNull(src.t) : src.t };
    if (ts.isObjectBindingPattern(pat)) {
      const used: string[] = [];
      for (const el of pat.elements) {
        if (el.dotDotDotToken) {
          // rest: copy remaining members (records: clone minus used keys)
          const rt = this.ct(this.checker.getTypeAtLocation(el));
          const nm = this.declare(this.checker.getSymbolAtLocation(el.name), (el.name as ts.Identifier).text);
          if (st.k === 'rec') out.push(`var ${nm} = JsObj.RestRecord(${tv}, ${used.map(csStr).join(', ')});`);
          else { out.push(`${ctText(rt)} ${nm} = JsDyn.Coerce<${ctText(rt)}>(JsObj.Rest((object)${tv}, ${['new string[] {', used.map(csStr).join(', '), '}'].join('')}));`); this.c.fallback('object rest in destructuring', el, 0); }
          continue;
        }
        const key = el.propertyName ? this.propName(el.propertyName) : (el.name as ts.Identifier).text;
        used.push(key);
        let v: E;
        if (st.k === 'user') {
          const m = this.c.memberOf(st, this.c.nonNullable(srcTs), key, el);
          // a member only some constituents of a union have (`({ kind, amount }) =>` on a GameEvents[K] payload), or one
          // the C# type lacks: read on the object at run time
          if (!m) this.c.fallback('destructuring a member the type does not declare', el, 0);
          v = m ? { c: `${tv}.${m.cs}`, t: m.t } : { c: `JsDyn.Get((object)${tv}, ${csStr(key)})`, t: OBJ };
        } else if (st.k === 'rec') v = { c: el.initializer && isValueType(st.t) ? `${tv}.getN(${csStr(key)})` : `${tv}[${csStr(key)}]`, t: el.initializer && isValueType(st.t) ? nullable(st.t) : st.t };
        else { v = { c: `JsDyn.Get((object)${tv}, ${csStr(key)})`, t: OBJ }; this.c.fallback('destructuring a dynamic value', el, 0); }
        const elT = this.checker.getTypeAtLocation(el);
        if (ts.isIdentifier(el.name)) {
          const sym = this.checker.getSymbolAtLocation(el.name);
          const t = this.ct(this.checker.getTypeOfSymbol(sym!));
          const nm = this.declare(sym, el.name.text);
          out.push(`${ctText(t)} ${nm} = ${el.initializer ? this.coalesce(v, el.initializer, t) : this.conv(v, t, el)};`);
        } else this.bindPattern(el.name, v, elT, out, el.initializer);
      }
    } else if (ts.isArrayBindingPattern(pat)) {
      let tv = tvE.c, st: CT = unNull(src.t);
      // destructuring an iterable that is not an array: take the needed elements first (closing a generator after)
      const iterEl: CT | null = st.k === 'iter' || st.k === 'set' ? st.t : st.k === 'map' ? { k: 'arr', t: this.c.types.commonCt([st.key, st.val]) } : this.userIterEl(st);
      if (iterEl) {
        const hasRest = pat.elements.some(e => !ts.isOmittedExpression(e) && !!e.dotDotDotToken);
        const tv2 = this.declare(undefined, '_da');
        out.push(`var ${tv2} = JsArray<${ctText(iterEl)}>.FromIter(${this.iterOf({ c: tv, t: st }, pat as any, iterEl)}, ${hasRest ? -1 : pat.elements.length});`);
        tv = tv2; st = { k: 'arr', t: iterEl };
      }
      pat.elements.forEach((el, i) => {
        if (ts.isOmittedExpression(el)) return;
        let v: E;
        if (st.k === 'arr') v = { c: el.initializer && isValueType(st.t) ? `${tv}.getN(${i}d)` : `${tv}[${i}d]`, t: el.initializer && isValueType(st.t) ? nullable(st.t) : st.t };
        else if (st.k === 'string') v = { c: `JsStr.at(${tv}, ${i}d)`, t: STRING };
        else { v = { c: `JsDyn.Get((object)${tv}, ${i}d)`, t: OBJ }; this.c.fallback('array destructuring of a dynamic value', el, 0); }
        if (el.dotDotDotToken) {
          const rt = this.ct(this.checker.getTypeAtLocation(el));
          const nm = this.declare(this.checker.getSymbolAtLocation(el.name), (el.name as ts.Identifier).text);
          out.push(`${ctText(rt)} ${nm} = ${st.k === 'arr' ? this.conv({ c: `${tv}.slice(${i}d)`, t: st }, rt, el, undefined, true) : `JsDyn.Coerce<${ctText(rt)}>(JsDyn.SliceFrom((object)${tv}, ${i}))`};`);
          return;
        }
        if (ts.isIdentifier(el.name)) {
          const sym = this.checker.getSymbolAtLocation(el.name);
          const t = this.ct(this.checker.getTypeOfSymbol(sym!));
          const nm = this.declare(sym, el.name.text);
          out.push(`${ctText(t)} ${nm} = ${el.initializer ? this.coalesce(v, el.initializer, t) : this.conv(v, t, el)};`);
        } else this.bindPattern(el.name, v, this.checker.getTypeAtLocation(el), out, el.initializer);
      });
    }
  }

  // ════════════════════════════════════════════════════════════════════════════════════════════
  //  statements
  // ════════════════════════════════════════════════════════════════════════════════════════════

  /** Locals declared up front because a closure written before their declaration refers to them (JS hoists the
   *  binding; C# needs the declaration first). */
  hoisted = new Set<ts.Symbol>();
  block(stmts: readonly ts.Statement[], w: Writer, noSplit = false) {
    // the hoisted marks live as long as this block's emission: a body emitted twice (int fast path + generic path)
    // declares its hoisted locals again
    const mine: ts.Symbol[] = [];
    try { this.block0(stmts, w, noSplit, mine); }
    finally { for (const s of mine) this.hoisted.delete(s); }
  }
  private block0(stmts: readonly ts.Statement[], w: Writer, noSplit: boolean, mine: ts.Symbol[]) {
    // hoist function declarations (C# local functions are hoisted already; just pre-declare names)
    for (const s of stmts) if (ts.isFunctionDeclaration(s) && s.name) { const sym = this.declSym(s); if (sym && !this.names.has(sym)) this.declare(sym, s.name.text); }
    // a function whose locals a nested class captures: its environment, first thing in the body
    const host = stmts[0]?.parent;
    if (host && ts.isBlock(host) && host.parent && ts.isFunctionLike(host.parent) && (host.parent as ts.FunctionLikeDeclaration).body === host) this.makeEnv(host.parent, w);
    // let / const used by a closure that appears earlier in the block: declare (default) first, assign at the declaration
    const decls = new Map<ts.Symbol, { d: ts.VariableDeclaration; at: number }>();
    for (const st of stmts) if (ts.isVariableStatement(st)) for (const d of st.declarationList.declarations) {
      if (!ts.isIdentifier(d.name) || this.isLocalFnArrow(d)) continue;
      const sym = this.declSym(d);
      if (sym && !this.names.has(sym) && !this.hoisted.has(sym)) decls.set(sym, { d, at: st.getStart() });
    }
    if (decls.size) {
      const early = new Set<ts.Symbol>();
      const visit = (n: ts.Node, inFn: boolean) => {
        if (ts.isIdentifier(n) && inFn) {
          const sy = this.checker.getSymbolAtLocation(n);
          const dd = sy && decls.get(sy);
          if (dd && n.getStart() < dd.at) early.add(sy!);
        }
        ts.forEachChild(n, c => visit(c, inFn || ts.isFunctionLike(c)));
      };
      for (const st of stmts) visit(st, false);
      // C# local functions need every captured local definitely assigned wherever they are called / converted —
      // which may be before the local's declaration in JS order: hoist the locals they capture
      const capt = (n: ts.Node) => {
        if (ts.isIdentifier(n)) { const sy = this.checker.getSymbolAtLocation(n); if (sy && decls.has(sy)) early.add(sy); }
        ts.forEachChild(n, capt);
      };
      for (const st of stmts) {
        if (ts.isFunctionDeclaration(st) && st.body) capt(st.body);
        if (ts.isVariableStatement(st)) for (const d of st.declarationList.declarations) if (this.isLocalFnArrow(d) && d.initializer) capt(d.initializer);
      }
      for (const sym of early) {
        const { d } = decls.get(sym)!;
        const t = this.symCt(sym);
        const tt = t.k === 'void' || t.k === 'null' ? OBJ : t;
        const nm = this.declare(sym, (d.name as ts.Identifier).text);
        this.hoisted.add(sym);
        mine.push(sym);
        w.line(`${ctText(tt)} ${nm} = ${this.defaultNull(tt)};`);
      }
    }
    const split = noSplit ? null : this.splitPlan(stmts);
    for (let i = 0; i < stmts.length; i++) {
      const s = stmts[i];
      if (split && i === split.at) { this.emitSplit(stmts.slice(i), split, w); return; }
      // (not when function declarations follow: they are hoisted to the whole block, a try { } would hide them from the code above)
      const pool = stmts.slice(i + 1).some(x => ts.isFunctionDeclaration(x)) ? null : this.poolable(s);
      if (pool) {
        // a temporary collection that never escapes: take it from a per-site pool, give it back when the scope ends
        this.line(w, s);
        const fld = this.c.addPool(pool.poolType);
        const nm = this.declare(pool.sym, pool.name);
        w.line(`var ${nm} = ${fld}.Take();`);
        w.line('try');
        w.line('{');
        w.indent();
        this.block(stmts.slice(i + 1), w, split !== null && split.at <= i);
        w.dedent();
        w.line('}');
        w.line(`finally { ${fld}.Release(${nm}); }`);
        return;
      }
      if (this.setAddFused(s, stmts[i + 1], w)) { if (ts.isIfStatement(s) && !ts.isPrefixUnaryExpression(skipParens(s.expression))) i++; continue; }
      this.stmt(s, w);
    }
  }

  /** `if (s.has(x)) continue; s.add(x);` and `if (!s.has(x)) { s.add(x); … }` on a Set: one lookup (`addNew`, true when
   * x was new). s and x are plain variables (or `this.f` fields), so nothing can change them between the two calls. */
  private setAddFused(s: ts.Statement, next: ts.Statement | undefined, w: Writer): boolean {
    if (this.c.opts.noPool || !ts.isIfStatement(s) || s.elseStatement) return false;
    const call = (e: ts.Expression, name: string): { set: ts.Expression; arg: ts.Expression } | null => {
      const x = skipParens(e);
      if (!ts.isCallExpression(x) || x.arguments.length !== 1 || !ts.isPropertyAccessExpression(x.expression) || x.expression.name.text !== name || x.questionDotToken || x.expression.questionDotToken) return null;
      if (!this.b.isLib(x.expression.name) || unNull(this.ct(this.typeAt(x.expression.expression))).k !== 'set') return null;
      return { set: x.expression.expression, arg: x.arguments[0] };
    };
    // a variable (its symbol) or a plain field of `this` (its property symbol); nothing else qualifies
    const plain = (e: ts.Expression): ts.Symbol | null => {
      const x = skipParens(e);
      if (ts.isIdentifier(x)) { const sy = this.symOf(x); return sy && sy.flags & ts.SymbolFlags.Variable ? sy : null; }
      if (ts.isPropertyAccessExpression(x) && x.expression.kind === SK.ThisKeyword) {
        const ps = this.checker.getSymbolAtLocation(x.name);
        return ps && ps.flags & ts.SymbolFlags.Property && !(ps.flags & ts.SymbolFlags.Accessor) ? ps : null;
      }
      return null;
    };
    const same = (a: ts.Expression, b: ts.Expression) => { const p = plain(a); return p !== null && p === plain(b); };
    const cond = skipParens(s.expression);
    const negated = ts.isPrefixUnaryExpression(cond) && cond.operator === SK.ExclamationToken;
    const has = call(negated ? (cond as ts.PrefixUnaryExpression).operand : cond, 'has');
    if (!has || !ts.isIdentifier(skipParens(has.arg)) || plain(has.arg) === null || plain(has.set) === null) return false;
    const addOf = (st: ts.Statement | undefined) => st && ts.isExpressionStatement(st) ? call(st.expression, 'add') : null;
    const emitHead = (positive: boolean) => {
      const st = unNull(this.ct(this.typeAt(has.set))) as { k: 'set'; t: CT };
      this.line(w, s);
      w.line(`if (${positive ? '' : '!'}${paren(this.ex(has.set).c)}.addNew(${this.exAs(has.arg, st.t)}))`);
    };
    if (negated) {
      // if (!s.has(x)) { s.add(x); rest }  →  if (s.addNew(x)) { rest }
      const then = s.thenStatement;
      if (!ts.isBlock(then) || !then.statements.length) return false;
      const add = addOf(then.statements[0]);
      if (!add || !same(add.set, has.set) || !same(add.arg, has.arg)) return false;
      emitHead(true);
      w.line('{'); w.indent();
      this.block(then.statements.slice(1), w);
      w.dedent(); w.line('}');
      return true;
    }
    // if (s.has(x) ) <jump>; s.add(x);  →  if (!s.addNew(x)) <jump>
    const jump = ts.isBlock(s.thenStatement) && s.thenStatement.statements.length === 1 ? s.thenStatement.statements[0] : s.thenStatement;
    if (!(ts.isContinueStatement(jump) || ts.isBreakStatement(jump) || ts.isReturnStatement(jump))) return false;
    const add = addOf(next);
    if (!add || !same(add.set, has.set) || !same(add.arg, has.arg)) return false;
    emitHead(false);
    this.body(s.thenStatement, w);
    return true;
  }

  // ── speculative integer versions ────────────────────────────────────────────────────────────
  // At the start of a function body (after its leading declarations) or of a loop body (after its leading consts),
  // number locals / parameters that hold small non-negative integers at run time can make the rest of the block
  // int-typed: indices, coordinates and counters derived from them. The rest of the block is emitted twice —
  // `if (every guarded value is an integer in its range) { int copy } else { original }` — and FlowInt, seeded with the
  // guard ranges, proves what the int copy may use (no overflow, no −0, no fractions). Both copies continue from the
  // same state, so the choice is invisible: values outside the ranges simply take the original code.

  /** Where a block could split and on which guards (no analysis yet). */
  private splitPoint(stmts: readonly ts.Statement[], fnNode: ts.Node, flow: { fi: import('./intflow.ts').FlowInt; base: FlowResult }, maxPrefix = Infinity): { at: number; guards: Guard[]; isLoopBody: boolean } | null {
    if (!stmts.length) return null;
    const block = stmts[0].parent;
    if (!ts.isBlock(block)) return null;
    const isFnBody = block.parent === fnNode && ts.isFunctionLike(fnNode);
    const isLoopBody = ts.isForStatement(block.parent) || ts.isWhileStatement(block.parent) || ts.isDoStatement(block.parent) || ts.isForOfStatement(block.parent);
    if (!isFnBody && !isLoopBody) return null;
    let k = 0;
    const reassignedDecl = (st: ts.VariableStatement) => st.declarationList.declarations.some(d => {
      const ids: ts.Identifier[] = [];
      const coll = (b: ts.BindingName) => { if (ts.isIdentifier(b)) ids.push(b); else for (const el of b.elements) if (!ts.isOmittedExpression(el)) coll(el.name); };
      coll(d.name);
      return ids.some(id => { const sy = this.checker.getSymbolAtLocation(id); return !!sy && flow.fi.reassigned.has(sy); });
    });
    while (k < stmts.length && k < maxPrefix && ts.isVariableStatement(stmts[k]) && (isFnBody || (stmts[k] as ts.VariableStatement).declarationList.flags & ts.NodeFlags.Const) && !reassignedDecl(stmts[k] as ts.VariableStatement)) k++;
    if (k >= stmts.length) return null;
    const region = stmts.slice(k);
    const rStart = region[0].pos, rEnd = region[region.length - 1].end;
    if (rEnd - rStart > 30000) return null;
    // nothing declared in the region may be visible outside it, no hoisted declarations
    for (const s of region) if (ts.isFunctionDeclaration(s) || ts.isClassDeclaration(s) || (ts.isVariableStatement(s) && !(s.declarationList.flags & (ts.NodeFlags.Let | ts.NodeFlags.Const)))) return null;
    // guard candidates: parameters (function body) and the leading declarations, number-typed, never reassigned,
    // not already ints, read in the region
    const cand: ts.Symbol[] = [];
    if (isFnBody) for (const p of (fnNode as ts.FunctionLikeDeclaration).parameters) {
      if (!ts.isIdentifier(p.name) || p.initializer || p.questionToken || p.dotDotDotToken) continue;
      const sym = this.declSym(p);
      if (!sym || !isPlainNumberType(this.checker.getTypeOfSymbol(sym))) continue;
      const ov = this.ctOverride.get(sym);
      if (ov && ov.k !== 'double') continue;
      if (this.assignsTo((fnNode as ts.FunctionLikeDeclaration).body!, sym)) continue;
      cand.push(sym);
    }
    if (isFnBody) for (const fsym of flow.fi.fieldSyms) cand.push(fsym);
    for (let i = 0; i < k; i++) for (const d of (stmts[i] as ts.VariableStatement).declarationList.declarations) {
      const ids: ts.Identifier[] = [];
      const coll = (b: ts.BindingName) => { if (ts.isIdentifier(b)) ids.push(b); else for (const el of b.elements) if (!ts.isOmittedExpression(el)) coll(el.name); };
      coll(d.name);
      for (const id of ids) {
        const sym = this.checker.getSymbolAtLocation(id);
        if (process.env.TSNET_SPLITLOG === '2') console.error(`[split?]   ${id.text}: sym ${!!sym} cand ${sym && flow.fi.cands.has(sym)} re ${sym && flow.fi.reassigned.has(sym)} int ${sym && flow.base.intVar(sym)}`);
        if (!sym || !flow.fi.cands.has(sym) || flow.fi.reassigned.has(sym) || flow.base.intVar(sym)) continue;
        cand.push(sym);
      }
    }
    if (process.env.TSNET_SPLITLOG === '2') console.error(`[split?] cand ${cand.map(c => c.name).join(',')} k=${k}`);
    if (!cand.length) return null;
    // usage in the region: multiplied by another variable (keep products in int32) / divisor (≥ 1)
    const used = new Set<ts.Symbol>(), mulVar = new Set<ts.Symbol>(), divisor = new Set<ts.Symbol>();
    const symOfId = (e: ts.Expression) => { let x = e; while (ts.isParenthesizedExpression(x)) x = x.expression; return ts.isIdentifier(x) ? this.checker.getSymbolAtLocation(x) : ts.isPropertyAccessExpression(x) && x.expression.kind === SK.ThisKeyword ? this.checker.getSymbolAtLocation(x.name) : undefined; };
    const fieldOf = (e: ts.Expression) => { let x = e; while (ts.isParenthesizedExpression(x)) x = x.expression; return ts.isPropertyAccessExpression(x) && x.expression.kind === SK.ThisKeyword ? this.checker.getSymbolAtLocation(x.name) : undefined; };
    // a guard only pays off for values used like integers: in an index, in % / * and bit operators, or compared
    // with a local of the region (`l >= this.n`); a value only stored or compared with element reads (a float
    // priority) would usually fail the guard
    const regionLocal = (e: ts.Expression) => {
      const sy = symOfId(e);
      const d = sy?.valueDeclaration;
      return !!d && ts.isVariableDeclaration(d) && d.pos >= region[0].pos && d.end <= region[region.length - 1].end;
    };
    const intish = (e: ts.Node) => {
      // walk up through + - and parentheses to the context the value is used in
      let x: ts.Node = e;
      while (x.parent && (ts.isParenthesizedExpression(x.parent) || (ts.isBinaryExpression(x.parent) && (x.parent.operatorToken.kind === SK.PlusToken || x.parent.operatorToken.kind === SK.MinusToken))
        || ((ts.isPostfixUnaryExpression(x.parent) || ts.isPrefixUnaryExpression(x.parent)) && (x.parent.operator === SK.PlusPlusToken || x.parent.operator === SK.MinusMinusToken)))) x = x.parent;
      const p = x.parent;
      if (!p) return false;
      if (ts.isElementAccessExpression(p) && p.argumentExpression === x) return true;
      if (ts.isBinaryExpression(p)) {
        const op = p.operatorToken.kind;
        if ([SK.PercentToken, SK.AsteriskToken, SK.SlashToken, SK.BarToken, SK.AmpersandToken, SK.CaretToken, SK.LessThanLessThanToken, SK.GreaterThanGreaterThanToken, SK.GreaterThanGreaterThanGreaterThanToken].includes(op)) return true;
        if ([SK.LessThanToken, SK.LessThanEqualsToken, SK.GreaterThanToken, SK.GreaterThanEqualsToken, SK.EqualsEqualsEqualsToken, SK.ExclamationEqualsEqualsToken].includes(op)) {
          const other = p.left === x ? p.right : p.left;
          return regionLocal(other) || ts.isNumericLiteral(skipParens(other)) || fits32(flow.base.range(other));
        }
        if (op === SK.EqualsToken && p.right === x && regionLocal(p.left)) return true;
      }
      if (ts.isVariableDeclaration(p) && p.initializer === x && ts.isIdentifier(p.name) && regionLocal(p.name)) return true;
      return false;
    };
    const visit = (n: ts.Node) => {
      if (ts.isIdentifier(n) && !(ts.isPropertyAccessExpression(n.parent) && n.parent.name === n)) { const s2 = this.checker.getSymbolAtLocation(n); if (s2 && cand.includes(s2) && intish(n)) used.add(s2); }
      if (ts.isPropertyAccessExpression(n)) { const s2 = fieldOf(n); if (s2 && cand.includes(s2) && intish(n)) used.add(s2); }
      if (ts.isBinaryExpression(n)) {
        const op = n.operatorToken.kind;
        if (op === SK.AsteriskToken) {
          const a = symOfId(n.left), b = symOfId(n.right);
          const lit = (e: ts.Expression) => ts.isNumericLiteral(skipParens(e));
          if (a && !lit(n.right)) mulVar.add(a);
          if (b && !lit(n.left)) mulVar.add(b);
        }
        if (op === SK.PercentToken || op === SK.SlashToken) { const b = symOfId(n.right); if (b) divisor.add(b); }
      }
      ts.forEachChild(n, visit);
    };
    for (const s of region) visit(s);
    // a bound compared with a multiplied coordinate (`ny >= h` next to `ny * w`) keeps that coordinate small too
    const smallCmp = new Set<ts.Symbol>();
    const allMul = new Set<ts.Symbol>();
    const mvisit = (n: ts.Node) => {
      if (ts.isBinaryExpression(n) && n.operatorToken.kind === SK.AsteriskToken) { const a = symOfId(n.left), b = symOfId(n.right); if (a) allMul.add(a); if (b) allMul.add(b); }
      ts.forEachChild(n, mvisit);
    };
    for (const s of region) mvisit(s);
    const cvisit = (n: ts.Node) => {
      if (ts.isBinaryExpression(n)) {
        const op = n.operatorToken.kind;
        if (op === SK.LessThanToken || op === SK.LessThanEqualsToken || op === SK.GreaterThanToken || op === SK.GreaterThanEqualsToken) {
          const a = symOfId(n.left), b = symOfId(n.right);
          if (a && b && allMul.has(a)) smallCmp.add(b);
          if (a && b && allMul.has(b)) smallCmp.add(a);
        }
      }
      ts.forEachChild(n, cvisit);
    };
    for (const s of region) cvisit(s);
    const guards: Guard[] = cand.filter(s => used.has(s)).map(s => ({ sym: s, lo: divisor.has(s) ? 1 : 0, hi: mulVar.has(s) || smallCmp.has(s) ? 1 << 15 : 1 << 29 }));
    if (!guards.length || guards.length > 8) return null;
    return { at: k, guards, isLoopBody };
  }

  splitPlan(stmts: readonly ts.Statement[]): { at: number; guards: Guard[]; res: FlowResult; fn: ts.Node; sets: GuardSet[] } | null {
    const dbg = (why: string) => { if (process.env.TSNET_SPLITLOG === '2') console.error(`[split?] ${stmts[0] ? this.c.where(stmts[0]) : ''} ${why}`); return null; };
    if (!this.c.ints || this.c.opts.noVersion || this.inFallback || this.versions.length >= 2 || !stmts.length) return dbg('off/fallback/depth');
    const f = this.frame;
    if (f.isGen || f.isAsync) return null;
    const block = stmts[0].parent;
    if (!ts.isBlock(block)) return null;
    // the enclosing function-like of the block (a loop body inside a lambda belongs to the lambda)
    let fn: ts.Node = block.parent;
    while (fn && !ts.isFunctionLike(fn) && !ts.isSourceFile(fn)) fn = fn.parent;
    if (!fn || ts.isSourceFile(fn) || fn !== f.node && !(ts.isArrowFunction(fn) || ts.isFunctionExpression(fn)) || this.versions.some(v => v.fn !== fn)) return dbg('fn');
    const flow = this.c.flow(fn);
    if (!flow) return null;
    // try splitting after each leading declaration (a guard on `const v = a[i]` helps most before `const c = v % w`)
    const pts: NonNullable<ReturnType<typeof this.splitPoint>>[] = [];
    const full = this.splitPoint(stmts, fn, flow);
    if (full) pts.push(full);
    for (let m = 1; full && m < full.at && pts.length < 3; m++) { const q = this.splitPoint(stmts, fn, flow, m); if (q && q.guards.length) pts.push(q); }
    if (!pts.length) return dbg('no point');
    let bestPlan: { at: number; guards: Guard[]; res: FlowResult; fn: ts.Node; sets: GuardSet[] } | null = null, bestBenefit = 0;
    for (const pt of pts) {
      const r = this.evalSplit(stmts, pt, fn, flow);
      if (r && r.benefit > bestBenefit) { bestBenefit = r.benefit; bestPlan = r.plan; }
    }
    if (process.env.TSNET_SPLITLOG) console.error(`[split] ${this.c.where(stmts[0])} ${bestPlan ? `at ${bestPlan.at} guards ${bestPlan.guards.map(g => g.sym.name + '∈[' + g.lo + ',' + g.hi + ']').join(' ')} benefit ${bestBenefit}` : 'none'}`);
    return bestPlan;
  }

  private evalSplit(stmts: readonly ts.Statement[], pt: { at: number; guards: Guard[]; isLoopBody: boolean }, fn: ts.Node, flow: { fi: import('./intflow.ts').FlowInt; base: FlowResult }): { benefit: number; plan: { at: number; guards: Guard[]; res: FlowResult; fn: ts.Node; sets: GuardSet[] } } | null {
    const dbg = (_: string) => null;
    const region = stmts.slice(pt.at);
    const outerSets = this.versions.length ? this.versions[this.versions.length - 1].sets : [];
    let sets: GuardSet[] = [...outerSets, { at: region[0], guards: pt.guards }];
    let res = flow.fi.analyzeGuarded(sets);
    for (let round = 0; round < 3; round++) {
      const bad = pt.guards.filter(g => flow.fi.fieldSyms.has(g.sym) && !res.fieldIntIn(g.sym, region[0].pos, region[region.length - 1].end));
      if (!bad.length) break;
      pt.guards = pt.guards.filter(g => !bad.includes(g));
      if (!pt.guards.length) return dbg('fields not int');
      sets = [...outerSets, { at: region[0], guards: pt.guards }];
      res = flow.fi.analyzeGuarded(sets);
    }
    // the benefit counts what nested loop-body splits (on locals that only become useful together with these
    // guards, like `const cur = heap.pop()` under guarded grid sizes) would add
    let probe = res;
    if (this.versions.length < 1) {
      const inner: GuardSet[] = [];
      const findLoops = (n: ts.Node) => {
        if (ts.isFunctionLike(n) || ts.isClassLike(n)) return;
        if ((ts.isForStatement(n) || ts.isWhileStatement(n) || ts.isDoStatement(n) || ts.isForOfStatement(n)) && ts.isBlock(n.statement)) {
          const ip = this.splitPoint(n.statement.statements, fn, flow);
          if (ip) inner.push({ at: n.statement.statements[ip.at], guards: ip.guards });
        }
        ts.forEachChild(n, findLoops);
      };
      for (const s of region) findLoops(s);
      if (inner.length) probe = flow.fi.analyzeGuarded([...sets, ...inner]);
    }
    let benefit = 0;
    const base = this.versions.length ? this.versions[this.versions.length - 1].res : flow.base;
    const walk = (n: ts.Node, depth: number) => {
      if (ts.isFunctionLike(n) || ts.isClassLike(n)) return;
      if (ts.isExpression(n) && !ts.isNumericLiteral(n) && !(ts.isIdentifier(n) && ts.isPropertyAccessExpression(n.parent) && n.parent.name === n) && fits32(probe.range(n)) && !fits32(base.range(n))) benefit += depth >= 2 ? 16 : depth === 1 ? 4 : 1;
      const d = ts.isForStatement(n) || ts.isWhileStatement(n) || ts.isDoStatement(n) || ts.isForOfStatement(n) || ts.isForInStatement(n) ? depth + 1 : depth;
      ts.forEachChild(n, c => walk(c, d));
    };
    for (const s of region) walk(s, pt.isLoopBody ? 1 : 0);
    if (benefit < 16) return null;
    return { benefit, plan: { at: pt.at, guards: pt.guards, res, fn, sets } };
  }

  emitSplit(region: readonly ts.Statement[], plan: { guards: Guard[]; res: FlowResult; fn: ts.Node; sets: GuardSet[] }, w: Writer) {
    const flow = this.c.flow(plan.fn)!;
    const srcOf = (g: Guard) => flow.fi.fieldSyms.has(g.sym) ? `${this.frame.thisRef ?? 'this'}.${this.memberName(this.checker.getTypeAtLocation(g.sym.valueDeclaration!.parent), g.sym.name)}` : this.conv(this.symRef(g.sym, region[0]), DOUBLE);
    const conds = plan.guards.map(g => `Js.IsIntIn(${srcOf(g)}, ${g.lo}, ${g.hi})`);
    const shadows = new Map<ts.Symbol, string>();
    const decls: string[] = [];
    for (const g of plan.guards) {
      const src = srcOf(g);
      const nm = this.declare(undefined, g.sym.name + '_i');
      decls.push(`int ${nm} = (int)${paren(src)};`);
      shadows.set(g.sym, nm);
    }
    w.line(`if (${conds.join(' && ')})`);
    w.line('{');
    w.indent();
    for (const d of decls) w.line(d);
    this.versions.push({ fn: plan.fn, res: plan.res, start: region[0].pos, end: region[region.length - 1].end, shadows, sets: plan.sets });
    this.c.mute++;
    try { this.block(region, w, true); }
    finally { this.c.mute--; this.versions.pop(); }
    w.dedent();
    w.line('}');
    w.line('else');
    w.line('{');
    w.indent();
    this.inFallback++;
    try { this.block(region, w, true); }
    finally { this.inFallback--; }
    w.dedent();
    w.line('}');
  }

  /** `const x = new Set()` / `new Map()` / `[]` whose value never leaves the function (see block). */
  poolable(st: ts.Statement): { sym: ts.Symbol; name: string; poolType: string } | null {
    if (!ts.isVariableStatement(st) || !(st.declarationList.flags & ts.NodeFlags.Const) || st.declarationList.declarations.length !== 1) return null;
    if (this.frame.isGen || this.frame.isAsync || this.c.opts.noPool) return null;
    const d = st.declarationList.declarations[0];
    if (!ts.isIdentifier(d.name) || !d.initializer || this.c.isModuleLevel(d)) return null;
    const init = skipParens(d.initializer);
    let kind: 'set' | 'map' | 'arr';
    if (ts.isNewExpression(init) && ts.isIdentifier(init.expression) && (!init.arguments || init.arguments.length === 0)
        && (init.expression.text === 'Set' || init.expression.text === 'Map') && this.c.types.isLibSymbol(this.symOf(init.expression)!)) kind = init.expression.text === 'Set' ? 'set' : 'map';
    else if (ts.isArrayLiteralExpression(init) && init.elements.length === 0) kind = 'arr';
    else return null;
    const sym = this.declSym(d);
    if (!sym) return null;
    const t = this.symCt(sym);
    if (t.k !== kind || containsTp(t)) return null;
    // the declaring function (escape analysis is relative to it)
    let fn: ts.Node = d;
    while (fn && !ts.isFunctionLike(fn) && !ts.isSourceFile(fn)) fn = fn.parent;
    if (!fn || ts.isSourceFile(fn)) return null;
    const body = (fn as ts.FunctionLikeDeclaration).body;
    if (!body) return null;
    const SELF = new Set(['add', 'set', 'sort', 'reverse', 'fill']);   // return the receiver: only as a statement
    const OK: Record<string, Set<string>> = {
      set: new Set(['has', 'add', 'delete', 'clear']),
      map: new Set(['get', 'has', 'set', 'delete', 'clear']),
      arr: new Set(['push', 'pop', 'shift', 'unshift', 'indexOf', 'lastIndexOf', 'includes', 'join', 'slice', 'concat', 'sort', 'reverse', 'fill', 'at']),
    };
    const CB = new Set(['some', 'every', 'find', 'findIndex', 'findLast', 'findLastIndex', 'filter', 'map', 'forEach', 'reduce']);
    let ok = true;
    const refOk = (id: ts.Identifier): boolean => {
      // inside a nested function the collection could outlive the call
      for (let q: ts.Node = id.parent; q && q !== fn; q = q.parent) if (ts.isFunctionLike(q)) return false;
      const p = id.parent;
      if (ts.isPropertyAccessExpression(p) && p.expression === id && !p.questionDotToken) {
        const name = p.name.text, gp = p.parent;
        if (ts.isCallExpression(gp) && gp.expression === p) {
          if (SELF.has(name) && !ts.isExpressionStatement(gp.parent)) return false;
          if (OK[kind].has(name)) return !gp.arguments.some(a => ts.isSpreadElement(a));
          // callback methods: a literal callback with ≤ 2 parameters cannot see the array (3rd argument)
          if (kind === 'arr' && CB.has(name)) {
            const cb = gp.arguments[0] && skipParens(gp.arguments[0]);
            const maxParams = name === 'reduce' ? 3 : 2;
            return !!cb && (ts.isArrowFunction(cb) || ts.isFunctionExpression(cb)) && cb.parameters.length <= maxParams && !cb.parameters.some(pp => pp.dotDotDotToken);
          }
          return false;
        }
        return name === (kind === 'arr' ? 'length' : 'size');
      }
      if (ts.isElementAccessExpression(p) && p.expression === id) return kind === 'arr' && !p.questionDotToken;
      if (ts.isForOfStatement(p) && p.expression === id) return true;
      if (ts.isSpreadElement(p) && p.expression === id && ts.isArrayLiteralExpression(p.parent)) return true;
      return false;
    };
    const visit = (n: ts.Node) => {
      if (!ok) return;
      if (ts.isIdentifier(n) && n !== d.name && this.checker.getSymbolAtLocation(n) === sym) { if (!refOk(n)) ok = false; return; }
      if (ts.isShorthandPropertyAssignment(n) && this.checker.getShorthandAssignmentValueSymbol(n) === sym) { ok = false; return; }
      ts.forEachChild(n, visit);
    };
    visit(body);
    if (!ok) return null;
    const el = (x: CT) => ctText(x.k === 'void' ? OBJ : x);
    const poolType = t.k === 'set' ? `JsSetPool<${el(t.t)}>` : t.k === 'map' ? `JsMapPool<${el(t.key)}, ${el(t.val)}>` : `JsArrayPool<${el((t as any).t)}>`;
    return { sym, name: d.name.text, poolType };
  }

  stmt(s: ts.Statement, w: Writer) {
    this.c.currentNode = s;
    switch (s.kind) {
      case SK.Block: w.line('{'); w.indent(); this.block((s as ts.Block).statements, w); w.dedent(); w.line('}'); return;
      case SK.EmptyStatement: return;
      case SK.VariableStatement: this.line(w, s); this.varDecls((s as ts.VariableStatement).declarationList, w); return;
      case SK.ExpressionStatement: this.line(w, s); this.exprStatement((s as ts.ExpressionStatement).expression, w); return;
      case SK.IfStatement: this.ifStmt(s as ts.IfStatement, w); return;
      case SK.ReturnStatement: this.line(w, s); this.returnStmt(s as ts.ReturnStatement, w); return;
      case SK.ForStatement: this.forStmt(s as ts.ForStatement, w); return;
      case SK.ForOfStatement: this.forOf(s as ts.ForOfStatement, w); return;
      case SK.ForInStatement: this.forIn(s as ts.ForInStatement, w); return;
      case SK.WhileStatement: this.whileStmt(s as ts.WhileStatement, w); return;
      case SK.DoStatement: this.doStmt(s as ts.DoStatement, w); return;
      case SK.BreakStatement: this.line(w, s); this.breakStmt(s as ts.BreakStatement, w); return;
      case SK.ContinueStatement: this.line(w, s); this.continueStmt(s as ts.ContinueStatement, w); return;
      case SK.ThrowStatement: this.line(w, s); this.throwStmt(s as ts.ThrowStatement, w); return;
      case SK.TryStatement: this.tryStmt(s as ts.TryStatement, w); return;
      case SK.SwitchStatement: this.switchStmt(s as ts.SwitchStatement, w); return;
      case SK.LabeledStatement: this.labeled(s as ts.LabeledStatement, w); return;
      case SK.FunctionDeclaration: this.localFunction(s as ts.FunctionDeclaration, w); return;
      case SK.InterfaceDeclaration: case SK.TypeAliasDeclaration: return;
      case SK.ClassDeclaration: this.classValueDecl(s as ts.ClassDeclaration, w); return;
      case SK.EnumDeclaration: {
        // an enum declared in a function: its class is module-level (constant members); computed members are
        // evaluated here, when the declaration runs
        const sink = (this.c as any).localEnumSink as { me: { enumDecl(st: ts.EnumDeclaration, w: Writer, init: Writer, fe: FnEmitter): void }; types: Writer } | undefined;
        if (!sink) { this.c.error('enum declaration outside a module', s); return; }
        sink.me.enumDecl(s as ts.EnumDeclaration, sink.types, w, this);
        return;
      }
      case SK.ImportDeclaration: case SK.ExportDeclaration: case SK.ExportAssignment: return;
    }
    this.c.error(`unsupported statement ${SK[s.kind]}`, s);
  }

  /** `const f = <T>(…) => …` inside a function: a generic local function (C# lambdas cannot be generic). */
  isLocalFnArrow(d: ts.VariableDeclaration): boolean {
    if (!d.initializer || !ts.isIdentifier(d.name) || !(ts.getCombinedNodeFlags(d) & ts.NodeFlags.Const)) return false;
    const init = skipParens(d.initializer);
    return (ts.isArrowFunction(init) || ts.isFunctionExpression(init)) && !!init.typeParameters?.length && !(init as ts.FunctionExpression).asteriskToken;
  }

  varDecls(list: ts.VariableDeclarationList, w: Writer) {
    for (const d of list.declarations) {
      if (this.c.isAliasDeclaration(d)) continue;   // `const C = THREE.Color` / `const { sqrt } = Math`: uses compile to the target
      if (ts.isIdentifier(d.name) && this.isLocalFnArrow(d)) {
        const fn = skipParens(d.initializer!) as ts.ArrowFunction;
        const sym = this.declSym(d);
        const name = this.declare(sym, d.name.text);
        const sig = this.checker.getSignatureFromDeclaration(fn)!;
        const { header, pre, frame } = this.c.signatureParts(this, fn, sig, name, false);
        this.frames.push({ ...frame, thisRef: this.frame.thisRef, thisCt: this.frame.thisCt });
        w.line(header);
        w.line('{');
        w.indent();
        this.c.emitFunctionBody(this, fn, pre, w);
        w.dedent();
        w.line('}');
        this.frames.pop();
        continue;
      }
      if (ts.isIdentifier(d.name)) {
        const sym = this.declSym(d);
        const t = this.symCt(sym!);
        const tt = t.k === 'void' || t.k === 'null' ? OBJ : t;
        if (sym && (this.hoisted.has(sym) || this.envDeclared.has(sym))) {
          if (d.initializer) w.line(`${this.names.get(sym)} = ${this.exAs(d.initializer, tt, this.checker.getTypeOfSymbol(sym))};`);
          continue;
        }
        // self-referencing initializer (a closure that uses the variable): declare first
        if (d.initializer && this.refersTo(d.initializer, sym!)) {
          const nm = this.declare(sym, d.name.text);
          w.line(`${ctText(tt)} ${nm} = ${this.defaultNull(tt)};`);
          w.line(`${nm} = ${this.exAs(d.initializer, tt)};`);
          continue;
        }
        // `const kids = obj.children` / `const u = mat.uniforms`: a const holding an engine collection / delegate keeps the
        // engine type (it aliases the engine's object, like JS) — uses convert where a TS type is wanted
        if (d.initializer && list.flags & ts.NodeFlags.Const && tt.k !== 'int' && !isContextSensitive(skipParens(d.initializer))) {
          const ie = this.ex(d.initializer);
          if (ie.softAs && unNull(ie.t).k === 'user') {
            // `const en = e as Enemy` (a downcast JS never checks): the local keeps e's class, members only Enemy declares
            // are read through a type test (see propAccessCore)
            const nm = this.declare(sym, d.name.text);
            this.ctOverride.set(sym!, ie.t);
            this.softLocals.set(sym!, ie.softAs);
            w.line(`${ctText(ie.t)} ${nm} = ${ie.c};`);
            continue;
          }
          if (ie.t.k === 'obj' && tt.k === 'arr') {
            // `const a = dyn as Fn[]` (dynArrayAlias): the local holds the original array, used dynamically
            const nm = this.declare(sym, d.name.text);
            this.ctOverride.set(sym!, OBJ);
            w.line(`object ${nm} = ${ie.c};`);
            continue;
          }
          if (keepEngineType(ie.t, tt, this.clr)) {
            const nm = this.declare(sym, d.name.text);
            this.ctOverride.set(sym!, ie.t);
            w.line(`${ctText(ie.t)} ${nm} = ${ie.c};`);
            continue;
          }
          const nm = this.declare(sym, d.name.text);
          w.line(`${ctText(tt)} ${nm} = ${this.conv(ie, tt, d.initializer, this.checker.getTypeOfSymbol(sym!))};`);
          continue;
        }
        const init = d.initializer ? this.exAs(d.initializer, tt, this.checker.getTypeOfSymbol(sym!)) : this.defaultNull(tt).replace('double.NaN', 'double.NaN');
        const nm = this.declare(sym, d.name.text);
        w.line(`${ctText(tt)} ${nm} = ${init};`);
      } else {
        if (!d.initializer) { this.c.error('destructuring declaration without initializer', d); continue; }
        const src = this.ex(d.initializer);
        const out: string[] = [];
        this.bindPattern(d.name, src, this.typeAt(d.initializer), out);
        for (const l of out) w.line(l);
      }
    }
  }

  /** Is `sym` assigned anywhere inside `n` (C# foreach variables are read-only)? */
  assignsTo(n: ts.Node, sym: ts.Symbol): boolean {
    let found = false;
    const isSym = (e: ts.Expression) => { const x = skipParens(e); return ts.isIdentifier(x) && this.checker.getSymbolAtLocation(x) === sym; };
    const visit = (x: ts.Node) => {
      if (found) return;
      if (ts.isBinaryExpression(x) && x.operatorToken.kind >= SK.FirstAssignment && x.operatorToken.kind <= SK.LastAssignment && isSym(x.left)) { found = true; return; }
      if ((ts.isPrefixUnaryExpression(x) || ts.isPostfixUnaryExpression(x)) && (x.operator === SK.PlusPlusToken || x.operator === SK.MinusMinusToken) && isSym(x.operand)) { found = true; return; }
      ts.forEachChild(x, visit);
    };
    visit(n);
    return found;
  }

  refersTo(n: ts.Node, sym: ts.Symbol): boolean {
    let found = false;
    const visit = (x: ts.Node) => {
      if (found) return;
      if (ts.isIdentifier(x) && this.checker.getSymbolAtLocation(x) === sym) { found = true; return; }
      ts.forEachChild(x, visit);
    };
    visit(n);
    return found;
  }

  exprStatement(expr: ts.Expression, w: Writer) {
    const n = skipParens(expr);
    if (ts.isConditionalExpression(n)) {
      // `c ? a() : b()` as a statement (also `return c ? voidA() : voidB()` in a void function): an if / else
      w.line(`if (${this.cond(n.condition)})`); w.line('{'); w.indent(); this.exprStatement(n.whenTrue, w); w.dedent(); w.line('}');
      w.line('else'); w.line('{'); w.indent(); this.exprStatement(n.whenFalse, w); w.dedent(); w.line('}');
      return;
    }
    if (ts.isBinaryExpression(n)) {
      const op = n.operatorToken.kind;
      if (op === SK.AmpersandAmpersandToken) { w.line(`if (${this.cond(n.left)})`); w.line('{'); w.indent(); this.exprStatement(n.right, w); w.dedent(); w.line('}'); return; }
      if (op === SK.BarBarToken) { w.line(`if (!${paren(this.cond(n.left))})`); w.line('{'); w.indent(); this.exprStatement(n.right, w); w.dedent(); w.line('}'); return; }
      if (op === SK.QuestionQuestionToken) {
        const a = this.exMaybe(n.left);
        if (isValueType(a.t)) { this.discard(a, w); return; }
        w.line(`if (${a.t.k === 'obj' ? `JsDyn.IsNullish(${a.c})` : `${a.c} == null`})`); w.line('{'); w.indent(); this.exprStatement(n.right, w); w.dedent(); w.line('}'); return;
      }
      if (op === SK.CommaToken) { this.exprStatement(n.left, w); this.exprStatement(n.right, w); return; }
      if (op === SK.EqualsToken) {
        const L = skipParens(n.left);
        if (ts.isArrayLiteralExpression(L) || ts.isObjectLiteralExpression(L)) { this.destructAssignStmt(L, n.right, w); return; }
        const tst = this.typedStore(L, n.right, true);
        if (tst) { w.line(`${tst.c};`); return; }
        const ma = this.methodAssign(n, L);
        if (ma) { w.line(`_ = ${ma.c};`); return; }
        const mo = this.clrMethodOverride(L, n.right);
        if (mo) { w.line(`_ = ${mo.c};`); return; }
        // `console.error = f` / `Math.random = f`: the expression form handles the built-in's replacement
        if (ts.isPropertyAccessExpression(L) && ts.isIdentifier(L.expression) && (L.expression.text === 'console' || L.expression.text === 'Math')) { w.line(`_ = ${this.assign(n).c};`); return; }
        const lv = this.lvalue(n.left);
        const tsL = this.typeAt(n.left);
        if (lv.dyn) { w.line(lv.dynSet!(this.exAs(n.right, OBJ, tsL)) + ';'); return; }
        if (lv.structSet) { w.line(`_ = ${lv.structSet('=', n.right)};`); return; }
        w.line(`${lv.c} = ${this.exAs(n.right, lv.t, tsL)};`);
        return;
      }
      if (op === SK.BarBarEqualsToken || op === SK.AmpersandAmpersandEqualsToken || op === SK.QuestionQuestionEqualsToken) {
        const lv = this.lvalue(n.left);
        if (lv.dyn && op !== SK.AmpersandAmpersandEqualsToken) { w.line(`_ = ${this.compound(n).c};`); return; }
        if (op === SK.QuestionQuestionEqualsToken) {
          if (isValueType(lv.t)) {
            const mb = this.maybeRead(n.left);
            if (mb) w.line(`if (${mb} == null) ${lv.c} = ${this.exAs(n.right, lv.t)};`);
            // a number member that may be missing (a type hole) reads as NaN: assign then
            else if (lv.t.k === 'double' && this.isMemberRead(n.left)) w.line(`if (double.IsNaN(${lv.c})) ${lv.c} = ${this.exAs(n.right, DOUBLE)};`);
            // another value-type member the object may lack (`g.sleeping ??= false` on an object given a narrower shape, a
            // copy of JSON lacking it): assign when it is absent
            else if (this.goneTest(n.left)) w.line(`if (${this.goneTest(n.left)}) ${lv.c} = ${this.exAs(n.right, lv.t)};`);
            return;
          }
          // (`x ??= null` on a `number | null`: the value converts as nullable — null stays null, not NaN)
          w.line(`${lv.c} ??= ${this.exAs(n.right, lv.t.k === 'nullable' && !this.mayBeNullish(n.right) ? lv.t.t : lv.t)};`);
          return;
        }
        const t = this.truthy({ c: lv.c, t: lv.t });
        w.line(`if (${op === SK.BarBarEqualsToken ? '!' + paren(t) : t}) ${lv.c} = ${this.exAs(n.right, lv.t)};`);
        return;
      }
    }
    if (ts.isConditionalExpression(n)) {
      w.line(`if (${this.cond(n.condition)})`); w.line('{'); w.indent(); this.exprStatement(n.whenTrue, w); w.dedent(); w.line('}');
      w.line('else'); w.line('{'); w.indent(); this.exprStatement(n.whenFalse, w); w.dedent(); w.line('}');
      return;
    }
    if (ts.isVoidExpression(n)) { const x = skipParens(n.expression); if (ts.isIdentifier(x) || ts.isLiteralExpression(x)) return; this.exprStatement(n.expression, w); return; }
    if (ts.isYieldExpression(n)) { this.yieldStmt(n, w); return; }
    if (ts.isCallExpression(n) && this.needsChain(n) && this.definedMethodBase(n)) {
      // o.m?.() of a declared method: a plain call
      const cb = this.chainBase(n)!;
      this.noChain.add(cb);
      try { this.exprStatement(n, w); } finally { this.noChain.delete(cb); }
      return;
    }
    const lmo = ts.isCallExpression(n) && this.needsChain(n) ? this.libMethodOpt(n) : null;
    if (lmo && (!(lmo.flags & ts.NodeFlags.OptionalChain) || !this.chainBase(lmo))) {
      // `p.catch?.(…)` of a built-in method: a plain call
      this.noChain.add(lmo);
      try { this.exprStatement(n, w); } finally { this.noChain.delete(lmo); }
      return;
    }
    if ((ts.isCallExpression(n) || ts.isPropertyAccessExpression(n) || ts.isElementAccessExpression(n)) && (this.needsChain(n) || lmo)) {
      // a?.b(); as a statement → if (a is {} t) t.b();
      // (`p?.catch?.(…)` of a built-in method: only the receiver short-circuits)
      const baseNode = lmo ? this.chainBase(lmo)! : this.chainBase(n)!;
      if (lmo) this.noChain.add(lmo);
      const base = this.ex(baseNode);
      if (base.t.k === 'ext' && base.t.name === '__clrmethod') {
        // an engine method called optionally (`o.dispose?.()` on an Object3D, `el.requestFullscreen?.().catch(…)`): it always
        // exists — a plain call
        this.noChain.add(baseNode);
        try { this.exprStatement(n, w); } finally { this.noChain.delete(baseNode); }
        return;
      }
      const tv = this.tmp('o');
      const bct = this.ct(this.c.nonNullable(this.typeAt(baseNode)));
      const inner0: CT = base.t.k === 'nullable' ? base.t.t : base.t;
      const pattern = base.t.k === 'nullable' ? `${base.c} is ${ctText(base.t.t)} ${tv}` : `${base.c} is {} ${tv}`;
      const sub: E = bct.k === 'void' || bct.k === 'obj' ? { c: tv, t: inner0 } : { c: this.conv({ c: tv, t: inner0 }, bct, baseNode), t: bct };
      w.line(`if (${pattern})`);
      w.line('{');
      w.indent();
      try { this.withSubst(baseNode, sub, () => this.exprStatement(n, w)); } finally { if (lmo) this.noChain.delete(lmo); }
      w.dedent();
      w.line('}');
      return;
    }
    if (ts.isDeleteExpression(n)) { w.line(`_ = ${this.ex(n).c};`); return; }
    const e = this.ex(n);
    this.discard(e, w, n);
  }

  discard(e: E, w: Writer, n?: ts.Expression) {
    let c = e.c;
    while (c.startsWith('(') && c.endsWith(')') && balanced(c.slice(1, -1))) c = c.slice(1, -1);
    if (e.t.k === 'void') { w.line(`${c};`); return; }
    w.line(`_ = ${c};`);
  }

  destructAssignStmt(pat: ts.ArrayLiteralExpression | ts.ObjectLiteralExpression, right: ts.Expression, w: Writer) {
    const src = this.ex(right);
    const tv = this.declare(undefined, '_d');
    w.line(`var ${tv} = ${src.c};`);
    const srcT = this.typeAt(right);
    if (ts.isArrayLiteralExpression(pat)) {
      pat.elements.forEach((el, i) => {
        if (ts.isOmittedExpression(el)) return;
        const target = ts.isBinaryExpression(el) && el.operatorToken.kind === SK.EqualsToken ? el.left : el;
        const lv = this.lvalue(target);
        const elT = src.t.k === 'arr' ? src.t.t : OBJ;
        const v: E = src.t.k === 'arr' ? { c: `${tv}[${i}d]`, t: elT } : { c: `JsDyn.Get((object)${tv}, ${i}d)`, t: OBJ };
        if (lv.dyn) w.line(lv.dynSet!(this.conv(v, OBJ)) + ';');
        else w.line(`${lv.c} = ${this.conv(v, lv.t, el)};`);
      });
    } else {
      for (const p of pat.properties) {
        let key: string, target: ts.Expression;
        if (ts.isShorthandPropertyAssignment(p)) { key = p.name.text; target = p.name; }
        else if (ts.isPropertyAssignment(p)) { key = this.propName(p.name); target = p.initializer; }
        else { this.c.error('unsupported destructuring assignment', p); continue; }
        const lv = this.lvalue(target);
        const m = src.t.k === 'user' ? this.c.memberOf(src.t, srcT, key, p) : null;
        const v: E = m ? { c: `${tv}.${m.cs}`, t: m.t } : src.t.k === 'rec' ? { c: `${tv}[${csStr(key)}]`, t: src.t.t } : { c: `JsDyn.Get((object)${tv}, ${csStr(key)})`, t: OBJ };
        w.line(`${lv.c} = ${this.conv(v, lv.t, p)};`);
      }
    }
  }

  ifStmt(s: ts.IfStatement, w: Writer) {
    this.line(w, s);
    w.line(`if (${this.cond(s.expression)})`);
    this.body(s.thenStatement, w);
    if (s.elseStatement) {
      w.line('else');
      this.body(s.elseStatement, w);
    }
  }

  /** A statement as a braced body. */
  body(s: ts.Statement, w: Writer) {
    w.line('{');
    w.indent();
    if (ts.isBlock(s)) this.block(s.statements, w); else this.stmt(s, w);
    w.dedent();
    w.line('}');
  }

  returnStmt(s: ts.ReturnStatement, w: Writer) {
    const f = this.frame;
    const fc = this.finCtx.length && this.finCtx[this.finCtx.length - 1].frame === f ? this.finCtx[this.finCtx.length - 1] : null;
    if (fc) {
      // the try of a try / finally whose finally may leave (finTry): the return completes after the finally block runs
      if (s.expression) {
        if (f.co) w.line(`${f.co}.__ret = ${this.conv(this.ex(s.expression), OBJ)};`);
        else if (f.isGen) { if (f.genIt) w.line(`${f.genIt}.__ret = ${this.conv(this.ex(s.expression), OBJ)};`); }
        else if (f.ret.k === 'void') this.exprStatement(s.expression, w);
        else w.line(`${fc.rv} = ${this.exAs(s.expression, f.ret)};`);
      }
      w.line(`${fc.pend} = 1; goto ${fc.id};`);
      return;
    }
    if (f.isGen) {
      if (f.co) {
        if (s.expression) w.line(`${f.co}.__ret = ${this.conv(this.ex(s.expression), OBJ)};`);
        w.line('return;');
        return;
      }
      if (s.expression && f.genIt) w.line(`${f.genIt}.__ret = ${this.conv(this.ex(s.expression), OBJ)};`);
      w.line('yield break;');
      return;
    }
    if (!s.expression) {
      if (f.isAsync && f.ret.k !== 'void') { w.line('return default;'); return; }
      if (f.ret.k !== 'void') { w.line(`return ${this.defaultNull(f.ret)};`); return; }
      w.line('return;');
      return;
    }
    if (f.ret.k === 'void') {
      if (ts.isConditionalExpression(skipParens(s.expression))) { this.exprStatement(s.expression, w); w.line('return;'); return; }
      const e = this.ex(s.expression);
      if (e.t.k !== 'void') this.discard(e, w, s.expression); else w.line(`${e.c};`);
      w.line('return;');
      return;
    }
    if (f.isAsync) {
      // return of a promise inside async: await it (JS adopts the promise; tick count differs slightly)
      let e = this.ex(s.expression);
      const ut = unNull(e.t);
      if (ut.k === 'clr' && ut.name === 'System.Threading.Tasks.Task') { const pt: CT = { k: 'promise', t: ut.args[0] ?? OBJ }; e = { c: this.conv(e, pt, s.expression), t: pt }; }
      if (e.t.k === 'promise') {
        const R = (f.ret as CT).k === 'void' ? OBJ : f.ret;
        const pe = ctEq(e.t.t, R) ? e.c : this.conv(e, { k: 'promise', t: R }, s.expression);
        w.line(`return JsPromise.AdoptReturn<${ctText(R)}>(${pe});`); return;
      }
      w.line(`return ${this.conv(e, f.ret, s.expression, this.typeAt(s.expression))};`);
      return;
    }
    if (f.srcRet) { w.line(`return ${this.conv({ c: this.exAs(s.expression, f.srcRet), t: f.srcRet }, f.ret, s.expression)};`); return; }
    w.line(`return ${this.exAs(s.expression, f.ret)};`);
  }

  /** `yield v` / `yield* g` in a coroutine generator: an await on the generator object, whose result is what next(v)
   *  sent (yield) or the inner generator's return value (yield*), converted to the expression's TS type. */
  yieldCall(y: ts.YieldExpression): string {
    const f = this.frame;
    const prot = yieldInFinallyScope(y) ? 'true' : 'false';
    if (y.asteriskToken && f.isAsync) {
      // yield* in an async generator: each value of the inner async iterable (or sync iterable, awaited) is yielded; the
      // expression is the inner iterator's return value
      const T = ctText(f.ret);
      const it = this.tmp('yi'), r = this.tmp('yr');
      return `((System.Func<JsPromise<object>>)(async () => { var ${it} = JsAsyncIter.Of<${T}>(${this.exAs(y.expression!, OBJ)}); while (true) { var ${r} = await ${it}.NextAsync(); if (${r}.done) return (object)${r}.value; await ${f.co}.__Yield(${r}.value, ${prot}); } }))()`;
    }
    if (y.asteriskToken) {
      const e = this.ex(y.expression!);
      const t = unNull(e.t);
      const src = t.k === 'iter' ? e.c : t.k === 'obj' ? `JsIterator.AsGen<${ctText(f.ret)}>(${e.c})` : `JsIterator.From(${this.iterOf(e, y.expression!, f.ret)})`;
      return `${f.co}.__YieldFrom(${src}, ${prot})`;
    }
    const v = y.expression ? this.exAs(y.expression, f.ret) : this.defaultNull(f.ret);
    // (async generators await the yielded value first, like JS)
    return `${f.co}.__Yield(${f.isAsync ? `await JsPromise.Resolve<${ctText(f.ret)}>(${v})` : v}, ${prot})`;
  }
  yieldExpr(y: ts.YieldExpression): E {
    const f = this.frame;
    if (!f.isGen) { this.c.error('yield outside a generator', y); return { c: 'default', t: OBJ }; }
    if (!f.co) { this.c.error('internal: a yield used as a value in a generator compiled as an iterator method', y); return { c: 'default', t: OBJ }; }
    const raw: E = { c: `(await ${this.yieldCall(y)})`, t: OBJ };
    const tt = this.ct(this.typeAt(y));
    if (tt.k === 'void' || tt.k === 'null' || tt.k === 'obj') return raw;
    return { c: this.conv(raw, tt, y), t: tt };
  }

  yieldStmt(y: ts.YieldExpression, w: Writer) {
    const f = this.frame;
    if (!f.isGen) { this.c.error('yield outside a generator', y); return; }
    if (f.co) { w.line(`await ${this.yieldCall(y)};`); return; }
    if (y.asteriskToken) {
      const e = this.ex(y.expression!);
      const v = this.tmp('y');
      w.line(`foreach (var ${v} in ${this.iterOf(e, y.expression!, f.ret)}) yield return ${v};`);
      return;
    }
    w.line(`yield return ${y.expression ? this.exAs(y.expression, f.ret) : this.defaultNull(f.ret)};`);
  }

  throwStmt(s: ts.ThrowStatement, w: Writer) {
    const e = this.ex(s.expression);
    if (e.t.k === 'ext' && e.t.name.startsWith('JsError')) { w.line(`throw ${e.c};`); return; }
    if (e.t.k === 'user' && e.t.ut.isErrorClass) { w.line(`throw ${e.c};`); return; }
    w.line(`throw JsError.FromThrown(${this.conv(e, OBJ)});`);
  }

  /** Open finTry forms (innermost last): their label, pending-completion and return-value variables. */
  finCtx: { id: string; pend: string; rv: string; frame: Frame; jumpDepth: number; pending: { code: number; stmt: ts.BreakStatement | ts.ContinueStatement }[] }[] = [];
  /** A break / continue inside the try of a finTry form, to a loop / label outside it: it completes after the finally. */
  finJump(s: ts.BreakStatement | ts.ContinueStatement, w: Writer): boolean {
    const fc = this.finCtx.length && this.finCtx[this.finCtx.length - 1].frame === this.frame ? this.finCtx[this.finCtx.length - 1] : null;
    if (!fc) return false;
    const target = s.label ? [...this.jumps].reverse().find(j => j.label === s.label!.text) : [...this.jumps].reverse().find(j => j.kind === 'loop' || (ts.isBreakStatement(s) && j.kind === 'switch'));
    const idx = target ? this.jumps.lastIndexOf(target) : -1;
    if (idx < 0 || idx >= fc.jumpDepth) return false;
    const code = 2 + fc.pending.length;
    fc.pending.push({ code, stmt: s });
    w.line(`${fc.pend} = ${code}; goto ${fc.id};`);
    return true;
  }
  /** Does this finally block leave on its own (a return, or a break / continue to a target outside it)? C# forbids that
   *  inside `finally`: the try statement is then compiled as finTry. */
  finallyExits(b: ts.Block): boolean {
    let found = false;
    const visit = (n: ts.Node, loops: number, labels: string[]) => {
      if (found || ts.isFunctionLike(n) || ts.isClassLike(n)) return;
      if (ts.isReturnStatement(n)) { found = true; return; }
      if (ts.isBreakStatement(n) || ts.isContinueStatement(n)) {
        if (n.label ? !labels.includes(n.label.text) : loops === 0) { found = true; return; }
      }
      const isLoop = ts.isIterationStatement(n, false), isSwitch = ts.isSwitchStatement(n);
      const lab = ts.isLabeledStatement(n) ? [...labels, n.label.text] : labels;
      ts.forEachChild(n, c => visit(c, loops + (isLoop || (isSwitch && !ts.isContinueStatement(c)) ? 1 : 0), lab));
    };
    ts.forEachChild(b, c => visit(c, 0, []));
    return found;
  }
  /** try { A } [catch { C }] finally { B } where B returns / breaks / continues (C# forbids leaving a finally): A (and C)
   *  run in a try that records how they completed (a value returned, a jump, an exception); B runs after it, outside any
   *  C# finally — a return in B simply returns, overriding A's completion like JS — then A's completion resumes. */
  finTry(s: ts.TryStatement, w: Writer) {
    const f = this.frame;
    const id = this.tmp('fin');
    const fc = { id, pend: `${id}_p`, rv: `${id}_r`, frame: f, jumpDepth: this.jumps.length, pending: [] as { code: number; stmt: ts.BreakStatement | ts.ContinueStatement }[] };
    const hasValue = !f.isGen && f.ret.k !== 'void';
    w.line(`int ${fc.pend} = 0; System.Exception ${id}_x = null;${hasValue ? ` ${ctText(f.ret)} ${fc.rv} = default;` : ''}`);
    this.finCtx.push(fc);
    w.line('try');
    w.line('{');
    w.indent();
    if (s.catchClause) this.tryStmt(s, w, true);
    else this.block(s.tryBlock.statements, w);
    w.dedent();
    w.line('}');
    w.line(`catch (System.Exception ${id}_e) { ${id}_x = ${id}_e; }`);
    this.finCtx.pop();
    w.line(`${id}:;`);
    this.body(s.finallyBlock!, w);
    w.line(`if (${id}_x != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(${id}_x).Throw();`);
    const ret = f.co || f.isGen ? (f.co ? 'return;' : 'yield break;') : hasValue ? `return ${fc.rv};` : 'return;';
    w.line(`if (${fc.pend} == 1) ${ret}`);
    for (const j of fc.pending) {
      w.line(`if (${fc.pend} == ${j.code})`);
      w.line('{');
      w.indent();
      if (ts.isBreakStatement(j.stmt)) this.breakStmt(j.stmt, w); else this.continueStmt(j.stmt, w);
      w.dedent();
      w.line('}');
    }
  }

  tryStmt(s: ts.TryStatement, w: Writer, noFinally = false) {
    if (!noFinally && s.finallyBlock && this.finallyExits(s.finallyBlock)) { this.line(w, s); this.finTry(s, w); return; }
    this.line(w, s);
    w.line('try');
    this.body(s.tryBlock, w);
    if (s.catchClause) {
      const cc = s.catchClause;
      const ev = this.declare(undefined, '_ex');
      // a coroutine generator closed by return(v) unwinds with JsGenReturn: only its finally blocks run
      w.line(`catch (System.Exception ${ev}) when (${ev} is not JsAdoptReturn${this.frame.co ? ' and not JsGenReturn' : ''})`);
      w.line('{');
      w.indent();
      if (cc.variableDeclaration) {
        const vd = cc.variableDeclaration;
        if (ts.isIdentifier(vd.name)) {
          const sym = this.declSym(vd);
          const t = this.ct(this.checker.getTypeOfSymbol(sym!));
          const nm = this.declare(sym, vd.name.text);
          if (t.k === 'obj') w.line(`object ${nm} = Js.Caught(${ev});`);
          else w.line(`${ctText(t)} ${nm} = JsDyn.Coerce<${ctText(t)}>(Js.Caught(${ev}));`);
        } else {
          // `catch ({ message, code })`: destructure the thrown value
          const out: string[] = [];
          this.bindPattern(vd.name, { c: `Js.Caught(${ev})`, t: OBJ }, this.typeAt(vd), out);
          for (const l of out) w.line(l);
        }
      }
      this.block(cc.block.statements, w);
      w.dedent();
      w.line('}');
    }
    if (s.finallyBlock && !noFinally) {
      w.line('finally');
      this.body(s.finallyBlock, w);
    }
  }

  // ── loops ─────────────────────────────────────────────────────────────────────────────────

  private takeLabel(): string | null { const l = this.pendingLabel; this.pendingLabel = null; return l; }

  /** Is any `let` declared in this for-initializer captured by a closure inside the loop? */
  capturedLoopVars(s: ts.ForStatement): ts.Symbol[] {
    const init = s.initializer;
    if (!init || !ts.isVariableDeclarationList(init) || !(init.flags & (ts.NodeFlags.Let | ts.NodeFlags.Const))) return [];
    const syms: ts.Symbol[] = [];
    for (const d of init.declarations) if (ts.isIdentifier(d.name)) { const sy = this.declSym(d); if (sy) syms.push(sy); }
    const captured = new Set<ts.Symbol>();
    const visit = (x: ts.Node, inFn: boolean) => {
      if (ts.isIdentifier(x) && inFn) { const sy = this.checker.getSymbolAtLocation(x); if (sy && syms.includes(sy)) captured.add(sy); }
      const fn = inFn || ts.isFunctionLike(x);
      ts.forEachChild(x, c => visit(c, fn));
    };
    visit(s.statement, false);
    if (s.condition) visit(s.condition, false);
    if (s.incrementor) visit(s.incrementor, false);
    return syms.filter(x => captured.has(x));
  }

  forStmt(s: ts.ForStatement, w: Writer) {
    this.line(w, s);
    this.traceLoop(w, s);
    const label = this.takeLabel();
    const captured = this.capturedLoopVars(s);
    const jump: Jump = { kind: 'loop', label: label ?? undefined, brk: this.tmp('brk'), cont: this.tmp('cont') };
    w.line('{');
    w.indent();
    if (captured.length) {
      // per-iteration bindings (JS `let` semantics when closures capture the loop variable)
      const init = s.initializer as ts.VariableDeclarationList;
      const outer = new Map<ts.Symbol, string>();
      for (const d of init.declarations) {
        const sym = this.declSym(d)!;
        const t = this.symCt(sym);
        const on = this.declare(undefined, (d.name as ts.Identifier).text + '_next');
        outer.set(sym, on);
        w.line(`${ctText(t)} ${on} = ${d.initializer ? this.exAs(d.initializer, t) : this.defaultNull(t)};`);
      }
      const first = this.declare(undefined, '_first');
      w.line(`bool ${first} = true;`);
      w.line('while (true)');
      w.line('{');
      w.indent();
      const inner = new Map<ts.Symbol, string>();
      for (const d of init.declarations) {
        const sym = this.declSym(d)!;
        const t = this.symCt(sym);
        const nm = this.declare(sym, (d.name as ts.Identifier).text);
        inner.set(sym, nm);
        w.line(`${ctText(t)} ${nm} = ${outer.get(sym)};`);
      }
      if (s.incrementor) { w.line(`if (!${first})`); w.line('{'); w.indent(); this.exprStatement(s.incrementor, w); w.dedent(); w.line('}'); }
      w.line(`${first} = false;`);
      if (s.condition) w.line(`if (!${paren(this.cond(s.condition))}) break;`);
      (jump as any).forceCont = true;   // `continue` must reach the copy-back below
      this.jumps.push(jump);
      w.line('{'); w.indent();
      if (ts.isBlock(s.statement)) this.block(s.statement.statements, w); else this.stmt(s.statement, w);
      w.dedent(); w.line('}');
      this.jumps.pop();
      w.line(`${jump.cont}:`);
      for (const [sym, on] of outer) w.line(`${on} = ${inner.get(sym)};`);
      w.dedent();
      w.line('}');
    } else {
      if (s.initializer) {
        if (ts.isVariableDeclarationList(s.initializer)) this.varDecls(s.initializer, w);
        else this.exprStatement(s.initializer, w);
      }
      const condC = s.condition ? this.cond(s.condition) : '';
      let inc = '';
      if (s.incrementor) {
        const iw = new Writer();
        this.exprStatement(s.incrementor, iw);
        const lines = iw.lines.map(l => l.trim()).filter(l => !l.startsWith('#line'));
        if (lines.length === 1 && lines[0].endsWith(';') && !lines[0].startsWith('if') && !lines[0].includes('\n')) inc = lines[0].slice(0, -1);
        else inc = '';
        if (!inc) {
          // complex incrementor: emulate with a continue label (every `continue` must reach it)
          (jump as any).forceCont = true;
          w.line(`for (; ${condC};)`);
          this.loopBody(s.statement, w, jump, () => { for (const l of iw.lines) w.raw(l); });
          w.dedent(); w.line('}');
          if (jump.usedBrk) w.line(`${jump.brk}:;`);
          return;
        }
      }
      w.line(`for (; ${condC}; ${inc})`);
      this.loopBody(s.statement, w, jump);
    }
    w.dedent();
    w.line('}');
    if (jump.usedBrk) w.line(`${jump.brk}:;`);
  }

  /** Emit a loop body with break/continue targets; `tail` runs at the continue point. */
  loopBody(body: ts.Statement, w: Writer, jump: Jump, tail?: () => void) {
    this.jumps.push(jump);
    w.line('{');
    w.indent();
    if (ts.isBlock(body)) this.block(body.statements, w); else this.stmt(body, w);
    if (jump.usedCont || tail) { w.line(`${jump.cont}:;`); }
    if (tail) tail();
    w.dedent();
    w.line('}');
    this.jumps.pop();
  }

  whileStmt(s: ts.WhileStatement, w: Writer) {
    this.line(w, s);
    this.traceLoop(w, s);
    const label = this.takeLabel();
    const jump: Jump = { kind: 'loop', label: label ?? undefined, brk: this.tmp('brk'), cont: this.tmp('cont') };
    w.line(`while (${this.cond(s.expression)})`);
    this.loopBody(s.statement, w, jump);
    if (jump.usedBrk) w.line(`${jump.brk}:;`);
  }

  doStmt(s: ts.DoStatement, w: Writer) {
    this.line(w, s);
    this.traceLoop(w, s);
    const label = this.takeLabel();
    const jump: Jump = { kind: 'loop', label: label ?? undefined, brk: this.tmp('brk'), cont: this.tmp('cont') };
    w.line('do');
    this.loopBody(s.statement, w, jump);
    w.line(`while (${this.cond(s.expression)});`);
    if (jump.usedBrk) w.line(`${jump.brk}:;`);
  }

  forOf(s: ts.ForOfStatement, w: Writer) {
    this.line(w, s);
    if (s.awaitModifier) { this.forAwait(s, w); return; }
    const label = this.takeLabel();
    const jump: Jump = { kind: 'loop', label: label ?? undefined, brk: this.tmp('brk'), cont: this.tmp('cont') };
    // Map/Set iteration (directly or through .values()/.keys()/.entries()) uses the allocation-free live enumerator
    let liveMap: { recv: E; mt: { k: 'map'; key: CT; val: CT }; part: 'kv' | 'k' | 'v' } | null = null;
    let liveSet: { recv: E; st: { k: 'set'; t: CT } } | null = null;
    {
      const ex0 = skipParens(s.expression);
      if (ts.isCallExpression(ex0) && ex0.arguments.length === 0 && ts.isPropertyAccessExpression(ex0.expression) && !(ex0.flags & ts.NodeFlags.OptionalChain)) {
        const mname = ex0.expression.name.text;
        const rt = unNull(this.ct(this.typeAt(ex0.expression.expression)));
        const msym = this.checker.getSymbolAtLocation(ex0.expression.name);
        if (msym && this.c.types.isLibSymbol(msym) && (mname === 'values' || mname === 'keys' || mname === 'entries')) {
          if (rt.k === 'map') liveMap = { recv: this.ex(ex0.expression.expression), mt: rt, part: mname === 'entries' ? 'kv' : mname === 'keys' ? 'k' : 'v' };
          else if (rt.k === 'set' && mname !== 'entries') liveSet = { recv: this.ex(ex0.expression.expression), st: rt };
        }
      }
    }
    const it = liveMap ? liveMap.recv : liveSet ? liveSet.recv : this.ex(s.expression);
    const itT = this.typeAt(s.expression);
    const decl = s.initializer;
    let elemCt: CT;
    let src: string;
    let mapKV = false;
    let livePart: 'k' | 'v' | null = null;
    const t = it.t.k === 'nullable' ? it.t.t : it.t;
    switch (liveMap ? 'livemap' : t.k) {
      case 'livemap':
        src = `${paren(this.conv(it, liveMap!.mt))}.Live()`;
        if (liveMap!.part === 'kv') { elemCt = { k: 'arr', t: this.c.types.commonCt([liveMap!.mt.key, liveMap!.mt.val]) }; mapKV = true; }
        else { livePart = liveMap!.part; elemCt = liveMap!.part === 'k' ? liveMap!.mt.key : liveMap!.mt.val; }
        break;
      case 'set': elemCt = (t as any).t; src = `${paren(it.c)}.Live()`; break;
      case 'arr': case 'iter': elemCt = (t as any).t; src = it.c; break;
      case 'map': elemCt = { k: 'arr', t: this.c.types.commonCt([(t as any).key, (t as any).val]) }; src = `${paren(it.c)}.Live()`; mapKV = true; break;
      case 'string': elemCt = STRING; src = `JsStr.Iterate(${it.c})`; break;
      case 'user': {
        const ue = this.userIterEl(t);
        if (ue) { elemCt = ue; src = it.c; break; }
        this.c.fallback('for…of over a dynamic value', s.expression, 0);
        elemCt = OBJ; src = `JsDyn.Iterate(${this.conv(it, OBJ)})`;
        break;
      }
      case 'ext': if (t.name.startsWith('BdvEngine.Three.')) { elemCt = DOUBLE; src = `${it.c}.ToDoubleArray()`; break; }
      // fallthrough
      default: {
        const ce = t.k === 'clr' ? this.clr.iterable(t) : null;
        if (ce) { elemCt = ce.el; src = ce.live(it.c); break; }
        this.c.fallback('for…of over a dynamic value', s.expression, 0);
        elemCt = OBJ; src = `JsDyn.Iterate(${this.conv(it, OBJ)})`;
      }
    }
    const pre: string[] = [];
    let varName: string;
    if (decl && ts.isVariableDeclarationList(decl)) {
      const d = decl.declarations[0];
      if (ts.isIdentifier(d.name)) {
        const sym = this.declSym(d)!;
        const vt = this.ct(this.checker.getTypeOfSymbol(sym));
        if (mapKV) {
          const kv = this.declare(undefined, '_kv');
          varName = kv;
          const nm = this.declare(sym, d.name.text);
          const mt = t as { k: 'map'; key: CT; val: CT };
          const u = (vt.k === 'arr' ? vt.t : OBJ);
          pre.push(`${ctText(vt)} ${nm} = JsArray<${ctText(u)}>.Of(${this.conv({ c: kv + '.Key', t: mt.key }, u)}, ${this.conv({ c: kv + '.Value', t: mt.val }, u)});`);
        } else if (livePart) {
          const kv = this.declare(undefined, '_kv');
          varName = kv;
          const nm = this.declare(sym, d.name.text);
          pre.push(`${ctText(vt)} ${nm} = ${this.conv({ c: `${kv}.${livePart === 'k' ? 'Key' : 'Value'}`, t: elemCt }, vt, d)};`);
        } else if (ctEq(vt, elemCt) && !this.assignsTo(s.statement, sym)) {
          varName = this.declare(sym, d.name.text);
        } else {
          const raw = this.declare(undefined, '_e');
          varName = raw;
          const nm = this.declare(sym, d.name.text);
          pre.push(`${ctText(vt)} ${nm} = ${this.conv({ c: raw, t: elemCt }, vt, d)};`);
        }
      } else if (mapKV && ts.isArrayBindingPattern(d.name)) {
        const kv = this.declare(undefined, '_kv');
        varName = kv;
        const mt = t as { k: 'map'; key: CT; val: CT };
        const els = d.name.elements;
        const bindOne = (el: ts.ArrayBindingElement | undefined, code: string, ct: CT) => {
          if (!el || ts.isOmittedExpression(el)) return;
          if (ts.isIdentifier(el.name)) {
            const sym = this.checker.getSymbolAtLocation(el.name)!;
            const vt = this.ct(this.checker.getTypeOfSymbol(sym));
            const nm = this.declare(sym, el.name.text);
            pre.push(`${ctText(vt)} ${nm} = ${el.initializer ? this.coalesce({ c: code, t: ct }, el.initializer, vt) : this.conv({ c: code, t: ct }, vt, el)};`);
          } else this.bindPattern(el.name, { c: code, t: ct }, this.checker.getTypeAtLocation(el), pre, el.initializer);
        };
        bindOne(els[0], kv + '.Key', mt.key);
        bindOne(els[1], kv + '.Value', mt.val);
      } else {
        const raw = this.declare(undefined, '_e');
        varName = raw;
        const rawRead = livePart ? `${raw}.${livePart === 'k' ? 'Key' : 'Value'}` : raw;
        this.bindPattern(d.name, { c: rawRead, t: elemCt }, this.c.nonNullable(this.checker.getTypeAtLocation(d)), pre);
      }
    } else {
      // for (x of arr) with an existing variable
      const raw = this.declare(undefined, '_e');
      varName = raw;
      const lv = this.lvalue(decl as ts.Expression);
      pre.push(`${lv.c} = ${this.conv({ c: livePart ? `${raw}.${livePart === 'k' ? 'Key' : 'Value'}` : raw, t: elemCt }, lv.t)};`);
    }
    w.line(`foreach (var ${varName} in ${src})`);
    this.jumps.push(jump);
    w.line('{');
    w.indent();
    for (const p of pre) w.line(p);
    if (ts.isBlock(s.statement)) this.block(s.statement.statements, w); else this.stmt(s.statement, w);
    if (jump.usedCont) w.line(`${jump.cont}:;`);
    w.dedent();
    w.line('}');
    this.jumps.pop();
    if (jump.usedBrk) w.line(`${jump.brk}:;`);
  }

  forIn(s: ts.ForInStatement, w: Writer) {
    this.line(w, s);
    const label = this.takeLabel();
    const jump: Jump = { kind: 'loop', label: label ?? undefined, brk: this.tmp('brk'), cont: this.tmp('cont') };
    const o = this.ex(s.expression);
    const t = unNull(o.t);
    let src: string;
    if (t.k === 'rec') src = `${paren(o.c)}.ForIn()`;
    else src = `JsObj.ForIn(${this.conv(o, OBJ)})`;
    const decl = s.initializer;
    let varName: string;
    const pre: string[] = [];
    if (ts.isVariableDeclarationList(decl)) {
      const d = decl.declarations[0];
      varName = this.declare(this.declSym(d), (d.name as ts.Identifier).text);
    } else {
      const raw = this.declare(undefined, '_k');
      varName = raw;
      const lv = this.lvalue(decl as ts.Expression);
      pre.push(`${lv.c} = ${raw};`);
    }
    w.line(`foreach (string ${varName} in ${src})`);
    this.jumps.push(jump);
    w.line('{'); w.indent();
    for (const p of pre) w.line(p);
    if (ts.isBlock(s.statement)) this.block(s.statement.statements, w); else this.stmt(s.statement, w);
    if (jump.usedCont) w.line(`${jump.cont}:;`);
    w.dedent(); w.line('}');
    this.jumps.pop();
    if (jump.usedBrk) w.line(`${jump.brk}:;`);
  }

  labeled(s: ts.LabeledStatement, w: Writer) {
    const label = s.label.text;
    const inner = s.statement;
    if (ts.isForStatement(inner) || ts.isForOfStatement(inner) || ts.isForInStatement(inner) || ts.isWhileStatement(inner) || ts.isDoStatement(inner)) {
      this.pendingLabel = label;
      this.stmt(inner, w);
      return;
    }
    const jump: Jump = { kind: 'label', label, brk: this.tmp('brk') };
    this.jumps.push(jump);
    this.body(inner, w);
    this.jumps.pop();
    if (jump.usedBrk) w.line(`${jump.brk}:;`);
  }

  breakStmt(s: ts.BreakStatement, w: Writer) {
    if (this.finJump(s, w)) return;
    if (s.label) {
      const j = [...this.jumps].reverse().find(j => j.label === s.label!.text);
      if (!j) { this.c.error('unknown break label', s); return; }
      j.usedBrk = true;
      w.line(`goto ${j.brk};`);
      return;
    }
    const j = [...this.jumps].reverse().find(j => j.kind === 'loop' || j.kind === 'switch');
    if (!j) { this.c.error('break outside a loop/switch', s); return; }
    if (j.kind === 'switch' && !j.csSwitch) { j.usedBrk = true; w.line(`goto ${j.brk};`); return; }
    // a plain break works if no non-C# construct intervenes
    w.line('break;');
  }

  continueStmt(s: ts.ContinueStatement, w: Writer) {
    if (this.finJump(s, w)) return;
    const target = s.label ? [...this.jumps].reverse().find(j => j.label === s.label!.text && j.kind === 'loop') : [...this.jumps].reverse().find(j => j.kind === 'loop');
    if (!target) { this.c.error('continue outside a loop', s); return; }
    // innermost loop with no label and no special continue point → plain continue
    const innermostLoop = [...this.jumps].reverse().find(j => j.kind === 'loop');
    if (target === innermostLoop && !target.cont?.startsWith('__force')) {
      // per-iteration-copy loops place the continue label before the copy-back
      if (target.cont && this.needsContLabel(target)) { target.usedCont = true; w.line(`goto ${target.cont};`); return; }
      w.line('continue;');
      return;
    }
    target.usedCont = true;
    w.line(`goto ${target.cont};`);
  }
  needsContLabel(j: Jump): boolean { return (j as any).forceCont === true; }

  // ── switch ────────────────────────────────────────────────────────────────────────────────

  switchStmt(s: ts.SwitchStatement, w: Writer) {
    this.line(w, s);
    const label = this.takeLabel();
    let disc = this.ex(s.expression);
    if (disc.t.k === 'int') disc = { c: `((double)(${disc.c}))`, t: DOUBLE };
    const dt = unNull(disc.t);
    const clauses = s.caseBlock.clauses;
    // constant cases → a C# switch (fallthrough via goto case)
    const consts: (string | null)[] = [];
    let allConst = dt.k === 'double' || dt.k === 'string' || dt.k === 'obj';
    const seen = new Set<string>();
    for (const c of clauses) {
      if (ts.isDefaultClause(c)) { consts.push(null); continue; }
      const v = this.constCase(c.expression, dt);
      if (v === null || seen.has(v)) { allConst = false; break; }
      seen.add(v);
      consts.push(v);
    }
    const jump: Jump = { kind: 'switch', label: label ?? undefined, brk: this.tmp('brk'), csSwitch: allConst };
    this.jumps.push(jump);
    if (allConst) {
      w.line(`switch (${disc.c})`);
      w.line('{');
      w.indent();
      clauses.forEach((c, i) => {
        w.line(consts[i] === null ? 'default:' : `case ${consts[i]}:`);
        if (c.statements.length === 0) {
          if (i === clauses.length - 1) { w.indent(); w.line('break;'); w.dedent(); }
          return;   // stacked labels fall through
        }
        w.line('{');
        w.indent();
        this.block(c.statements, w);
        const last = c.statements[c.statements.length - 1];
        if (!isTerminator(last)) {
          if (i === clauses.length - 1) w.line('break;');
          else {
            // fall through to the next clause
            const nx = consts[i + 1];
            w.line(nx === null ? 'goto default;' : `goto case ${nx};`);
          }
        }
        w.dedent();
        w.line('}');
      });
      w.dedent();
      w.line('}');
    } else {
      const tv = this.declare(undefined, '_sw');
      w.line('{');
      w.indent();
      w.line(`var ${tv} = ${disc.c};`);
      const labels = clauses.map(() => this.tmp('case'));
      let defaultLabel: string | null = null;
      clauses.forEach((c, i) => {
        if (ts.isDefaultClause(c)) { defaultLabel = labels[i]; return; }
        const ce = this.ex(c.expression);
        const eq = this.strictEq({ c: tv, t: disc.t }, ce);
        w.line(`if (${eq}) goto ${labels[i]};`);
      });
      jump.usedBrk = true;
      w.line(`goto ${defaultLabel ?? jump.brk};`);
      clauses.forEach((c, i) => {
        w.line(`${labels[i]}:;`);
        if (c.statements.length) {
          w.line('{'); w.indent();
          this.block(c.statements, w);
          w.dedent(); w.line('}');
        }
      });
      w.dedent();
      w.line('}');
    }
    this.jumps.pop();
    if (jump.usedBrk) w.line(`${jump.brk}:;`);
  }

  strictEq(a: E, b: E): string {
    const at = unNull(a.t), bt = unNull(b.t);
    if (isNum(at) && isNum(bt)) return `(${a.c} == ${b.c})`;
    if (at.k === 'string' && bt.k === 'string') return `(${a.c} == ${b.c})`;
    if (at.k === 'bool' && bt.k === 'bool') return `(${a.c} == ${b.c})`;
    return `Js.StrictEquals(${this.conv(a, OBJ)}, ${this.conv(b, OBJ)})`;
  }

  constCase(e: ts.Expression, dt: CT): string | null {
    const n = skipParens(e);
    if (ts.isStringLiteralLike(n)) return dt.k === 'string' || dt.k === 'obj' ? csStr(n.text) : null;
    if (ts.isNumericLiteral(n)) return dt.k === 'double' || dt.k === 'obj' ? csNum(Number(n.getText().replace(/_/g, ''))).replace(/^\((.*)\)$/, '$1') : null;
    if (ts.isPrefixUnaryExpression(n) && n.operator === SK.MinusToken && ts.isNumericLiteral(n.operand)) return dt.k === 'double' ? csNum(-Number(n.operand.text)).replace(/^\((.*)\)$/, '$1') : null;
    // enum members / const values
    const v = this.checker.getConstantValue(n as any);
    if (typeof v === 'number' && dt.k === 'double') return csNum(v).replace(/^\((.*)\)$/, '$1');
    if (typeof v === 'string' && dt.k === 'string') return csStr(v);
    const t = this.typeAt(n);
    if (t.isStringLiteral() && dt.k === 'string' && (ts.isPropertyAccessExpression(n) || ts.isIdentifier(n))) {
      // a const declared as a string literal type
      const sym = this.symOf(n);
      const d = sym?.valueDeclaration;
      if (d && ts.isVariableDeclaration(d) && d.initializer && ts.isStringLiteralLike(d.initializer) && (ts.getCombinedNodeFlags(d) & ts.NodeFlags.Const)) return csStr(t.value);
    }
    return null;
  }

  // ── local functions ───────────────────────────────────────────────────────────────────────

  localFunction(s: ts.FunctionDeclaration, w: Writer) {
    if (!s.body) return;
    this.line(w, s);
    const sym = this.declSym(s);
    const name = sym && this.names.get(sym) ? this.names.get(sym)! : this.declare(sym, s.name!.text);
    const sig = this.checker.getSignatureFromDeclaration(s)!;
    const fnct = this.c.types.sigCt(sig) as { k: 'fn'; params: CT[]; ret: CT };
    const { header, pre, frame } = this.c.signatureParts(this, s, sig, name, false);
    this.frames.push(frame);
    w.line(header);
    w.line('{');
    w.indent();
    this.c.emitFunctionBody(this, s, pre, w);
    w.dedent();
    w.line('}');
    this.frames.pop();
  }
}

export function blockMayFallOff(b: ts.Block): boolean {
  const last = b.statements[b.statements.length - 1];
  if (!last) return true;
  if (ts.isReturnStatement(last) || ts.isThrowStatement(last)) return false;
  if (ts.isIfStatement(last) && last.elseStatement) {
    const t = ts.isBlock(last.thenStatement) ? blockMayFallOff(last.thenStatement) : !(ts.isReturnStatement(last.thenStatement) || ts.isThrowStatement(last.thenStatement));
    const e = ts.isBlock(last.elseStatement) ? blockMayFallOff(last.elseStatement) : ts.isIfStatement(last.elseStatement) ? blockMayFallOff(ts.factory.createBlock([last.elseStatement])) : !(ts.isReturnStatement(last.elseStatement) || ts.isThrowStatement(last.elseStatement));
    return t || e;
  }
  if (ts.isWhileStatement(last) && last.expression.kind === SK.TrueKeyword) return false;
  if (ts.isBlock(last)) return blockMayFallOff(last);
  return true;
}

/** Expressions emitted against a wanted type (literals, functions, conditionals …): exAs, not ex + conv. */
function isContextSensitive(n: ts.Expression): boolean {
  return ts.isObjectLiteralExpression(n) || ts.isArrayLiteralExpression(n) || ts.isArrowFunction(n) || ts.isFunctionExpression(n) || ts.isConditionalExpression(n)
    || n.kind === SK.NullKeyword || (ts.isIdentifier(n) && n.text === 'undefined') || ts.isNewExpression(n) || ts.isBinaryExpression(n) || ts.isNonNullExpression(n)
    || ts.isAwaitExpression(n) || ts.isTemplateExpression(n) || ts.isElementAccessExpression(n);
}
/** Keep a const's engine type instead of its TS type (engine collections and delegates alias, a conversion would copy). */
function keepEngineType(f: CT, t: CT, clr?: ClrEmit): boolean {
  const u = unNull(f);
  if (ctEq(f, t)) return false;
  if (clr && u.k === 'clr' && t.k === 'clr' && clr.isDowncast(u, t)) return true;   // const m = o as Mesh
  // (a TS class deriving from the engine class — `const s = add(new Sprite())` through an erased `<T extends Object3D>`
  // helper — is the object itself: the local takes the class, its members stay typed)
  if (clr && u.k === 'clr' && t.k === 'user' && t.ut.kind === 'class' && clr.userDerives(t, u)) return false;
  if (u.k === 'clr' && t.k !== 'clr' && (t.k === 'arr' || t.k === 'rec' || t.k === 'obj' || t.k === 'user')) return true;
  if (u.k === 'fn' && t.k === 'fn' && (u.params.some(p => p.k === 'clr') || u.ret.k === 'clr')) return true;
  return false;
}

/** An expression without side effects that may be evaluated twice: identifiers, `this`, member chains of those, and
 * parentheses / type assertions / `!` around them. */
export function pureRef(n: ts.Expression): boolean {
  while (ts.isParenthesizedExpression(n) || ts.isAsExpression(n) || ts.isTypeAssertionExpression(n) || ts.isNonNullExpression(n) || ts.isSatisfiesExpression(n)) n = n.expression;
  if (ts.isIdentifier(n) || n.kind === ts.SyntaxKind.ThisKeyword) return true;
  if (ts.isPropertyAccessExpression(n)) return pureRef(n.expression);
  return false;
}
/** An expression as V8 prints it in a TypeError (its CallPrinter): `navigator.vibrate`, `a.b(...).c`, `xs[0]`, `this.f` —
 *  graceful engine gaps throw `TypeError: <this> is not a function` like Chrome (docs/TSNET.md §12). */
export function v8Text(n: ts.Node): string {
  const r = (x: ts.Node): string => {
    if (ts.isIdentifier(x) || ts.isPrivateIdentifier(x)) return x.text;
    if (x.kind === ts.SyntaxKind.ThisKeyword) return 'this';
    if (x.kind === ts.SyntaxKind.SuperKeyword) return 'super';
    if (ts.isPropertyAccessExpression(x)) return r(x.expression) + (x.questionDotToken ? '?.' : '.') + x.name.text;
    if (ts.isElementAccessExpression(x)) {
      const a = x.argumentExpression;
      if (ts.isStringLiteral(a) || ts.isNoSubstitutionTemplateLiteral(a)) return r(x.expression) + '.' + a.text;
      if (ts.isNumericLiteral(a)) return `${r(x.expression)}[${a.text}]`;
      return `${r(x.expression)}[${ts.isIdentifier(a) ? a.text : '(intermediate value)'}]`;
    }
    if (ts.isCallExpression(x)) return r(x.expression) + '(...)';
    if (ts.isNewExpression(x)) return r(x.expression);
    if (ts.isParenthesizedExpression(x) || ts.isAsExpression(x) || ts.isNonNullExpression(x) || ts.isTypeAssertionExpression(x) || ts.isSatisfiesExpression(x)) return r(x.expression);
    return '(intermediate value)';
  };
  return r(n);
}

export function skipParens(n: ts.Expression): ts.Expression {
  while (ts.isParenthesizedExpression(n) || ts.isSatisfiesExpression(n)) n = n.expression;
  return n;
}
/** A callee: `(X.f)(a)` would parse as a cast in C# — a parenthesized plain name loses its parentheses. */
export function calleeText(c: string, wrap = true): string {
  const m = /^\(([A-Za-z_@:][\w.@:\u0001\u0002]*)\)$/.exec(c);
  return m ? m[1] : wrap ? paren(c) : c;
}
export function paren(c: string): string {
  if (/^[A-Za-z_@][\w@]*$/.test(c) || /^[\w.@:<>,\u0001\u0002 ]+$/.test(c) && !c.includes(' ')) return c;   // (type tokens \u0001…\u0002 are names)
  if (c.startsWith('(') && c.endsWith(')') && balanced(c.slice(1, -1))) return c;
  return `(${c})`;
}
export function balanced(s: string): boolean {
  let d = 0, inStr = false;
  for (let i = 0; i < s.length; i++) {
    const ch = s[i];
    if (inStr) { if (ch === '\\') i++; else if (ch === '"') inStr = false; continue; }
    if (ch === '"') { inStr = true; continue; }
    if (ch === '(') d++;
    else if (ch === ')') { d--; if (d < 0) return false; }
  }
  return d === 0;
}
function isNum(t: CT) { return t.k === 'double' || t.k === 'int'; }
function isPlainNumberType(t: ts.Type) { return !(t.flags & ts.TypeFlags.EnumLike) && !!(t.flags & (ts.TypeFlags.Number | ts.TypeFlags.NumberLiteral)); }
function isNumLike(t: CT) { const u = unNull(t); return u.k === 'double' || u.k === 'int' || u.k === 'bool'; }
export function isTerminator(s: ts.Statement): boolean {
  if (ts.isBreakStatement(s) || ts.isContinueStatement(s) || ts.isReturnStatement(s) || ts.isThrowStatement(s)) return true;
  if (ts.isBlock(s) && s.statements.length) return isTerminator(s.statements[s.statements.length - 1]);
  if (ts.isIfStatement(s) && s.elseStatement) return isTerminator(s.thenStatement) && isTerminator(s.elseStatement);
  return false;
}

/** A dynamic value that nothing else references yet — a JSON.parse result, a dynamic object literal — may be copied into an
 * object shape's class (fast fields); any other object is seen through a live view (JS's `x as T` is x). */
function freshDyn(code: string): boolean {
  const c = code.trim().replace(/^\(+(object\))?/, '');
  return /^(global::BdvEngine\.Js\.)?JsJson\.parse\(/.test(c) || /^(new (global::BdvEngine\.Js\.)?JsObject\b|(global::BdvEngine\.Js\.)?JsObject\.Of\()/.test(c);
}
