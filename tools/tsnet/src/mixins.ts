// Mixins (docs/TSNET.md §3 "Mixins"): a function returning `class extends Base { … }` where Base is its parameter.
//
// JS builds a new class each time the function runs, deriving from whatever class it is given. tsnet compiles the
// mixin's body once per base class it is applied to in the program (`Named(Entity)`, `Ticking(Named(Entity))`,
// `class Player extends Ticking(Named(Entity))`): a "spec" — a module-level C# class `Named_Entity : Entity` with the
// mixin's members — so instances are real subclasses (virtual dispatch, base calls, instanceof Entity). Running the
// function returns the spec of the class it was given (JsMixins.Pick); `class X extends F(Base)` derives from the spec.
// Inside the mixin body the mixin's own type is the spec being emitted; a value typed `F<…> & Base` (what TS gives
// `new (F(Base))()`) is that spec.
import ts from 'typescript';
import type { Compiler } from './compiler.ts';
import { type UT, newUtId } from './model.ts';
import { csId } from './util.ts';

export interface MixinSpec {
  mixin: ts.ClassLikeDeclaration;
  /** the function whose parameter the mixin extends */
  fn: ts.FunctionLikeDeclaration;
  base: UT;
  ut: UT;
}

const stripExpr = (e: ts.Expression): ts.Expression => {
  while (ts.isParenthesizedExpression(e) || ts.isAsExpression(e) || ts.isNonNullExpression(e) || ts.isSatisfiesExpression(e)) e = e.expression;
  return e;
};

export class Mixins {
  private c: Compiler;
  private specs = new Map<string, MixinSpec>();
  private bySpecUt = new Map<UT, MixinSpec>();
  private mixinCache = new Map<ts.Node, { fn: ts.FunctionLikeDeclaration; index: number } | null>();
  private scanned = false;
  /** The spec whose body is being emitted (its mixin's own type is that spec meanwhile). */
  current: MixinSpec | null = null;
  constructor(c: Compiler) { this.c = c; }

  /** A class extending a parameter of the function it is declared in: the function and the parameter's index. */
  mixinOf(cls: ts.Node): { fn: ts.FunctionLikeDeclaration; index: number } | null {
    if (!ts.isClassLike(cls)) return null;
    const hit = this.mixinCache.get(cls);
    if (hit !== undefined) return hit;
    let r: { fn: ts.FunctionLikeDeclaration; index: number } | null = null;
    const ext = cls.heritageClauses?.find(h => h.token === ts.SyntaxKind.ExtendsKeyword)?.types[0]?.expression;
    if (ext && ts.isIdentifier(ext)) {
      const s = this.c.checker.getSymbolAtLocation(ext);
      const d = s?.valueDeclaration;
      if (d && ts.isParameter(d) && ts.isFunctionLike(d.parent) && d.parent.pos <= cls.pos && d.parent.end >= cls.end)
        r = { fn: d.parent as ts.FunctionLikeDeclaration, index: d.parent.parameters.indexOf(d) };
    }
    this.mixinCache.set(cls, r);
    return r;
  }
  isMixin(cls: ts.Node | undefined): boolean { return !!cls && !!this.mixinOf(cls); }
  /** The mixin class declared by a symbol (its class-like declaration is a mixin). */
  mixinOfSymbol(sym: ts.Symbol | undefined): ts.ClassLikeDeclaration | null {
    const d = sym?.declarations?.find(x => ts.isClassLike(x));
    return d && this.isMixin(d) ? d as ts.ClassLikeDeclaration : null;
  }

  /** The mixin class a function returns (the one class in it extending its parameter), else null. */
  private mixinInFn(fn: ts.Node): ts.ClassLikeDeclaration | null {
    let found: ts.ClassLikeDeclaration | null = null;
    const visit = (n: ts.Node) => {
      if (found) return;
      if (ts.isClassLike(n) && this.mixinOf(n)?.fn === fn) { found = n; return; }
      ts.forEachChild(n, visit);
    };
    ts.forEachChild(fn, visit);
    return found;
  }
  /** The function a callee names: a function declaration, or a const initialised with a function / arrow. */
  private fnOf(callee: ts.Expression): ts.FunctionLikeDeclaration | null {
    let s = this.c.checker.getSymbolAtLocation(stripExpr(callee));
    if (s && s.flags & ts.SymbolFlags.Alias) { try { s = this.c.checker.getAliasedSymbol(s); } catch { } }
    const d = s?.valueDeclaration;
    if (!d) return null;
    if (ts.isFunctionDeclaration(d)) return d;
    if (ts.isVariableDeclaration(d) && d.initializer) {
      const init = stripExpr(d.initializer);
      if (ts.isArrowFunction(init) || ts.isFunctionExpression(init)) return init;
    }
    return null;
  }

  /** The class an expression statically is: a module-level class, or a mixin application (its spec). */
  classOf(e: ts.Expression): UT | null {
    e = stripExpr(e);
    if (ts.isCallExpression(e)) return this.specOfCall(e)?.ut ?? null;
    let s = this.c.checker.getSymbolAtLocation(e);
    if (s && s.flags & ts.SymbolFlags.Alias) { try { s = this.c.checker.getAliasedSymbol(s); } catch { } }
    if (!s) return null;
    if (s.flags & ts.SymbolFlags.Class) {
      const cd = s.declarations?.find(x => ts.isClassLike(x));
      if (!cd || this.isMixin(cd) || this.c.nested.isNested(cd)) return null;
      return this.c.types.utForDeclared(s);
    }
    // `const NamedEntity = Named(Entity)`: the application it holds
    const d = s.valueDeclaration;
    if (d && ts.isVariableDeclaration(d) && d.initializer && ts.getCombinedNodeFlags(d) & ts.NodeFlags.Const) return this.classOf(d.initializer);
    return null;
  }

