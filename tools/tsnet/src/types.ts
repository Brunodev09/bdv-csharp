// TS type → C# type (CT) mapping, user-type registry, structural implementation edges.
import ts from 'typescript';
import {
  type CT, type UT, type Member, DOUBLE, BOOL, STRING, VOID, OBJ, nullable, isValueType, ctKey, newUtId, ctText, containsTp, unNull,
} from './model.ts';
import { csId } from './util.ts';
import type { Compiler } from './compiler.ts';
import { originOf, bdvFullName, clrTypeOf } from './clr.ts';

const F = ts.TypeFlags;

export class TypeMapper {
  c: Compiler;
  checker: ts.TypeChecker;
  /** class / interface / alias symbol → UT */
  bySym = new Map<ts.Symbol, UT>();
  byShape = new Map<string, UT>();
  byUnion = new Map<string, UT>();
  all: UT[] = [];
  byId = new Map<number, UT>();
  /** Element type of a class with a `[Symbol.iterator]()` method (declared on it or inherited), else null. */
  iterableElement(ut: UT): CT | null {
    if (ut.kind !== 'class' && ut.kind !== 'iface') return null;
    const prop = this.checker.getPropertiesOfType(ut.tsType).find(p => p.name.startsWith('__@iterator'));
    if (!prop) return null;
    const sig = this.checker.getSignaturesOfType(this.checker.getTypeOfSymbol(prop), ts.SignatureKind.Call)[0];
    const rt = sig ? this.ct(sig.getReturnType()) : null;
    if (rt && (rt.k === 'iter' || rt.k === 'arr')) return rt.t;
    // an iterator object written by hand without an Iterator<T> annotation: the type of its next() result's value
    const next = sig ? this.checker.getPropertyOfType(sig.getReturnType(), 'next') : undefined;
    const nsig = next ? this.checker.getSignaturesOfType(this.checker.getTypeOfSymbol(next), ts.SignatureKind.Call)[0] : undefined;
    const val = nsig ? this.checker.getPropertyOfType(this.checker.getNonNullableType(nsig.getReturnType()), 'value') : undefined;
    if (val) { const vt = this.ct(this.checker.getNonNullableType(this.checker.getTypeOfSymbol(val))); return vt.k === 'void' || vt.k === 'null' ? OBJ : vt; }
    return OBJ;
  }
    register(ut: UT) { ut.group = this.c.currentGroup; this.all.push(ut); this.byId.set(ut.id, ut); }
  private cache = new Map<ts.Type, CT>();
  resetCache() { this.cache.clear(); }
  private inProgress = new Set<ts.Type>();
  /** Anonymous object types being mapped: a self-reference (`m(): this` in an object literal) gets the shape itself. */
  private pendingSelf = new Map<ts.Type, () => CT>();
  private shapeDone = new Map<ts.Type, CT>();
  usedNames = new Map<string, number>();   // ns.name → count (for unique naming)

  constructor(c: Compiler) { this.c = c; this.checker = c.checker; }

  // ── classification helpers ───────────────────────────────────────────────────────────────────

  isLibDecl(d: ts.Node): boolean {
    const sf = d.getSourceFile();
    return this.c.program.isSourceFileDefaultLibrary(sf) || sf.fileName.includes('/node_modules/') || sf.isDeclarationFile;
  }
  isLibSymbol(sym: ts.Symbol | undefined): boolean {
    if (!sym || !sym.declarations || sym.declarations.length === 0) return false;
    // a library type the program augments (`declare module 'three' { interface Object3D { tint: number } }`, `declare global
    // { interface Window { game: Game } }`) stays the library's type: the members the augmentation adds are the program's
    // own properties of those objects (expandos, isBuiltinExtra) — JS adds them at run time
    let lib = false;
    for (const d of sym.declarations) {
      if (this.isLibDecl(d)) lib = true;
      else if (!(ts.isInterfaceDeclaration(d) && isAugmentation(d))) return false;
    }
    return lib;
  }
  /** A member only declared by a program's augmentation of a library type (`declare module 'three' { interface Object3D
   *  { tint?: number } }`): the program's own property of library objects (an expando), not a library member. */
  isAugmentedMember(p: ts.Symbol | undefined): boolean {
    const ds = p?.declarations;
    return !!ds?.length && ds.every(d => !!d.parent && ts.isInterfaceDeclaration(d.parent) && isAugmentation(d.parent));
  }
  libName(t: ts.Type): string | null {
    const s = t.aliasSymbol && this.isLibSymbol(t.aliasSymbol) ? t.aliasSymbol : t.symbol;
    if (s && this.isLibSymbol(s)) return s.name;
    return null;
  }

  nullKind(t: ts.Type): 'null' | 'undef' | 'both' | 'none' {
    let n = false, u = false;
    const each = (x: ts.Type) => { if (x.flags & F.Null) n = true; if (x.flags & (F.Undefined | F.Void)) u = true; };
    if (t.isUnion()) t.types.forEach(each); else each(t);
    return n && u ? 'both' : n ? 'null' : u ? 'undef' : 'none';
  }

  // ── main mapping ─────────────────────────────────────────────────────────────────────────────

  ct(t: ts.Type): CT {
    // a mixin's type (mixins.ts): the spec being emitted / the application an intersection describes (not cached)
    if (t.symbol || t.isIntersection()) {
      const sp = this.c.mixins.specForType(t);
      if (sp !== undefined) return sp ? { k: 'user', ut: sp, args: [] } : OBJ;
    }
    const hit = this.cache.get(t);
    if (hit) return hit;
    if (this.inProgress.has(t)) { const self = this.pendingSelf.get(t); return self ? self() : OBJ; }
    this.inProgress.add(t);
    let r: CT;
    try { r = this.map(t); }
    finally { this.inProgress.delete(t); }
    this.cache.set(t, r);
    return r;
  }

  arrayLikeSpread(e: ts.Expression): boolean {
    const t = this.checker.getNonNullableType(this.checker.getTypeAtLocation(e));
    const one = (x: ts.Type) => this.checker.isArrayType(x) || this.checker.isTupleType(x) || !!(x.flags & ts.TypeFlags.StringLike);
    return t.isUnion() ? t.types.every(one) : one(t);
  }

  private map(t: ts.Type): CT {
    const fl = t.flags;
    if (fl & (F.Any | F.Unknown)) return OBJ;
    if (fl & (F.EnumLiteral | F.Enum)) { const e = this.bdvEnum(t); if (e) return e; }
    if (fl & (F.Number | F.NumberLiteral)) return DOUBLE;
    if (fl & (F.String | F.StringLiteral | F.TemplateLiteral | F.StringMapping)) return STRING;
    if (fl & (F.Boolean | F.BooleanLiteral)) return BOOL;
    if (fl & F.EnumLiteral && !(fl & F.Union)) return (fl & F.StringLiteral) ? STRING : DOUBLE;
    if (fl & F.Enum) return this.enumCt(t);
    if (fl & F.Void) return VOID;
    if (fl & (F.Undefined | F.Null)) return OBJ;
    if (fl & F.Never) return OBJ;
    if (fl & (F.BigInt | F.BigIntLiteral)) { return OBJ; }
    if (fl & (F.ESSymbol | F.UniqueESSymbol)) return OBJ;
    if (fl & F.TypeParameter) return this.tpCt(t as ts.TypeParameter);
    // the type of an object literal an array / string is spread into (`{ ...[a, b] }`: index keys known at run time,
    // and TS lists the array's members in it): a dynamic object
    if (t.symbol?.declarations?.some(d => ts.isObjectLiteralExpression(d) && d.properties.some(p => ts.isSpreadAssignment(p) && this.arrayLikeSpread(p.expression)))) return OBJ;
    if (fl & F.Index) return STRING;                                   // keyof T
    if (fl & F.IndexedAccess) {
      // Rec[K] where Rec is a record-like (mapped) type → its value type
      const rv = this.recordValueType((t as ts.IndexedAccessType).objectType);
      if (rv) return this.ct(rv);
      const c = this.checker.getBaseConstraintOfType(t);
      return c && c !== t ? this.ct(c) : OBJ;
    }
    if (fl & F.Conditional || fl & F.Substitution) {
      const c = this.checker.getBaseConstraintOfType(t);
      return c && c !== t ? this.ct(c) : OBJ;
    }
    if (t.isUnion()) return this.unionCt(t);
    if (t.isIntersection()) return this.intersectionCt(t);
    if (fl & F.Object) return this.objectCt(t as ts.ObjectType);
    if (fl & F.NonPrimitive) return OBJ;   // `object`
    return OBJ;
  }

