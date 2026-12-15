// tsnet compiler: TS project → C# sources (one file per module + types + module init/program).
import ts from 'typescript';
import { isTopScope } from './ns.ts';
import { Mixins } from './mixins.ts';
import fs from 'node:fs';
import path from 'node:path';
import { TypeMapper } from './types.ts';
import { type CT, type UT, OBJ, VOID, STRING, ctText, ctKey, unNull } from './model.ts';
import { csId, csStr } from './util.ts';
import { FnEmitter, type E } from './emit.ts';
import { type ClrApi, loadApi, ttCt, parseTT, clrDictVal, RENAMES, originOf } from './clr.ts';
import { writeBdvDts, writeCsharpDts, BDV_DTS } from './dts.ts';
import * as D from './decls.ts';
import { ModuleEmitter } from './decls.ts';
import { finalizeTypes } from './finalize.ts';
import { IntInfer } from './intinfer.ts';
import { Nested } from './nested.ts';
import { recursiveFunctions } from './recursion.ts';
import { FlowInt, guardedStat, type FlowResult } from './intflow.ts';

/** A non-script module import (see Compiler.assetOf). */
export interface Asset { kind: 'css' | 'raw' | 'url' | 'json'; file: string; url: string; id: number }

export interface Options {
  project: string;            // dir or tsconfig path
  out: string;
  namespace?: string;
  files?: string[];           // restrict to these root files (+ their imports)
  entry?: string;             // entry module (its __init runs last; Main calls it)
  noLines?: boolean;
  quiet?: boolean;
  strictUnsupported?: boolean;
  traceCalls?: boolean;        // instrument function entries (JsTrace) to locate hangs
  noStackCheck?: boolean;      // no JsStack.Check() in recursive functions (runaway recursion then kills the process)
  profile?: boolean;           // instrument functions with JsProf timing
  profileOnly?: string[];      // … only the functions with these names
  noInt?: boolean;             // no integer inference (every number local stays a double) — A/B and debugging
  noPool?: boolean;            // no pooling of non-escaping temporary collections
  noVersion?: boolean;         // no speculative integer versions
  noMono?: boolean;            // keep shape-interface constraints even for generics used with one class
  /** web app build: the project root (index.html); import.meta.url / env, CSS and asset imports refer to it */
  webRoot?: string;
  /** compile a project with TypeScript errors (a game Vite runs without type-checking): they are printed, counted as
   *  deviations, and the code is compiled as the checker understood it (e.g. a missing required property reads as its
   *  C# default, not undefined) — opt-in, never the default */
  allowTsErrors?: boolean;
  /** Script project build (docs/TSNET.md "Script projects"): the TypeScript scripts of an engine project (project.json +
   *  `scripts/**\/*.ts`) compile to engine script classes in the project's root namespace (`namespace`), next to its C#
   *  scripts. `csharpApi`: the project's C# classes (project-api.json) TS scripts may use (module 'bdv:csharp'). */
  scripts?: { projectDir: string; csharpApi?: string };
  /** The previous build's program (tsnet serve): unchanged files are not parsed again. */
  oldProgram?: ts.Program;
  /** Engine gaps (a member / overload / conversion / built-in the engine or runtime lacks) are build errors, as before
   *  graceful gaps (docs/TSNET.md §12). Default: each compiles to a dynamic run-time path with JS semantics, is reported as
   *  a warning and logged at run time the first time it runs (JsGaps / JsDiag). `tsnet run/build/scripts --strict`. */
  strictGaps?: boolean;
  /** Also write the compile-time gap sites (the report's `gapSites`) to this JSON file (`--gaps-report out.json`). */
  gapsReport?: string;
  /** Write only the output files whose text changed and delete stale ones (web project builds: the live host's incremental
   *  Roslyn build and MSBuild re-read only what changed). Script builds always do. */
  keepUnchanged?: boolean;
}

/** A graceful engine-gap site (docs/TSNET.md §12): one `JsGapSite` in the generated `__Gaps` class. */
export interface GapSite { file: string; line: number; col: number; kind: string; member: string; msg: string; text: string; where: string }

export interface Diag { kind: 'error' | 'fallback' | 'deviation' | 'warning' | 'gap'; msg: string; where: string; }

export class Compiler {
  opts: Options;
  program!: ts.Program;
  checker!: ts.TypeChecker;
  types!: TypeMapper;
  rootDir = '';
  rootNs = 'App';
  /** The project directory (tsconfig's / the project argument's): page URLs of assets are relative to it. */
  projectDir = '';
  modules: ts.SourceFile[] = [];          // in ESM evaluation order
  moduleIndex = new Map<ts.SourceFile, number>();
  diags: Diag[] = [];
  classesToEmit = new Set<UT>();
  reservedTypeNames = new Set(['Js', 'JsArray', 'JsMap', 'JsSet', 'JsRecord', 'JsObject', 'JsDyn', 'JsStr', 'JsNumber', 'JsConsole', 'JsJson',
    'JsError', 'JsPromise', 'JsIterator', 'JsIterResult', 'JsMath', 'JsDate', 'JsRegExp', 'JsRegExpMatch', 'JsNull', 'JsThrown', 'JsTimers', 'JsEventLoop',
    'JsMaterialize', 'JsDataView', 'JsProxy', 'JsCollections', 'JsArrayStatic', 'JsArrayConv', 'JsInspect', 'JsGlobal', 'IJsObject', 'IJsArray', 'Func', 'Action', 'Math', 'System',
    'Object', 'String', 'Exception', 'BdvEngine', 'Console', 'List', 'Dictionary', 'Task', 'JsExpando', 'JsObj', 'JsEnum', 'Enumerable', 'Type', 'Delegate', 'Array', 'Nullable', 'IEnumerable']);
  nsSegments = new Set<string>();
  /** file → namespace */
  private nsCache = new Map<string, string>();
  private _nested: Nested | null = null;
  private _polyStatic = new Map<ts.Node, boolean>();
  /** A static method using `this` in a class with subclasses: `this` is the class it is called on (JS), passed as a
   *  hidden first parameter. */
  polyStatic(m: ts.MethodDeclaration): boolean {
    let r = this._polyStatic.get(m);
    if (r !== undefined) return r;
    r = false;
    if (m.body && ts.getCombinedModifierFlags(m) & ts.ModifierFlags.Static && ts.isClassDeclaration(m.parent) && m.parent.name) {
      let uses = false;
      const v = (n: ts.Node) => { if (uses || ts.isFunctionDeclaration(n) || ts.isFunctionExpression(n) || ts.isClassLike(n)) return; if (n.kind === ts.SyntaxKind.ThisKeyword) { uses = true; return; } ts.forEachChild(n, v); };
      ts.forEachChild(m.body, v);
      const ut = uses ? this.types.utForDeclared(this.checker.getSymbolAtLocation(m.parent.name)!) : null;
      r = !!ut && this.hasSubclasses(ut) && !this.nested.info(m.parent);
    }
    this._polyStatic.set(m, r);
    return r;
  }
  private _proto: Map<ts.Symbol, Set<string>> | null = null;
  /** Methods code reaches through a class's prototype (`C.prototype.m = function (this: C, …) {…}`, `const orig =
   *  C.prototype.m`): per class symbol, the method names. The class gets a class-wide slot for each (decls.protoPatch):
   *  instances use the assigned function, `C.prototype.m` reads the current one (the original: its own implementation, or
   *  the engine's for a method inherited from an engine class). */
  protoMethods(): Map<ts.Symbol, Set<string>> {
    if (this._proto) return this._proto;
    const r = new Map<ts.Symbol, Set<string>>();
    this._proto = r;
    const srcs = this.program.getSourceFiles().filter(sf => !sf.isDeclarationFile && !sf.fileName.includes('/node_modules/'));
    const visit = (n: ts.Node) => {
      const cs = this.protoClassOf(n);
      if (cs) { let set = r.get(cs.cls); if (!set) r.set(cs.cls, set = new Set()); set.add(cs.name); }
      ts.forEachChild(n, visit);
    };
    for (const sf of srcs) visit(sf);
    return r;
  }
  /** `C.prototype.m` (C a TS class, m a method of it): the class symbol and the name, else null. */
  protoClassOf(n: ts.Node): { cls: ts.Symbol; name: string } | null {
    if (!ts.isPropertyAccessExpression(n) || !ts.isPropertyAccessExpression(n.expression) || n.expression.name.text !== 'prototype' || !ts.isIdentifier(n.expression.expression)) return null;
    let cs = this.checker.getSymbolAtLocation(n.expression.expression);
    if (cs && cs.flags & ts.SymbolFlags.Alias) { try { cs = this.checker.getAliasedSymbol(cs); } catch { return null; } }
    if (!cs || !(cs.flags & ts.SymbolFlags.Class) || this.types.isLibSymbol(cs)) return null;
    const cd = cs.declarations?.find(d => ts.isClassDeclaration(d)) as ts.ClassDeclaration | undefined;
    if (!cd || cd.typeParameters?.length) return null;
    const ps = this.checker.getPropertyOfType(this.checker.getDeclaredTypeOfSymbol(cs), n.name.text);
    if (!ps || !(ps.flags & ts.SymbolFlags.Method)) return null;
    return { cls: cs, name: n.name.text };
  }
  /** The TS function type of method `name` of class `cls` as a value (what `C.prototype.m` holds). */
  protoFnCt(cls: ts.Symbol, name: string): CT {
    const ps = this.checker.getPropertyOfType(this.checker.getDeclaredTypeOfSymbol(cls), name)!;
    const sigs = this.checker.getSignaturesOfType(this.checker.getTypeOfSymbol(ps), ts.SignatureKind.Call);
    return sigs.length ? this.types.sigCt(sigs[sigs.length - 1]) : OBJ;
  }
  private _erased: Set<ts.Symbol> | null = null;
  /** Generic classes some code names with an `any` type argument (`journalSwitch(from: MenuScreen)` with
   *  `MenuScreen<Args = any, Res = any>`): C# generic classes are invariant, so a `MenuScreen<CodexArgs, X>` could never
   *  flow into it — every instantiation of such a class is the C# class over `object` (type arguments erased; the
   *  values keep their identity, members typed by a type parameter are read as dynamic values). */
  erasedGenerics(): Set<ts.Symbol> {
    if (this._erased) return this._erased;
    const r = new Set<ts.Symbol>();
    this._erased = r;
    const srcs = this.program.getSourceFiles().filter(sf => !sf.isDeclarationFile && !sf.fileName.includes('/node_modules/'));
    const visit = (n: ts.Node) => {
      if (ts.isTypeReferenceNode(n) || ts.isExpressionWithTypeArguments(n)) {
        const t = this.checker.getTypeAtLocation(n);
        let sym = (t as ts.TypeReference).target?.symbol ?? t.symbol;
        if (sym && sym.flags & ts.SymbolFlags.Alias) { try { sym = this.checker.getAliasedSymbol(sym); } catch { } }
        const cls = sym?.declarations?.find(d => ts.isClassDeclaration(d)) as ts.ClassDeclaration | undefined;
        if (sym && cls?.typeParameters?.length && !cls.getSourceFile().isDeclarationFile && (t as ts.TypeReference).target) {
          const args = this.checker.getTypeArguments(t as ts.TypeReference);
          if (args.some(a => a.flags & ts.TypeFlags.Any)) r.add(sym);
        }
      }
      ts.forEachChild(n, visit);
    };
    for (const sf of srcs) visit(sf);
    return r;
  }
  private _subStaticWrites: Set<ts.Symbol> | null = null;
  /** Statics some code assigns through a subclass (`Sub.n = 1`, `this.n++` in a static method of a class with
   *  subclasses): reads through subclasses then look for the subclass's own value (JsStatics). */
  subclassStaticWrites(): Set<ts.Symbol> {
    if (this._subStaticWrites) return this._subStaticWrites;
    const r = new Set<ts.Symbol>();
    const srcs = this.program.getSourceFiles().filter(sf => !sf.isDeclarationFile && !sf.fileName.includes('/node_modules/'));
    const target = (e: ts.Expression) => {
      e = ts.isParenthesizedExpression(e) ? e.expression : e;
      if (!ts.isPropertyAccessExpression(e)) return;
      const ps = this.checker.getSymbolAtLocation(e.name);
      const d = ps?.valueDeclaration;
      if (!ps || !d || !ts.isPropertyDeclaration(d) || !(ts.getCombinedModifierFlags(d) & ts.ModifierFlags.Static)) return;
      if (e.expression.kind === ts.SyntaxKind.ThisKeyword) { let m: ts.Node | undefined = e; while (m && !ts.isMethodDeclaration(m)) m = m.parent; if (m && this.polyStatic(m as ts.MethodDeclaration)) r.add(ps); return; }
      let cs = ts.isIdentifier(e.expression) ? this.checker.getSymbolAtLocation(e.expression) : undefined;
      if (cs && cs.flags & ts.SymbolFlags.Alias) { try { cs = this.checker.getAliasedSymbol(cs); } catch { } }
      if (cs && cs.flags & ts.SymbolFlags.Class && !cs.declarations?.includes(d.parent as ts.Declaration)) r.add(ps);
    };
    const visit = (n: ts.Node) => {
      if (ts.isBinaryExpression(n) && n.operatorToken.kind >= ts.SyntaxKind.FirstAssignment && n.operatorToken.kind <= ts.SyntaxKind.LastAssignment) target(n.left);
      if ((ts.isPrefixUnaryExpression(n) || ts.isPostfixUnaryExpression(n)) && (n.operator === ts.SyntaxKind.PlusPlusToken || n.operator === ts.SyntaxKind.MinusMinusToken)) target(n.operand);
      ts.forEachChild(n, visit);
    };
    for (const sf of srcs) visit(sf);
    return this._subStaticWrites = r;
  }
  /** Classes nested in functions and the environments of the locals they capture (nested.ts). */
  get nested(): Nested { return this._nested ??= new Nested(this); }
  /** Mixins: classes extending a function parameter, compiled per base class they are applied to (mixins.ts). */
  get mixins(): Mixins { return this._mixins ??= new Mixins(this); }
  private _mixins: Mixins | undefined;
  currentNode: ts.Node | null = null;
  output = new Map<string, string>();     // file name → C# text
  esmDeps = new Map<ts.SourceFile, ts.SourceFile[]>();
  headers = new Map<number, string>();
  extras = new Map<number, string>();
  /** Extra members of a class from function bodies (cached callback delegates), by type id. */
  classExtra = new Map<number, string[]>();
  lambdaCacheId = 0;
  addClassExtra(utId: number, line: string) { const l = this.classExtra.get(utId) ?? []; l.push(line); this.classExtra.set(utId, l); }
  enumNames = new Map<ts.Symbol, string>();
  classFields = new Map<UT, { paramProps: string[]; fields: string[]; tsNames: string[] }>();
  toStringClasses = new Set<UT>();
  valueOfClasses = new Set<UT>();
  nsValueModules = new Set<ts.SourceFile>();   // modules whose namespace object is used as a value (export tables)
  subclassOf = new Set<UT>();
  overridden = new Set<string>();
  hierarchyDone = false;
  nsObjects: Map<ts.Symbol, D.NsObj> | null = null;
  /** Namespace of the module being emitted (synthesized shapes are placed there). */
  currentNs: string | null = null;
  currentGroup: string | null = null;
  groupOf = new Map<ts.SourceFile, string>();   // module → its entry group (multi-entry builds)
  profIds: string[] = [];
  /** Integer inference (int32 locals, integer expression ranges); null with --no-int. */
  ints: IntInfer | null = null;
  private flows = new Map<ts.Node, { fi: FlowInt; base: FlowResult }>();
  /** The flow analysis that declares each number local. */
  symFlow = new Map<ts.Symbol, FlowInt>();
  /** Per-function integer flow analysis (memoized; enclosing functions are analysed first). */
  flow(fn: ts.Node): { fi: FlowInt; base: FlowResult } | null {
    if (!this.ints) return null;
    // debugging aid: TSNET_NOINT=<substring>[,…] keeps every number a double in matching files / functions
    if (process.env.TSNET_NOINT) {
      const where = this.where(fn);
      const nm = (fn as any).name?.getText?.() ?? '';
      if (process.env.TSNET_NOINT.split(',').some(p => {
        const m = /^(.*):(\d+)-(\d+)$/.exec(p);   // file:from-to (function-likes starting on those lines)
        if (m) { const w2 = /^(.*):(\d+):\d+$/.exec(where); return !!w2 && w2[1].endsWith(m[1]) && +w2[2] >= +m[2] && +w2[2] <= +m[3]; }
        return where.includes(p) || nm === p;
      })) return null;
    }
    const hit = this.flows.get(fn);
    if (hit) return hit;
    for (let p = fn.parent; p; p = p.parent) if (ts.isFunctionLike(p) || ts.isSourceFile(p)) { this.flow(p); break; }
    const fi: FlowInt = new FlowInt(this, fn, (s) => {
      // a local of an enclosing function: its storage range when it is an int there
      const d = this.symFlow.get(s);
      if (!d || d === fi) return undefined;
      const r = this.flows.get(d.fn)?.base;
      if (!r || !r.intVar(s)) return undefined;
      const v = r.stored.get(s)!;
      return v;
    });
    for (const s of fi.cands) this.symFlow.set(s, fi);
    const t0 = process.env.TSNET_FLOWSTAT ? performance.now() : 0;
    const f = { fi, base: fi.analyze() };
    if (process.env.TSNET_FLOWSTAT) { const ms = performance.now() - t0; if (ms > 20) console.error(`[flow] ${ms.toFixed(0)} ms ${(fi as any).ix.size}/${fi.cands.size} slots ${this.where(fn)}`); }
    this.flows.set(fn, f);
    return f;
  }
  /** Static pool fields of the module being emitted (temporaries that never escape their function). */
  pools: string[] = [];
  addPool(typeText: string): string {
    const n = this.pools.length;
    this.pools.push(`public static readonly ${typeText} p${n} = new();`);
    return `global::${this.currentNs}.__Pools.p${n}`;
  }
  /** A per-site inline cache slot (the record slot where a literal key was last found). */
  addIc(): string {
    const n = this.pools.length;
    this.pools.push(`public static int p${n};`);
    return `global::${this.currentNs}.__Pools.p${n}`;
  }

