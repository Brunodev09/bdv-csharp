// Classes nested in functions (docs/TSNET.md §3 "Classes"): a class declared in a function body, or a class expression
// evaluated at run time (`return class extends … { … }` from a factory, `const C = class { … }` inside a function).
//
// JS creates a new class every time the declaration / expression is evaluated: its own identity (instanceof, ===), its
// own static members, and methods that see the enclosing function's locals of that call. tsnet compiles the class once,
// as a C# class at module level (`N`), plus a "class value" class (`N__Class : JsClassValue`) made at each evaluation:
//   * locals of the enclosing functions the class uses live in an environment object per function call (`__EnvK`: the
//     function's code reads / writes them as `__envK.x`); the class value keeps the environments it was created with;
//   * every instance points to its class value (`__cv_N`), so methods reach the captured locals (`__cv_N.__envK.x`) and
//     the statics of their own evaluation (`__cv_N.count`);
//   * static members are instance members of the class value; `new N(…)` passes the class value as a hidden first
//     constructor argument; `x instanceof N` also compares the class value.
import ts from 'typescript';
import type { Compiler } from './compiler.ts';
import { type CT, type UT, OBJ, containsTp } from './model.ts';
import { csId } from './util.ts';
import { isTopScope } from './ns.ts';

/** The captured locals of one function: an environment object made at the start of each call. */
export interface FnEnv { fn: ts.Node; id: number; cls: string; local: string; ns: string; vars: Map<ts.Symbol, { field: string; ct: CT }> }
export interface NestedClass {
  cls: ts.ClassLikeDeclaration;
  ut: UT;
  /** field (instances) / parameter (constructor) / property (class value) naming the class value: `__cv_N` */
  cv: string;
  /** the class value's C# class (`global::ns.N__Class`) */
  cvClass: string;
  cvName: string;
  /** environments of the enclosing functions, innermost first */
  envs: FnEnv[];
  captured: Set<ts.Symbol>;
  /** the class value of a nested base class (`class B extends A` with A nested too) */
  baseNested: NestedClass | null;
}

const isFnScope = (n: ts.Node) => ts.isFunctionLike(n) && !ts.isFunctionTypeNode(n) && !ts.isConstructorTypeNode(n) && !ts.isMethodSignature(n) && !ts.isCallSignatureDeclaration(n) && !ts.isConstructSignatureDeclaration(n) && !ts.isIndexSignatureDeclaration(n) && !ts.isPropertySignature(n as any);

export class Nested {
  private infos = new Map<ts.Node, NestedClass>();
  private envs = new Map<ts.Node, FnEnv>();
  private scanned = false;
  private nextId = 0;
  /** locals kept in an environment (no int inference: their storage is a field of the env's type) */
  envSyms = new Set<ts.Symbol>();
  private c: Compiler;
  constructor(c: Compiler) { this.c = c; }

  /** A class compiled as a nested class (not a module-level declaration / module-level `const X = class …`). */
  isNested(cls: ts.Node): boolean {
    // (a mixin — a class extending its function's parameter — is compiled per base class instead: mixins.ts)
    if (ts.isClassLike(cls) && this.c.mixins.isMixin(cls)) return false;
    if (ts.isClassDeclaration(cls)) return !isTopScope(cls.parent);
    if (ts.isClassExpression(cls)) {
      let p: ts.Node = cls.parent;
      while (ts.isParenthesizedExpression(p) || ts.isAsExpression(p) || ts.isSatisfiesExpression(p)) p = p.parent;
      return !(ts.isVariableDeclaration(p) && this.c.isAliasDeclaration(p));
    }
    return false;
  }

  /** The function (or source file, for block-scoped module code) a declaration's binding belongs to. */
  scopeOf(decl: ts.Node): ts.Node {
    if (ts.isParameter(decl)) return decl.parent;
    let p: ts.Node = decl.parent;
    while (p && !isFnScope(p) && !ts.isSourceFile(p)) p = p.parent;
    return p;
  }