  /** An enum of bdv.d.ts / csharp.d.ts (an engine / project C# enum): that C# enum type (a value type). */
  bdvEnum(t: ts.Type): CT | null {
    let sym = t.aliasSymbol ?? t.symbol;
    if (!sym) return null;
    let d = sym.valueDeclaration ?? sym.declarations?.[0];
    if (d && ts.isEnumMember(d)) d = d.parent;
    if (!d || !ts.isEnumDeclaration(d) || originOf(this.c, d) !== 'bdv') return null;
    const full = bdvFullName(this.c, d, d.name.text, 0);
    return full ? { k: 'clr', name: full, args: [], value: true } : null;
  }

  private enumCt(t: ts.Type): CT {
    if (t.isUnion()) return t.types.every(x => x.flags & F.StringLiteral) ? STRING : DOUBLE;
    return DOUBLE;
  }

  private tpCt(t: ts.TypeParameter): CT {
    if ((t as any).isThisType) {
      const c = this.checker.getBaseConstraintOfType(t);
      return c ? this.ct(c) : OBJ;
    }
    // type params constrained to a primitive are erased to the constraint (C# cannot constrain to string/double)
    const con = this.checker.getBaseConstraintOfType(t);
    if (con && con !== t && !(con.flags & F.Unknown) && con.flags & F.Object) {
      // { length: number; [i: number]: number } → any number array (JsArray<double>, typed arrays)
      const ni = this.checker.getIndexInfoOfType(con, ts.IndexKind.Number);
      const len = this.checker.getPropertyOfType(con, 'length');
      if (ni && len && ni.type.flags & (F.Number | F.NumberLiteral)) return { k: 'ext', name: 'IJsNumArray' };
    }
    if (con && con !== t && !(con.flags & F.Unknown)) {
      const cc = this.ct(con);
      if (cc.k === 'string' || cc.k === 'double' || cc.k === 'bool') return cc;
      if (cc.k === 'clr') return cc;   // `T extends THREE.Material`: erased to the engine class (casts at use sites)
      if (cc.k === 'promise') return cc;   // `T extends Telegraph` (a promise with extras): JsPromise is sealed — erased to it
      // `T extends unknown[]` (variadic tuples) → the array type
      if (cc.k === 'arr' && (this.checker.isArrayType(con) || this.checker.isTupleType(con))) return cc;
    }
    // type parameters of function TYPES (`<T>(x: T) => T` as a type) have no C# generic to bind to
    const d = t.symbol?.declarations?.[0];
    // a generic function VALUE (`m: <T extends X>(l: T): T => …` in an object literal, `cb(<T>(x: T) => …)`) is a C# lambda,
    // which cannot be generic: T is erased to its constraint (a user shape → its interface; else object)
    if (d && d.parent && this.c.isErasedGenericFn(d.parent)) {
      const uc = this.tpConstraint(t);
      if (uc) return uc;
      if (con && con !== t && !(con.flags & F.Unknown)) { const cc = this.ct(con); if (cc.k === 'clr' || cc.k === 'arr' || cc.k === 'ext') return cc; }
      return OBJ;
    }
    if (d && d.parent && (ts.isFunctionTypeNode(d.parent) || ts.isCallSignatureDeclaration(d.parent) || ts.isConstructorTypeNode(d.parent) || (ts.isMethodSignature(d.parent) && ts.isTypeLiteralNode(d.parent.parent)))) return OBJ;
    // a generic interface method some code assigns a function to (`r.pick = arr => …` on `interface Rng { pick<T>(…) }`):
    // the value is a C# lambda / a delegate slot, which cannot be generic — T is erased like a generic function value's
    if (d && d.parent && ts.isMethodSignature(d.parent) && this.c.isReassignedSig(d.parent)) {
      const uc = this.tpConstraint(t);
      if (uc) return uc;
      if (con && con !== t && !(con.flags & F.Unknown)) { const cc = this.ct(con); if (cc.k === 'clr' || cc.k === 'arr' || cc.k === 'ext') return cc; }
      return OBJ;
    }
    return { k: 'tp', name: this.tpName(t) };
  }
  tpName(t: ts.Type): string { return csId(t.symbol?.name ?? 'T'); }

  private unionCt(t: ts.UnionType): CT {
    let nullish = false;
    const rest: ts.Type[] = [];
    for (const m of t.types) {
      if (m.flags & (F.Undefined | F.Null | F.Void)) nullish = true;
      else rest.push(m);
    }
    if (rest.length === 0) return t.types.some(m => m.flags & F.Void) ? VOID : OBJ;
    // IteratorResult<T, R> = IteratorYieldResult<T> | IteratorReturnResult<R> → JsIterResult<T>
    const yr = rest.find(m => this.libName(m) === 'IteratorYieldResult');
    if (yr && rest.every(m => { const n = this.libName(m); return n === 'IteratorYieldResult' || n === 'IteratorReturnResult'; })) return this.ct(yr);
    let base: CT;
    const be = rest.length && rest.every(m => m.flags & F.EnumLiteral) ? this.bdvEnum(rest[0]) : null;
    if (be && rest.every(m => { const x = this.bdvEnum(m); return !!x && (x as any).name === (be as any).name; })) base = be;
    else if (rest.every(m => m.flags & (F.BooleanLiteral | F.Boolean))) base = BOOL;
    else if (rest.every(m => m.flags & (F.Number | F.NumberLiteral) || (m.flags & F.EnumLiteral && !(m.flags & F.StringLiteral)))) base = DOUBLE;
    else if (rest.every(m => m.flags & (F.String | F.StringLiteral | F.TemplateLiteral | F.StringMapping))) base = STRING;
    else if (rest.length === 1) base = this.ct(rest[0]);
    else {
      const cts = rest.map(m => this.ct(m));
      const keys = new Set(cts.map(ctKey));
      if (keys.size === 1) base = cts[0];
      else if (cts.every(c => c.k === 'ext' && c.name.startsWith('BdvEngine.Three.') && /Array$/.test(c.name))) base = { k: 'clr', name: 'BdvEngine.Three.TypedArray', args: [] };
      else if (cts.every(c => c.k === 'clr' && !c.args.length)) {
        // a union of engine classes (THREE.Mesh | THREE.Points): their nearest common engine base class
        const api = this.c.clrApi();
        let common: string | null = (cts[0] as any).name;
        while (common && !cts.every(c => api.derives((c as any).name, common!))) { const b = api.types.get(common)?.base; common = b ? b.replace(/<.*$/, '') : null; }
        base = common ? { k: 'clr', name: common, args: [] } : OBJ;
      }
      else if (cts.every(c => c.k === 'user' && (c.ut.kind === 'class' || c.ut.kind === 'iface' || c.ut.kind === 'union'))) {
        base = this.unionIface(t, rest, cts as any);
      }
      else if (cts.every(c => c.k === 'fn')) base = this.c.fallback('union of different function types', null, OBJ);
      else base = OBJ;   // mixed primitives / mixed kinds → dynamic
    }
    // `T | undefined` for an unconstrained type parameter: boxed, so a value-type instantiation (T = number) can
    // still hold undefined (C# `T` would read 0 / NaN)
    if (nullish && base.k === 'tp' && rest.length === 1 && rest[0].flags & F.TypeParameter && !this.constraintOf(rest[0] as ts.TypeParameter)) return OBJ;
    return nullish ? nullable(base) : base;
  }