  constructor(opts: Options) { this.opts = opts; }

  // ── type parameters that values are asserted to (`d as T`) and the shapes they are instantiated with ──
  private assertedTps = new Set<ts.Node>();
  private tpArgs = new Map<ts.Node, { uts: Set<UT>; tps: Set<ts.Node> }>();
  /** `x as T` with T a type parameter (its declaration from the asserted type). */
  noteAssertedTp(t: ts.Type) {
    if (!(t.flags & ts.TypeFlags.TypeParameter)) return;
    const d = t.symbol?.declarations?.find(x => ts.isTypeParameterDeclaration(x));
    if (d) this.assertedTps.add(d);
  }
  /** A generic call's argument for type parameter <paramref name="tp"/>: a shape, or another type parameter (passed on). */
  noteTpArg(tp: ts.Node, a: CT, t?: ts.Type) {
    let e = this.tpArgs.get(tp);
    if (!e) this.tpArgs.set(tp, e = { uts: new Set(), tps: new Set() });
    const u = unNull(a);
    if (u.k === 'user') e.uts.add(u.ut);
    else if (u.k === 'tp' && t && t.flags & ts.TypeFlags.TypeParameter) {
      const d = t.symbol?.declarations?.find(x => ts.isTypeParameterDeclaration(x));
      if (d) e.tps.add(d);
    }
  }
  /** Before the whole-program type decisions: every interface shape some asserted type parameter is instantiated with (also
   *  through other generics) stays an interface with a view class, like a shape a dynamic value is asserted to directly. */
  private viewAssertedTpArgs() {
    const seen = new Set<ts.Node>();
    const visit = (tp: ts.Node) => {
      if (seen.has(tp)) return;
      seen.add(tp);
      const e = this.tpArgs.get(tp);
      if (!e) return;
      for (const ut of e.uts) this.forceViewableUt(ut);
      for (const t of e.tps) visit(t);
    };
    for (const tp of this.assertedTps) visit(tp);
  }
  forceViewableUt(ut: UT, seen = new Set<UT>()) {
    if (seen.has(ut) || ut.kind !== 'iface' || ut.typeParams.length) return;
    seen.add(ut);
    ut.forceIface = true;
    for (const m of this.types.members(ut)) {
      const mt = unNull(m.t);
      if (mt.k === 'user' && mt.ut.kind === 'iface') this.forceViewableUt(mt.ut, seen);
    }
  }