  private scan() {
    if (this.scanned) return;
    this.scanned = true;
    const c = this.c;
    const srcs = c.program.getSourceFiles().filter(sf => !sf.isDeclarationFile && !sf.fileName.includes('/node_modules/'));
    const classes: ts.ClassLikeDeclaration[] = [];
    const find = (n: ts.Node) => { if ((ts.isClassDeclaration(n) || ts.isClassExpression(n)) && this.isNested(n)) classes.push(n); ts.forEachChild(n, find); };
    for (const sf of srcs) find(sf);
    const caps = new Map<ts.ClassLikeDeclaration, Set<ts.Symbol>>();
    for (const cls of classes) {
      const set = new Set<ts.Symbol>();
      caps.set(cls, set);
      const sf = cls.getSourceFile();
      const visit = (n: ts.Node) => {
        if (ts.isIdentifier(n)) {
          const par = n.parent;
          // member names (x.name, { name: … }, name() {}) are not references
          const isName = (ts.isPropertyAccessExpression(par) && par.name === n) || ((ts.isPropertyAssignment(par) || ts.isMethodDeclaration(par) || ts.isPropertyDeclaration(par) || ts.isGetAccessor(par) || ts.isSetAccessor(par) || ts.isPropertySignature(par) || ts.isMethodSignature(par)) && par.name === n);
          if (!isName) {
            const sym = ts.isShorthandPropertyAssignment(par) && par.name === n ? c.checker.getShorthandAssignmentValueSymbol(par) : c.checker.getSymbolAtLocation(n);
            if (sym && sym.flags & (ts.SymbolFlags.Variable | ts.SymbolFlags.Function | ts.SymbolFlags.Class) && !(sym.flags & ts.SymbolFlags.Alias)) {
              const d = sym.valueDeclaration ?? sym.declarations?.[0];
              if (d && d.getSourceFile() === sf && !(d.pos >= cls.pos && d.end <= cls.end)) {
                const scope = this.scopeOf(d);
                const topLevel = ts.isSourceFile(scope) && (ts.isFunctionDeclaration(d) || ts.isClassDeclaration(d) || ts.isEnumDeclaration(d) || (ts.isVariableDeclaration(d) && ts.isVariableStatement(d.parent.parent) && isTopScope(d.parent.parent.parent)) || ts.isBindingElement(d) && this.topBinding(d));
                if (!topLevel && scope && scope.pos <= cls.pos && scope.end >= cls.end) set.add(sym);
              }
            }
          }
        }
        ts.forEachChild(n, visit);
      };
      ts.forEachChild(cls, visit);
    }
    // environments: one per function owning captured locals
    for (const [, set] of caps) for (const sym of set) {
      const d = sym.valueDeclaration ?? sym.declarations![0];
      const scope = this.scopeOf(d);
      let env = this.envs.get(scope);
      if (!env) {
        const id = this.nextId++;
        env = { fn: scope, id, cls: `__Env${id}`, local: `__env${id}`, ns: c.nsOfFile(scope.getSourceFile()), vars: new Map() };
        this.envs.set(scope, env);
      }
      if (!env.vars.has(sym)) {
        let field = csId(sym.name);
        while ([...env.vars.values()].some(v => v.field === field)) field += '_';
        env.vars.set(sym, { field, ct: OBJ });   // (the type is decided when first needed: types need the program's mapper)
        this.envSyms.add(sym);
      }
    }
    for (const cls of classes) {
      const sym = (cls.name ? c.checker.getSymbolAtLocation(cls.name) : (cls as any).symbol) as ts.Symbol;
      const ut = c.types.utForDeclared(sym)!;
      const envs: FnEnv[] = [];
      for (let p: ts.Node = cls.parent; p; p = p.parent) { const e = this.envs.get(p); if (e) envs.push(e); if (ts.isSourceFile(p)) break; }
      this.infos.set(cls, { cls, ut, cv: `__cv_${ut.name}`, cvName: `${ut.name}__Class`, cvClass: `global::${ut.ns}.${ut.name}__Class`, envs, captured: caps.get(cls)!, baseNested: null });
    }
    for (const info of this.infos.values()) {
      const ext = info.cls.heritageClauses?.find(h => h.token === ts.SyntaxKind.ExtendsKeyword)?.types[0];
      if (!ext) continue;
      let bs = c.checker.getSymbolAtLocation(ext.expression);
      if (bs && bs.flags & ts.SymbolFlags.Alias) { try { bs = c.checker.getAliasedSymbol(bs); } catch { } }
      const bd = bs?.declarations?.find(x => ts.isClassLike(x));
      if (bd) info.baseNested = this.infos.get(bd) ?? null;
    }
  }
  private topBinding(d: ts.BindingElement): boolean {
    let p: ts.Node = d;
    while (ts.isBindingElement(p) || ts.isObjectBindingPattern(p) || ts.isArrayBindingPattern(p)) p = p.parent;
    return ts.isVariableDeclaration(p) && ts.isVariableStatement(p.parent.parent) && isTopScope(p.parent.parent.parent);
  }

  info(cls: ts.Node): NestedClass | null { this.scan(); return this.infos.get(cls) ?? null; }
  all(): NestedClass[] { this.scan(); return [...this.infos.values()]; }
  ofSymbol(sym: ts.Symbol | undefined): NestedClass | null {
    if (!sym) return null;
    const d = sym.declarations?.find(x => ts.isClassLike(x));
    return d ? this.info(d) : null;
  }
  env(fn: ts.Node): FnEnv | null { this.scan(); return this.envs.get(fn) ?? null; }
  allEnvs(): FnEnv[] { this.scan(); return [...this.envs.values()]; }
  /** The environment holding a captured local, and its field. */
  envOf(sym: ts.Symbol): { env: FnEnv; field: string; ct: CT } | null {
    this.scan();
    if (!this.envSyms.has(sym)) return null;
    const d = sym.valueDeclaration ?? sym.declarations![0];
    const env = this.envs.get(this.scopeOf(d));
    const v = env?.vars.get(sym);
    if (!env || !v) return null;
    if (v.ct === OBJ && !(v as any).typed) {
      (v as any).typed = true;
      const nc = sym.flags & ts.SymbolFlags.Class ? this.ofSymbol(sym) : null;
      if (nc) v.ct = { k: 'ext', name: nc.cvClass };
      else if (sym.flags & ts.SymbolFlags.Function && d && ts.isFunctionDeclaration(d)) v.ct = this.c.types.sigCt(this.c.checker.getSignatureFromDeclaration(d)!);
      else { const t = this.c.ct(this.c.checker.getTypeOfSymbol(sym)); v.ct = t.k === 'void' || t.k === 'null' || containsTp(t) ? OBJ : t; }   // (the environment class is not generic)
    }
    return { env, field: v.field, ct: v.ct };
  }
  /** The innermost nested class containing a node. */
  classAround(n: ts.Node): NestedClass | null {
    this.scan();
    for (let p: ts.Node | undefined = n.parent; p; p = p.parent) {
      if (ts.isClassLike(p)) { const i = this.infos.get(p); if (i) return i; }
      if (ts.isSourceFile(p)) break;
    }
    return null;
  }
  /** Is node inside the body (members) of this class? */
  inside(info: NestedClass, n: ts.Node): boolean { return n.getSourceFile() === info.cls.getSourceFile() && n.pos >= info.cls.pos && n.end <= info.cls.end; }
}