  private intersectionCt(t: ts.IntersectionType): CT {
    // branded primitives: string & { __brand }
    for (const m of t.types) {
      if (m.flags & (F.String | F.StringLiteral)) return STRING;
      if (m.flags & (F.Number | F.NumberLiteral)) return DOUBLE;
      if (m.flags & (F.Boolean | F.BooleanLiteral)) return BOOL;
    }
    // constructors intersected (`typeof Named(Entity)`: a mixin class value & its base's static side): a class value
    if (t.types.some(m => this.checker.getSignaturesOfType(m, ts.SignatureKind.Construct).length > 0)) return OBJ;
    // T & any[] (Array.isArray narrowing of a type parameter) → the array type
    const arrM = t.types.find(m => this.checker.isArrayType(m) || this.checker.isTupleType(m));
    if (arrM) return this.ct(arrM);
    // NonNullable<X> = X & {}: drop the empty object type
    const rest = t.types.filter(m => !(m.flags & F.Object && this.checker.getPropertiesOfType(m).length === 0 && !this.checker.getSignaturesOfType(m, ts.SignatureKind.Call).length && !this.checker.getIndexInfosOfType(m).length));
    if (rest.length === 1 && rest.length < t.types.length) return this.ct(rest[0]);
    // an engine type intersected with extras (`Window & typeof globalThis`, `THREE.Material & { … }`): the engine type
    for (const m of rest) {
      const s = m.aliasSymbol ?? m.symbol;
      const og = s ? originOf(this.c, s.declarations?.[0]) : null;
      if (og === 'three' || og === 'dom' || og === 'bdv') { const c = this.ct(m); if (c.k === 'clr') return c; }
    }
    // a user class intersected with extra members (`Entity & { points?: number; draw: (g: Gfx) => void }`): the class
    // itself — values keep their identity (no copy into a shape class), the class's members stay typed and the extra
    // members are read / written dynamically on the instance (its own fields, patched methods, or expando properties)
    const cls = this.intersectionClass(t);
    if (cls) return cls;
    // a function with properties (`Object.assign(fn, { stats })`: `F & { stats(): string }`): the function — the extra
    // members live beside the delegate (expando properties, read / written dynamically)
    const fnM = rest.find(m => this.checker.getSignaturesOfType(m, ts.SignatureKind.Call).length > 0);
    if (fnM) { const f = this.ct(fnM); if (f.k === 'fn') return f; }
    // a type parameter intersected with extra members (`d as T & { _demo?: boolean }`): the type parameter itself (the
    // value keeps its identity; the extras are read dynamically)
    const tps = rest.filter(m => m.flags & F.TypeParameter);
    if (tps.length === 1 && rest.every(m => m === tps[0] || (m.flags & F.Object))) return this.ct(tps[0]);
    return this.shapeOrRecord(t);
  }
  /** A (non-generic) user interface extending a built-in promise / array / Map / Set (`interface Telegraph extends
   *  Promise<void> { cancel(): void }`, filled by `const p = new Promise(…) as Telegraph; p.cancel = …`): the built-in
   *  itself — values keep their identity (a real promise: await / then / Promise.all), and the interface's own members
   *  live beside the object (expando properties, read / written / called dynamically), else null. */
  builtinBase(t: ts.Type): CT | null {
    const sym = t.symbol;
    if (!sym || !(sym.flags & ts.SymbolFlags.Interface) || this.isLibSymbol(sym)) return null;
    const declared = this.checker.getDeclaredTypeOfSymbol(sym);
    if (!(declared.flags & F.Object) || ((declared as ts.InterfaceType).typeParameters?.length ?? 0) > 0) return null;
    for (const b of this.checker.getBaseTypes(declared as ts.InterfaceType)) {
      const bc = this.ct(b);
      if (bc.k === 'promise' || bc.k === 'arr' || bc.k === 'map' || bc.k === 'set') return bc;
      // an engine class (`interface SlashMesh extends THREE.Mesh<…> { userData: { free: boolean } }`, filled by
      // `new THREE.Mesh(…) as unknown as SlashMesh`): the engine object itself (not option bags: those are interfaces
      // without a class / `declare var` behind them)
      const bs = b.symbol;
      if (bc.k === 'clr' && bs && (bs.flags & ts.SymbolFlags.Class || bs.flags & ts.SymbolFlags.Variable) && this.isLibSymbol(bs)) return bc;
    }
    return null;
  }
  /** Is `name` a member a user interface adds to a built-in it extends (builtinBase)? */
  isBuiltinExtra(objT: ts.Type, name: string): boolean {
    const nn = this.checker.getApparentType(this.checker.getNonNullableType(objT));
    const ps = this.checker.getPropertyOfType(nn, name);
    if (!ps || this.isLibSymbol(ps) || !ps.declarations?.length) return false;
    const owner = (ps.declarations[0].parent as ts.Node | undefined);
    // (declared by the interface extending it, or by the rest of an intersection: `THREE.Object3D & { dispose?(): void }`)
    return !!owner && (ts.isInterfaceDeclaration(owner) || ts.isTypeLiteralNode(owner));
  }
  /** The class an intersection stands for (see intersectionCt): its one user-class constituent (the most derived when
   * several are in one hierarchy), else null. */
  intersectionClass(t: ts.Type): CT | null {
    if (!t.isIntersection()) return null;
    const classes: { k: 'user'; ut: UT; args: CT[] }[] = [];
    for (const m of t.types) {
      const s = m.getSymbol();
      if (!s || !(s.flags & ts.SymbolFlags.Class) || this.isLibSymbol(s)) continue;
      const c = this.ct(m);
      if (c.k === 'user' && c.ut.kind === 'class') classes.push(c as any);
    }
    if (!classes.length) return null;
    const derives = (a: UT, b: UT) => { for (let u: UT | undefined = a; u; u = u.baseClass?.ut) if (u === b) return true; return false; };
    const best = classes.find(a => classes.every(b => derives(a.ut, b.ut)));
    return best ?? null;
  }