  // ── diagnostics ──────────────────────────────────────────────────────────────────────────────
  where(node: ts.Node | null): string {
    const n = node ?? this.currentNode;
    if (!n) return '?';
    const sf = n.getSourceFile();
    let pos = 0;
    try { pos = n.getStart(sf); } catch { pos = n.pos; }
    const { line, character } = sf.getLineAndCharacterOfPosition(pos);
    return `${path.relative(process.cwd(), sf.fileName)}:${line + 1}:${character + 1}`;
  }
  /** > 0 while emitting a speculative copy of code that is also emitted normally (diagnostics are reported once). */
  mute = 0;
  error(msg: string, node: ts.Node | null) {
    if (this.mute) return;
    this.diags.push({ kind: 'error', msg, where: this.where(node) });
    if (process.env.TSNET_ERR_STACK) console.error(`error: ${msg}\n${new Error().stack?.split('\n').slice(2, 12).join('\n')}`);
  }
  warn(msg: string, node: ts.Node | null) { if (!this.mute) this.diags.push({ kind: 'warning', msg, where: this.where(node) }); }
  deviation(msg: string, node: ts.Node | null) { if (!this.mute) this.diags.push({ kind: 'deviation', msg, where: this.where(node) }); }
  fallback<T>(msg: string, node: ts.Node | null, ret: T): T { if (!this.mute) this.diags.push({ kind: 'fallback', msg, where: this.where(node) }); return ret; }
  /** An engine gap: the TS code uses a three / web API (or a built-in) the engine / runtime lacks, or with another
   *  signature. Graceful (the default, docs/TSNET.md §12): a warning, listed under `gaps` / `gapSites` in the report, and
   *  the C# expression of the site's `JsGapSite` is returned — the caller emits the dynamic run-time path through `JsGaps`
   *  (JS semantics: undefined / TypeError when it runs), which counts each run of the site. Strict (`--strict`): an error,
   *  and null is returned (the caller emits a placeholder; the build fails anyway). */
  gap(msg: string, node: ts.Node | null, info?: { kind?: string; member?: string; text?: string }): string | null {
    const n = node ?? this.currentNode;
    // (engine types by their web / three names: `double → CanvasStyle`, not `global::BdvEngine.CanvasStyle`)
    const pretty = (x: string) => x.replace(/global::BdvEngine\.(?:(?:Three|Dom|WebAudio|Js)\.)?/g, '').replace(/global::/g, '');
    msg = pretty(msg);
    if (info?.member) info = { ...info, member: pretty(info.member) };
    let file = '?', line = 0, col = 0;
    if (n) {
      const sf = n.getSourceFile();
      let pos = 0;
      try { pos = n.getStart(sf); } catch { pos = n.pos; }
      const lc = sf.getLineAndCharacterOfPosition(pos);
      file = path.resolve(sf.fileName); line = lc.line + 1; col = lc.character + 1;
    }
    const key = `${file}:${line}:${col}|${msg}`;
    let id = this.gapIndex.get(key);
    if (id === undefined) {
      id = this.gapSites.length;
      this.gapIndex.set(key, id);
      const member = info?.member ?? msg;
      this.gapSites.push({ file, line, col, kind: info?.kind ?? 'member', member, msg, text: info?.text ?? member, where: this.where(n) });
      if (!this.mute) this.diags.push({ kind: this.opts.strictGaps ? 'error' : 'gap', msg: 'engine gap: ' + msg, where: this.where(n) });
    }
    if (process.env.TSNET_GAP_STACK) console.error(`engine gap: ${msg}\n${new Error().stack?.split('\n').slice(2, 14).join('\n')}`);
    if (this.opts.strictGaps) return null;
    return `global::${this.nsOfScriptsProgram()}.__Gaps.g${id}`;
  }
  /** Graceful gap sites, in the order met (index = `__Gaps.g<i>`); deduplicated by location + message (code emitted
   *  twice — int / generic paths — shares its site). */
  gapSites: GapSite[] = [];
  private gapIndex = new Map<string, number>();
  /** The generated `__Gaps` class: one JsGapSite per graceful gap site (docs/TSNET.md §12). */
  gapsFile(): string {
    const lines: string[] = [];
    lines.push('// <auto-generated> tsnet: graceful engine-gap sites (docs/TSNET.md §12) </auto-generated>');
    lines.push('#nullable disable');
    lines.push(`namespace ${this.nsOfScriptsProgram()};`);
    lines.push('/// <summary>Where the program uses what the engine / runtime lacks: each site\'s code counts its runs (JsGaps / JsDiag).</summary>');
    lines.push('internal static class __Gaps');
    lines.push('{');
    this.gapSites.forEach((g, i) => lines.push(`    internal static readonly global::BdvEngine.Js.JsGapSite g${i} = new(${csStr(g.file)}, ${g.line}, ${g.col}, ${csStr(g.kind)}, ${csStr(g.member)}, ${csStr(g.msg)}, ${csStr(g.text)});`));
    lines.push(`    internal static readonly global::BdvEngine.Js.JsGapSite[] All = { ${this.gapSites.map((_, i) => 'g' + i).join(', ')} };`);
    lines.push('}');
    return lines.join('\n') + '\n';
  }
  /** The page's code handles the backquote key itself (a '`' / 'Backquote' / '~' string literal): the overlay console
   *  then toggles with F12 only (BdvEngine.Dev.DevConsole.PageUsesBackquote). */
  /** The page's code handles F12 itself (an 'F12' string literal): the overlay console toggles with Shift+F12 there. */
  usesF12(): boolean { return this.modules.some(sf => /(['"])F12\1/.test(sf.text)); }
  usesBackquote(): boolean {
    for (const sf of this.modules) {
      if (/(['"])(`|Backquote|~)\1/.test(sf.text) || /`\\``/.test(sf.text)) return true;
    }
    return false;
  }

  // ── engine binding (clr.ts) ─────────────────────────────────────────────────────────────────
  private _clrApi: ClrApi | null = null;
  private _clrApiError: unknown = null;
  clrApi(): ClrApi {
    // a failed engine build / API dump is not retried for every lib symbol (each attempt is a `dotnet build`)
    if (this._clrApiError) throw this._clrApiError;
    if (!this._clrApi) {
      try {
        const api = loadApi(TSNET_DIR);
        if (this.opts.scripts) {
          // a script project: the engine's API plus the project's C# classes; C# names of TS script classes map back
          // to the TS classes (a C# member typed `MyGame.Door` holds the TS class Door)
          const f = api.fork();
          const pj = this.opts.scripts.csharpApi;
          if (pj && fs.existsSync(pj)) f.merge(JSON.parse(fs.readFileSync(pj, 'utf8')));
          f.userType = (full: string) => {
            const sym = this.scriptClassByFull.get(full);
            if (!sym) return null;
            const ut = this.types.utForDeclared(sym);
            return ut ? { k: 'user', ut, args: [] } : null;
          };
          this._clrApi = f;
        } else this._clrApi = api;
      }
      catch (e) { this._clrApiError = e; throw e; }
    }
    return this._clrApi;
  }
  /** Script mode: the C# namespace of the project (module 'bdv:csharp' and the TS script classes live there). */
  csharpNs(): string { return this.opts.namespace ?? this.rootNs; }
  /** The namespace of `__Program` (script mode: `<Root>.__ts`, out of the way of the project's own types). */
  nsOfScriptsProgram(): string { return this.opts.scripts ? this.rootNs + '.__ts' : this.rootNs; }
  get scriptMode(): boolean { return !!this.opts.scripts; }
  /** Script mode: exported top-level classes of the project's modules (C# full name → class symbol) — they are compiled
   *  into the project's root namespace, like C# scripts, so scene files, ClassDB and C# code find them by name. */
  scriptClassByFull = new Map<string, ts.Symbol>();
  /** Is this class declaration one of those (its C# namespace is the project's root namespace)? */
  isRootClass(decl: ts.Node): boolean {
    if (!this.opts.scripts || !ts.isClassDeclaration(decl) || !decl.name || !ts.isSourceFile(decl.parent)) return false;
    if (decl.getSourceFile().isDeclarationFile || this.moduleLocalClasses.has(decl)) return false;
    return !!decl.modifiers?.some(m => m.kind === ts.SyntaxKind.ExportKeyword);
  }
  /** Script mode: exported classes that stay in their module's namespace — several modules export a class of that name
   *  (separate ES modules may), and these are not engine scripts / resources (those must be unique: scenes name them). */
  moduleLocalClasses = new Set<ts.Node>();
  /** Does a TS class derive (through TS classes) from an engine class of bdv.d.ts / csharp.d.ts? */
  derivesFromEngine(d: ts.ClassDeclaration, depth = 0): boolean {
    const ext = d.heritageClauses?.find(h => h.token === ts.SyntaxKind.ExtendsKeyword)?.types[0];
    if (!ext || depth > 32) return false;
    let s = this.checker.getSymbolAtLocation(ext.expression);
    if (s && s.flags & ts.SymbolFlags.Alias) { try { s = this.checker.getAliasedSymbol(s); } catch { return false; } }
    const bd = s?.declarations?.find(x => ts.isClassDeclaration(x)) as ts.ClassDeclaration | undefined;
    if (!bd) return false;
    if (bd.getSourceFile().isDeclarationFile) return originOf(this, bd) === 'bdv';
    return this.derivesFromEngine(bd, depth + 1);
  }
  /** Views of engine objects as TS interface types (structural typing), generated by finalize: key → request. */
  clrViewReqs = new Map<string, { ut: UT; clr: CT; name: string }>();
  /** An engine object seen through a TS interface type (`window as unknown as { game: Game }`): a view class whose
   *  members forward to the engine object's members by name (missing ones live in a per-object expando). */
  clrView(fe: FnEmitter, e: E, to: CT, node: ts.Node | null): string {
    if (to.k !== 'user' || to.ut.kind === 'class' || to.args.length) {
      // graceful gap (docs/TSNET.md §12): converted at run time (a view when it can be one, else a TypeError)
      const site = this.gap(`an engine object (${fe.desc(e.t)}) used as the TS type ${fe.desc(to)}`, node, { kind: 'conversion', member: `${fe.desc(e.t)} → ${fe.desc(to)}` });
      return site ? `global::BdvEngine.Js.JsGaps.Coerce<${ctText(to)}>(${site}, (object)(${e.c}))` : `((${ctText(to)})(object)(${e.c}))`;
    }
    to.ut.forceIface = true;
    const key = to.ut.id + '|' + ctKey(e.t);
    let r = this.clrViewReqs.get(key);
    if (!r) { r = { ut: to.ut, clr: e.t, name: `__ClrView${this.clrViewReqs.size}_${to.ut.name}` }; this.clrViewReqs.set(key, r); }
    const v = fe.tmp('cv');
    return `(${e.c} is {} ${v} ? (${ctText(to)})new global::${to.ut.ns}.${r.name}(${v}) : null)`;
  }

  // ── setup ────────────────────────────────────────────────────────────────────────────────────
  load() {
    if (this.opts.scripts) { this.loadScripts(); return; }
    let cfgPath = this.opts.project;
    let options: ts.CompilerOptions;
    let rootNames: string[];
    const st = fs.existsSync(cfgPath) ? fs.statSync(cfgPath) : null;
    if (st && st.isDirectory()) {
      const cand = path.join(cfgPath, 'tsconfig.json');
      if (fs.existsSync(cand)) cfgPath = cand; else cfgPath = '';
    }
    if (cfgPath && cfgPath.endsWith('.json')) {
      const cfg = ts.readConfigFile(cfgPath, ts.sys.readFile);
      const parsed = ts.parseJsonConfigFileContent(cfg.config, ts.sys, path.dirname(cfgPath), undefined, path.resolve(cfgPath));
      options = parsed.options;
      rootNames = parsed.fileNames;
      this.rootDir = path.resolve(path.dirname(cfgPath));
    } else {
      const dir = st && st.isDirectory() ? this.opts.project : path.dirname(this.opts.project);
      this.rootDir = path.resolve(dir);
      options = {
        target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.ESNext, moduleResolution: ts.ModuleResolutionKind.Bundler,
        strict: true, lib: ['lib.es2023.d.ts'], types: [], skipLibCheck: true, noEmit: true, moduleDetection: ts.ModuleDetectionKind.Force,
      };
      rootNames = st && st.isFile() ? [path.resolve(this.opts.project)] : ts.sys.readDirectory(dir, ['.ts'], ['node_modules'], undefined).filter((f: string) => !f.endsWith('.d.ts'));
      rootNames.push(ENV_DTS);
    }
    options = { ...options, noEmit: true, skipLibCheck: true };
    if (this.opts.files && this.opts.files.length) {
      // the entry files (relative to the working directory, else to the project) + the project's ambient declarations
      // (src/vite-env.d.ts …: module declarations for assets, ImportMeta) that the tsconfig's include brought in
      const ambient = rootNames.filter(f => f.endsWith('.d.ts'));
      const abs = (f: string) => fs.existsSync(path.resolve(f)) || path.isAbsolute(f) ? path.resolve(f) : path.resolve(this.rootDir, f);
      rootNames = [...this.opts.files.map(abs), ...ambient.filter(f => f !== ENV_DTS), ...(rootNames.includes(ENV_DTS) ? [ENV_DTS] : [])];
      // modules a Worker runs (`new Worker(new URL('./w.ts', import.meta.url))`) and import.meta.glob targets are roots too
      const seen = new Set(rootNames);
      const queue = [...rootNames];
      while (queue.length) {
        const f = queue.pop()!;
        if (!f.endsWith('.ts') || f.endsWith('.d.ts') || !fs.existsSync(f)) continue;
        const text = fs.readFileSync(f, 'utf8');
        const add = (g: string) => { if (!seen.has(g)) { seen.add(g); rootNames.push(g); queue.push(g); } };
        for (const m of text.matchAll(/new\s+URL\(\s*['"]([^'"]+)['"]\s*,\s*import\.meta\.url\s*\)/g)) add(path.resolve(path.dirname(f), m[1]));
        for (const m of text.matchAll(/import\.meta\.glob(?:<[^>]*>)?\(\s*(\[[^\]]*\]|['"][^'"]+['"])/g)) {
          for (const q of m[1].matchAll(/['"]([^'"]+)['"]/g)) {
            if (q[1].startsWith('!')) continue;
            for (const g of q[1].startsWith('/') ? globFiles(this.opts.webRoot ?? this.rootDir, '.' + q[1]) : globFiles(path.dirname(f), q[1])) add(g);
          }
        }
        for (const m of text.matchAll(/import\s+(?:[\w*{}\s,]+from\s+)?['"](\.{1,2}\/[^'"]+)['"]/g)) {
          const t = resolveTs(path.resolve(path.dirname(f), m[1]));
          if (t) add(t);
        }
      }
    }
    // common source root: the directory containing all root files
    // (tsnet serve: the previous build's program — unchanged files are not parsed again)
    this.program = ts.createProgram({ rootNames, options, oldProgram: this.opts.oldProgram });
    this.checker = this.program.getTypeChecker();
    this.types = new TypeMapper(this);
    this.rootNs = this.opts.namespace ?? (csId(path.basename(this.rootDir)) || 'App');
    const srcs = this.program.getSourceFiles().filter(sf => !sf.isDeclarationFile && !sf.fileName.includes('/node_modules/'));
    const common = commonDir(srcs.map(s => path.dirname(path.resolve(s.fileName))));
    this.projectDir = this.rootDir;
    this.rootDir = common;
    for (const sf of srcs) this.nsOfFile(sf);
  }

  /** Script project: the project's TypeScript scripts (`scripts/**\/*.ts` + the tsconfig's own files) with bdv.d.ts, the
   *  project's csharp.d.ts and the host globals; compiler options from the project's tsconfig.json when it has one. */
  loadScripts() {
    const dir = path.resolve(this.opts.scripts!.projectDir);
    this.rootDir = dir;
    this.projectDir = dir;
    let options: ts.CompilerOptions = {
      target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.ESNext, moduleResolution: ts.ModuleResolutionKind.Bundler,
      strict: true, lib: ['lib.es2023.d.ts'], moduleDetection: ts.ModuleDetectionKind.Force, allowImportingTsExtensions: true,
    };
    const roots = new Set(scriptFiles(dir));
    const cfgFile = path.join(dir, 'tsconfig.json');
    if (fs.existsSync(cfgFile)) {
      const cfg = ts.readConfigFile(cfgFile, ts.sys.readFile);
      const parsed = ts.parseJsonConfigFileContent(cfg.config ?? {}, ts.sys, dir, undefined, cfgFile);
      options = { ...options, ...parsed.options };
      for (const f of parsed.fileNames) {
        const rel = path.relative(dir, f).split(path.sep);
        if (rel[0] === '..' || rel.includes('node_modules') || rel[0] === 'bin' || rel[0] === 'obj') continue;
        if (f.endsWith('.ts') && !f.endsWith('.d.ts')) roots.add(path.resolve(f));
        else if (f.endsWith('.d.ts') && path.basename(f) !== 'bdv.d.ts' && path.basename(f) !== 'csharp.d.ts') roots.add(path.resolve(f));
      }
    }
    // standard decorators (TS 5): the engine attributes are `@Export` / `@Tool` …; types never come from @types packages
    options = { ...options, noEmit: true, skipLibCheck: true, types: [], experimentalDecorators: false, emitDecoratorMetadata: false };
    this.rootNs = this.opts.namespace ?? (csId(path.basename(dir)) || 'App');
    // the classes the scripts export (a C# member typed with one is the TS class): parse only, before the program exists
    const exported: { name: string; file: string }[] = [];
    for (const f of roots) {
      if (f.endsWith('.d.ts')) continue;
      const sf = ts.createSourceFile(f, fs.readFileSync(f, 'utf8'), ts.ScriptTarget.ES2022, false);
      for (const st of sf.statements) if (ts.isClassDeclaration(st) && st.name && st.modifiers?.some(m => m.kind === ts.SyntaxKind.ExportKeyword)) exported.push({ name: st.name.text, file: f });
    }
    // declarations: the engine (bdv.d.ts, regenerated when the engine changed) and the project's C# classes
    const api = this.clrApi();
    writeBdvDts(loadApi(TSNET_DIR));
    const csDts = path.join(path.resolve(this.opts.out), 'csharp.d.ts');
    // a name several modules export is ambiguous for C#: left out of csharp.d.ts
    const nameCount = new Map<string, number>();
    for (const e of exported) nameCount.set(e.name, (nameCount.get(e.name) ?? 0) + 1);
    writeCsharpDts(api, this.csharpNs(), csDts, exported.filter(e => nameCount.get(e.name) === 1));
    const rootNames = [...roots, BDV_DTS, csDts, ENV_DTS];
    this.program = ts.createProgram({ rootNames, options, oldProgram: this.opts.oldProgram });
    this.checker = this.program.getTypeChecker();
    this.types = new TypeMapper(this);
    const declOf = (e: { name: string; file: string }) => this.program.getSourceFile(e.file)?.statements.find((x): x is ts.ClassDeclaration => ts.isClassDeclaration(x) && x.name?.text === e.name);
    // separate modules exporting classes of one name: the engine-derived one (a script / resource) keeps the root
    // namespace, the others stay in their modules' namespaces (two engine-derived ones are an error: types.ts)
    for (const [name, n] of nameCount) {
      if (n < 2) continue;
      const group = exported.filter(e => e.name === name).map(declOf).filter((d): d is ts.ClassDeclaration => !!d);
      for (const d of group) if (!this.derivesFromEngine(d)) this.moduleLocalClasses.add(d);
    }
    for (const e of exported) {
      const st = declOf(e);
      if (!st || this.moduleLocalClasses.has(st)) continue;
      const sym = st.name ? this.checker.getSymbolAtLocation(st.name) : undefined;
      if (sym) this.scriptClassByFull.set(this.csharpNs() + '.' + e.name, sym);
    }
    const srcs = this.program.getSourceFiles().filter(sf => !sf.isDeclarationFile && !sf.fileName.includes('/node_modules/'));
    for (const sf of srcs) this.nsOfFile(sf);
  }

  tsErrorsAllowed = false;
  /** TypeScript errors of the last typecheck (script builds report them structured). */
  tsDiags: { file: string; line: number; col: number; code: string; msg: string }[] = [];
  typecheck(): boolean {
    const diags = ts.getPreEmitDiagnostics(this.program).filter(d => d.category === ts.DiagnosticCategory.Error);
    if (this.opts.scripts) {
      // scripts are type-checked like C# is: a TypeScript error fails the build (the last good build keeps running)
      for (const d of diags) {
        const msg = ts.flattenDiagnosticMessageText(d.messageText, '\n');
        if (d.file && d.start !== undefined) {
          const { line, character } = d.file.getLineAndCharacterOfPosition(d.start);
          this.tsDiags.push({ file: path.resolve(d.file.fileName), line: line + 1, col: character + 1, code: 'TS' + d.code, msg });
        } else this.tsDiags.push({ file: this.rootDir, line: 1, col: 1, code: 'TS' + d.code, msg });
      }
      return diags.length === 0;
    }
    if (this.opts.allowTsErrors) for (const d of diags) {
      const at = d.file && d.start !== undefined ? `${path.relative(process.cwd(), d.file.fileName)}:${d.file.getLineAndCharacterOfPosition(d.start).line + 1}` : '?';
      this.diags.push({ kind: 'deviation', msg: `TypeScript error TS${d.code} compiled anyway (--allow-ts-errors)`, where: at });
    }
    // (structured for hosts: web project builds report them as warnings — Vite never type-checks)
    for (const d of diags) {
      const msg = ts.flattenDiagnosticMessageText(d.messageText, '\n');
      if (d.file && d.start !== undefined) {
        const { line, character } = d.file.getLineAndCharacterOfPosition(d.start);
        this.tsDiags.push({ file: path.resolve(d.file.fileName), line: line + 1, col: character + 1, code: 'TS' + d.code, msg });
      } else this.tsDiags.push({ file: this.rootDir, line: 1, col: 1, code: 'TS' + d.code, msg });
    }
    if (this.opts.quiet) return diags.length === 0;
    for (const d of diags.slice(0, 50)) {
      const msg = ts.flattenDiagnosticMessageText(d.messageText, '\n');
      if (d.file && d.start !== undefined) {
        const { line, character } = d.file.getLineAndCharacterOfPosition(d.start);
        console.error(`${path.relative(process.cwd(), d.file.fileName)}:${line + 1}:${character + 1}: TS${d.code}: ${msg}`);
      } else console.error(`TS${d.code}: ${msg}`);
    }
    return diags.length === 0;
  }

  nsOfFile(sf: ts.SourceFile): string {
    const hit = this.nsCache.get(sf.fileName);
    if (hit) return hit;
    const rel = path.relative(this.rootDir, path.resolve(sf.fileName)).replace(/\.tsx?$/, '');
    const segs = rel.split(/[\\/]/).map(s => csId(s.replace(/[^A-Za-z0-9_$]/g, '_')).replace(/^@/, '_'));
    // script projects: module namespaces under <Root>.__ts (the root namespace holds the script classes themselves)
    if (this.opts.scripts) segs.unshift('__ts');
    const ns = [this.rootNs, ...segs].join('.');
    this.nsCache.set(sf.fileName, ns);
    let acc = this.rootNs;
    for (const s of segs) { acc += '.' + s; this.nsSegments.add(acc); }
    return ns;
  }
  private _reassigned: Set<ts.Symbol> | null = null;
  reassignedNames = new Set<string>();
  /** The interface types whose method `name` some code replaces (`r.pick = …` on an `Rng`): see nameSlot. */
  private reassignedIfaces = new Map<string, (ts.Type | null)[]>();
  private _nameSlot = new Map<string, boolean>();
  /** A class method named like an interface method some code replaces gets a slot (decls.method, finalize) — only when
   *  the class's instances can be that interface (a class that merely shares the name, `Gen.pick<T>` beside `Rng.pick`,
   *  keeps a plain method). A generic interface (not checkable without its arguments) counts as a match. */
  nameSlot(classType: ts.Type | undefined, name: string): boolean {
    this.reassignedMethods();
    if (!this.reassignedNames.has(name)) return false;
    const its = this.reassignedIfaces.get(name) ?? [];
    if (!classType) return true;
    const key = (classType as any).id + ':' + name;
    const hit = this._nameSlot.get(key);
    if (hit !== undefined) return hit;
    let ok = false;
    for (const it of its) {
      if (!it) { ok = true; break; }
      try { if (this.checker.isTypeAssignableTo(classType, it)) { ok = true; break; } } catch { ok = true; break; }
    }
    this._nameSlot.set(key, ok);
    return ok;
  }
  /** Classes some generic method constrains a type parameter to (`add<T extends Widget>`): never sealed. */
  constraintClassIds = new Set<number>();
  /** Class methods some code assigns or deletes (`obj.method = …`, `delete obj.method`): an own property shadowing the
   * prototype's method, like JS. Emitted with a replaceable slot: the topmost class declaring the method holds the slot
   * and a dispatcher (`m(…)` → the slot when set, else `__orig_m(…)`); every declaration of the method in that
   * hierarchy (the root's and each override) is compiled as `__orig_m`. The set holds the symbols of all of them.
   * The receiver's classes decide the hierarchy — also when the class lacks the method and only subclasses declare it
   * (`(e as Entity & { guard?: … }).guard = …` patches Enemy.guard). */
  reassignedMethods(): Set<ts.Symbol> {
    if (this._reassigned) return this._reassigned;
    const r = new DeclSymSet();
    this._reassigned = r;
    // (class expressions too: `new (class extends FxBase { update() { … } })()` overrides a replaceable method)
    const classes: ts.ClassLikeDeclaration[] = [];
    const collect = (n: ts.Node) => { if ((ts.isClassDeclaration(n) && n.name) || ts.isClassExpression(n)) classes.push(n as ts.ClassLikeDeclaration); ts.forEachChild(n, collect); };
    const srcs = this.program.getSourceFiles().filter(sf => !sf.isDeclarationFile && !sf.fileName.includes('/node_modules/'));
    for (const sf of srcs) collect(sf);
    const baseOf = (c: ts.ClassLikeDeclaration): ts.ClassLikeDeclaration | null => {
      const ext = c.heritageClauses?.find(h => h.token === ts.SyntaxKind.ExtendsKeyword)?.types[0];
      if (!ext) return null;
      let bs = this.checker.getTypeAtLocation(ext.expression).getSymbol() ?? this.checker.getSymbolAtLocation(ext.expression);
      if (bs && bs.flags & ts.SymbolFlags.Alias) bs = this.checker.getAliasedSymbol(bs);
      const bd = bs?.declarations?.find(d => ts.isClassLike(d)) as ts.ClassLikeDeclaration | undefined;
      return bd && !bd.getSourceFile().isDeclarationFile ? bd : null;
    };
    const keyName = (n: ts.PropertyName) => ts.isIdentifier(n) || ts.isStringLiteral(n) || ts.isPrivateIdentifier(n) ? n.text : n.getText();
    const methodIn = (c: ts.ClassLikeDeclaration, name: string) => c.members.find((m): m is ts.MethodDeclaration => ts.isMethodDeclaration(m)
      && !(ts.getCombinedModifierFlags(m) & ts.ModifierFlags.Static) && !!m.name && keyName(m.name) === name && !m.asteriskToken
      && !m.modifiers?.some(x => x.kind === ts.SyntaxKind.AsyncKeyword));
    const rootOf = (c: ts.ClassLikeDeclaration, name: string) => { let top: ts.ClassLikeDeclaration | null = null; for (let k: ts.ClassLikeDeclaration | null = c; k; k = baseOf(k)) if (methodIn(k, name)) top = k; return top; };
    const derives = (c: ts.ClassLikeDeclaration, b: ts.ClassLikeDeclaration) => { for (let k: ts.ClassLikeDeclaration | null = c; k; k = baseOf(k)) if (k === b) return true; return false; };
    const done = new Set<string>();
    const mark = (root: ts.ClassLikeDeclaration, name: string) => {
      const key = root.pos + ':' + root.getSourceFile().fileName + ':' + name;
      if (done.has(key)) return;
      done.add(key);
      for (const d of classes) {
        const m = methodIn(d, name);
        if (!m || !derives(d, root)) continue;
        const ms = this.checker.getSymbolAtLocation(m.name);
        if (ms) r.add(ms);
      }
    };
    const classesOfType = (t: ts.Type): ts.ClassLikeDeclaration[] => {
      const out: ts.ClassLikeDeclaration[] = [];
      const each = (x: ts.Type) => {
        if (x.isUnion() || x.isIntersection()) { x.types.forEach(each); return; }
        if (x.flags & ts.TypeFlags.TypeParameter) { const bc = this.checker.getBaseConstraintOfType(x); if (bc && bc !== x) each(bc); return; }
        const sym = x.getSymbol();
        const d = sym && sym.flags & ts.SymbolFlags.Class ? sym.declarations?.find(dd => ts.isClassLike(dd)) as ts.ClassLikeDeclaration | undefined : undefined;
        if (d && !d.getSourceFile().isDeclarationFile && !d.getSourceFile().fileName.includes('/node_modules/')) out.push(d);
      };
      each(t);
      return out;
    };
    const patched = (recv: ts.Expression, name: string) => {
      for (const c of classesOfType(this.checker.getTypeAtLocation(recv))) {
        const root = rootOf(c, name);
        if (root) { mark(root, name); continue; }
        // the class lacks the method: the instance may be a subclass that declares it
        for (const d of classes) if (d !== c && derives(d, c)) { const rd = rootOf(d, name); if (rd) mark(rd, name); }
      }
    };
    const visit = (n: ts.Node) => {
      // (`C.prototype.m = …` patches the class, not an instance: protoMethods)
      if (ts.isBinaryExpression(n) && n.operatorToken.kind === ts.SyntaxKind.EqualsToken && ts.isPropertyAccessExpression(n.left) && !this.protoClassOf(n.left)) {
        const s = this.checker.getSymbolAtLocation(n.left.name);
        const d = s?.valueDeclaration;
        // a method of an interface (`hud.dispose = …` on a Hud): a delegate property there; classes implementing it with a
        // method of that name get a slot
        if (s && d && ts.isMethodSignature(d) && !d.getSourceFile().isDeclarationFile) {
          r.add(s); this.reassignedNames.add(s.name);
          let it: ts.Type | null = null;
          const owner = d.parent;
          if (ts.isInterfaceDeclaration(owner) && !owner.typeParameters?.length) it = this.checker.getTypeAtLocation(owner.name);
          else if (ts.isTypeLiteralNode(owner) && !(ts.isTypeAliasDeclaration(owner.parent) && owner.parent.typeParameters?.length)) it = this.checker.getTypeAtLocation(owner);
          const l = this.reassignedIfaces.get(s.name) ?? [];
          l.push(it);
          this.reassignedIfaces.set(s.name, l);
        }
        patched(n.left.expression, n.left.name.text);
      }
      if (ts.isDeleteExpression(n) && ts.isPropertyAccessExpression(skipParensTs(n.expression))) {
        const pa = skipParensTs(n.expression) as ts.PropertyAccessExpression;
        patched(pa.expression, pa.name.text);
      }
      ts.forEachChild(n, visit);
    };
    for (const sf of srcs) visit(sf);
    return r;
  }
  private _truthyOnly = new Map<ts.Symbol, boolean>();
  /** A local whose primitive union value (`let hit = x > 0 && solid[i - 1] || …`: number | boolean) is only ever tested
   * for truthiness (if / while / ?: conditions, `!`, operands of && / || in such a condition) and assigned: compiled as a C#
   * bool holding its truthiness (no boxing; the value itself is never observable). */
  truthyOnlyLocal(sym: ts.Symbol, decl: ts.Node): boolean {
    const hit = this._truthyOnly.get(sym);
    if (hit !== undefined) return hit;
    let ok = false;
    try {
      ok = ts.isVariableDeclaration(decl) && ts.isIdentifier(decl.name) && !this.isModuleLevel(decl)
        && !(decl.parent?.parent && ts.isForOfStatement(decl.parent.parent) || decl.parent?.parent && ts.isForInStatement(decl.parent.parent));
      if (ok) {
        // the type: a union of primitives only (no objects / functions)
        const ty = this.checker.getTypeOfSymbol(sym);
        const prim = (x: ts.Type) => !!(x.flags & (ts.TypeFlags.NumberLike | ts.TypeFlags.BooleanLike | ts.TypeFlags.StringLike | ts.TypeFlags.Null | ts.TypeFlags.Undefined));
        ok = ty.isUnion() ? ty.types.every(prim) : prim(ty);
      }
      if (ok) {
        let scope: ts.Node = decl;
        while (scope.parent && !ts.isFunctionLike(scope) && !ts.isSourceFile(scope)) scope = scope.parent;
        const truthyPos = (n: ts.Expression): boolean => {
          let x: ts.Node = n;
          while (x.parent && ts.isParenthesizedExpression(x.parent)) x = x.parent;
          const p = x.parent;
          if (!p) return false;
          if ((ts.isIfStatement(p) || ts.isWhileStatement(p) || ts.isDoStatement(p)) && p.expression === x) return true;
          if (ts.isForStatement(p) && p.condition === x) return true;
          if (ts.isConditionalExpression(p) && p.condition === x) return true;
          if (ts.isPrefixUnaryExpression(p) && p.operator === ts.SyntaxKind.ExclamationToken) return true;
          if (ts.isBinaryExpression(p) && (p.operatorToken.kind === ts.SyntaxKind.AmpersandAmpersandToken || p.operatorToken.kind === ts.SyntaxKind.BarBarToken)) return truthyPos(p);
          return false;
        };
        const visit = (n: ts.Node): void => {
          if (!ok) return;
          if (ts.isIdentifier(n) && n !== (decl as ts.VariableDeclaration).name && n.text === sym.name && this.checker.getSymbolAtLocation(n) === sym) {
            const p = n.parent;
            const isWrite = ts.isBinaryExpression(p) && p.left === n && p.operatorToken.kind === ts.SyntaxKind.EqualsToken;
            if (!isWrite && !truthyPos(n)) ok = false;
            return;
          }
          ts.forEachChild(n, visit);
        };
        visit(scope);
      }
    } catch { ok = false; }
    this._truthyOnly.set(sym, ok);
    return ok;
  }

  /** A class method whose topmost declaration is an optional stub of a base class (`update?(dt): void;` in Entity, a body in
   *  Actor): compiled as `__orig_m` under the stub's dispatcher (decls.method), so `super.m()` reaches `base.__orig_m`. */
  stubRooted(ps: ts.Symbol | undefined): boolean {
    const d = ps?.valueDeclaration;
    if (!d || !ts.isMethodDeclaration(d) || !d.body || !ts.isClassLike(d.parent)) return false;
    const name = ps!.name;
    let top: ts.Symbol | undefined;
    let t: ts.Type | undefined = this.checker.getTypeAtLocation(d.parent);
    for (let guard = 0; t && guard < 64; guard++) {
      const bs = (t as ts.InterfaceType).symbol ? this.checker.getBaseTypes(t as ts.InterfaceType) : [];
      if (!bs.length) break;
      t = bs[0];
      const p = this.checker.getPropertyOfType(t, name);
      if (!p) break;
      top = p;
    }
    return !!top && this.isOptionalStub(top);
  }
  private _softClr: Map<ts.Symbol, { store: CT; as: CT }> | null = null;
  /** Class fields typed as one engine class that some code fills with an unrelated engine class through an assertion
   *  (`this.cord = new THREE.Line(g, m) as unknown as THREE.Mesh` — JS never checks): stored as the common engine base
   *  (Object3D), read with `softAs` = the declared class (members the base lacks through a type test, else by name). */
  softClrField(sym: ts.Symbol | undefined): { store: CT; as: CT } | null {
    if (!sym) return null;
    if (!this._softClr) {
      const r = new Map<ts.Symbol, { store: CT; as: CT }>();
      this._softClr = r;
      const api = (() => { try { return this.clrApi(); } catch { return null; } })();
      const full = (t: CT): string | null => t.k === 'clr' && t.name !== '[]' ? (t.args.length ? t.name + '`' + t.args.length : t.name) : null;
      const consider = (target: ts.Symbol | undefined, rhs: ts.Expression) => {
        const d = target?.valueDeclaration;
        if (!api || !target || !d || !ts.isPropertyDeclaration(d) || !ts.isClassLike(d.parent) || d.getSourceFile().isDeclarationFile) return;
        let x = rhs, asserted = false;
        while (ts.isParenthesizedExpression(x) || ts.isAsExpression(x) || ts.isTypeAssertionExpression(x)) { if (!ts.isParenthesizedExpression(x)) asserted = true; x = (x as any).expression; }
        if (!asserted) return;
        const decl = unNull(this.ct(this.checker.getTypeOfSymbol(target)));
        const src = unNull(this.ct(this.checker.getTypeAtLocation(x)));
        const fd = full(decl), fs = full(src);
        if (!fd || !fs || api.derives(fs, fd) || api.derives(fd, fs)) return;
        // the nearest base of the source the declared class also derives from
        let b: string | undefined = fs;
        while (b && !api.derives(fd, b)) { const bb: string | undefined = api.types.get(b)?.base; b = bb ? bb.replace(/<.*$/, '') : undefined; }
        if (!b || b === 'System.Object') return;
        const prev = r.get(target);
        const store: CT = { k: 'clr', name: b, args: [] };
        if (prev && full(prev.store) !== b && !api.derives(b, full(prev.store)!)) {
          // two unrelated sources: their common base
          let c2: string | undefined = full(prev.store)!;
          while (c2 && !api.derives(b, c2)) { const bb: string | undefined = api.types.get(c2)?.base; c2 = bb ? bb.replace(/<.*$/, '') : undefined; }
          if (c2) r.set(target, { store: { k: 'clr', name: c2, args: [] }, as: decl });
          return;
        }
        if (!prev) r.set(target, { store, as: decl });
      };
      const visit = (n: ts.Node) => {
        if (ts.isBinaryExpression(n) && n.operatorToken.kind === ts.SyntaxKind.EqualsToken && ts.isPropertyAccessExpression(n.left)) consider(this.checker.getSymbolAtLocation(n.left.name), n.right);
        if (ts.isPropertyDeclaration(n) && n.initializer) consider(this.checker.getSymbolAtLocation(n.name), n.initializer);
        ts.forEachChild(n, visit);
      };
      for (const sf of this.program.getSourceFiles()) if (!sf.isDeclarationFile && !sf.fileName.includes('/node_modules/')) visit(sf);
    }
    return this._softClr.get(sym) ?? null;
  }
  /** An interface method signature some code assigns a function to (see reassignedMethods). */
  isReassignedSig(m: ts.MethodSignature): boolean {
    const s = m.name ? this.checker.getSymbolAtLocation(m.name) : undefined;
    return !!s && this.reassignedMethods().has(s);
  }
  /** Is this class method one whose instances may carry an own replacement (see reassignedMethods)? */
  isPatchable(m: ts.MethodDeclaration): boolean {
    const s = m.name ? this.checker.getSymbolAtLocation(m.name) : undefined;
    return !!s && this.reassignedMethods().has(s);
  }
  private _engineCb: Map<ts.Symbol, CT[]> | null = null;
  /** `function f(this: T, shader: { … })` assigned to an engine callback member (`mat.onBeforeCompile = f as …`): f's
   *  parameters that are TS shapes take the engine's argument types (the engine object itself, members by name). */
  engineCallbackParams(): Map<ts.Symbol, CT[]> {
    if (this._engineCb) return this._engineCb;
    const r = new Map<ts.Symbol, CT[]>();
    this._engineCb = r;
    const visit = (n: ts.Node) => {
      if (ts.isBinaryExpression(n) && n.operatorToken.kind === ts.SyntaxKind.EqualsToken && ts.isPropertyAccessExpression(n.left)) {
        let x: ts.Expression = n.right;
        while (ts.isParenthesizedExpression(x) || ts.isAsExpression(x) || ts.isTypeAssertionExpression(x)) x = (x as any).expression;
        let s = ts.isIdentifier(x) ? this.checker.getSymbolAtLocation(x) : undefined;
        if (s && s.flags & ts.SymbolFlags.Alias) s = this.checker.getAliasedSymbol(s);
        const fd = s?.valueDeclaration;
        if (s && fd && ts.isFunctionDeclaration(fd) && D.thisParam(fd)) {
          const rt = this.ct(this.checker.getTypeAtLocation(n.left.expression));
          const full = rt.k === 'clr' ? rt.name : null;
          const m = full ? this.clrApi().members(full, n.left.name.text).find(x => !x.st && (x.k === 'field' || x.k === 'prop')) : undefined;
          if (m?.t) {
            const ft = ttCt(this.clrApi(), parseTT(m.t));
            if (ft.k === 'fn') r.set(s, ft.params);
          }
        }
      }
      ts.forEachChild(n, visit);
    };
    for (const sf of this.program.getSourceFiles()) if (!sf.isDeclarationFile && !sf.fileName.includes('/node_modules/')) visit(sf);
    return r;
  }
  private _enginePlain: Map<ts.Symbol, (CT | undefined)[]> | null = null;
  /** Plain functions whose shape-typed parameters receive the same engine object at every call site
   * (`function patch(shader: { vertexShader: string; uniforms: Record<string, IUniform> })` called with three's shader
   * object): the parameter takes the engine type, so writes through it (`Object.assign(shader.uniforms, …)`) reach the
   * engine object. Only for functions that are only ever called directly (never used as values). */
  enginePlainParams(): Map<ts.Symbol, (CT | undefined)[]> {
    if (this._enginePlain) return this._enginePlain;
    const r = new Map<ts.Symbol, (CT | undefined)[]>();
    this._enginePlain = r;
    const calls = new Map<ts.Symbol, ts.CallExpression[]>();
    const escaped = new Set<ts.Symbol>();
    const fnOf = (id: ts.Identifier): ts.Symbol | undefined => {
      let s = this.checker.getSymbolAtLocation(id);
      if (s && s.flags & ts.SymbolFlags.Alias) { try { s = this.checker.getAliasedSymbol(s); } catch { return undefined; } }
      const d = s?.valueDeclaration;
      return s && d && ts.isFunctionDeclaration(d) && d.body && !D.thisParam(d) && !d.typeParameters?.length && !d.getSourceFile().isDeclarationFile ? s : undefined;
    };
    const visit = (n: ts.Node) => {
      if (ts.isIdentifier(n) && !(n.parent && ts.isFunctionDeclaration(n.parent) && n.parent.name === n) && !(n.parent && (ts.isImportSpecifier(n.parent) || ts.isImportClause(n.parent) || ts.isExportSpecifier(n.parent)))) {
        const s = fnOf(n);
        if (s) {
          if (ts.isCallExpression(n.parent) && n.parent.expression === n) { const l = calls.get(s) ?? []; l.push(n.parent); calls.set(s, l); }
          else escaped.add(s);
        }
      }
      ts.forEachChild(n, visit);
    };
    for (const sf of this.program.getSourceFiles()) if (!sf.isDeclarationFile && !sf.fileName.includes('/node_modules/')) visit(sf);
    for (const [s, cs] of calls) {
      if (escaped.has(s)) continue;
      const fd = s.valueDeclaration as ts.FunctionDeclaration;
      const out: (CT | undefined)[] = [];
      let any = false;
      fd.parameters.forEach((p, i) => {
        if (!ts.isIdentifier(p.name) || p.initializer || p.questionToken || p.dotDotDotToken) return;
        const pt = this.checker.getTypeAtLocation(p);
        if (!(pt.flags & ts.TypeFlags.Object) || !pt.symbol || !(pt.symbol.flags & ts.SymbolFlags.TypeLiteral)) return;
        let full: string | null = null;
        for (const call of cs) {
          const a = call.arguments[i];
          if (!a || ts.isSpreadElement(a)) { full = null; break; }
          const at = this.ct(this.checker.getNonNullableType(this.checker.getTypeAtLocation(a)));
          if (at.k !== 'clr' || (full && full !== at.name)) { full = null; break; }
          full = at.name;
        }
        if (!full) return;
        const props = this.checker.getPropertiesOfType(pt).map(x => x.name);
        if (!props.every(n => this.clrApi().members(full!, n).some(m => !m.st))) return;
        out[i] = { k: 'clr', name: full, args: [] };
        any = true;
      });
      if (any) r.set(s, out);
    }
    return r;
  }
  private _segNames: Set<string> | null = null;
  /** Simple names of every namespace segment (locals must not shadow them in C#). */
  nsSegmentNames(): Set<string> {
    if (!this._segNames) { this._segNames = new Set(); for (const s of this.nsSegments) this._segNames.add(s.slice(s.lastIndexOf('.') + 1)); }
    return this._segNames;
  }
  /** Would a type `name` in `ns` collide with a namespace `ns.name`? */
  nsSegmentClash(ns: string, name: string) { return this.nsSegments.has(ns + '.' + name); }
  modClass(sf: ts.SourceFile) { return 'global::' + this.nsOfFile(sf) + '.__Module'; }

  // ── ESM evaluation order (same import elision as ts.transpileModule, which is what Node runs) ──
  /** Module specifiers a file really imports at run time — the imports ts.transpileModule (what Node runs) keeps:
   * side-effect imports, re-exports, and imports with at least one binding used as a value. */
  runtimeImports(sf: ts.SourceFile): string[] {
    const aliasSyms = new Map<ts.Symbol, ts.ImportDeclaration>();
    for (const st of sf.statements) {
      if (!ts.isImportDeclaration(st) || !st.importClause || st.importClause.isTypeOnly) continue;
      const ic = st.importClause;
      const names: ts.Identifier[] = [];
      if (ic.name) names.push(ic.name);
      if (ic.namedBindings) {
        if (ts.isNamespaceImport(ic.namedBindings)) names.push(ic.namedBindings.name);
        else for (const el of ic.namedBindings.elements) if (!el.isTypeOnly) names.push(el.name);
      }
      for (const n of names) { const sy = this.checker.getSymbolAtLocation(n); if (sy) aliasSyms.set(sy, st); }
    }
    const used = new Set<ts.ImportDeclaration>();
    if (aliasSyms.size) {
      const visit = (n: ts.Node) => {
        // `class X extends Base`: Base is a value (the import stays); `implements` / interface `extends` are types
        if (ts.isExpressionWithTypeArguments(n) && n.parent && ts.isHeritageClause(n.parent)) {
          if (n.parent.token === ts.SyntaxKind.ExtendsKeyword && ts.isClassLike(n.parent.parent)) visit(n.expression);
          return;
        }
        if (ts.isImportDeclaration(n) || ts.isTypeNode(n) || ts.isInterfaceDeclaration(n) || ts.isTypeAliasDeclaration(n)) return;
        if (ts.isIdentifier(n)) {
          let sy: ts.Symbol | undefined;
          if (ts.isShorthandPropertyAssignment(n.parent) && n.parent.name === n) sy = this.checker.getShorthandAssignmentValueSymbol(n.parent);
          else if (ts.isExportSpecifier(n.parent)) sy = this.checker.getExportSpecifierLocalTargetSymbol(n.parent);
          else sy = this.checker.getSymbolAtLocation(n);
          const d = sy ? aliasSyms.get(sy) : undefined;
          if (d) used.add(d);
          return;
        }
        ts.forEachChild(n, visit);
      };
      ts.forEachChild(sf, visit);
    }
    const out: string[] = [];
    for (const st of sf.statements) {
      if (ts.isImportDeclaration(st) && ts.isStringLiteral(st.moduleSpecifier)) {
        if (!st.importClause || used.has(st)) out.push(st.moduleSpecifier.text);
      } else if (ts.isExportDeclaration(st) && st.moduleSpecifier && ts.isStringLiteral(st.moduleSpecifier) && !st.isTypeOnly) {
        if (!st.exportClause || !ts.isNamedExports(st.exportClause) || st.exportClause.elements.some(e => !e.isTypeOnly)) out.push(st.moduleSpecifier.text);
      }
    }
    return out;
  }

  // ── ES-module evaluation order ──
  /** Modules evaluated on demand (dynamic import(), import.meta.glob, Worker scripts) — not by Init(). */
  lazyRoots = new Set<ts.SourceFile>();
  workerModules = new Set<ts.SourceFile>();
  private _workerClosure: Set<ts.SourceFile> | null = null;
  private _recursive: Set<ts.Node> | null = null;
  /** Function-likes on a cycle of the call graph (recursion.ts): their bodies start with JsStack.Check(), so a runaway
   *  recursion is a catchable RangeError as in browsers (not a process-killing .NET stack overflow). */
  mayRecurse(fn: ts.Node): boolean {
    if (this.opts.noStackCheck) return false;
    this._recursive ??= recursiveFunctions(this.checker, this.modules);
    return this._recursive.has(fn);
  }
  recursiveCount(): number { return this._recursive?.size ?? 0; }

  /** Modules a Worker script's static closure reaches (the worker modules included): their module state (top-level
   *  variables, the evaluated flag) is per thread — a worker evaluates its own instance of every module it imports, like a
   *  browser worker's separate module graph — so concurrent workers (pools of the same script) and the page never share
   *  module-level scratch objects (`const _v = new Vector3()`) or caches. */
  workerClosure(): Set<ts.SourceFile> {
    if (this._workerClosure) return this._workerClosure;
    const r = new Set<ts.SourceFile>();
    for (const w of this.workerModules) for (const m of this.closureOf(w)) r.add(m);
    return this._workerClosure = r;
  }
  /** Modules Init() evaluates (the entries' static closure). */
  initSet = new Set<ts.SourceFile>();
  /** Static closure (ESM order) of a module. */
  closureOf(m: ts.SourceFile): ts.SourceFile[] {
    const c = new Set<ts.SourceFile>();
    const visit = (x: ts.SourceFile) => { if (c.has(x)) return; c.add(x); for (const d of this.esmDeps.get(x) ?? []) visit(d); };
    visit(m);
    return this.modules.filter(x => c.has(x));
  }
  /** Source file of a module specifier used in `fromFile`. */
  resolveModule(spec: string, fromFile: string): ts.SourceFile | null {
    const res = ts.resolveModuleName(spec, fromFile, this.program.getCompilerOptions(), ts.sys);
    const fn = res.resolvedModule?.resolvedFileName ?? (fs.existsSync(path.resolve(path.dirname(fromFile), spec)) ? path.resolve(path.dirname(fromFile), spec) : undefined);
    const sf = fn ? this.program.getSourceFile(fn) : undefined;
    return sf && !sf.isDeclarationFile ? sf : null;
  }
  /** Targets of dynamic import(), Worker URLs and import.meta.glob in a module. */
  lazyTargets(sf: ts.SourceFile): ts.SourceFile[] {
    const out: ts.SourceFile[] = [];
    const visit = (n: ts.Node) => {
      if (ts.isCallExpression(n) && n.expression.kind === ts.SyntaxKind.ImportKeyword && n.arguments.length && ts.isStringLiteralLike(n.arguments[0])) {
        const t = this.resolveModule(n.arguments[0].text, sf.fileName); if (t) out.push(t);
      }
      if (ts.isNewExpression(n) && n.arguments?.length) {
        const u = this.workerUrl(n);
        if (u) { const t = this.resolveModule(u, sf.fileName); if (t) { out.push(t); this.workerModules.add(t); } }
      }
      if (ts.isCallExpression(n)) {
        const g = this.globOf(n, sf);
        if (g) for (const f of g.files) { const t = this.program.getSourceFile(f); if (t) out.push(t); }
      }
      ts.forEachChild(n, visit);
    };
    visit(sf);
    return out;
  }
  /** `import.meta.glob(pattern | pattern[], { eager, import, query })` (Vite): the matched files (every positive
   * pattern, minus the `!negative` ones and the importer itself, sorted by absolute path like Vite) with their keys
   * (the path relative to the importer, `./`-prefixed; root-relative `/src/…` for absolute patterns). Null when `n` is
   * not a glob call or its patterns are not string literals. */
  globOf(n: ts.CallExpression, sf: ts.SourceFile): { files: string[]; keys: string[]; eager: boolean; importKey: string | null; query: string | null } | null {
    if (!ts.isPropertyAccessExpression(n.expression) || n.expression.name.text !== 'glob' || !ts.isMetaProperty(n.expression.expression) || !n.arguments.length) return null;
    const a0 = n.arguments[0];
    const pats: string[] = [];
    if (ts.isStringLiteralLike(a0)) pats.push(a0.text);
    else if (ts.isArrayLiteralExpression(a0) && a0.elements.every(e => ts.isStringLiteralLike(e))) for (const e of a0.elements) pats.push((e as ts.StringLiteral).text);
    else return null;
    const dir = path.dirname(sf.fileName);
    const webRoot = this.opts.webRoot ?? this.projectDir;
    const inc = new Set<string>(), exc = new Set<string>();
    for (const p of pats) {
      const neg = p.startsWith('!');
      const q = neg ? p.slice(1) : p;
      for (const f of q.startsWith('/') ? globFiles(webRoot, '.' + q) : globFiles(dir, q)) (neg ? exc : inc).add(f);
    }
    const files = [...inc].filter(f => !exc.has(f) && path.resolve(f) !== path.resolve(sf.fileName)).sort();
    const relative = pats.some(p => !p.replace(/^!/, '').startsWith('/'));
    const keys = files.map(f => {
      if (relative) { let k = path.relative(dir, f).split(path.sep).join('/'); if (!k.startsWith('./') && !k.startsWith('../')) k = './' + k; return k; }
      return '/' + path.relative(webRoot, f).split(path.sep).join('/');
    });
    let eager = false, importKey: string | null = null, query: string | null = null;
    const o = n.arguments[1];
    if (o && ts.isObjectLiteralExpression(o)) for (const p of o.properties) {
      if (!ts.isPropertyAssignment(p)) continue;
      const k = p.name.getText().replace(/['"]/g, '');
      if (k === 'eager') eager = p.initializer.kind === ts.SyntaxKind.TrueKeyword;
      else if (k === 'import' && ts.isStringLiteralLike(p.initializer)) importKey = p.initializer.text === '*' ? null : p.initializer.text;
      else if (k === 'query' && ts.isStringLiteralLike(p.initializer)) query = p.initializer.text;
    }
    return { files, keys, eager, importKey, query };
  }
  /** Modules an eager `import.meta.glob` imports statically (Vite prepends them as `import * as …` to the module). */
  eagerGlobTargets(sf: ts.SourceFile): ts.SourceFile[] {
    const out: ts.SourceFile[] = [];
    const visit = (n: ts.Node) => {
      if (ts.isCallExpression(n)) { const g = this.globOf(n, sf); if (g?.eager && !g.query) for (const f of g.files) { const t = this.program.getSourceFile(f); if (t) out.push(t); } }
      ts.forEachChild(n, visit);
    };
    if (sf.text.includes('import.meta.glob')) visit(sf);
    return out;
  }
  /** `new Worker(new URL('./w.ts', import.meta.url), …)` → './w.ts'. */
  workerUrl(n: ts.NewExpression): string | null {
    const a0 = n.arguments?.[0];
    if (!a0 || !ts.isNewExpression(a0) || !ts.isIdentifier(a0.expression) || a0.expression.text !== 'URL' || !a0.arguments || a0.arguments.length !== 2) return null;
    const [u, b] = a0.arguments;
    if (!ts.isStringLiteralLike(u) || !ts.isPropertyAccessExpression(b) || b.name.text !== 'url' || !ts.isMetaProperty(b.expression)) return null;
    return u.text;
  }

  /** `engineDict as unknown as Record<string, V>`: the engine dictionary's type when the cast only renames it (the value
   * stays the engine object, so writes through the record reach the engine), else null. */
  engineDictSoftCast(e: ts.Expression): CT | null {
    let core: ts.Expression = e;
    while (ts.isParenthesizedExpression(core)) core = core.expression;
    if (!ts.isAsExpression(core) && !ts.isTypeAssertionExpression(core)) return null;
    const to = this.ct(this.checker.getTypeAtLocation(core));
    if (to.k !== 'rec') return null;
    let x: ts.Expression = core.expression;
    while ((ts.isAsExpression(x) || ts.isTypeAssertionExpression(x) || ts.isParenthesizedExpression(x)) && (ts.isParenthesizedExpression(x) || this.ct(this.checker.getTypeAtLocation(x)).k === 'obj')) x = (x as any).expression;
    const xt = this.ct(this.checker.getNonNullableType(this.checker.getTypeAtLocation(x)));
    const dv = xt.k === 'clr' ? clrDictVal(this.clrApi(), xt) : null;
    // (also when the record's values are a TS shape / any and the dictionary holds engine objects — `THREE.ShaderLib as
    // unknown as Record<string, { uniforms: … }>`, `UniformsLib.fog as Record<string, { value: any }>`: the dictionary itself,
    // its values viewed where a shape is wanted, so `Object.assign(libs[k].uniforms, UNI)` writes the engine's uniforms)
    const tv = unNull(to.t);
    return dv && (ctKey(dv) === ctKey(to.t) || (unNull(dv).k === 'clr' && (tv.k === 'user' || tv.k === 'obj'))) ? xt : null;
  }

  private _ducks: Set<ts.Symbol> | null = null;
  /** Classes an object literal is asserted to (`{ add } as unknown as ItemBuilder`): emitted with a `__Duck` subclass that
   * forwards the class's methods to the object's function members (JS duck typing). */
  duckClasses(): Set<ts.Symbol> {
    if (this._ducks) return this._ducks;
    const r = new Set<ts.Symbol>();
    const visit = (n: ts.Node) => {
      if ((ts.isAsExpression(n) || ts.isTypeAssertionExpression(n)) && this.duckLiteral(n)) {
        const cs = this.checker.getTypeAtLocation(n).symbol;
        if (cs) r.add(cs);
      }
      // an object literal where a class type is expected (`const p: Point = { x: 1, y: 2 }`, `len({ x: 3, y: 4 })`)
      if (ts.isObjectLiteralExpression(n)) { const cs = this.literalClass(n); if (cs) r.add(cs); }
      ts.forEachChild(n, visit);
    };
    for (const sf of this.program.getSourceFiles()) if (!sf.isDeclarationFile && !sf.fileName.includes('/node_modules/')) visit(sf);
    return this._ducks = r;
  }
  /** `{ … } as unknown as C` with C a project class (not generic): the object literal, else null. */
  duckLiteral(n: ts.AsExpression | ts.TypeAssertion): ts.ObjectLiteralExpression | null {
    const cs = this.checker.getTypeAtLocation(n).symbol;
    if (!cs || !(cs.flags & ts.SymbolFlags.Class) || this.types.isLibSymbol(cs)) return null;
    const cd = cs.valueDeclaration;
    if (!cd || !ts.isClassDeclaration(cd) || cd.typeParameters?.length || ts.getCombinedModifierFlags(cd) & ts.ModifierFlags.Abstract) return null;
    let x: ts.Expression = n.expression;
    while (ts.isParenthesizedExpression(x) || ts.isAsExpression(x) || ts.isTypeAssertionExpression(x)) x = (x as any).expression;
    return ts.isObjectLiteralExpression(x) ? x : null;
  }
  /** The class an object literal is typed as by its context (structural typing: `const p: Point = { x: 1, y: 2 }`) — a
   * project class that is not generic or abstract — else null. (FnEmitter.objLit decides the same way.) */
  literalClass(n: ts.ObjectLiteralExpression): ts.Symbol | null {
    let sp: ts.Node = n.parent;
    while (ts.isParenthesizedExpression(sp)) sp = sp.parent;
    if (ts.isSpreadAssignment(sp)) return null;
    const ctxT = this.checker.getContextualType(n);
    if (!ctxT) return null;
    const nn = this.nonNullable(ctxT);
    let picked: ts.Type | null = nn;
    if (nn.isUnion()) {
      picked = null;
      const natT = this.checker.getTypeAtLocation(n);
      for (const m of nn.types) if ((this.checker as any).isTypeAssignableTo(natT, m)) { picked = m; break; }
    }
    const cs = picked?.symbol;
    if (!cs || !(cs.flags & ts.SymbolFlags.Class) || this.types.isLibSymbol(cs)) return null;
    const cd = cs.valueDeclaration;
    if (!cd || !ts.isClassDeclaration(cd) || cd.typeParameters?.length || ts.getCombinedModifierFlags(cd) & ts.ModifierFlags.Abstract) return null;
    if (!isTopScope(cd.parent)) return null;   // (a class nested in a function: no duck subclass)
    return cs;
  }
  isDuck(ut: UT): boolean {
    const d = ut.decl;
    const sym = d && (d as ts.ClassDeclaration).name ? this.checker.getSymbolAtLocation((d as ts.ClassDeclaration).name!) : undefined;
    return !!sym && this.duckClasses().has(sym);
  }

  /** `m?(…): R;` in a class with no body anywhere: an optional function-valued property set at run time (`this.m = …`).
   * Emitted as a delegate slot plus a dispatching method; read as a value it is the slot (undefined until set). */
  isOptionalStub(sym: ts.Symbol | undefined): boolean {
    const ds = sym?.declarations ?? [];
    return ds.length > 0 && ds.every(d => ts.isMethodDeclaration(d) && !d.body && !!d.questionToken && ts.isClassLike(d.parent)
      && !(ts.getCombinedModifierFlags(d) & (ts.ModifierFlags.Abstract | ts.ModifierFlags.Static)));
  }

  // ── value aliases: `const C = THREE.Color`, `const { sqrt, max } = Math` ──
  private _aliases = new Map<ts.Symbol, { kind: 'class'; init: ts.Expression } | { kind: 'math'; name: string } | null>();
  /** A const that only names a class (engine or user) or a Math function: uses compile to the class / function itself
   * and the declaration emits nothing (no runtime storage). Null for ordinary variables. */
  valueAlias(sym: ts.Symbol | undefined): { kind: 'class'; init: ts.Expression } | { kind: 'math'; name: string } | null {
    if (!sym) return null;
    if (this._aliases.has(sym)) return this._aliases.get(sym)!;
    let r: { kind: 'class'; init: ts.Expression } | { kind: 'math'; name: string } | null = null;
    const d = sym.valueDeclaration;
    const constList = (vd: ts.VariableDeclaration) => !!(vd.parent && ts.isVariableDeclarationList(vd.parent) && vd.parent.flags & ts.NodeFlags.Const);
    let init: ts.Expression | undefined;
    if (d && ts.isVariableDeclaration(d) && ts.isIdentifier(d.name) && d.initializer && constList(d)) {
      init = d.initializer;
      while (ts.isParenthesizedExpression(init) || ts.isAsExpression(init) || ts.isNonNullExpression(init) || ts.isSatisfiesExpression(init)) init = init.expression;
      // `const X = class [Name] { … }` at module level (evaluated once): the class itself
      if (ts.isClassExpression(init) && this.isModuleLevel(d)) r = { kind: 'class', init };
      else if (ts.isIdentifier(init) || ts.isPropertyAccessExpression(init)) {
        let cs = this.checker.getSymbolAtLocation(ts.isPropertyAccessExpression(init) ? init.name : init);
        if (cs && cs.flags & ts.SymbolFlags.Alias) { try { cs = this.checker.getAliasedSymbol(cs); } catch { } }
        if (cs && cs.flags & ts.SymbolFlags.Class) r = { kind: 'class', init };
      }
    } else if (d && ts.isBindingElement(d) && ts.isObjectBindingPattern(d.parent) && !d.dotDotDotToken && !d.initializer && ts.isIdentifier(d.name)) {
      const vd = d.parent.parent;
      const vi = ts.isVariableDeclaration(vd) ? vd.initializer : undefined;
      if (ts.isVariableDeclaration(vd) && constList(vd) && vi && ts.isIdentifier(vi) && vi.text === 'Math') {
        const ms = this.checker.getSymbolAtLocation(vi);
        if (ms && this.types.isLibSymbol(ms)) r = { kind: 'math', name: (d.propertyName && ts.isIdentifier(d.propertyName) ? d.propertyName : d.name).text };
      }
    }
    this._aliases.set(sym, r);
    return r;
  }
  /** Is this declaration made only of value aliases (emitted as nothing)? */
  isAliasDeclaration(d: ts.VariableDeclaration): boolean {
    if (ts.isIdentifier(d.name)) return !!this.valueAlias(this.checker.getSymbolAtLocation(d.name));
    if (ts.isObjectBindingPattern(d.name)) return d.name.elements.length > 0 && d.name.elements.every(el => ts.isIdentifier(el.name) && !!this.valueAlias(this.checker.getSymbolAtLocation(el.name)));
    return false;
  }

  // ── asset imports (Vite's rules for non-script modules) ──
  /** Registered asset imports, in first-seen order (their index names the `__Assets` members). */
  assets: Asset[] = [];
  private assetByKey = new Map<string, Asset>();
  /** A non-script module specifier: `x.css` (side effect: a stylesheet in <head>; `?inline` / `?raw`: its text),
   * `?raw` (file text), `?url` / images / audio / fonts / any other file (its page URL), `x.json` (the parsed value);
   * null for script modules, bare (package) specifiers and missing files. */
  assetOf(spec: string, fromFile: string): Asset | null {
    const q = spec.indexOf('?');
    const file0 = q >= 0 ? spec.slice(0, q) : spec, query = q >= 0 ? spec.slice(q + 1) : '';
    const webRoot = this.opts.webRoot ?? this.projectDir;
    let file: string;
    if (file0.startsWith('/')) file = fs.existsSync(path.join(webRoot, file0)) ? path.join(webRoot, file0) : path.join(webRoot, 'public', file0);
    else if (file0.startsWith('.')) file = path.resolve(path.dirname(fromFile), file0);
    else return null;
    const ext = path.extname(file).toLowerCase();
    const params = new Set(query.split('&').filter(Boolean));
    let kind: Asset['kind'];
    if (params.has('raw') || (ext === '.css' && params.has('inline'))) kind = 'raw';
    else if (params.has('url') || params.has('inline')) kind = 'url';
    else if (['.ts', '.tsx', '.mts', '.cts', '.js', '.mjs', '.cjs', '.jsx'].includes(ext) || params.has('worker')) return null;
    else if (ext === '.css') kind = 'css';
    else if (ext === '.json') kind = 'json';
    else kind = 'url';
    if (!fs.existsSync(file) || !fs.statSync(file).isFile()) return null;
    const key = kind + ':' + file;
    let a = this.assetByKey.get(key);
    if (!a) {
      const rel = path.relative(webRoot, file).split(path.sep).join('/');
      const pub = path.relative(path.join(webRoot, 'public'), file).split(path.sep).join('/');
      const url = !pub.startsWith('..') ? '/' + pub : !rel.startsWith('..') ? '/' + rel : '/@fs' + file.split(path.sep).join('/');
      a = { kind, file, url, id: this.assets.length };
      this.assets.push(a);
      this.assetByKey.set(key, a);
    }
    return a;
  }
  /** The value an import binding of an asset module reads (`import x from './a.png'` → its URL, …). */
  assetValue(a: Asset, imported: string | null): E {
    const ref = `global::${this.rootNs}.__Assets`;
    switch (a.kind) {
      case 'url': return { c: csStr(a.url), t: STRING };
      case 'raw': case 'css': return { c: `${ref}.Text${a.id}`, t: STRING };
      case 'json':
        if (imported && imported !== 'default') return { c: `JsDyn.Get(${ref}.Json${a.id}, ${csStr(imported)})`, t: OBJ };
        return { c: `${ref}.Json${a.id}`, t: OBJ };
    }
  }
  /** Evaluation order with stylesheets: a module's imports (modules and CSS, in source order), then its body. */
  esmSeq = new Map<ts.SourceFile, (ts.SourceFile | Asset)[]>();
  /** C# statements evaluating `roots` and their static closure in ES-module order, CSS injected where Vite would. */
  initStatements(roots: ts.SourceFile[], withCss = true): string[] {
    const out: string[] = [];
    const seen = new Set<ts.SourceFile | Asset>();
    const visit = (m: ts.SourceFile) => {
      if (seen.has(m)) return;
      seen.add(m);
      for (const d of this.esmSeq.get(m) ?? this.esmDeps.get(m) ?? []) {
        if (!ts.isSourceFile(d)) { if (withCss && d.kind === 'css' && !seen.has(d)) { seen.add(d); out.push(`global::${this.rootNs}.__Assets.Css${d.id}();`); } }
        else visit(d);
      }
      out.push(this.initCall(m) + ';');
    };
    for (const r of roots) visit(r);
    // a graph with top-level await: dynamic import() waits for the roots' evaluation
    const ar = roots.filter(r => this.asyncModule(r));
    if (ar.length === 1) out.push(`global::BdvEngine.Js.JsTla.Watch(${this.modClass(ar[0])}.__evaluate());`);
    return out;
  }
  /** The call evaluating one module (its dependencies already started): `M.__init()`, or for a module with top-level await
   * — or depending on one — `M.__evaluate(<its async dependencies' evaluations>)` (JsTla). */
  initCall(m: ts.SourceFile): string {
    if (!this.asyncModule(m)) return this.modClass(m) + '.__init()';
    const deps = [...new Set(this.esmDeps.get(m) ?? [])].filter(d => this.asyncModule(d));
    return `${this.modClass(m)}.__evaluate(${deps.map(d => this.modClass(d) + '.__evaluate()').join(', ')})`;
  }
  private _tla = new Map<ts.SourceFile, boolean>();
  /** Does the module await at top level (`await x`, `for await` outside any function)? */
  tlaModule(sf: ts.SourceFile): boolean {
    let r = this._tla.get(sf);
    if (r !== undefined) return r;
    r = false;
    const visit = (n: ts.Node): void => {
      if (r) return;
      if (ts.isFunctionLike(n) || ts.isClassLike(n)) return;
      if (ts.isAwaitExpression(n) || (ts.isForOfStatement(n) && !!n.awaitModifier)) { r = true; return; }
      ts.forEachChild(n, visit);
    };
    if (!sf.isDeclarationFile) ts.forEachChild(sf, visit);
    this._tla.set(sf, r);
    return r;
  }
  private _async = new Map<ts.SourceFile, boolean>();
  /** Is the module evaluated asynchronously: it awaits at top level, or a module it imports (statically) is. */
  asyncModule(sf: ts.SourceFile): boolean {
    const known = this._async.get(sf);
    if (known !== undefined) return known;
    this._async.set(sf, false);   // (an import cycle: decided by the rest of the cycle)
    let r = this.tlaModule(sf);
    if (!r) for (const d of this.esmDeps.get(sf) ?? []) if (this.asyncModule(d)) { r = true; break; }
    this._async.set(sf, r);
    return r;
  }

  computeOrder(entries: ts.SourceFile[]) {
    // lazily evaluated modules (dynamic import / workers / glob) are compiled too; Init() only runs the entries' closure
    {
      const seen = new Set<ts.SourceFile>(entries);
      const todo = [...entries];
      const stat = new Set<ts.SourceFile>();
      while (todo.length) {
        const sf = todo.pop()!;
        if (stat.has(sf)) continue;
        stat.add(sf);
        for (const spec of this.runtimeImports(sf)) { const d = this.resolveModule(spec, sf.fileName); if (d && !d.fileName.includes('/node_modules/')) todo.push(d); }
        for (const t of this.lazyTargets(sf)) {
          // script mode: every script is an entry (Init() evaluates them all), so an import() / glob target needs only
          // its namespace object
          if (this.opts.scripts && !this.workerModules.has(t)) this.nsValueModules.add(t);
          if (!seen.has(t)) { seen.add(t); this.lazyRoots.add(t); todo.push(t); }
        }
      }
      this.computeOrder0(entries);
      for (const m of this.modules) this.initSet.add(m);
      if (this.lazyRoots.size) this.computeOrder0([...entries, ...[...this.lazyRoots].filter(r => !this.initSet.has(r))]);
      for (const r of this.lazyRoots) if (!this.workerModules.has(r)) this.nsValueModules.add(r);
      return;
    }
  }
  computeOrder0(entries: ts.SourceFile[]) {
    const reach = new Set<ts.SourceFile>();
    const pending = [...entries];
    while (pending.length) {
      const sf = pending.pop()!;
      if (reach.has(sf)) continue;
      reach.add(sf);
      const deps: ts.SourceFile[] = [];
      const seq: (ts.SourceFile | Asset)[] = [];
      // eager globs are static imports that Vite puts before the module's own
      for (const dep of this.eagerGlobTargets(sf)) { deps.push(dep); seq.push(dep); pending.push(dep); }
      for (const spec of this.runtimeImports(sf)) {
        const asset = this.assetOf(spec, sf.fileName);
        if (asset) { if (asset.kind === 'css') seq.push(asset); continue; }
        const res = ts.resolveModuleName(spec, sf.fileName, this.program.getCompilerOptions(), ts.sys);
        const fn = res.resolvedModule?.resolvedFileName;
        if (!fn) continue;
        const dep = this.program.getSourceFile(fn);
        if (dep && !dep.isDeclarationFile && !dep.fileName.includes('/node_modules/')) { deps.push(dep); seq.push(dep); pending.push(dep); }
      }
      this.esmDeps.set(sf, deps);
      this.esmSeq.set(sf, seq);
    }
    const visited = new Set<ts.SourceFile>();
    const order: ts.SourceFile[] = [];
    const visit = (sf: ts.SourceFile) => {
      if (visited.has(sf)) return;
      visited.add(sf);
      for (const d of this.esmDeps.get(sf) ?? []) visit(d);
      order.push(sf);
    };
    for (const e of entries) visit(e);
    this.modules = order;
    order.forEach((m, i) => this.moduleIndex.set(m, i));
  }

  // ── Object.defineProperty targets ──
  /** Declarations of the members `Object.defineProperty` / `Object.defineProperties` may turn into accessor properties
   * (whole program, before any type is emitted): their generated classes store them in get / set slots + a value
   * (IJsDefine), so reads and writes everywhere see the accessor. */
  definableDecls = new Set<ts.Node>();
  collectDefinable() {
    const visit = (n: ts.Node) => {
      if (ts.isCallExpression(n) && ts.isPropertyAccessExpression(n.expression) && ts.isIdentifier(n.expression.expression) && n.expression.expression.text === 'Object'
        && (n.expression.name.text === 'defineProperty' || n.expression.name.text === 'defineProperties') && n.arguments.length >= 2) {
        const tt = this.checker.getApparentType(this.nonNullable(this.checker.getTypeAtLocation(n.arguments[0])));
        let names: string[] | null = null;
        if (n.expression.name.text === 'defineProperty') names = this.keyNames(n.arguments[1]);
        else if (ts.isObjectLiteralExpression(n.arguments[1])) {
          names = [];
          for (const p of n.arguments[1].properties) { if (!p.name || ts.isComputedPropertyName(p.name)) { names = null; break; } names.push(p.name.getText().replace(/^['"]|['"]$/g, '')); }
        }
        const props = names ? names.map(k => this.checker.getPropertyOfType(tt, k)).filter((p): p is ts.Symbol => !!p) : this.checker.getPropertiesOfType(tt);
        for (const p of props) for (const d of p.declarations ?? []) this.definableDecls.add(d);
      }
      ts.forEachChild(n, visit);
    };
    for (const sf of this.modules) if (sf.text.includes('definePropert')) visit(sf);
  }
  /** The property names a key expression can be: its string / number literal type(s), through a type parameter's
   * constraint (`K extends keyof T`); null when any string is possible. */
  keyNames(k: ts.Expression): string[] | null {
    let kt = this.checker.getTypeAtLocation(k);
    for (let i = 0; i < 4 && (kt.flags & (ts.TypeFlags.TypeParameter | ts.TypeFlags.Index | ts.TypeFlags.IndexedAccess)); i++) {
      const b = this.checker.getBaseConstraintOfType(kt);
      if (!b || b === kt) break;
      kt = b;
    }
    const out: string[] = [];
    for (const t of kt.isUnion() ? kt.types : [kt]) {
      if (t.isStringLiteral()) out.push(t.value);
      else if (t.isNumberLiteral()) out.push(String(t.value));
      else return null;
    }
    return out;
  }
  /** A class declaring fields some Object.defineProperty may target (it implements IJsDefine). */
  classOwnDefinable(d: ts.Node | undefined): boolean { return !!d && ts.isClassLike(d) && d.members.some(m => this.definableDecls.has(m)); }
  /** Does a base class of `ut` already implement IJsDefine (its __define is then overridden)? */
  ancestorDefinable(ut: UT): boolean {
    let t = ut.tsType as ts.InterfaceType;
    for (let i = 0; i < 64; i++) {
      const bs = t.isClassOrInterface() ? this.checker.getBaseTypes(t) : [];
      if (!bs.length) return false;
      t = bs[0] as ts.InterfaceType;
      if (this.classOwnDefinable(t.symbol?.valueDeclaration)) return true;
    }
    return false;
  }
  /** A generic function expression / arrow / object-literal method that compiles to a (non-generic) C# lambda: its type
   * parameters are erased (TypeMapper.tpCt). Module-level `const f = <T>…` (a C# method), `const f = <T>…` inside a
   * function (a generic local function) and members of namespace objects stay generic. */
  isErasedGenericFn(fn: ts.Node): boolean {
    const lit = ts.isArrowFunction(fn) || ts.isFunctionExpression(fn);
    if (!lit && !(ts.isMethodDeclaration(fn) && ts.isObjectLiteralExpression(fn.parent))) return false;
    if (!(fn as ts.FunctionLikeDeclaration).typeParameters?.length) return false;
    let p: ts.Node = lit ? fn.parent : fn;
    while (ts.isParenthesizedExpression(p)) p = p.parent;
    if (ts.isVariableDeclaration(p) && ts.isIdentifier(p.name)) {
      if (this.isModuleLevel(p) && this.isStaticArrow(p)) return false;
      if (ts.getCombinedNodeFlags(p) & ts.NodeFlags.Const && !(fn as ts.FunctionExpression).asteriskToken) return false;
    }
    if ((ts.isPropertyAssignment(p) || ts.isMethodDeclaration(p)) && ts.isObjectLiteralExpression(p.parent)) {
      let v: ts.Node = p.parent.parent;
      while (ts.isParenthesizedExpression(v) || ts.isAsExpression(v) || ts.isSatisfiesExpression(v)) v = v.parent;
      if (ts.isVariableDeclaration(v) && ts.isIdentifier(v.name) && this.nsObject(this.checker.getSymbolAtLocation(v.name)!)) return false;
    }
    return true;
  }
  /** A member declaration some Object.defineProperty may turn into an accessor. */
  isDefinable(p: ts.Symbol | undefined): boolean { return !!p?.declarations?.some(d => this.definableDecls.has(d)); }

  // ── helpers used by emitters ─────────────────────────────────────────────────────────────────
  nonNullable(t: ts.Type) { return this.checker.getNonNullableType(t); }
  undefinedOr(t: ts.Type): ts.Type {
    const u = (this.checker as any).getUndefinedType?.() as ts.Type | undefined;
    if (!u) return t;
    return (this.checker as any).getUnionType ? (this.checker as any).getUnionType([t, u]) : t;
  }
  ct(t: ts.Type): CT { return this.types.ct(t); }
  typeAt(n: ts.Node): ts.Type { return this.checker.getTypeAtLocation(n); }

  // ── build ────────────────────────────────────────────────────────────────────────────────────
  /** Files the build produced (name → C# text); script builds write only the ones that changed. */
  outputs = new Map<string, string>();
  /** Script builds: the files written / left unchanged (absolute paths). */
  written: string[] = [];
  outFiles: string[] = [];
  private emitFile(name: string, text: string) { this.outputs.set(name, text); }
  private flushOutputs() {
    const out = this.opts.out;
    fs.mkdirSync(out, { recursive: true });
    if (!this.opts.scripts && !this.opts.keepUnchanged) {
      for (const old of fs.readdirSync(out)) if (old.endsWith('.cs')) fs.rmSync(path.join(out, old));
      for (const [n, t] of this.outputs) fs.writeFileSync(path.join(out, n), t);
      return;
    }
    // script builds (and web project builds): unchanged files keep their time stamps (the live host's Roslyn build re-parses
    // only what changed; MSBuild's CoreCompile stays up to date)
    for (const old of fs.readdirSync(out)) if (old.endsWith('.cs') && !this.outputs.has(old)) fs.rmSync(path.join(out, old));
    for (const [n, t] of this.outputs) {
      const f = path.join(out, n);
      this.outFiles.push(f);
      if (fs.existsSync(f) && fs.readFileSync(f, 'utf8') === t) continue;
      fs.writeFileSync(f, t);
      this.written.push(f);
    }
  }

  /** `TSNET_PHASES=1`: the time of each build phase on stderr (load, typecheck, emit, finalize, write). */
  phaseMs: Record<string, number> = {};
  private _phaseT = 0;
  private phase(name: string) { const t = performance.now(); if (this._phaseT) this.phaseMs[name] = (this.phaseMs[name] ?? 0) + t - this._phaseT; this._phaseT = t; }

  build(): boolean {
    this._phaseT = performance.now();
    this.load();
    this.phase('load');
    // (the full check also fixes the checker's resolution order: skipping it changes what the emit sees — measured on Dive or Die)
    const okTs = this.typecheck();
    this.phase('typecheck');
    if (!okTs) {
      if (this.opts.scripts) return false;
      if (!this.opts.allowTsErrors) { console.error('tsnet: TypeScript errors (fix them first, or --allow-ts-errors; tsnet run compiles through them unless --strict)'); return false; }
      console.error('tsnet: TypeScript errors above — compiling anyway (--allow-ts-errors: the result may deviate where the types are wrong)');
      this.tsErrorsAllowed = true;
    }
    const srcs = this.program.getSourceFiles().filter(sf => !sf.isDeclarationFile && !sf.fileName.includes('/node_modules/'));
    let entries: ts.SourceFile[];
    if (this.opts.entry) {
      const e = this.program.getSourceFile(path.resolve(this.opts.entry)) ?? this.program.getSourceFile(path.resolve(this.projectDir, this.opts.entry));
      if (!e) throw new Error('entry not found: ' + this.opts.entry);
      entries = [e];
    } else entries = this.program.getRootFileNames().map(f => this.program.getSourceFile(f)!).filter(sf => !!sf && !sf.isDeclarationFile);
    this.computeOrder(entries);
    this.collectDefinable();
    this.phase('order');
    if (!this.opts.noInt) { this.ints = new IntInfer(this); this.ints.run(this.modules); }
    this.phase('intinfer');
    // emit modules
    const emitted: { sf: ts.SourceFile; text: string }[] = [];
    // with several independent entries (the test suite: one program per test), synthesized shapes are not shared
    // between entries' module groups, so each program's generated code stands alone
    const groupOf = this.groupOf;
    // (a script project is one program: every script is an entry, and they all share one set of synthesized shapes)
    if (entries.length > 1 && !this.opts.scripts) {
      for (const e of entries) {
        const visit = (m: ts.SourceFile) => { if (groupOf.has(m)) return; groupOf.set(m, e.fileName); for (const d of this.esmDeps.get(m) ?? []) visit(d); };
        visit(e);
      }
    }
    for (const sf of this.modules) {
      const g = groupOf.get(sf) ?? null;
      if (g !== this.currentGroup) this.types.resetCache();
      this.currentGroup = g;
      const me = new ModuleEmitter(this, sf);
      emitted.push({ sf, text: me.emit() });
    }
    // export tables of modules used as namespace objects (`ns[name]`, re-exports included)
    const exportFiles: { sf: ts.SourceFile; text: string }[] = [];
    for (const sf of this.nsValueModules) {
      if (!this.modules.includes(sf)) continue;
      const g = groupOf.get(sf) ?? null;
      if (g !== this.currentGroup) this.types.resetCache();
      this.currentGroup = g;
      exportFiles.push({ sf, text: this.exportTable(sf) });
    }
    this.phase('emit');
    this.viewAssertedTpArgs();
    // whole-program type decisions + generated types
    const typeFiles = finalizeTypes(this);
    this.phase('finalize');
    const resolve = (s: string) => this.resolveTokens(s);
    const nsFile = new Map<string, string>();
    for (const { sf, text } of emitted) {
      const rel = path.relative(this.rootDir, sf.fileName).replace(/\.tsx?$/, '').replace(/[\\/]/g, '.');
      nsFile.set(this.nsOfFile(sf), rel);
      this.emitFile(rel + '.cs', resolve(text));
    }
    for (const { sf, text } of exportFiles) {
      const rel = path.relative(this.rootDir, sf.fileName).replace(/\.tsx?$/, '').replace(/[\\/]/g, '.');
      this.emitFile(rel + '.__exports.cs', resolve(text));
    }
    // generated types live next to their module (types of synthesized shapes: in the module that first used them)
    for (const [ns, text] of typeFiles) {
      const rel = nsFile.get(ns);
      // (`.__types` / `.__exports`: a module `a.ts` next to a module `a/types.ts` must not share a file name)
      this.emitFile((rel ? rel + '.__types' : '__types' + (ns === this.rootNs ? '' : '.' + ns)) + '.cs', resolve(text));
    }
    if (this.gapSites.length && !this.opts.strictGaps) this.emitFile('__gaps.cs', this.gapsFile());
    this.emitFile('__program.cs', resolve(this.programFile(entries)));
    if (this.opts.scripts && this.diags.some(d => d.kind === 'error')) { this.writeReport(); return false; }
    this.phase('resolve');
    this.flushOutputs();
    this.writeReport();
    this.phase('write');
    if (process.env.TSNET_PHASES) console.error('[tsnet phases] ' + Object.entries(this.phaseMs).map(([k, v]) => `${k} ${v.toFixed(0)} ms`).join(', '));
    if (process.env.TSNET_FLOWSTAT) console.error(`[flow] guarded analyses: ${guardedStat.n} (${guardedStat.ms.toFixed(0)} ms), cache hits ${guardedStat.hits}`);
    const errs = this.diags.filter(d => d.kind === 'error');
    return errs.length === 0;
  }

  /** `__export(name)` / `__exportNames` for a module used as a namespace object: every exported value by name,
   * re-exports (`export { f } from './x'`) included — what JS sees on the module namespace object. */
  exportTable(sf: ts.SourceFile): string {
    const fe = new FnEmitter(this, sf, null, null, VOID, sf);
    const msym = this.checker.getSymbolAtLocation(sf) ?? (sf as any).symbol as ts.Symbol | undefined;
    const names: string[] = [];
    const cases: string[] = [];
    for (const ex of msym ? this.checker.getExportsOfModule(msym) : []) {
      let s = ex;
      if (s.flags & ts.SymbolFlags.Alias) { try { s = this.checker.getAliasedSymbol(s); } catch { continue; } }
      if (!(s.flags & ts.SymbolFlags.Value) || s.flags & ts.SymbolFlags.Class) continue;
      if (s.flags & ts.SymbolFlags.Interface || s.flags & ts.SymbolFlags.TypeAlias) continue;
      try {
        const e = fe.symRef(s, sf);
        if (e.genericFn) continue;   // a generic function has no single delegate type
        const code = e.t.k === 'fn' ? `(object)(${ctText(e.t)})(${e.c})` : fe.conv(e, OBJ);
        names.push(ex.name);
        cases.push(`case ${csStr(ex.name)}: return ${code};`);
      } catch { /* not representable: absent from the table */ }
    }
    const ns = this.nsOfFile(sf);
    return `// <auto-generated> tsnet: export table of ${path.basename(sf.fileName)} </auto-generated>\n#nullable disable\nusing System;\nusing BdvEngine.Js;\nnamespace ${ns}\n{\n    public static partial class __Module\n    {\n        public static readonly string[] __exportNames = { ${names.map(csStr).join(', ')} };\n        public static object __export(string name)\n        {\n            switch (name)\n            {\n${cases.map(c => '                ' + c).join('\n')}\n            }\n            return null;\n        }\n    }\n}\n`;
  }

  /** Replace type tokens with final C# names. */
  resolveTokens(s: string): string {
    return s.replace(/\u0001([TLCHXKS])(\d+)\u0002/g, (_, kind: string, id: string) => {
      if (kind === 'K') return this.resolveTokens(this.constraintText(Math.floor(+id / 64), +id % 64));
      if (kind === 'S') return this.monoConstraintClasses().has(+id) || this.constraintClassIds.has(+id) ? '' : 'sealed ';   // a constraint class cannot be sealed
      const ut = this.types.byId.get(+id);
      if (!ut) return 'object /*?' + id + '*/';
      const q = 'global::' + ut.ns + '.';
      switch (kind) {
        case 'H': return this.resolveTokens(this.headers.get(ut.id) ?? '');
        case 'X': return this.resolveTokens((this.extras.get(ut.id) ?? '') + (this.classExtra.get(ut.id) ?? []).map(l => '\n        ' + l).join(''));
        case 'T': return q + (ut.kind === 'class' || ut.closed ? ut.name : 'I' + ut.name);
        case 'L': return q + (ut.closed ? ut.name : ut.name + '_Lit');
        case 'C': return q + ut.name;
        default: return '';
      }
    });
  }

  private monoClasses: Set<number> | null = null;
  /** Classes that are the single instantiation of a shape-constrained type parameter (they become C# constraints). */
  monoConstraintClasses(): Set<number> {
    if (this.monoClasses) return this.monoClasses;
    const r = new Set<number>();
    for (const ut of this.types.all) (ut.tpConstraints ?? []).forEach((cc, i) => {
      if (!cc || cc.k !== 'user' || cc.args.length) return;
      const only = this.monoArg(ut, i);
      if (only) r.add(only.ut.id);
    });
    return this.monoClasses = r;
  }
  private monoArg(ut: UT, i: number): { k: 'user'; ut: UT; args: CT[] } | null {
    const seen = ut.argsSeen?.[i];
    if (!seen || seen.size !== 1 || this.opts.noMono) return null;
    const only = [...seen.values()][0];
    return only.k === 'user' && only.ut.kind === 'class' && !only.args.length && !only.ut.typeParams.length ? only : null;
  }
  /** C# constraint of type parameter i of a generic class: its only instantiation class when every use binds the
   *  parameter to that same (non-generic) class, else the shape interface. */
  constraintText(utId: number, i: number): string {
    const ut = this.types.byId.get(utId)!;
    const cc = ut.tpConstraints![i]!;
    const only = this.monoArg(ut, i);
    return only ? ctText(only) : ctText(cc);
  }

  /** lib.dom's global constructors (`declare var AudioContext: { prototype: AudioContext; new(…): AudioContext }`, `declare var
   *  Audio: { new(src?): HTMLAudioElement }`) that map to an engine class (DOM / WebAudio, or a RENAMES target): [name, type]. */
  globalCtors(): [string, string][] {
    const api = this._clrApi;
    if (!api) return [];
    const out = new Map<string, string>();
    const usable = (full: string | null | undefined): full is string => {
      if (!full || /`\d+$/.test(full)) return false;
      const ti = api.types.get(full);
      if (!ti || ti.kind !== 'class' || ti.static) return false;
      return /^BdvEngine\.(Dom|WebAudio)(\.|$)/.test(full.slice(0, full.lastIndexOf('.'))) || Object.entries(RENAMES).some(([k, v]) => v === full && !k.startsWith('three:'));
    };
    for (const sf of this.program.getSourceFiles()) {
      if (!this.program.isSourceFileDefaultLibrary(sf) || !/^lib\.(dom|webworker)/.test(path.basename(sf.fileName))) continue;
      for (const st of sf.statements) {
        if (!ts.isVariableStatement(st)) continue;
        for (const d of st.declarationList.declarations) {
          if (!ts.isIdentifier(d.name) || !d.type || !ts.isTypeLiteralNode(d.type)) continue;
          const sig = d.type.members.find(ts.isConstructSignatureDeclaration);
          if (!sig) continue;
          const name = d.name.text;
          if (out.has(name)) continue;
          const lookup = (n: string) => RENAMES['dom:' + n] ?? RENAMES[n] ?? api.find(n, 'dom');
          let full: string | null | undefined = lookup(name);
          if (!usable(full) && sig.type && ts.isTypeReferenceNode(sig.type) && ts.isIdentifier(sig.type.typeName)) full = lookup(sig.type.typeName.text);
          if (usable(full)) out.set(name, full);
        }
      }
    }
    return [...out].sort((a, b) => a[0] < b[0] ? -1 : a[0] > b[0] ? 1 : 0);
  }

  /** Script projects: `__Program.Init()` — every module once, in ES-module order, the JS event loop hooked to the engine's
   *  frames first. Called by every script class's static constructor (so module code runs when the scripts are first used,
   *  after the project loaded); a module whose top level throws is reported and the others still load. */
  scriptsProgramFile(entries: ts.SourceFile[]): string {
    const lines: string[] = [];
    lines.push('// <auto-generated> tsnet: TypeScript scripts — module initialisation in ES-module evaluation order </auto-generated>');
    lines.push('#nullable disable');
    lines.push('using BdvEngine.Js;');
    lines.push(`namespace ${this.nsOfScriptsProgram()};`);
    lines.push('public static class __Program');
    lines.push('{');
    lines.push('    private static bool __inited;');
    lines.push('    /// <summary>Evaluate every script module once, in ESM order (re-entrant calls return at once).</summary>');
    lines.push('    public static void Init()');
    lines.push('    {');
    lines.push('        if (__inited) return;');
    lines.push('        __inited = true;');
    lines.push('        global::BdvEngine.Js.JsScripts.Attach();');
    if (this.gapSites.length && !this.opts.strictGaps) lines.push('        global::BdvEngine.Js.JsDiag.Register(__Gaps.All);   // graceful engine gaps (docs/TSNET.md §12)');
    if (this.usesBackquote()) lines.push('        global::BdvEngine.Dev.DevConsole.PageUsesBackquote = true;   // the code handles the backquote key: F12 alone toggles the overlay console');
    if (this.usesF12()) lines.push('        global::BdvEngine.Dev.DevConsole.PageUsesF12 = true;   // the code handles F12: Shift+F12 toggles the overlay console');
    const seen = new Set<ts.SourceFile>();
    const visit = (m: ts.SourceFile) => {
      if (seen.has(m)) return;
      seen.add(m);
      for (const d of this.esmDeps.get(m) ?? []) visit(d);
      const rel = path.relative(this.rootDir, m.fileName).split(path.sep).join('/');
      lines.push(`        try { ${this.initCall(m)}; } catch (System.Exception e) { global::BdvEngine.Js.JsScripts.ModuleInitFailed(${JSON.stringify(rel)}, e); }`);
    };
    for (const e of entries) visit(e);
    lines.push('    }');
    // dynamic import() / import.meta.glob: every script module is evaluated by Init(); the promise resolves (in a later
    // task, like a browser fetching the module) to its namespace object
    lines.push('    /// <summary>`import(file)` now: the module (and its dependencies) evaluated if needed → its namespace object.</summary>');
    lines.push('    public static object ImportNow(string file)');
    lines.push('    {');
    lines.push('        Init();');
    lines.push('        switch (file)');
    lines.push('        {');
    for (const m of this.modules) {
      if (!this.nsValueModules.has(m) && !this.lazyRoots.has(m)) continue;
      lines.push(`            case ${JSON.stringify(path.relative(this.rootDir, m.fileName))}: ${this.initStatements([m], false).join(' ')} return JsModuleRef.Of(typeof(${this.modClass(m)}));`);
    }
    lines.push('        }');
    lines.push('        throw new JsError("Failed to fetch dynamically imported module: " + file);');
    lines.push('    }');
    lines.push('    /// <summary>`import(file)`: a promise of the module namespace object, settled in a later task.</summary>');
    lines.push('    public static JsPromise<object> Import(string file)');
    lines.push('    {');
    lines.push('        var p = new JsPromise<object>();');
    lines.push('        JsEventLoop.QueueTask(() => { object m; global::BdvEngine.Js.JsTla.Last = null; try { m = ImportNow(file); } catch (System.Exception e) { p.Reject(JsError.ToJsValue(e)); return; } var ev = global::BdvEngine.Js.JsTla.TakeLast(); if (ev == null) p.Resolve(m); else ((IJsPromise)ev).ThenUntyped(_ => p.Resolve(m), r => p.Reject(r)); });');
    lines.push('        return p;');
    lines.push('    }');
    lines.push(`    /// <summary>import.meta.env (a production build: Vite's MODE / DEV / PROD / BASE_URL / SSR).</summary>`);
    lines.push(`    public static readonly object Env = JsObject.Of("BASE_URL", "/", "MODE", "production", "DEV", false, "PROD", true, "SSR", false);`);
    lines.push('    /// <summary>Module file names in evaluation order.</summary>');
    lines.push('    public static readonly string[] Modules = { ' + [...seen].map(m => JSON.stringify(path.relative(this.rootDir, m.fileName).split(path.sep).join('/'))).join(', ') + ' };');
    lines.push('}');
    return lines.join('\n') + '\n';
  }

  programFile(entries: ts.SourceFile[]): string {
    if (this.opts.scripts) return this.scriptsProgramFile(entries);
    const lines: string[] = [];
    lines.push('// <auto-generated> tsnet: module initialisation in ES-module evaluation order </auto-generated>');
    lines.push('#nullable disable');
    lines.push('using BdvEngine.Js;');
    lines.push(`namespace ${this.rootNs};`);
    lines.push('public static class __Program');
    lines.push('{');
    lines.push('    /// <summary>Evaluate every module (dependency-first, like ESM), then run the event loop until idle.</summary>');
    lines.push('    public static void Main()');
    lines.push('    {');
    lines.push('        Init();');
    lines.push('        JsEventLoop.Run();');
    lines.push('    }');
    // the web API constructors the engine implements, as properties of the global object (window.AudioContext)
    const ctors = this.globalCtors();
    if (ctors.length) {
      lines.push('    /// <summary>lib.dom constructors the engine implements, by global name (`window.AudioContext`, `\'ResizeObserver\' in window`).</summary>');
      lines.push('    public static System.Type __GlobalCtor(string name) => name switch');
      lines.push('    {');
      for (const [n, full] of ctors) lines.push(`        ${JSON.stringify(n)} => typeof(global::${full}),`);
      lines.push('        _ => null,');
      lines.push('    };');
    }
    lines.push('    /// <summary>Evaluate every module once, in ESM order.</summary>');
    lines.push('    public static void Init()');
    lines.push('    {');
    if (this.gapSites.length && !this.opts.strictGaps) lines.push('        global::BdvEngine.Js.JsDiag.Register(__Gaps.All);   // graceful engine gaps (docs/TSNET.md §12)');
    if (this.opts.webRoot && this.usesBackquote()) lines.push('        global::BdvEngine.Dev.DevConsole.PageUsesBackquote = true;   // the page handles the backquote key: F12 alone toggles the overlay console');
    if (this.opts.webRoot && this.usesF12()) lines.push('        global::BdvEngine.Dev.DevConsole.PageUsesF12 = true;   // the page handles F12: Shift+F12 toggles the overlay console');
    if (ctors.length) lines.push('        JsGlobal.CtorResolver ??= __GlobalCtor;');
    // the entries' static closure, depth-first in import order (= computeOrder0), stylesheets where Vite injects them
    for (const st of this.initStatements(entries)) lines.push(`        ${st}`);
    lines.push('    }');
    // lazily evaluated modules: dynamic import() / import.meta.glob (a module namespace object after its closure ran)
    lines.push('    /// <summary>`import(file)` evaluated now: the module (and its dependencies) if needed → its namespace object.</summary>');
    lines.push('    public static object ImportNow(string file)');
    lines.push('    {');
    lines.push('        switch (file)');
    lines.push('        {');
    for (const m of this.modules) {
      const rel = path.relative(this.rootDir, m.fileName);
      if (!this.nsValueModules.has(m) && !this.lazyRoots.has(m)) continue;
      lines.push(`            case ${JSON.stringify(rel)}: ${this.initStatements([m]).join(' ')} return JsModuleRef.Of(typeof(${this.modClass(m)}));`);
    }
    lines.push('        }');
    lines.push('        throw new JsError("Failed to fetch dynamically imported module: " + file);');
    lines.push('    }');
    lines.push('    /// <summary>`import(file)`: a promise of the module namespace object. The module is evaluated in a later task (like a');
    lines.push('    /// browser fetching it / Node loading it): the code after import() runs first.</summary>');
    lines.push('    public static JsPromise<object> Import(string file)');
    lines.push('    {');
    lines.push('        var p = new JsPromise<object>();');
    lines.push('        JsEventLoop.QueueTask(() => { object m; global::BdvEngine.Js.JsTla.Last = null; try { m = ImportNow(file); } catch (System.Exception e) { p.Reject(JsError.ToJsValue(e)); return; } var ev = global::BdvEngine.Js.JsTla.TakeLast(); if (ev == null) p.Resolve(m); else ((IJsPromise)ev).ThenUntyped(_ => p.Resolve(m), r => p.Reject(r)); });');
    lines.push('        return p;');
    lines.push('    }');
    // Web Worker scripts: the worker thread evaluates the module's closure (modules the page already evaluated are shared)
    let wi = 0;
    for (const w of this.workerModules) {
      lines.push(`    /// <summary>Worker script ${path.relative(this.rootDir, w.fileName)}.</summary>`);
      lines.push(`    public static void Worker${wi++}(global::BdvEngine.WebAudio.JsWorkerScope scope) { ${this.initStatements([w], false).join(' ')} }`);
    }
    lines.push(`    /// <summary>import.meta.env (a production build: Vite's MODE / DEV / PROD / BASE_URL / SSR).</summary>`);
    lines.push(`    public static readonly object Env = JsObject.Of("BASE_URL", "/", "MODE", "production", "DEV", false, "PROD", true, "SSR", false);`);
    lines.push('    /// <summary>Per entry module: evaluate its dependency closure in ESM order (test runners use one entry per program).</summary>');
    lines.push('    public static readonly System.Collections.Generic.Dictionary<string, System.Action> Entries = new()');
    lines.push('    {');
    for (const e of entries) {
      const closure = new Set<ts.SourceFile>();
      const visit = (m: ts.SourceFile) => { if (closure.has(m)) return; closure.add(m); for (const d of this.esmDeps.get(m) ?? []) visit(d); };
      visit(e);
      lines.push(`        [${JSON.stringify(path.relative(this.rootDir, e.fileName))}] = () => { ${this.initStatements([e]).join(' ')} },`);
    }
    lines.push('    };');
    lines.push('    /// <summary>Module file names in evaluation order.</summary>');
    if (this.profIds.length) {
      lines.push('}');
      lines.push('public static class __Prof');
      lines.push('{');
      this.profIds.forEach((n, i) => lines.push(`    public static readonly int __prof${i} = JsProf.Id(${JSON.stringify(n)});`));
    }
    lines.push('    public static readonly string[] Modules = { ' + this.modules.map(m => JSON.stringify(path.relative(this.rootDir, m.fileName))).join(', ') + ' };');
    lines.push('}');
    if (this.assets.length) {
      // asset imports: file contents embedded at compile time (what Vite inlines / serves)
      lines.push('/// <summary>Asset imports (Vite rules): stylesheets, `?raw` texts, parsed JSON modules.</summary>');
      lines.push('public static class __Assets');
      lines.push('{');
      for (const a of this.assets) {
        lines.push(`    // ${a.kind}: ${path.relative(this.rootDir, a.file).split(path.sep).join('/')} (${a.url})`);
        if (a.kind === 'url') continue;
        lines.push(`    public static readonly string Text${a.id} = ${csStr(fs.readFileSync(a.file, 'utf8').replace(/^\uFEFF/, ''))};`);
        if (a.kind === 'css') {
          lines.push(`    private static bool __css${a.id};`);
          lines.push(`    public static void Css${a.id}() { if (__css${a.id}) return; __css${a.id} = true; global::BdvEngine.Web.WebApp.AddStyleSheet(Text${a.id}, ${csStr(a.url)}); }`);
        }
        if (a.kind === 'json') lines.push(`    public static readonly object Json${a.id} = JsJson.parse(Text${a.id});`);
      }
      lines.push('}');
    }
    return lines.join('\n') + '\n';
  }

  writeReport() {
    const by = (k: Diag['kind']) => this.diags.filter(d => d.kind === k);
    const count = (ds: Diag[]) => {
      const m = new Map<string, number>();
      for (const d of ds) m.set(d.msg, (m.get(d.msg) ?? 0) + 1);
      return [...m.entries()].sort((a, b) => b[1] - a[1]);
    };
    const report = {
      modules: this.modules.length,
      types: this.types.all.length,
      errors: by('error'),
      // engine gaps: errors with --strict, otherwise graceful (compiled to a dynamic path; each site in gapSites)
      gaps: count([...by('error').filter(d => d.msg.startsWith('engine gap: ')), ...by('gap')]),
      gapSites: this.gapSites.map(g => ({ where: g.where, file: g.file, line: g.line, col: g.col, kind: g.kind, member: g.member, msg: g.msg })),
      fallbacks: { count: by('fallback').length, byKind: count(by('fallback')), sites: by('fallback') },
      deviations: { count: by('deviation').length, byKind: count(by('deviation')), sites: by('deviation') },
      warnings: by('warning'),
    };
    fs.mkdirSync(this.opts.out, { recursive: true });
    fs.writeFileSync(path.join(this.opts.out, 'tsnet-report.json'), JSON.stringify(report, null, 1));
    if (this.opts.gapsReport) {
      fs.mkdirSync(path.dirname(path.resolve(this.opts.gapsReport)), { recursive: true });
      fs.writeFileSync(this.opts.gapsReport, JSON.stringify({ gaps: report.gapSites.length, strict: !!this.opts.strictGaps, sites: report.gapSites }, null, 1));
    }
    if (!this.opts.quiet) {
      for (const e of report.errors) console.error(`${e.where}: error: ${e.msg}`);
      // graceful gaps: warnings (the build goes on; each site is a dynamic path logged when it runs — --strict refuses them)
      if (!this.opts.scripts && !this.opts.strictGaps) for (const g of this.gapSites) console.error(`tsnet: gap: ${g.where}: ${g.msg}`);
      const ng = this.opts.strictGaps ? 0 : this.gapSites.length;
      console.log(`tsnet: ${this.modules.length} modules, ${report.errors.length} errors, ${ng} gap${ng === 1 ? '' : 's'}${ng ? ' (graceful: dynamic at run time, --strict refuses)' : ''}, ${report.fallbacks.count} dynamic fallbacks, ${report.deviations.count} deviations`);
    }
  }
}

// declaration-level services (implemented in decls.ts)
export interface Compiler {
  isModuleLevel: typeof D.isModuleLevel; moduleMemberName: typeof D.moduleMemberName; moduleMemberCt: typeof D.moduleMemberCt;
  isStaticArrow: typeof D.isStaticArrow; staticName: typeof D.staticName; memberOf: typeof D.memberOf; unionMembersHaving: typeof D.unionMembersHaving;
  paramCsCt: typeof D.paramCsCt; csTypeParamIndices: typeof D.csTypeParamIndices; declReturnCt: typeof D.declReturnCt;
  enumRef: typeof D.enumRef; enumName: typeof D.enumName; enumMember: typeof D.enumMember; signatureParts: typeof D.signatureParts;
  emitFunctionBody: typeof D.emitFunctionBody; emitObjectLiteral: typeof D.emitObjectLiteral; spreadToObjects: typeof D.spreadToObjects;
  hasSubclasses: typeof D.hasSubclasses; ensureHierarchy: typeof D.ensureHierarchy; isOverridden: typeof D.isOverridden; baseMethod: typeof D.baseMethod;
  baseAccessor: typeof D.baseAccessor; overridesBaseField: typeof D.overridesBaseField; effectiveCtor: typeof D.effectiveCtor; memberKeyName: typeof D.memberKeyName;
  nsObject: typeof D.nsObject; fieldStorageCt: typeof D.fieldStorageCt; rootEnum: typeof D.rootEnum; csOverrideParams: typeof D.csOverrideParams;
}
for (const k of ['isModuleLevel', 'moduleMemberName', 'moduleMemberCt', 'isStaticArrow', 'staticName', 'memberOf', 'unionMembersHaving', 'paramCsCt',
  'csTypeParamIndices', 'declReturnCt', 'enumRef', 'enumName', 'enumMember', 'signatureParts', 'emitFunctionBody', 'emitObjectLiteral', 'spreadToObjects',
  'hasSubclasses', 'ensureHierarchy', 'isOverridden', 'baseMethod', 'baseAccessor', 'overridesBaseField', 'effectiveCtor', 'memberKeyName', 'nsObject', 'fieldStorageCt', 'rootEnum', 'csOverrideParams'])
  (Compiler.prototype as any)[k] = (D as any)[k];

const TSNET_DIR = path.dirname(path.dirname(new URL(import.meta.url).pathname));
const ENV_DTS = path.join(TSNET_DIR, 'lib', 'env.d.ts');

/** A script project's TypeScript scripts: `scripts/**\/*.ts` (declaration files excluded), sorted. */
export function scriptFiles(dir: string): string[] {
  const out: string[] = [];
  const walk = (d: string) => {
    let ents: fs.Dirent[];
    try { ents = fs.readdirSync(d, { withFileTypes: true }); } catch { return; }
    for (const e of ents) {
      const p = path.join(d, e.name);
      if (e.isDirectory()) { if (!e.name.startsWith('.') && e.name !== 'node_modules' && e.name !== 'bin' && e.name !== 'obj') walk(p); }
      else if (e.name.endsWith('.ts') && !e.name.endsWith('.d.ts')) out.push(p);
    }
  };
  walk(path.join(dir, 'scripts'));
  return out.sort();
}

/** A module path as written in an import (`./x`, `./x.js`, `./x.ts`) → the .ts file. */
function resolveTs(p: string): string | null {
  for (const c of [p, p + '.ts', p.replace(/\.js$/, '.ts'), path.join(p, 'index.ts')]) if (c.endsWith('.ts') && fs.existsSync(c) && fs.statSync(c).isFile()) return c;
  return null;
}
/** Files matching a Vite glob (`./views/*.ts`, `../a/**\/*.json`) relative to `dir`, sorted like Vite (path order). */
export function globFiles(dir: string, pattern: string): string[] {
  const abs = path.resolve(dir, pattern);
  const parts = abs.split('/');
  const fixed: string[] = [];
  while (parts.length && !/[*?{[]/.test(parts[0])) fixed.push(parts.shift()!);
  const base = fixed.join('/') || '/';
  if (!parts.length) return fs.existsSync(base) && fs.statSync(base).isFile() ? [base] : [];   // a plain file path
  const re = globRegExp(parts.join('/'));
  const out: string[] = [];
  const walk = (d: string, rel: string) => {
    if (!fs.existsSync(d)) return;
    for (const e of fs.readdirSync(d, { withFileTypes: true })) {
      const r = rel ? rel + '/' + e.name : e.name;
      if (e.isDirectory()) { if (e.name !== 'node_modules') walk(path.join(d, e.name), r); }
      else if (re.test(r)) out.push(path.join(d, e.name));
    }
  };
  walk(base, '');
  return out.sort();
}

/** A glob (the picomatch subset Vite's import.meta.glob accepts) → a RegExp over '/'-separated relative paths:
 * `**` (any number of directories; `**\/` may match none), `*`, `?`, `[abc]` / `[!a-z]`, `{a,b}` (nested). */
export function globRegExp(glob: string): RegExp {
  let i = 0;
  const parse = (inBrace: boolean): string => {
    let out = '';
    while (i < glob.length) {
      const ch = glob[i];
      if (inBrace && (ch === ',' || ch === '}')) break;
      if (ch === '*') {
        if (glob[i + 1] === '*') {
          i += 2;
          if (glob[i] === '/') { i++; out += '(?:[^/]+/)*'; }
          else out += '.*';
        } else { i++; out += '[^/]*'; }
      } else if (ch === '?') { i++; out += '[^/]'; }
      else if (ch === '[') {
        const end = glob.indexOf(']', i + 1);
        if (end < 0) { i++; out += '\\['; continue; }
        let body = glob.slice(i + 1, end);
        if (body.startsWith('!')) body = '^' + body.slice(1);
        out += '[' + body.replace(/\\/g, '\\\\') + ']';
        i = end + 1;
      } else if (ch === '{') {
        i++;
        const alts: string[] = [];
        for (;;) {
          alts.push(parse(true));
          if (glob[i] === ',') { i++; continue; }
          if (glob[i] === '}') i++;
          break;
        }
        out += '(?:' + alts.join('|') + ')';
      } else { i++; out += ch.replace(/[.+^$()|\\\]]/g, '\\$&'); }
    }
    return out;
  };
  return new RegExp('^' + parse(false) + '$');
}

function commonDir(dirs: string[]): string {
  if (dirs.length === 0) return process.cwd();
  let parts = dirs[0].split(path.sep);
  for (const d of dirs.slice(1)) {
    const p = d.split(path.sep);
    let i = 0;
    while (i < parts.length && i < p.length && parts[i] === p[i]) i++;
    parts = parts.slice(0, i);
  }
  return parts.join(path.sep) || path.sep;
}

function skipParensTs(n: ts.Expression): ts.Expression {
  while (ts.isParenthesizedExpression(n) || ts.isAsExpression(n) || ts.isTypeAssertionExpression(n) || ts.isNonNullExpression(n) || ts.isSatisfiesExpression(n)) n = n.expression;
  return n;
}

/** A symbol set that also matches the other symbol objects TypeScript makes for the same declarations (members read
 * through an instantiated class type — the `this` type — are transient copies of the declared symbol). */
class DeclSymSet extends Set<ts.Symbol> {
  private decls = new Set<ts.Declaration>();
  override add(s: ts.Symbol): this { super.add(s); for (const d of s.declarations ?? []) this.decls.add(d); return this; }
  override has(s: ts.Symbol): boolean { return super.has(s) || !!s?.declarations?.some(d => this.decls.has(d)); }
}