  /** `F(X)` with F a mixin function and X a class known here: its spec (made on first use). */
  specOfCall(call: ts.CallExpression): MixinSpec | null {
    const fn = this.fnOf(call.expression);
    if (!fn) return null;
    const mixin = this.mixinInFn(fn);
    if (!mixin) return null;
    const { index } = this.mixinOf(mixin)!;
    const arg = call.arguments[index];
    const base = arg ? this.classOf(arg) : null;
    if (!base) { this.c.error(`the class a mixin (${fn.name?.getText() ?? 'function'}) is applied to must be known at compile time: a class, or another mixin application`, arg ?? call); return null; }
    return this.spec(mixin, fn, base);
  }

  private spec(mixin: ts.ClassLikeDeclaration, fn: ts.FunctionLikeDeclaration, base: UT): MixinSpec {
    const key = `${mixin.getSourceFile().fileName}:${mixin.pos}|${base.id}`;
    const hit = this.specs.get(key);
    if (hit) return hit;
    const c = this.c;
    const sym = (mixin.name ? c.checker.getSymbolAtLocation(mixin.name) : (mixin as any).symbol) as ts.Symbol;
    const mname = mixin.name?.text ?? (fn.name && ts.isIdentifier(fn.name) ? fn.name.text
      : ts.isVariableDeclaration(fn.parent) && ts.isIdentifier(fn.parent.name) ? fn.parent.name.text : 'Mixin');
    const ns = c.nsOfFile(mixin.getSourceFile());
    const name = c.types.uniqueName(ns, csId(`${mname}_${base.name}`));
    const ut: UT = {
      id: newUtId(), kind: 'class', name, ns, typeParams: [], decl: mixin, tsType: c.checker.getDeclaredTypeOfSymbol(sym), sym,
      edgesOut: new Set(), edgesIn: new Set(), file: mixin.getSourceFile(),
    };
    ut.baseClass = { ut: base, args: [] };
    if (base.isErrorClass) ut.isErrorClass = true;
    c.types.register(ut);
    c.classesToEmit.add(ut);
    const sp: MixinSpec = { mixin, fn, base, ut };
    (ut as any).mixinSpec = sp;
    this.specs.set(key, sp);
    this.bySpecUt.set(ut, sp);
    return sp;
  }

  /** Every application in the program (made into specs): before the class hierarchy is analysed. */
  scanAll() {
    if (this.scanned) return;
    this.scanned = true;
    const c = this.c;
    for (const sf of c.program.getSourceFiles()) {
      if (sf.isDeclarationFile || sf.fileName.includes('/node_modules/')) continue;
      const visit = (n: ts.Node) => {
        if (ts.isCallExpression(n)) { const fn = this.fnOf(n.expression); if (fn && this.mixinInFn(fn)) this.specOfCall(n); }
        ts.forEachChild(n, visit);
      };
      visit(sf);
    }
  }
  all(): MixinSpec[] { this.scanAll(); return [...this.specs.values()]; }
  forFile(sf: ts.SourceFile): MixinSpec[] { return this.all().filter(s => s.mixin.getSourceFile() === sf); }
  specsOf(mixin: ts.Node): MixinSpec[] { return this.all().filter(s => s.mixin === mixin); }
  ofUt(ut: UT): MixinSpec | null { return this.bySpecUt.get(ut) ?? null; }

  /** The spec a type stands for: the mixin's own type while its body is emitted; an intersection of mixin types and a
   *  base class (`Named<…>.(class) & Entity`) — the application chain it describes. Else null (`undefined` when the type
   *  is not a mixin type at all). */
  specForType(t: ts.Type): UT | null | undefined {
    const parts = t.isIntersection() ? t.types : [t];
    const mixins: ts.ClassLikeDeclaration[] = [];
    let base: UT | null = null;
    for (const p of parts) {
      // (the class's static side — `typeof NamedEntity`, a constructor — is not its instance type)
      if (this.c.checker.getSignaturesOfType(p, ts.SignatureKind.Construct).length) return undefined;
      const m = this.mixinOfSymbol(p.symbol);
      if (m) { mixins.push(m); continue; }
      if (p.symbol && p.symbol.flags & ts.SymbolFlags.Class) {
        const cd = p.symbol.declarations?.find(x => ts.isClassLike(x));
        if (cd && !this.c.nested.isNested(cd)) base = this.c.types.utForDeclared(p.symbol);
      }
    }
    if (!mixins.length) return undefined;
    if (this.current && mixins.length === 1 && !t.isIntersection() && mixins[0] === this.current.mixin) return this.current.ut;
    // a chain: the spec whose mixins (outermost first, down the base chain) are these and whose root base is `base`
    for (const sp of this.all()) {
      const chain: ts.ClassLikeDeclaration[] = [];
      let u: UT | undefined = sp.ut;
      let root: UT | undefined;
      while (u) { const s2 = this.bySpecUt.get(u); if (!s2) { root = u; break; } chain.push(s2.mixin); u = s2.base; }
      if (chain.length !== mixins.length || !mixins.every(m => chain.includes(m))) continue;
      if (base && root !== base) {
        // (the base part may be a class deriving from the root: accept a root it extends)
        let b: UT | undefined = base; let ok = false;
        while (b) { if (b === root) { ok = true; break; } b = b.baseClass?.ut; }
        if (!ok) continue;
      }
      return sp.ut;
    }
    return this.current && mixins.includes(this.current.mixin) ? this.current.ut : null;
  }
}