  private objectCt(t: ts.ObjectType): CT {
    const of = t.objectFlags;
    const lib = this.libName(t);
    if (of & ts.ObjectFlags.Reference) {
      const ref = t as ts.TypeReference;
      const target = ref.target;
      const args = this.checker.getTypeArguments(ref);
      if (target.objectFlags & ts.ObjectFlags.Tuple) {
        const els = args.map(a => this.ct(a));
        if (els.length === 0) return { k: 'arr', t: OBJ };
        return { k: 'arr', t: this.commonCt(els, args) };
      }
      if (lib) {
        const a0 = args[0], a1 = args[1];
        switch (lib) {
          case 'Array': case 'ReadonlyArray': case 'ConcatArray': return { k: 'arr', t: this.ct(a0) };
          case 'ArrayLike': { const el = this.ct(a0); return el.k === 'double' ? { k: 'ext', name: 'IJsNumArray' } : { k: 'arr', t: el }; }
          case 'Map': case 'ReadonlyMap': case 'WeakMap': return { k: 'map', key: this.ct(a0), val: this.ct(a1) };
          case 'Set': case 'ReadonlySet': case 'WeakSet': return { k: 'set', t: this.ct(a0) };
          case 'Promise': case 'PromiseLike': return { k: 'promise', t: this.promiseArg(a0) };
          case 'Iterable': case 'Iterator': case 'IterableIterator': case 'IteratorObject': case 'Generator': case 'MapIterator':
          case 'SetIterator': case 'ArrayIterator': case 'StringIterator': case 'BuiltinIterator':
            return { k: 'iter', t: this.ct(a0) };
          case 'IteratorResult': case 'IteratorYieldResult': case 'IteratorReturnResult': return { k: 'ext', name: 'JsIterResult', args: [this.ct(a0)] };
          // async generators / iterables (for await)
          case 'AsyncGenerator': { const e = this.ct(a0); return { k: 'ext', name: 'JsAsyncGen', args: [e.k === 'void' ? OBJ : e] }; }
          case 'AsyncIterable': case 'AsyncIterator': case 'AsyncIterableIterator': case 'AsyncIteratorObject': { const e = this.ct(a0); return { k: 'ext', name: 'IJsAsyncIter', args: [e.k === 'void' ? OBJ : e] }; }
        }
      }
      const sym = target.symbol;
      if (sym && !this.isLibSymbol(sym) && (sym.flags & ts.SymbolFlags.Interface) && this.checker.getPropertiesOfType(t).length === 0
        && !this.checker.getSignaturesOfType(t, ts.SignatureKind.Call).length && (this.checker.getIndexInfoOfType(t, ts.IndexKind.String) || this.checker.getIndexInfoOfType(t, ts.IndexKind.Number)))
        return this.shapeOrRecord(t);
      if (sym && !this.isLibSymbol(sym) && (sym.flags & (ts.SymbolFlags.Class | ts.SymbolFlags.Interface))) {
        const bb = sym.flags & ts.SymbolFlags.Interface ? this.builtinBase(target) : null;
        if (bb) return bb;
        const ut = this.utForDeclared(sym);
        if (ut) {
          // a generic class nested in a function is constructed through its class value (type arguments object): its
          // instances are N<object, …> wherever they are seen (only its own type parameters stay, inside it)
          const nestedGeneric = ut.typeParams.length > 0 && !!sym.valueDeclaration && this.c.nested.isNested(sym.valueDeclaration);
          const ownTps = nestedGeneric ? ((sym.valueDeclaration as ts.ClassLikeDeclaration).typeParameters ?? []).map(p => p.name.text) : [];
          // (a class named with `any` arguments somewhere is used over object everywhere: Compiler.erasedGenerics)
          const erased = ut.kind === 'class' && this.c.erasedGenerics().has(sym);
          // (an erased parameter with a shape constraint — `Registry<T extends { id: string }>` also named `Registry<any>` —
          // is the constraint's interface, which satisfies the C# `where T : IObj_id`; object would not)
          const erasedArg = (i: number): CT => { const cc = ut.tpConstraints?.[i]; return cc && cc.k === 'user' && cc.ut.kind !== 'class' && !cc.args.length ? cc : OBJ; };
          const cargs = args.slice(0, ut.typeParams.length).map((a, i) => {
            const x = this.ct(a);
            if (x.k === 'void') return OBJ;
            if (erased && !(x.k === 'tp' && ut.typeParams.includes(x.name))) {
              const ea = erasedArg(i);
              // (the values the TS instantiation passes — `Registry<PhenomenonDef>.add(def)` — flow into the constraint)
              if (ea.k === 'user' && x.k === 'user' && x.ut !== ea.ut) this.addEdge(x.ut, ea.ut);
              return ea;
            }
            return nestedGeneric && !(x.k === 'tp' && ownTps.includes(x.name)) ? OBJ : x;
          });
          cargs.forEach((a, i) => {
            const con = ut.tpConstraints?.[i]; if (con && con.k === 'user' && a.k === 'user') this.addEdge(a.ut, con.ut);
            // record the instantiation (references to the class's own type parameters inside it do not count)
            if (!(a.k === 'tp' && ut.typeParams.includes(a.name))) ((ut.argsSeen ??= [])[i] ??= new Map()).set(ctKey(a), a);
          });
          return { k: 'user', ut, args: cargs };
        }
      }
    }
    if (lib && t.aliasSymbol && lib === t.aliasSymbol.name && t.symbol && this.isLibSymbol(t.symbol) && t.symbol.name !== lib) {
      const og = originOf(this.c, t.aliasSymbol.declarations?.[0]);
      if (og === 'dom' && !clrTypeOf(this.c, t, t.aliasSymbol)) return this.objectCtNamed(t, t.symbol.name);
    }
    return this.objectCtNamed(t, lib);
  }

  private objectCtNamed(t: ts.ObjectType, lib: string | null): CT {
    const of = t.objectFlags;
    if (lib) {
      switch (lib) {
        case 'Error': case 'TypeError': case 'RangeError': case 'SyntaxError': case 'ReferenceError': case 'EvalError': case 'URIError': case 'AggregateError':
          return { k: 'ext', name: lib === 'Error' ? 'JsError' : 'JsError.' + lib };
        case 'RegExp': return { k: 'ext', name: 'JsRegExp' };
        case 'RegExpMatchArray': case 'RegExpExecArray': return { k: 'ext', name: 'JsRegExpMatch' };
        case 'Date': return { k: 'ext', name: 'JsDate' };
        case 'DataView': return { k: 'ext', name: 'JsDataView' };
        // an ArrayBuffer is the typed array that owns the storage (TypedArray.BufferOf): a dynamic value
        case 'ArrayBuffer': case 'SharedArrayBuffer': case 'ArrayBufferLike': return OBJ;
        case 'Float32Array': case 'Float64Array': case 'Int8Array': case 'Int16Array': case 'Int32Array': case 'Uint8Array':
        case 'Uint16Array': case 'Uint32Array': case 'Uint8ClampedArray':
          return { k: 'ext', name: 'BdvEngine.Three.' + lib };
        case 'Function': case 'CallableFunction': case 'NewableFunction': return OBJ;
        case 'Object': return OBJ;
        case 'Record': case 'Partial': case 'Readonly': case 'Required': return this.shapeOrRecord(t);
        case 'Array': return { k: 'arr', t: OBJ };
        // the namespace objects as values (JsBuiltinNs: their members read dynamically; direct Math.x(…) calls compile statically)
        case 'Console': return OBJ;
        case 'TemplateStringsArray': return { k: 'arr', t: STRING };
        case 'IArguments': return { k: 'arr', t: OBJ };   // a function's `arguments` (JsArgs.Arguments)
        case 'Math': case 'JSON': return OBJ;
      }
      // three / lib.dom types: the engine type of that name (clr.ts); option bags without one stay structural shapes
      const sym = t.aliasSymbol && this.isLibSymbol(t.aliasSymbol) ? t.aliasSymbol : t.symbol;
      const og = originOf(this.c, sym?.declarations?.[0]);
      // the type of a library module namespace (`export const _three = THREE`: `typeof import('three')`): its value is
      // the engine's static class as a System.Type, held dynamically (JsDyn reads its statics)
      if (t.symbol && t.symbol.flags & ts.SymbolFlags.ValueModule && !(t.symbol.flags & (ts.SymbolFlags.Class | ts.SymbolFlags.Interface)) && (og === 'three' || og === 'dom')) return OBJ;
      if (og === 'three' || og === 'dom' || og === 'bdv' || og === 'npm') {
        const r = this.clrOf(t, sym);
        if (r) return r;
        const calls = this.checker.getSignaturesOfType(t, ts.SignatureKind.Call);
        const props = this.checker.getPropertiesOfType(t);
        if (calls.length > 0 && props.length === 0) return this.sigCt(calls[calls.length - 1]);
        // a class value (`typeof AudioContext`, `{ new(): X; prototype: X }`): System.Type of the engine class
        const cons = this.checker.getSignaturesOfType(t, ts.SignatureKind.Construct);
        if (cons.length) {
          const inst = this.ct(this.checker.getReturnTypeOfSignature(cons[0]));
          if (inst.k === 'clr') return { k: 'ext', name: '__clrtype', args: [inst] };
        }
        if (sym && sym.flags & ts.SymbolFlags.Class) return this.c.fallback(`three class '${lib}' without an engine type`, null, OBJ);
        // a lib interface the engine lacks: a data-only bag (options, *Init, *Parameters) is a structural shape; one with
        // methods (an unimplemented web API: ImageBitmap, ReadableStream …) stays dynamic
        if (props.some(p => p.declarations?.some(d => ts.isMethodSignature(d) || ts.isMethodDeclaration(d)))) return this.c.fallback(`web API type '${lib}' without an engine type`, null, OBJ);
        return this.shapeOrRecord(t);
      }
      // an anonymous lib function type (the result of `f.bind(…)`, callback types): a delegate
      {
        const calls = this.checker.getSignaturesOfType(t, ts.SignatureKind.Call);
        const props = this.checker.getPropertiesOfType(t);
        if (calls.length > 0 && props.length === 0) return calls.length > 1 ? this.c.fallback('overloaded function type', null, this.sigCt(calls[calls.length - 1])) : this.sigCt(calls[0]);
      }
      return this.c.fallback(`external type '${lib}'`, null, OBJ);
    }
    if (t.symbol && t.symbol.flags & ts.SymbolFlags.Class && !(of & ts.ObjectFlags.Reference)) {
      const ut = this.utForDeclared(t.symbol);
      if (ut && ut.kind === 'class' && !(of & ts.ObjectFlags.Anonymous)) return { k: 'user', ut, args: [] };
    }
    if (t.symbol && t.symbol.flags & ts.SymbolFlags.Interface && !this.isLibSymbol(t.symbol)) {
      const bb = this.builtinBase(t);
      if (bb) return bb;
      // an interface that is only a call signature is a function type; with members too (a callable object), the
      // function — its members are properties beside the delegate
      const cs = this.checker.getSignaturesOfType(t, ts.SignatureKind.Call);
      if (cs.length >= 1) return this.sigCt(cs[cs.length - 1]);
      // an interface that is only an index signature ({ [k: string]: V }) is a record
      if (this.checker.getPropertiesOfType(t).length === 0 && !cs.length && (this.checker.getIndexInfoOfType(t, ts.IndexKind.String) || this.checker.getIndexInfoOfType(t, ts.IndexKind.Number))) return this.shapeOrRecord(t);
      const ut = this.utForDeclared(t.symbol);
      if (ut) return { k: 'user', ut, args: [] };
    }
    // function types
    const calls = this.checker.getSignaturesOfType(t, ts.SignatureKind.Call);
    const props = this.checker.getPropertiesOfType(t);
    if (calls.length > 0 && props.length === 0) {
      if (calls.length > 1) return this.c.fallback('overloaded function type', null, this.sigCt(calls[calls.length - 1]));
      return this.sigCt(calls[0]);
    }
    // a callable object type (`{ (x: number): string; desc: string }`): the function, members beside it
    if (calls.length > 0 && !this.checker.getSignaturesOfType(t, ts.SignatureKind.Construct).length) return this.sigCt(calls[calls.length - 1]);
    // a class used as a value (`new (n: string) => Screen`, `typeof Point` with its statics): its System.Type, dynamic
    if (this.checker.getSignaturesOfType(t, ts.SignatureKind.Construct).length > 0 && (props.filter(p => p.name !== 'prototype').length === 0 || (t.symbol && t.symbol.flags & ts.SymbolFlags.Class)))
      return this.c.fallback('constructor type (class as value)', null, OBJ);
    if (t.symbol && (t.symbol.flags & ts.SymbolFlags.Enum)) return { k: 'ext', name: 'object' };   // typeof Enum
    if (t.symbol && (t.symbol.flags & (ts.SymbolFlags.ValueModule | ts.SymbolFlags.NamespaceModule))) return OBJ;
    return this.shapeOrRecord(t);
  }

  /** The engine type bound to a three / lib.dom type (clremit.ts typeOf), or null. */
  private clrOf(t: ts.Type, sym: ts.Symbol | undefined): CT | null { return clrTypeOf(this.c, t, sym); }

  private promiseArg(a: ts.Type | undefined): CT {
    if (!a) return OBJ;
    const c = this.ct(a);
    return c.k === 'void' ? OBJ : c;
  }

  /** Common C# type of tuple elements / array-literal elements. */
  commonCt(cts: CT[], tsTypes?: readonly ts.Type[]): CT {
    const keys = new Set(cts.map(ctKey));
    if (keys.size === 1) return cts[0];
    const stripped = cts.map(unNull);
    if (new Set(stripped.map(ctKey)).size === 1) return nullable(stripped[0]);
    return OBJ;
  }

  sigCt(sig: ts.Signature): CT {
    const params: CT[] = [];
    const min: number = (sig as any).minArgumentCount ?? sig.parameters.length;
    sig.parameters.forEach((p, i) => {
      const pt = this.checker.getTypeOfSymbol(p);
      const decl = p.valueDeclaration as ts.ParameterDeclaration | undefined;
      let c = this.ct(pt);
      if (i >= min && !(decl && decl.dotDotDotToken)) c = nullable(c);
      params.push(c);
    });
    const ret = this.checker.getReturnTypeOfSignature(sig);
    let rc = this.ct(ret);
    if (ret.flags & F.Void || (ret.isUnion() && ret.types.every(x => x.flags & (F.Void | F.Undefined)))) rc = VOID;
    if (params.length > 16) return this.c.fallback('function type with more than 16 parameters', null, OBJ);
    const lastDecl = sig.parameters.length ? sig.parameters[sig.parameters.length - 1].valueDeclaration as ts.ParameterDeclaration | undefined : undefined;
    const rest = !!lastDecl && ts.isParameter(lastDecl) && !!lastDecl.dotDotDotToken;
    return rest ? { k: 'fn', params, ret: rc, rest } : { k: 'fn', params, ret: rc };
  }

  // ── records vs shapes ─────────────────────────────────────────────────────────────────────

  recordValueType(t: ts.Type): ts.Type | null {
    // Record<K, V> / Partial<Record<K, V>> / index-signature-only objects
    const al = t.aliasSymbol;
    if (al && this.isLibSymbol(al)) {
      const args = t.aliasTypeArguments ?? [];
      if (al.name === 'Record' && args.length === 2) {
        const k = args[0];
        if (this.isStringOrNumberKey(k)) return args[1];
      }
      if ((al.name === 'Partial' || al.name === 'Readonly' || al.name === 'Required') && args.length === 1) {
        const inner = this.recordValueType(args[0]);
        if (inner) {
          if (al.name === 'Partial') return this.c.undefinedOr(inner);
          return inner;
        }
      }
    }
    const props = this.checker.getPropertiesOfType(t);
    const sidx = this.checker.getIndexInfoOfType(t, ts.IndexKind.String);
    const nidx = this.checker.getIndexInfoOfType(t, ts.IndexKind.Number);
    if ((sidx || nidx) && props.length === 0) return (sidx ?? nidx)!.type;
    // mapped type over a non-keyof constraint: { [K in 'a' | 'b']: V }
    const decl = t.symbol?.declarations?.[0];
    if (decl && ts.isMappedTypeNode(decl) && !this.isLibDecl(decl)) {
      const con = decl.typeParameter.constraint;
      if (con && !(ts.isTypeOperatorNode(con) && con.operator === ts.SyntaxKind.KeyOfKeyword)) {
        // { [K in 'a' | 'b']: V } with one value type for every key → a record
        if (props.length > 0) {
          const t0 = this.checker.getTypeOfSymbol(props[0]);
          if (props.every(p => this.checker.getTypeOfSymbol(p) === t0)) return t0;
        }
      }
      // { [K in keyof Events]?: V } with Events a type parameter: keys unknown → a record
      if (con && ts.isTypeOperatorNode(con) && con.operator === ts.SyntaxKind.KeyOfKeyword && props.length === 0 && decl.type) {
        const kt = this.checker.getTypeAtLocation(con.type);
        if (kt.flags & F.TypeParameter) {
          const vt = this.checker.getTypeAtLocation(decl.type);
          return decl.questionToken ? this.c.undefinedOr(vt) : vt;
        }
      }
    }
    return null;
  }
  private isStringOrNumberKey(k: ts.Type): boolean {
    if (k.flags & (F.String | F.Number | F.StringLiteral | F.NumberLiteral | F.EnumLiteral | F.TemplateLiteral)) return true;
    if (k.isUnion()) return k.types.every(x => this.isStringOrNumberKey(x));
    if (k.flags & F.TypeParameter) return true;
    if (k.flags & F.Index) return true;
    return false;
  }

  private shapeOrRecord(t: ts.Type): CT {
    const rv = this.recordValueType(t);
    if (rv) return { k: 'rec', t: this.ct(rv) };
    const props = this.checker.getPropertiesOfType(t).filter(p => !p.name.startsWith('__@'));
    if (props.length === 0) {
      if (this.checker.getSignaturesOfType(t, ts.SignatureKind.Call).length) return this.sigCt(this.checker.getSignaturesOfType(t, ts.SignatureKind.Call)[0]);
      return OBJ;   // {} / object
    }
    // named alias (type Foo = { … })
    const al = t.aliasSymbol;
    if (al && !this.isLibSymbol(al)) {
      const ut = this.utForAlias(al, t);
      if (ut) {
        const args = (t.aliasTypeArguments ?? []).map(a => this.ct(a));
        return { k: 'user', ut, args: args.slice(0, ut.typeParams.length) };
      }
    }
    return this.shape(t, props);
  }

  // ── user type registry ─────────────────────────────────────────────────────────────────────

  private nsOf(node: ts.Node): string { return this.c.nsOfFile(node.getSourceFile()); }

  uniqueName(ns: string, base: string): string {
    let name = base;
    const reserved = this.c.reservedTypeNames;
    let n = 0;
    while (this.usedNames.has(ns + '.' + name) || reserved.has(name) || this.c.nsSegmentClash(ns, name)) { n++; name = base + '_' + n; }
    this.usedNames.set(ns + '.' + name, 1);
    return name;
  }

  utForDeclared(sym: ts.Symbol): UT | null {
    if (sym.flags & ts.SymbolFlags.Alias) sym = this.checker.getAliasedSymbol(sym);
    const hit = this.bySym.get(sym);
    if (hit) return hit;
    // a mixin has no class of its own: the spec being emitted, else none (mixins.ts)
    if (this.c.mixins.mixinOfSymbol(sym)) return this.c.mixins.current && this.c.mixins.current.ut.sym === sym ? this.c.mixins.current.ut : null;
    const decls = sym.declarations ?? [];
    const cls = decls.find(d => ts.isClassDeclaration(d) || ts.isClassExpression(d)) as ts.ClassLikeDeclaration | undefined;
    const ifc = decls.find(d => ts.isInterfaceDeclaration(d)) as ts.InterfaceDeclaration | undefined;
    const decl = cls ?? ifc;
    if (!decl) return null;
    const declared = this.checker.getDeclaredTypeOfSymbol(sym);
    const tps = (declared as ts.InterfaceType).typeParameters ?? [];
    // script projects: exported classes live in the project's root namespace, like its C# scripts (Compiler.isRootClass)
    const rootClass = !!cls && this.c.isRootClass(cls);
    const ns = rootClass ? this.c.csharpNs() : this.nsOf(decl);
    // (an anonymous class expression is named by its variable: `const Anon = class {}` → Anon, like JS's Anon.name)
    const ownName = cls && ts.isClassExpression(cls) && !cls.name && ts.isVariableDeclaration(cls.parent) && ts.isIdentifier(cls.parent.name) ? cls.parent.name.text : sym.name;
    const uname = this.uniqueName(ns, csId(ownName));
    if (rootClass && uname !== csId(sym.name)) this.c.error(`two exported classes are named '${sym.name}': script classes share the project's C# namespace ${ns}`, cls!.name ?? cls!);
    const ut: UT = {
      id: newUtId(), kind: cls ? 'class' : 'iface', name: uname, ns, typeParams: tps.map(tp => this.tpName(tp)),
      decl, tsType: declared, sym, edgesOut: new Set(), edgesIn: new Set(), file: decl.getSourceFile(),
    };
    this.bySym.set(sym, ut);
    this.register(ut);
    if (tps.length) ut.tpConstraints = tps.map(tp => this.tpConstraint(tp));
    if (cls) {
      ut.abstract = !!ts.getCombinedModifierFlags(cls as ts.Declaration) && (ts.getCombinedModifierFlags(cls as ts.Declaration) & ts.ModifierFlags.Abstract) !== 0;
      this.c.classesToEmit.add(ut);
      // base class
      // (`class Player extends Ticking(Named(Entity))`: the mixin application's spec — mixins.ts)
      const extExpr = cls.heritageClauses?.find(h => h.token === ts.SyntaxKind.ExtendsKeyword)?.types[0]?.expression;
      const viaMixin = extExpr && (ts.isCallExpression(extExpr) || ts.isIdentifier(extExpr)) ? this.c.mixins.classOf(extExpr) : null;
      const mixinBase = viaMixin && this.c.mixins.ofUt(viaMixin) ? viaMixin : null;
      const bases = mixinBase ? [] : (declared as ts.InterfaceType).symbol ? this.checker.getBaseTypes(declared as ts.InterfaceType) : [];
      ut.baseClass = mixinBase ? { ut: mixinBase, args: [] } : null;
      if (mixinBase?.isErrorClass) ut.isErrorClass = true;
      for (const b of bases) {
        if (b.symbol && b.symbol.flags & ts.SymbolFlags.Class && !this.isLibSymbol(b.symbol)) {
          const bct = this.ct(b);
          if (bct.k === 'user') ut.baseClass = { ut: bct.ut, args: bct.args };
        } else if (b.symbol && this.isLibSymbol(b.symbol) && /Error$/.test(b.symbol.name)) {
          ut.isErrorClass = true;
        } else if (b.symbol && this.isLibSymbol(b.symbol) && b.symbol.flags & ts.SymbolFlags.Class) {
          // a three / DOM class (`class InkRenderPass extends Pass`): the C# class derives from the engine class
          const bct = this.ct(b);
          if (bct.k === 'clr') ut.clrBase = bct;
        }
      }
      if (ut.baseClass?.ut.isErrorClass) ut.isErrorClass = true;
      // implements clauses → edges
      for (const h of cls.heritageClauses ?? []) {
        if (h.token !== ts.SyntaxKind.ImplementsKeyword) continue;
        for (const e of h.types) {
          const it = this.ct(this.checker.getTypeAtLocation(e));
          if (it.k === 'user' && it.ut.kind !== 'class') this.addEdge(ut, it.ut, it.args);
        }
      }
    } else {
      // interface extends → edges
      for (const b of this.checker.getBaseTypes(declared as ts.InterfaceType)) {
        const bct = this.ct(b);
        if (bct.k === 'user' && bct.ut !== ut) this.addEdge(ut, bct.ut, bct.args);
      }
      // (a member referring to the interface itself — `fork(): Rng` in `interface Rng` — meets the type while its mapping
      // is in progress: it is this interface, not a dynamic value)
      const prevSelf = this.pendingSelf.get(declared);
      if (!tps.length) this.pendingSelf.set(declared, () => ({ k: 'user', ut, args: [] }));
      try { this.members(ut); }
      finally { if (!tps.length) { if (prevSelf) this.pendingSelf.set(declared, prevSelf); else this.pendingSelf.delete(declared); } }
    }
    return ut;
  }

  private tpConstraint(tp: ts.TypeParameter): CT | null {
    const con = this.checker.getBaseConstraintOfType(tp);
    if (!con || con === tp || con.flags & F.Unknown) return null;
    // a constraint that strings / arrays satisfy (`T extends { length: number }`) cannot be a C# interface
    // constraint: T stays unconstrained and its members are read dynamically
    if (this.checker.isTypeAssignableTo(this.checker.getStringType(), con)) return null;
    const ARRAYISH = new Set(['length', 'slice', 'indexOf', 'includes', 'concat', 'at', 'join', 'map', 'filter', 'forEach', 'push', 'pop']);
    const cps = this.checker.getPropertiesOfType(con);
    if (cps.length && cps.every(p => ARRAYISH.has(p.name)) && !(con.symbol && con.symbol.flags & (ts.SymbolFlags.Interface | ts.SymbolFlags.Class))) return null;
    const c = this.ct(con);
    if (c.k === 'user') { c.ut.forceIface = true; return c; }
    return null;
  }
  /** C# constraint of a type parameter (user interface), marking it as one that must stay an interface. */
  constraintOf(tp: ts.TypeParameter): CT | null { return this.tpConstraint(tp); }

  utForAlias(al: ts.Symbol, t: ts.Type): UT | null {
    const hit = this.bySym.get(al);
    if (hit) return hit;
    const decl = al.declarations?.[0];
    if (!decl || !ts.isTypeAliasDeclaration(decl)) return null;
    const declared = this.checker.getDeclaredTypeOfSymbol(al);
    const tps = decl.typeParameters?.map(tp => this.checker.getTypeAtLocation(tp)) ?? [];
    const ns = this.nsOf(decl);
    const ut: UT = {
      id: newUtId(), kind: 'iface', name: this.uniqueName(ns, csId(al.name)), ns, typeParams: tps.map(tp => this.tpName(tp)),
      decl, tsType: declared, sym: al, edgesOut: new Set(), edgesIn: new Set(), file: decl.getSourceFile(),
    };
    this.bySym.set(al, ut);
    this.register(ut);
    this.members(ut);
    return ut;
  }

  private shape(t: ts.Type, props: ts.Symbol[]): CT {
    try { return this.shapeInner(t, props); }
    finally { this.pendingSelf.delete(t); this.shapeDone.delete(t); }
  }
  private shapeInner(t: ts.Type, props: ts.Symbol[]): CT {
    // a self-reference met while computing the members: create the shape's UT on demand (it gets a unique key)
    const df0 = t.symbol?.declarations?.[0]?.getSourceFile();
    const home0 = df0 && this.c.groupOf.has(df0) ? { group: this.c.groupOf.get(df0)!, ns: this.c.nsOfFile(df0) } : null;
    let selfUt: UT | null = null;
    this.pendingSelf.set(t, () => {
      if (this.shapeDone.has(t)) return this.shapeDone.get(t)!;
      if (!selfUt) {
        const ns = home0 ? home0.ns : this.c.currentNs ?? this.c.rootNs;
        selfUt = { id: newUtId(), kind: 'iface', name: this.uniqueName(ns, 'Obj_' + props.slice(0, 3).map(p => csId(p.name).replace(/^@/, '')).join('_')), ns, typeParams: [], tsType: t, edgesOut: new Set(), edgesIn: new Set() };
      }
      return { k: 'user', ut: selfUt, args: [] };
    });
    // structural key
    const parts: string[] = [];
    try {
    for (const p of props) {
      const pt = this.checker.getTypeOfSymbol(p);
      const opt = (p.flags & ts.SymbolFlags.Optional) ? '?' : '';
      const isMethod = !!p.declarations?.some(d => ts.isMethodSignature(d) || ts.isMethodDeclaration(d));
      const isGet = !!p.declarations?.some(d => (ts.isGetAccessorDeclaration(d) || ts.isSetAccessorDeclaration(d)) && ts.isObjectLiteralExpression(d.parent));
      parts.push(p.name + opt + (isMethod ? '()' : isGet ? '{get}' : '') + ':' + ctKey(this.ct(pt)));
    }
    } finally { }
    if (selfUt) {
      const ut: UT = selfUt;
      const key = (home0 ? home0.group : (this.c.currentGroup ?? '')) + '#self' + ut.id;
      ut.shapeKey = key;
      this.byShape.set(key, ut);
      this.register(ut);
      if (home0) ut.group = home0.group;
      this.shapeDone.set(t, { k: 'user', ut, args: [] });
      this.members(ut);
      return { k: 'user', ut, args: [] };
    }
    // a shape belongs to the module group of the file that declares it (anonymous types declared in a test's file
    // stay in that test's namespace even when first met while emitting something else)
    const df = t.symbol?.declarations?.[0]?.getSourceFile();
    const home = df && this.c.groupOf.has(df) ? { group: this.c.groupOf.get(df)!, ns: this.c.nsOfFile(df) } : null;
    const key = (home ? home.group : (this.c.currentGroup ?? '')) + '#' + [...parts].sort().join(';');
    const hit = this.byShape.get(key);
    const tps: string[] = [];
    const collect = (c: CT) => { if (c.k === 'tp') { if (!tps.includes(c.name)) tps.push(c.name); } };
    for (const p of props) this.walkCt(this.ct(this.checker.getTypeOfSymbol(p)), collect);
    if (hit) return { k: 'user', ut: hit, args: hit.typeParams.map(n => ({ k: 'tp', name: n }) as CT) };
    const ns = home ? home.ns : this.c.currentNs ?? this.c.rootNs;
    const nameBase = 'Obj_' + props.slice(0, 3).map(p => csId(p.name).replace(/^@/, '')).join('_');
    const ut: UT = {
      id: newUtId(), kind: 'iface', name: this.uniqueName(ns, nameBase), ns, typeParams: tps, tsType: t,
      edgesOut: new Set(), edgesIn: new Set(), shapeKey: key,
    };
    this.byShape.set(key, ut);
    this.register(ut);
    if (home) ut.group = home.group;
    this.shapeDone.set(t, { k: 'user', ut, args: tps.map(n => ({ k: 'tp', name: n }) as CT) });
    const saved = this.c.currentGroup;
    if (home && home.group !== saved) { this.resetCache(); this.c.currentGroup = home.group; }
    this.members(ut);   // now, while the shape's module group is set (nested shapes belong to the same group)
    if (home && home.group !== saved) { this.resetCache(); this.c.currentGroup = saved; }
    return { k: 'user', ut, args: tps.map(n => ({ k: 'tp', name: n }) as CT) };
  }

  walkCt(c: CT, f: (c: CT) => void) {
    f(c);
    switch (c.k) {
      case 'nullable': case 'arr': case 'set': case 'rec': case 'promise': case 'iter': this.walkCt(c.t, f); break;
      case 'map': this.walkCt(c.key, f); this.walkCt(c.val, f); break;
      case 'fn': c.params.forEach(p => this.walkCt(p, f)); this.walkCt(c.ret, f); break;
      case 'user': case 'clr': c.args.forEach(a => this.walkCt(a, f)); break;
    }
  }

  private unionIface(t: ts.UnionType, rest: ts.Type[], cts: { k: 'user'; ut: UT; args: CT[] }[]): CT {
    // a common base class that declares every common member → use it
    const key = (this.c.currentGroup ?? '') + '#' + [...new Set(cts.map(ctKey))].sort().join('|');
    let ut = this.byUnion.get(key);
    if (!ut) {
      let ns = this.c.currentNs ?? this.c.rootNs, base = '';
      const al = t.aliasSymbol;
      if (al && !this.isLibSymbol(al) && al.declarations?.[0]) { ns = this.nsOf(al.declarations[0]); base = csId(al.name); }
      else base = 'U_' + cts.slice(0, 3).map(c => c.ut.name).join('_or_');
      ut = {
        id: newUtId(), kind: 'union', name: this.uniqueName(ns, base), ns, typeParams: [], tsType: this.checker.getNonNullableType(t),
        edgesOut: new Set(), edgesIn: new Set(), unionOf: [],
      };
      this.byUnion.set(key, ut);
      this.register(ut);
      for (const c of cts) {
        if (!ut.unionOf!.includes(c.ut)) ut.unionOf!.push(c.ut);
        this.addEdge(c.ut, ut);
      }
      // generic constituents → keep it simple: unions over generic instantiations are not generic themselves
      if (cts.some(c => c.args.some(containsTp))) this.c.fallback('union of generic types', null, OBJ);
      this.members(ut);
    }
    return { k: 'user', ut, args: [] };
  }

  addEdge(from: UT, to: UT, args?: CT[]) {
    if (from === to) return;
    if (to.kind === 'class') return;
    // generic interface: remember the instantiation (only when it is expressible in the implementer's header)
    if (args && to.typeParams.length && !from.edgeArgs?.has(to) && args.every(a => !containsTp(a) || (a.k === 'tp' && from.typeParams.includes(a.name))))
      (from.edgeArgs ??= new Map()).set(to, args);
    if (from.edgesOut.has(to)) return;
    from.edgesOut.add(to);
    to.edgesIn.add(from);
  }

  /** Does `from` implement `to` (transitively through edges / base classes)? */
  implementsUt(from: UT, to: UT, seen = new Set<UT>()): boolean {
    if (from === to) return true;
    if (seen.has(from)) return false;
    seen.add(from);
    for (const e of from.edgesOut) if (this.implementsUt(e, to, seen)) return true;
    if (from.baseClass && this.implementsUt(from.baseClass.ut, to, seen)) return true;
    return false;
  }
  isSubclass(from: UT, to: UT): boolean {
    let u: UT | undefined = from;
    while (u) { if (u === to) return true; u = u.baseClass?.ut; }
    return false;
  }

  // ── members ───────────────────────────────────────────────────────────────────────────────

  /** The engine class every constituent of a union of TS classes derives from (their nearest common one), else null:
   *  `Sprite | Ribbon` (both `extends THREE.Mesh`) → Mesh. */
  unionClrBase(ut: UT): CT | null {
    if (ut.kind !== 'union' || !ut.unionOf?.length) return null;
    const api = this.c.clrApi();
    const bases = ut.unionOf.map(u => { for (let x: UT | undefined = u; x; x = x.baseClass?.ut) if (x.clrBase) return x.clrBase; return undefined; });
    if (bases.some(b => !b || b.k !== 'clr')) return null;
    let common: string | null = (bases[0] as any).name;
    while (common && !bases.every(b => api.derives((b as any).name, common!))) { const b = api.types.get(common)?.base; common = b ? b.replace(/<.*$/, '') : null; }
    return common ? { k: 'clr', name: common, args: [] } : null;
  }

  members(ut: UT): Member[] {
    if (ut.members) return ut.members;
    ut.members = [];
    const t = ut.tsType;
    const props = this.checker.getPropertiesOfType(t).filter(p => !p.name.startsWith('__@') && !(p.flags & ts.SymbolFlags.Prototype));
    const out: Member[] = [];
    // (a union of classes deriving from one engine class: the members they inherit from it are read through the engine
    // binding on the object cast to that class — emit.propAccessCore — not as interface members)
    const ucb = ut.kind === 'union' ? this.unionClrBase(ut) : null;
    for (const p of props) {
      const decls = p.declarations ?? [];
      // class members: skip statics / private-name fields
      if (ut.kind === 'class') continue;
      if (ucb && (this.isLibSymbol(p) || this.isAugmentedMember(p))) continue;
      const pt = this.checker.getTypeOfSymbol(p);
      const isMethod = decls.some(d => ts.isMethodSignature(d) || ts.isMethodDeclaration(d));
      const optional = (p.flags & ts.SymbolFlags.Optional) !== 0;
      let cs = csId(p.name);
      if (cs === ut.name || cs === 'I' + ut.name || cs === ut.name + '_Lit') cs = cs + '_';
      // keys that are not identifiers (`'&': '&amp;'`) can map to the same C# name
      while (out.some(o => o.cs === cs)) cs = cs + '_';
      let mt = this.ct(pt);
      if (optional) mt = nullable(mt);
      const m: Member = { name: p.name, cs, t: mt, optional, readonly: false, tsType: pt, nullKind: this.nullKind(pt) };
      if (decls.some(d => (ts.isGetAccessorDeclaration(d) || ts.isSetAccessorDeclaration(d)) && ts.isObjectLiteralExpression(d.parent)) && !ut.decl) m.accessor = true;
      // a member some Object.defineProperty may turn into an accessor: get / set slots + a stored value
      if (!m.accessor && this.c.isDefinable(p)) (m as any).hybrid = true;
      if (isMethod && !this.c.reassignedMethods().has(p)) {
        const sigs = this.checker.getSignaturesOfType(this.c.nonNullable(pt), ts.SignatureKind.Call);
        if (sigs.length) {
          let f = this.sigCt(sigs[sigs.length - 1]);
          let minArgs = (sigs[sigs.length - 1] as any).minArgumentCount as number;
          if (sigs.length > 1 && f.k === 'fn') {
            // overloads (`on(k: 'tick', fn: (dt: number) => void); on(k: 'draw', fn: (g: Gfx) => void)`): one C# method whose
            // parameters / result are dynamic where the overloads disagree
            const all = sigs.map(sg => this.sigCt(sg)).filter((x): x is { k: 'fn'; params: CT[]; ret: CT } => x.k === 'fn');
            const n = Math.max(...all.map(x => x.params.length));
            const params: CT[] = [];
            for (let i = 0; i < n; i++) {
              const ts_ = all.map(x => x.params[i]);
              const first = ts_.find(x => !!x)!;
              params.push(ts_.every(x => x && ctKey(x) === ctKey(first)) ? first : ts_.some(x => !x) && ts_.filter(x => !!x).every(x => ctKey(x!) === ctKey(first)) ? (isValueType(first) ? nullable(first) : first) : OBJ);
            }
            const r0 = all[0].ret;
            const ret = all.every(x => ctKey(x.ret) === ctKey(r0)) ? r0 : all.every(x => x.ret.k === 'void') ? VOID : OBJ;
            f = { k: 'fn', params, ret };
            minArgs = Math.min(...sigs.map(sg => (sg as any).minArgumentCount as number));
          }
          if (f.k === 'fn') {
            const longest = sigs.reduce((a, b) => b.parameters.length > a.parameters.length ? b : a, sigs[sigs.length - 1]);
            m.method = { params: f.params, ret: f.ret, optional, paramNames: longest.parameters.map(x => csId(x.name)), minArgs };
            m.t = f;
            // a generic method of an interface (`shuffle<T>(arr: T[]): T[]`): a C# generic interface method, so values keep
            // their identity (an array shuffled in place is the caller's array). Unconstrained type parameters only.
            const md = decls.find(d => ts.isMethodSignature(d)) as ts.MethodSignature | undefined;
            if (sigs.length === 1 && !optional && md?.typeParameters?.length && ts.isInterfaceDeclaration(md.parent)) {
              const keep = this.c.csTypeParamIndices(md);
              const names = keep.map(i => csId(md.typeParameters![i].name.text));
              if (keep.length && keep.every(i => !md.typeParameters![i].constraint) && !names.some(n => ut.typeParams.includes(n))) m.method.gen = names;
            }
          }
        }
      }
      // a member whose type mentions type parameters the C# type does not declare (a union over generic members, a shape
      // of a generic function's locals) is typed as object
      const own = m.method?.gen ?? [];
      const foreign = (t: CT): boolean => { let bad = false; this.walkCt(t, x => { if (x.k === 'tp' && !ut.typeParams.includes(x.name) && !own.includes(x.name)) bad = true; }); return bad; };
      if (foreign(m.t)) { m.t = m.method ? m.t : OBJ; if (m.method) { m.method = undefined; m.t = OBJ; } }
      out.push(m);
    }
    ut.members = out;
    return out;
  }

  /** Type-parameter substitution map for a CT user reference. */
  substMap(ut: UT, args: CT[]): Map<string, CT> {
    const m = new Map<string, CT>();
    ut.typeParams.forEach((n, i) => { if (args[i]) m.set(n, args[i]); });
    return m;
  }
}

export { ctText, isValueType };

/** An interface declared inside `declare module '…' { … }` or `declare global { … }` (it merges with a library type). */
export function isAugmentation(d: ts.Node): boolean {
  for (let p: ts.Node | undefined = d.parent; p; p = p.parent) {
    if (ts.isModuleDeclaration(p) && (ts.isStringLiteral(p.name) || (p.flags & ts.NodeFlags.GlobalAugmentation) !== 0)) return true;
    if (ts.isSourceFile(p)) return false;
  }
  return false;
}
