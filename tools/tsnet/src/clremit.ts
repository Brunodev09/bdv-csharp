// Emission against the engine API (see clr.ts): member reads/writes, method and constructor calls with C# overload
// resolution, lib globals (document, window …), static members (THREE.DoubleSide, MathUtils.clamp), object literals
// passed as engine objects, and the conversions between tsnet's JS representations and the engine's C# types.
import ts from 'typescript';
import { type CT, DOUBLE, BOOL, STRING, VOID, OBJ, INT, NULLT, nullable, isValueType, unNull, ctKey, ctEq, ctText } from './model.ts';
import { csStr } from './util.ts';
import type { FnEmitter, E } from './emit.ts';
import { aliasedArgs } from './decls.ts';
import { paren, skipParens, v8Text } from './emit.ts';
import { type ClrApi, type ClrMember, type ClrParam, type TT, parseTT, ttCt, keyOf, declKey, clrListEl, clrDictVal, originOf, RENAMES, NPM_MODULES, npmPackageOf, DYNAMIC_HINTS, clrTypeOf, substText, bdvFullName } from './clr.ts';

const SK = ts.SyntaxKind;
const CS_KW = new Set(`abstract as base bool break byte case catch char checked class const continue decimal default delegate do double else enum event explicit extern false finally fixed float for foreach goto if implicit in int interface internal is lock long namespace new null object operator out override params private protected public readonly ref return sbyte sealed short sizeof stackalloc static string struct switch this throw true try typeof uint ulong unchecked unsafe ushort using virtual void volatile while`.split(/\s+/));
export function clrId(n: string) { return CS_KW.has(n) ? '@' + n : n; }
const NUMERIC_CLR = new Set(['float', 'long', 'ulong', 'uint', 'short', 'ushort', 'byte', 'sbyte', 'decimal']);
const INF = 1e9;
/** Engine data classes a TS object shape may become (its generated class derives from it). */
export const STRUCTURAL_BASES = new Set(['BdvEngine.Three.Uniform', 'BdvEngine.Three.HSL', 'BdvEngine.Three.Vector2', 'BdvEngine.Three.Vector3', 'BdvEngine.Three.Vector4']);

type Arg =
  | { kind: 'expr'; node: ts.Expression; e: E }
  | { kind: 'lambda'; node: ts.ArrowFunction | ts.FunctionExpression; n: number; ps: CT[] }
  | { kind: 'obj'; node: ts.ObjectLiteralExpression }
  | { kind: 'arr'; node: ts.ArrayLiteralExpression }
  | { kind: 'null'; node: ts.Expression }
  | { kind: 'undef'; node: ts.Expression }
  | { kind: 'spread'; node: ts.SpreadElement; e: E };

interface Pick { m: { ps: ClrParam[]; gen?: string[]; genCons?: string[][]; ret?: string; owner?: string; name?: string; st?: boolean; ext?: boolean }; gmap: Map<string, CT>; cost: number; expanded: boolean }

export class ClrEmit {
  e: FnEmitter;
  constructor(e: FnEmitter) { this.e = e; }
  get c() { return this.e.c; }
  get api(): ClrApi { return this.c.clrApi(); }
  get checker() { return this.e.checker; }

  ct(s: string, gmap?: Map<string, CT>): CT { return ttCt(this.api, parseTT(s), gmap); }
  /** CT of a member's type, with `dynamic` members read as the type they really hold. */
  memberCt(m: ClrMember, gmap?: Map<string, CT>): CT {
    if (m.t === 'dynamic') {
      const h = DYNAMIC_HINTS[m.owner + '.' + m.name];
      if (h && h !== 'dynamic') return this.ct(h);
      return OBJ;
    }
    return this.ct(substText(m.t!, m.sub), gmap);
  }
  /** A member's signature with its inheritance substitution applied (parameter / return type strings). */
  bound(m: ClrMember): ClrMember {
    if (!m.sub) return m;
    return { ...m, t: m.t && substText(m.t, m.sub), ret: m.ret && substText(m.ret, m.sub), ps: m.ps?.map(p => ({ ...p, t: substText(p.t, m.sub) })), sub: undefined };
  }
  fullOf(t: CT): string | null {
    if (t.k === 'clr') return t.name === '[]' ? null : (t.args.length ? t.name + '`' + t.args.length : t.name);
    if (t.k === 'ext' && t.name.startsWith('BdvEngine.Three.')) return t.name;   // typed arrays
    return null;
  }
  /** C# type arguments of a generic engine type reference (for member signatures mentioning T). */
  typeArgMap(t: CT): Map<string, CT> {
    const m = new Map<string, CT>();
    if (t.k !== 'clr' || !t.args.length) return m;
    const ti = this.api.types.get(this.fullOf(t)!);
    ti?.gen?.forEach((g, i) => { if (t.args[i]) m.set(g, t.args[i]); });
    return m;
  }

  // ════════════════════════════════════════════════════════════════════════════════════════════
  //  TS types → engine types
  // ════════════════════════════════════════════════════════════════════════════════════════════

  typeOf(t: ts.Type, sym: ts.Symbol | undefined): CT | null { return clrTypeOf(this.c, t, sym); }

  // ════════════════════════════════════════════════════════════════════════════════════════════
  //  lib values: globals, statics, classes, namespaces
  // ════════════════════════════════════════════════════════════════════════════════════════════

  /** A lib (three / lib.dom) value symbol used as an expression. */
  libValue(sym: ts.Symbol, node: ts.Node): E | null {
    if (sym.flags & ts.SymbolFlags.Alias) { try { const a = this.checker.getAliasedSymbol(sym); if (a && !(a.flags & ts.SymbolFlags.Alias)) return this.libValueNs(a, sym.name, node) ?? this.libValue(a, node); } catch { } }
    const decl = sym.valueDeclaration ?? sym.declarations?.[0];
    const origin = originOf(this.c, decl);
    if (origin === 'bdv') return this.bdvValue(sym, decl!, node);
    if (origin === 'npm') {
      // an export of an npm package the engine implements (NPM_MODULES): the engine class's static member
      const owner = NPM_MODULES[npmPackageOf(decl!.getSourceFile().fileName)!];
      const ms = this.api.members(owner, sym.name).filter(m => m.st);
      if (ms.length && ms[0].k === 'method') return { c: `global::${owner}.${clrId(sym.name)}`, t: { k: 'ext', name: '__clrmethod' }, clrMethod: { owner, name: sym.name, recv: null } };
      if (ms.length) return this.memberRead(`global::${owner}`, ms[0], sym.name);
      return this.gapUndefined(`npm export '${sym.name}' has no engine member (looked in ${shortName(owner)})`, node, 'global', sym.name);
    }
    if (origin !== 'three' && origin !== 'dom') return null;
    const name = sym.name;
    if (decl && (ts.isNamespaceExport(decl) || ts.isSourceFile(decl))) return this.libValueNs(sym, name, node);
    // a class (three `declare class`, lib.dom `declare var X: { prototype: X; new(): X }`)
    if (sym.flags & ts.SymbolFlags.Class || (origin === 'dom' && sym.flags & ts.SymbolFlags.Interface && sym.flags & ts.SymbolFlags.Variable)) {
      const t = this.typeOf(this.checker.getDeclaredTypeOfSymbol(sym), sym);
      if (t && t.k === 'clr') return this.classValue(t);
      if (origin === 'dom' && RENAMES[name]) return this.classValue({ k: 'clr', name: RENAMES[name], args: [] });
    }
    // a namespace (`export * as MathUtils from …`): its static class
    if (sym.flags & (ts.SymbolFlags.ValueModule | ts.SymbolFlags.NamespaceModule)) {
      const full = this.api.find(name, origin);
      if (full && this.api.types.get(full)?.static) return this.classValue({ k: 'clr', name: full, args: [] });
      return this.gapUndefined(`namespace '${name}' has no engine static class`, node, 'global', name);
    }
    if (origin === 'dom') return this.domGlobal(name, node);
    // `export const MathUtils: { … }`: the engine's static class of that name
    if (sym.flags & ts.SymbolFlags.Variable) {
      const sc = this.api.find(name, 'three');
      if (sc && this.api.types.get(sc)?.static) return this.classValue({ k: 'clr', name: sc, args: [] });
    }
    // three: a free function / constant of a module file → static member of the class named like the file, or THREE
    const owners = this.ownersFor(decl!);
    for (const o of owners) {
      const ms = this.api.members(o, name).filter(m => m.st);
      if (!ms.length) continue;
      if (ms[0].k === 'method') return { c: `global::${o}.${clrId(name)}`, t: { k: 'ext', name: '__clrmethod' }, clrMethod: { owner: o, name, recv: null } };
      return this.memberRead(`global::${o}`, ms[0], name);
    }
    return this.gapUndefined(`three export '${name}' has no engine member (looked in ${owners.map(shortName).join(', ')})`, node, 'global', name);
  }

  /** A graceful gap whose value is undefined (a namespace / export / declaration the engine lacks, read as a value):
   *  member reads throw JS's `Cannot read properties of undefined`, calls `X is not a function` — when they run. */
  gapUndefined(msg: string, node: ts.Node, kind: string, member: string): E {
    const site = this.c.gap(msg, node, { kind, member, text: v8Text(node) });
    if (!site) return { c: 'null', t: OBJ };
    return { c: `global::BdvEngine.Js.JsGaps.Undefined(${site})`, t: OBJ, gap: { site, text: v8Text(node) } };
  }

  /** A graceful gap read as a dynamic member of `recvObj` (object-typed receiver code): the value JS code stored there
   *  (an expando), a member found by reflection, else undefined; written, an expando; called, `JsGaps.CallMethod`. */
  gapGet(msg: string, node: ts.Node, recvObj: string, name: string, member: string, kind = 'member'): E | null {
    const text = v8Text(node);
    const site = this.c.gap(msg, node, { kind, member, text });
    if (!site) return null;
    const ob = `(object)global::BdvEngine.Js.JsGaps.At(${site}, ${recvObj})`;
    const key = csStr(name);
    const gap = { site, text, recv: recvObj, name };
    // (a dynamic value whatever TS says it is: a missing `boolean` member prints undefined, not false — the uses convert it)
    return { c: `global::BdvEngine.Js.JsDyn.Get(${ob}, ${key})`, t: OBJ, dynProp: true, slot: { obj: ob, key }, gap };
  }

  /** A value of bdv.d.ts / csharp.d.ts (script projects): a class or enum (statics, `new`, `instanceof`), a namespace
   *  (`Gui.Button`: resolved by the property access). Decorator functions are compile-time only. */
  bdvValue(sym: ts.Symbol, decl: ts.Node, node: ts.Node): E | null {
    if (sym.flags & (ts.SymbolFlags.Class | ts.SymbolFlags.Enum | ts.SymbolFlags.Interface)) {
      const declared = this.checker.getDeclaredTypeOfSymbol(sym);
      const t = sym.flags & ts.SymbolFlags.Enum ? this.c.types.bdvEnum(declared) : this.typeOf(declared, sym);
      if (t && t.k === 'clr') return this.classValue(t.args.length ? t : { ...t });
      // a generic class used without type arguments as a value (`Out`): its open name never appears in C# code
      const full = bdvFullName(this.c, decl, sym.name, (decl as ts.ClassDeclaration).typeParameters?.length ?? 0);
      if (full) return this.classValue({ k: 'clr', name: full.replace(/`\d+$/, ''), args: [] });
    }
    if (sym.flags & (ts.SymbolFlags.ValueModule | ts.SymbolFlags.NamespaceModule)) return { c: '', t: { k: 'ext', name: '__bdvns' }, bdvNs: sym };
    if (sym.flags & ts.SymbolFlags.Function) { this.c.error(`'${sym.name}' (a decorator) is only usable as a decorator: @${sym.name}`, node); return { c: 'null', t: OBJ }; }
    return this.gapUndefined(`'${sym.name}' of the engine declarations has no C# value`, node, 'global', sym.name);
  }

  /** `export * as MathUtils from './math/MathUtils.js'` → the static class MathUtils. */
  libValueNs(sym: ts.Symbol, name: string, node: ts.Node): E | null {
    const decl = sym.valueDeclaration ?? sym.declarations?.[0];
    if (!decl || !(ts.isSourceFile(decl) || ts.isNamespaceExport(decl))) return null;
    if (originOf(this.c, decl) !== 'three') return null;
    let nm = /^["']/.test(name) || name.includes('/') ? (ts.isSourceFile(decl) ? decl.fileName.split('/').pop()!.replace(/\.d\.ts$/, '') : name) : name;
    // the `three` package itself (`import * as THREE from 'three'` used as a value, `export { THREE }`): the THREE class
    if (/^(three\.module|three\.core|three|Three)$/i.test(nm) || name === '"three"') nm = 'THREE';
    const full = this.api.find(nm, 'three');
    if (full && this.api.types.get(full)?.static) return this.classValue({ k: 'clr', name: full, args: [] });
    return this.gapUndefined(`namespace '${nm}' has no engine static class`, node, 'global', nm);
  }

  /** An engine class used as a value: statics / `new` / `instanceof` use `clrType`; as a JS value it is its System.Type
   *  (`const AC = window.AudioContext; if (AC) new AC()` → `new AudioContext()`). */
  classValue(t: CT): E { return { c: `typeof(${ctText(t)})`, t: { k: 'ext', name: '__clrtype', args: [t] }, clrType: t }; }

  ownersFor(decl: ts.Node): string[] {
    const base = decl.getSourceFile().fileName.replace(/\\/g, '/').split('/').pop()!.replace(/\.d\.ts$/, '').replace(/\.js$/, '');
    const out: string[] = [];
    const f = this.api.find(base, 'three');
    if (f) out.push(f);
    out.push('BdvEngine.Three.THREE');
    return out;
  }

  /** A lib.dom global: a static member of BdvEngine.Dom.DOM, else a member of `window`. */
  domGlobal(name: string, node: ts.Node): E {
    const ms = this.api.members('BdvEngine.Dom.DOM', name).filter(m => m.st);
    if (ms.length) {
      if (ms[0].k === 'method') return { c: `global::BdvEngine.Dom.DOM.${clrId(name)}`, t: { k: 'ext', name: '__clrmethod' }, clrMethod: { owner: 'BdvEngine.Dom.DOM', name, recv: null } };
      return this.memberRead('global::BdvEngine.Dom.DOM', ms[0], name);
    }
    const wm = this.api.members('BdvEngine.Dom.Window', name).filter(m => !m.st);
    if (wm.length) {
      const recv = 'global::BdvEngine.Dom.DOM.window';
      if (wm[0].k === 'method') return { c: `${recv}.${clrId(name)}`, t: { k: 'ext', name: '__clrmethod' }, clrMethod: { owner: 'BdvEngine.Dom.Window', name, recv } };
      return this.memberRead(recv, wm[0], name);
    }
    if (name === 'self' || name === 'globalThis') return this.domGlobal('window', node);
    // (a property of the global object at run time — a polyfill the page set — else undefined)
    return this.gapGet(`global '${name}' is not in the engine (BdvEngine.Dom.DOM / Window)`, node, '(object)global::BdvEngine.Dom.DOM.window', name, name, 'global')
      ?? { c: 'null', t: OBJ };
  }

  memberRead(recv: string, m: ClrMember, name: string, gmap?: Map<string, CT>, recvT?: CT | null): E {
    const t = this.memberCt(m, gmap);
    if (m.extOf) return { c: `global::${m.extOf}.get_${name}(${recv})`, t };   // (C# 14 extension property: read-only here)
    const code = `${recv}.${clrId(name)}`;
    if (m.t === 'dynamic') {
      // read as object (a C# `dynamic` expression would turn every use into a runtime-bound call)
      const h = DYNAMIC_HINTS[m.owner + '.' + m.name];
      if (h && h !== 'dynamic') return { c: `((${ctText(t)})(object)${code})`, t, lv: m.ro ? undefined : code };
      return { c: `((object)${code})`, t: OBJ, lv: m.ro ? undefined : code, clrDyn: true };
    }
    const r: E = { c: code, t, lv: m.ro || m.const ? undefined : code, clrRo: m.ro || m.const ? shortName(m.owner ?? '') + '.' + name : undefined };
    // a struct read from a property (`node.Position`): a copy — a member written through it is written back
    if (m.k === 'prop' && !m.ro && t.k === 'clr' && t.value && this.api.types.get(t.name)?.kind === 'struct') r.propRead = { recv, recvT: recvT ?? null, member: name };
    return r;
  }

  // ════════════════════════════════════════════════════════════════════════════════════════════
  //  member access
  // ════════════════════════════════════════════════════════════════════════════════════════════

  /** Receiver code and engine type: the TS type at the node narrows (`if (o instanceof Mesh) o.geometry`). */
  recv(o: E, objNode: ts.Expression | null): { code: string; t: CT } {
    let t = unNull(o.t);
    let code = o.c;
    if (o.t.k === 'nullable') code = `(${o.c}).Value`;
    if (objNode && t.k === 'clr') {
      const tsT = unNull(this.e.ct(this.e.typeAt(objNode)));
      if (tsT.k === 'clr' && !ctEq(tsT, t)) {
        const a = this.fullOf(tsT), b = this.fullOf(t);
        if (a && b && a !== b && this.api.derives(a, b)) { code = `((${ctText(tsT)})${paren(code)})`; t = tsT; }
      }
    }
    return { code: paren(code), t };
  }

  /** `o.name` on an engine object. */
  get(o: E, objNode: ts.Expression | null, name: string, node: ts.Node): E {
    if (o.clrType) return this.staticGet(o.clrType, name, node);
    if (o.clrProto) {
      // `Material.prototype.onBeforeCompile`: the default an instance starts with (the engine's field initial value)
      const pm = this.api.members(o.clrProto, name).find(m => !m.st && (m.k === 'field' || m.k === 'prop'));
      if (pm) { const mt = this.memberCt(pm); return { c: `default(${ctText(mt)})`, t: mt }; }
      return this.gapUndefined(`${shortName(o.clrProto)}.prototype.${name} (only fields / properties have a prototype default)`, node, 'member', `${shortName(o.clrProto)}.prototype.${name}`);
    }
    // a member the value's own engine type has needs no cast to the TS-narrowed type (`(o as Mesh).isMesh` on a Group
    // must read false, not throw); otherwise cast to the narrowed type
    const own = unNull(o.t);
    const ownFull = this.fullOf(own);
    const onOwn = !!ownFull && this.api.members(ownFull, name).some(m => !m.st);
    const r = onOwn ? { code: paren(o.t.k === 'nullable' ? `(${o.c}).Value` : o.c), t: own } : this.recv(o, objNode);
    if (!onOwn && !ctEq(r.t, own) && own.k === 'clr' && r.t.k === 'clr') {
      // a member of the narrowed type only: JS reads undefined when the object is not one (`(m as
      // MeshStandardMaterial).isMeshStandardMaterial` on a MeshBasicMaterial) — a type test, not a throwing cast
      const pm = this.api.members(this.fullOf(r.t)!, name).find(m => !m.st && (m.k === 'field' || m.k === 'prop'));
      const adapted = name === 'material' && this.api.members(this.fullOf(r.t)!, 'materials').length > 0;
      // (`(c as THREE.Mesh).material` on any child — a LineSegments has a material too): read by name, no throwing cast
      if (pm && adapted) {
        const ob = `(object)${paren(o.t.k === 'nullable' ? `(${o.c}).Value` : o.c)}`;
        return { c: `global::BdvEngine.Js.JsDyn.Get(${ob}, ${csStr(name)})`, t: OBJ, clrDyn: true, dynSlot: { obj: ob, key: csStr(name) } };
      }
      if (pm && pm.t !== 'dynamic' && !adapted) {
        const mt = this.memberCt(pm, this.typeArgMap(r.t));
        const v = this.e.tmp('nv');
        const read = `(${paren(o.t.k === 'nullable' ? `(${o.c}).Value` : o.c)} is ${ctText(r.t)} ${v} ? ${isValueType(mt) ? `(${ctText(nullable(mt))})` : ''}${v}.${clrId(name)} : ${this.e.defaultNull(nullable(mt))})`;
        return { c: read, t: nullable(mt), lv: pm.ro || pm.const ? undefined : `${r.code}.${clrId(name)}`, lvT: mt, clrRo: pm.ro || pm.const ? shortName(pm.owner ?? '') + '.' + name : undefined };
      }
    }
    // T[] / List<T> / IList<T>: JS array members
    const el = clrListEl(r.t);
    if (el) {
      if (name === 'length') return { c: `(double)global::BdvEngine.Js.JsClr.Count(${r.code})`, t: DOUBLE, matSet: (v: string) => `global::BdvEngine.Js.JsClr.SetCount(${r.code}, ${v})` };
      // (a JS array member read on a copy; called, JsGaps.CallMethod runs it on a JS copy too)
      return this.gapGet(`member '${name}' of the engine list ${this.e.desc(r.t)}`, node, `(object)${r.code}`, name, `${this.e.desc(r.t)}.${name}`)
        ?? { c: 'null', t: OBJ };
    }
    const full = this.fullOf(r.t);
    if (!full) return this.gapGet(`member '${name}' of ${this.e.desc(r.t)}`, node, `(object)${r.code}`, name, `${this.e.desc(r.t)}.${name}`) ?? { c: 'null', t: OBJ };
    const gm = this.typeArgMap(r.t);
    const ms = this.api.members(full, name).filter(m => !m.st);
    const prop = ms.find(m => m.k === 'field' || m.k === 'prop');
    // three's `mesh.material: Material | Material[]`: the engine keeps arrays in `materials`
    if (prop && name === 'material' && this.api.members(full, 'materials').length) {
      const tsT = this.e.ct(this.e.typeAt(node));
      const ut0 = unNull(tsT);
      // (a TS material class — `Mesh<PlaneGeometry, SpriteMaterial>` — is the engine material itself: cast)
      if (ut0.k === 'user' && ut0.ut.kind === 'class' && this.userDerives(ut0, { k: 'clr', name: 'BdvEngine.Three.Material', args: [] })) {
        const rd = this.memberRead(r.code, prop, name, gm, r.t);
        return { ...rd, c: `((${ctText(ut0)})${paren(rd.c)})`, t: ut0 };
      }
      if (unNull(tsT).k !== 'clr') {
        const recv = r.code;
        return { c: `global::BdvEngine.Js.JsClr.MaterialOf(${recv})`, t: OBJ, clrDyn: true, matSet: (v: string) => `global::BdvEngine.Js.JsClr.SetMaterial(${recv}, ${v})` };
      }
    }
    if (prop) {
      const rd = this.memberRead(r.code, prop, name, gm, r.t);
      // a nullable engine delegate three declares as a method (`material.onBeforeCompile`, an empty function by default):
      // read as a no-op when unset (`const prev = m.onBeforeCompile; …; prev.call(m, shader)`)
      const ft = unNull(rd.t);
      if (ft.k === 'fn' && ts.isPropertyAccessExpression(node) && !rd.clrDyn) {
        const ps = this.e.symOf(node.name);
        if (ps && !(ps.flags & ts.SymbolFlags.Optional) && ps.declarations?.some(d => ts.isMethodSignature(d) || ts.isMethodDeclaration(d))) {
          const f = ft as { k: 'fn'; params: CT[]; ret: CT };
          const noop = `((${ctText(f)})((${f.params.map((_, i) => '_n' + i).join(', ')}) => ${f.ret.k === 'void' ? '{ }' : `default(${ctText(f.ret)})`}))`;
          return { ...rd, c: `(${rd.c} ?? ${noop})`, t: ft };
        }
      }
      return rd;
    }
    const meth = ms.find(m => m.k === 'method');
    if (meth) return { c: `${r.code}.${clrId(name)}`, t: { k: 'ext', name: '__clrmethod' }, clrMethod: { owner: full, name, recv: r.code, recvT: r.t } };
    // a typed array's length
    if (r.t.k === 'ext') { if (name === 'length') return { c: `(double)${r.code}.length`, t: DOUBLE }; }
    // dictionary-like engine types: a missing key reads undefined
    const dv = full === 'BdvEngine.Three.Uniforms' ? null : clrDictVal(this.api, r.t);
    if (dv) return { c: `global::BdvEngine.Js.JsClr.DictGet<${ctText(dv)}>((global::System.Collections.Generic.IDictionary<string, ${ctText(dv)}>)${r.code}, ${csStr(name)})`, t: dv, lv: `${r.code}[${csStr(name)}]` };
    const idx = this.api.members(full, '[]').find(m => m.ps?.length === 1 && m.ps[0].t === 'string');
    if (idx) {
      const t = this.memberCt(idx, gm);
      const ti = this.api.types.get(full);
      const read = full === 'BdvEngine.Three.Uniforms' ? `global::BdvEngine.Js.JsClr.UniformGet(${r.code}, ${csStr(name)})` : `${r.code}[${csStr(name)}]`;
      if (ti?.dynamicObject || full === 'BdvEngine.Three.Uniforms') return { c: read, t, lv: idx.ro ? undefined : `${r.code}[${csStr(name)}]` };
      return { c: read, t, lv: idx.ro ? undefined : `${r.code}[${csStr(name)}]` };
    }
    const ext = this.extMethods(full, name);
    if (ext.length) return { c: `global::${ext[0].owner}.${clrId(name)}`, t: { k: 'ext', name: '__clrmethod' }, clrMethod: { owner: full, name, recv: r.code, recvT: r.t } };
    if (this.api.types.get(full)?.dynamicObject) return { c: `global::BdvEngine.Js.JsDyn.Get((object)${r.code}, ${csStr(name)})`, t: OBJ, clrDyn: true, lv: undefined, dynSlot: { obj: `(object)${r.code}`, key: csStr(name) } };
    // a lib class read off the global object (`window.AudioContext`): the class value
    if (ts.isPropertyAccessExpression(node)) {
      const ps = this.checker.getSymbolAtLocation(node.name);
      if (ps && this.c.types.isLibSymbol(ps) && ps.flags & ts.SymbolFlags.Variable) { const lv = this.libValue(ps, node); if (lv && lv.clrType) return lv; }
    }
    // a member every constituent of a union of engine types has (`(input | select).value`): dispatch on the type
    if (objNode) {
      const u = this.unionDispatch(r.code, objNode, name, node);
      if (u) return u;
    }
    // a named C# tuple (three's `geometry.parameters`: `(double width, double height, …)`): C# resolves the element
    // name from the member's declared type; the TS type says what it is
    if (full.startsWith('System.ValueTuple') && ts.isPropertyAccessExpression(node)) {
      // by position: the element's index among the TS type's properties (the engine ports three's `parameters` objects
      // as tuples in the same order; a nullable / converted receiver has lost the C# element names)
      const t = this.e.ct(this.e.typeAt(node));
      const props = this.checker.getPropertiesOfType(this.c.nonNullable(this.e.typeAt(node.expression))).map(p => p.name);
      const i = props.indexOf(name);
      const el = i >= 0 && i < 7 ? `Item${i + 1}` : clrId(name);
      return { c: `global::BdvEngine.Js.JsDyn.Coerce<${ctText(t)}>((object)(${r.code}.${el}))`, t };
    }
    // a member a user interface adds to the engine class it extends (types.builtinBase: `interface SlashMesh extends
    // THREE.Mesh { trail: number[] }`): an expando property of the engine object, read / written dynamically
    if (objNode && this.c.types.isBuiltinExtra(this.e.typeAt(objNode), name)) {
      this.c.fallback('member a user interface adds to an engine class', node, 0);
      const ob = `(object)${r.code}`;
      const t = this.e.ct(this.e.typeAt(node));
      if (t.k === 'double' || t.k === 'string' || t.k === 'bool') return { c: `global::BdvEngine.Js.JsDyn.Coerce<${ctText(t)}>(global::BdvEngine.Js.JsDyn.Get(${ob}, ${csStr(name)}))`, t, dynProp: true, slot: { obj: ob, key: csStr(name) } };
      return { c: `global::BdvEngine.Js.JsDyn.Get(${ob}, ${csStr(name)})`, t: OBJ, dynProp: true, slot: { obj: ob, key: csStr(name) }, v8: v8Text(node) };
    }
    return this.gapGet(`${shortName(full)}.${name} is missing`, node, `(object)${r.code}`, name, `${shortName(full)}.${name}`)
      ?? { c: `default(object) /* ${shortName(full)}.${name} */`, t: OBJ };
  }

  unionDispatch(code: string, objNode: ts.Expression, name: string, node: ts.Node): E | null {
    const tsT = this.c.nonNullable(this.e.typeAt(objNode));
    if (!tsT.isUnion()) return null;
    const arms: { t: CT; m: ClrMember }[] = [];
    for (const m of tsT.types) {
      const ct = this.e.ct(m);
      const f = this.fullOf(ct);
      const mm = f ? this.api.members(f, name).find(x => !x.st && (x.k === 'field' || x.k === 'prop')) : undefined;
      if (!mm) return null;
      arms.push({ t: ct, m: mm });
    }
    const cts = arms.map(a => this.memberCt(a.m));
    const R = cts.every(x => ctEq(x, cts[0])) ? cts[0] : OBJ;
    const v = this.e.tmp('u');
    let expr = `${this.e.defaultNull(R)}`;
    for (let i = arms.length - 1; i >= 0; i--) {
      const vi = v + i;
      expr = `(${code} is ${ctText(arms[i].t)} ${vi} ? ${this.e.castTo(this.e.conv({ c: `${vi}.${clrId(name)}`, t: cts[i] }, R, node), R)} : ${expr})`;
    }
    return { c: expr, t: R };
  }

  staticGet(t: CT, name: string, node: ts.Node): E {
    const full = this.fullOf(t)!;
    if (name === 'prototype') return { c: 'null', t: OBJ, clrProto: full };
    // an engine enum's member (`ProcessMode.Always`)
    const eti = this.api.types.get(full);
    if (eti?.kind === 'enum' && eti.values && Object.hasOwn(eti.values, name)) return { c: `${ctText(t)}.${clrId(name)}`, t: { k: 'clr', name: full, args: [], value: true } };
    const ms = this.api.members(full, name).filter(m => m.st);
    if (!ms.length) {
      const nested = this.api.types.get(full + '.' + name);
      if (nested) return this.classValue({ k: 'clr', name: full + '.' + name, args: [] });
      return this.gapGet(`static ${shortName(full)}.${name} is missing`, node, `(object)typeof(${ctText(t)})`, name, `${shortName(full)}.${name}`)
        ?? { c: 'null', t: OBJ };
    }
    if (ms[0].k === 'method') return { c: `${ctText(t)}.${clrId(name)}`, t: { k: 'ext', name: '__clrmethod' }, clrMethod: { owner: full, name, recv: null } };
    return this.memberRead(ctText(t), ms[0], name);
  }

  extMethods(full: string, name: string): ClrMember[] {
    return (this.api.ext.get(name) ?? []).filter(m => {
      const p0 = m.ps?.[0];
      if (!p0) return false;
      // `static T Class<T>(this T b, …) where T : Box`: any receiver satisfying T's constraint
      const gi = m.gen?.indexOf(p0.t) ?? -1;
      if (gi >= 0) return (m.genCons?.[gi] ?? []).some(c => this.api.derives(full, declKey(c)));
      const k = declKey(p0.t);
      return this.api.derives(full, k);
    });
  }

  /** Element type of an engine type implementing IList<T> / IReadOnlyList<T> (NodeList<T>), else null. */
  engineListEl(t: CT): CT | null {
    const full = this.fullOf(t);
    const ti = full ? this.api.types.get(full) : undefined;
    for (const i of ti?.ifaces ?? []) {
      const it = parseTT(i);
      if ((it.name === 'System.Collections.Generic.IList' || it.name === 'System.Collections.Generic.IReadOnlyList') && it.args.length === 1) return ttCt(this.api, it.args[0], this.typeArgMap(t));
    }
    return null;
  }

  /** Let a TS shape's generated class derive from engine data class `to` (STRUCTURAL_BASES): true when it does. */
  markBase(f: CT, to: CT): boolean {
    if (f.k !== 'user' || to.k !== 'clr' || !STRUCTURAL_BASES.has(to.name) || f.ut.kind !== 'iface' || f.args.length) return false;
    const ok = this.c.types.members(f.ut).every(m => !m.method && this.api.members(to.name, m.name).some(x => !x.st && (x.k === 'field' || x.k === 'prop') && !x.ro));
    if (!ok || (f.ut.clrBase && !ctEq(f.ut.clrBase, to))) return false;
    f.ut.clrBase = to;
    return true;
  }

  /** Does user class `u` derive from engine type `to` (its engine base class, through user base classes)? */
  /** Does the engine type have an instance member `name` (field, property, method, extension method)? */
  hasMember(t: CT, name: string): boolean {
    const full = this.fullOf(t);
    return !!full && (this.api.members(full, name).some(m => !m.st) || this.extMethods(full, name).length > 0);
  }
  /** Is `name` an instance field / property of the engine type (not a C# method)? */
  isPropMember(t: CT, name: string): boolean {
    const full = this.fullOf(t);
    return !!full && this.api.members(full, name).some(m => !m.st && (m.k === 'field' || m.k === 'prop'));
  }
  /** Is `name` a `dynamic`-typed instance member of the engine type (material.uniforms, userData …)? */
  isDynamicMember(t: CT, name: string): boolean {
    const full = this.fullOf(t);
    return !!full && this.api.members(full, name).some(m => !m.st && (m.k === 'field' || m.k === 'prop') && m.t === 'dynamic');
  }
  /** A union of TS classes that all derive from the engine class `to` (`[...sprites, ...ribbons]` passed to `scene.add`). */
  unionDerives(u: CT, to: CT): boolean {
    if (u.k !== 'user' || u.ut.kind !== 'union' || !u.ut.unionOf?.length) return false;
    return u.ut.unionOf.every(m => this.userDerives({ k: 'user', ut: m, args: [] }, to));
  }
  userDerives(u: CT, to: CT): boolean {
    if (u.k !== 'user' || u.ut.kind !== 'class') return false;
    const tf = this.fullOf(to);
    if (!tf) return false;
    for (let x: typeof u.ut | undefined = u.ut; x; x = x.baseClass?.ut) {
      const cb = x.clrBase ? this.fullOf(x.clrBase) : null;
      if (cb) return this.api.derives(cb, tf);
    }
    return false;
  }

  /** Is `to` an engine class derived from `from` (a downcast)? */
  isDowncast(from: CT, to: CT): boolean {
    const a = this.fullOf(from), b = this.fullOf(to);
    return !!a && !!b && a !== b && this.api.derives(b, a);
  }

  /** `o[k]` on an engine value. */
  elem(o: E, objNode: ts.Expression, keyNode: ts.Expression, nullableRead: boolean): E | null {
    const r = this.recv(o, objNode);
    const el = clrListEl(r.t);
    if (el) {
      const k = this.e.exAs(keyNode, DOUBLE);
      return { c: `global::BdvEngine.Js.JsClr.At(${r.code}, ${k})`, t: nullableRead && isValueType(el) ? nullable(el) : el, lv: `${r.code}[(int)(${k})]` };
    }
    const eel = this.engineListEl(r.t);
    if (eel) {
      const k = this.e.exAs(keyNode, DOUBLE);
      const lt = `global::System.Collections.Generic.IReadOnlyList<${ctText(eel)}>`;
      return { c: `global::BdvEngine.Js.JsClr.At((${lt})${r.code}, ${k})`, t: nullableRead && isValueType(eel) ? nullable(eel) : eel };
    }
    const dv = (r.t as any).name === 'BdvEngine.Three.Uniforms' ? null : clrDictVal(this.api, r.t);
    if (dv) {
      const k = this.e.exAs(keyNode, STRING);
      return { c: `global::BdvEngine.Js.JsClr.DictGet<${ctText(dv)}>((global::System.Collections.Generic.IDictionary<string, ${ctText(dv)}>)${r.code}, ${k})`, t: dv, lv: `${r.code}[${k}]` };
    }
    const full = this.fullOf(r.t);
    if (full) {
      const kt = this.e.ct(this.e.typeAt(keyNode));
      const idx = this.api.members(full, '[]').find(m => m.ps?.length === 1 && (kt.k === 'string' ? m.ps[0].t === 'string' : m.ps[0].t === 'double' || m.ps[0].t === 'int'));
      if (idx) {
        const k = this.e.exAs(keyNode, this.ct(idx.ps![0].t));
        const t = this.memberCt(idx);
        const read = full === 'BdvEngine.Three.Uniforms' ? `global::BdvEngine.Js.JsClr.UniformGet(${r.code}, ${k})` : `${r.code}[${k}]`;
        return { c: read, t, lv: idx.ro ? undefined : `${r.code}[${k}]` };
      }
    }
    return null;
  }

  /** Element type and a live enumeration (by index: elements added during the loop are visited, like JS) of an
   *  engine collection, or null. */
  iterable(t: CT): { el: CT; live: (code: string) => string } | null {
    const el = clrListEl(t);
    if (el) return { el, live: c => (t as any).name === 'System.Collections.Generic.IEnumerable' ? c : `global::BdvEngine.Js.JsClr.Live(${c})` };
    const full = this.fullOf(t);
    const ti = full ? this.api.types.get(full) : undefined;
    if (!ti) return null;
    // IEnumerable<X> implemented by the engine type (NodeList, HTMLCollection, Uniforms …)
    const seen = new Set<string>();
    const find = (f: string): CT | null => {
      if (seen.has(f)) return null;
      seen.add(f);
      const x = this.api.types.get(f);
      if (!x) return null;
      for (const i of x.ifaces ?? []) {
        const it = parseTT(i);
        if (it.name === 'System.Collections.Generic.IEnumerable' && it.args.length === 1) return ttCt(this.api, it.args[0], this.typeArgMap(t));
      }
      return x.base ? find(declKey(x.base)) : null;
    };
    const e = find(full!);
    if (e) return { el: e, live: c => c };
    return null;
  }

  // ════════════════════════════════════════════════════════════════════════════════════════════
  //  calls
  // ════════════════════════════════════════════════════════════════════════════════════════════

  /** Call of an engine method (instance, static or extension) named by a `__clrmethod` E. */
  callMethod(fe: E, node: ts.CallExpression): E {
    const cm = fe.clrMethod!;
    let cands: ClrMember[];
    let isExt = false;
    if (cm.recv === null) cands = this.api.members(cm.owner, cm.name).filter(m => m.st && m.k === 'method').map(m => this.bound(m));
    else {
      cands = this.api.members(cm.owner, cm.name).filter(m => !m.st && m.k === 'method').map(m => this.bound(m));
      if (!cands.length) { cands = this.extMethods(cm.owner, cm.name); isExt = true; }
    }
    const gm = cm.recvT ? this.typeArgMap(cm.recvT) : new Map<string, CT>();
    if (isExt && cm.recvT) {
      // `this T b` (a fluent extension returning its receiver): T is the receiver's type
      for (const m of cands) { const p0 = m.ps?.[0]?.t; if (p0 && m.gen?.includes(p0) && !gm.has(p0)) gm.set(p0, cm.recvT); }
    }
    if (isExt && cm.recvT && cm.recvT.k === 'clr' && cm.recvT.args.length) {
      // an extension method on a generic receiver (`then<T>(this Task<T> t, …)` on a Task<X>): T from the receiver's arguments
      const ra = cm.recvT.args;
      for (const m of cands) {
        const p0 = m.ps?.[0] ? parseTT(m.ps[0].t) : null;
        if (!p0 || p0.args.length !== ra.length) continue;
        p0.args.forEach((a, i) => { if (m.gen?.includes(a.name) && !a.args.length && !gm.has(a.name)) gm.set(a.name, ra[i]); });
      }
    }
    // a generic method's type argument passed as a class (`Tree.Autoload(GameManager)`, bdv.d.ts's `type: Class<T>` overloads):
    // the argument names T and is not passed
    let argNodes: readonly ts.Expression[] = node.arguments;
    let classArg: CT | null = null;
    {
      const sd = this.checker.getResolvedSignature(node)?.declaration;
      const p0 = sd && ts.isMethodDeclaration(sd) ? sd.parameters[0] : undefined;
      if (p0 && ts.isIdentifier(p0.name) && p0.name.text === 'type' && p0.type && ts.isTypeReferenceNode(p0.type) && /(^|\.)Class$/.test(p0.type.typeName.getText()) && node.arguments.length) {
        const ct = this.checker.getTypeAtLocation(node.arguments[0]);
        const inst = this.checker.getSignaturesOfType(ct, ts.SignatureKind.Construct)[0];
        if (inst) { classArg = this.e.ct(this.checker.getReturnTypeOfSignature(inst)); argNodes = node.arguments.slice(1); }
      }
    }
    const args = this.classify(argNodes);
    let all = cands.map(m => ({ ps: isExt ? m.ps!.slice(1) : m.ps!, gen: m.gen, genCons: m.genCons, ret: m.ret, owner: m.owner, name: m.name, st: m.st, ext: isExt }));
    // explicit type arguments (`GetNode<Player>("P")`) or the class argument bind the method's own type parameters
    const explicit = classArg ? [classArg] : node.typeArguments?.map(a => this.e.ct(this.checker.getTypeFromTypeNode(a)));
    if (explicit?.length) {
      const withGen = all.filter(m => m.gen?.length === explicit.length);
      if (withGen.length) {
        all = withGen;
        for (const m of all) m.gen!.forEach((g, i) => gm.set(g, explicit[i]));
      }
    }
    let pick = this.pick(all, args, gm, node, `${shortName(cm.owner)}.${cm.name}`);
    if (!pick) {
      // graceful gap (docs/TSNET.md §12): no engine overload takes these arguments — called at run time by name (a method
      // found by reflection with the arguments converted, extra arguments dropped like JS), else TypeError when it runs
      const site = this.c.gap(this.pickFail, node, { kind: 'overload', member: `${shortName(cm.owner)}.${cm.name}`, text: v8Text(node.expression) });
      if (!site) return { c: 'default(object)', t: OBJ };
      const recv = cm.recv === null ? `(object)typeof(global::${cm.owner})` : `(object)${paren(cm.recv)}`;
      return { c: `global::BdvEngine.Js.JsGaps.CallMethod(${site}, ${recv}, ${csStr(cm.name)}${this.dynArgs(args).map(a => ', ' + a).join('')})`, t: OBJ };
    }
    // an overload generic only in its return type (`querySelectorAll<T>(s)` for TS's `querySelectorAll('style')` →
    // NodeListOf<HTMLStyleElement>): its type argument comes from the type TS gives the call
    {
      const want = this.e.ct(this.e.typeAt(node));
      const got = this.ct(pick.m.ret!, pick.gmap);
      if (want.k === 'clr' && got.k === 'clr' && want.name === got.name && want.args.length && ctKey(want) !== ctKey(got)) {
        for (const m of all) {
          if (!m.gen?.length || !m.ret || m.ps.length !== pick.m.ps.length) continue;
          const rt = parseTT(m.ret);
          const g = new Map(gm);
          rt.args.forEach((a, i) => { if (m.gen!.includes(a.name) && !a.args.length && want.args[i]) g.set(a.name, want.args[i]); });
          if (m.gen.some(x => !g.has(x))) continue;
          const p2 = this.pick([m], args, g, node, `${shortName(cm.owner)}.${cm.name}`);
          if (p2 && ctKey(this.ct(m.ret, p2.gmap)) === ctKey(want)) { pick = p2; break; }
        }
      }
    }
    // a type parameter only the result mentions (`T Autoload<T>()` called without type arguments): from the type TS gives the call
    if (pick.m.gen?.some(g => !pick!.gmap.has(g)) && pick.m.ret) {
      const want = unNull(this.e.ct(this.e.typeAt(node)));
      const rt = parseTT(pick.m.ret);
      const bind = (r: TT, w: CT) => {
        if (pick!.m.gen!.includes(r.name) && !r.args.length) { if (!pick!.gmap.has(r.name) && w.k !== 'obj' && w.k !== 'void') pick!.gmap.set(r.name, w); return; }
        if (r.name === '?' ) { bind(r.args[0], unNull(w)); return; }
        if ((r.name === '[]' || r.args.length === 1 && /(List|Enumerable|Collection)$/.test(r.name)) && w.k === 'arr') bind(r.name === '[]' ? r.args[0] : r.args[0], w.t);
      };
      bind(rt, want);
    }
    const argCode = this.emitArgs(pick, args, node, all.map(m => ({ ps: m.ps })) as any);
    const targs = pick.m.gen?.length ? '<' + pick.m.gen.map((g, i) => ctText(pick.gmap.get(g) ?? this.genDefault(pick.m, i))).join(', ') + '>' : '';
    let call: string;
    if (isExt) call = `global::${pick.m.owner}.${clrId(cm.name)}${targs}(${[cm.recv!, ...argCode].join(', ')})`;
    else if (cm.recv === null) call = `global::${pick.m.owner}.${clrId(cm.name)}${targs}(${argCode.join(', ')})`;
    else call = `${cm.recv}.${clrId(cm.name)}${targs}(${argCode.join(', ')})`;
    const rt = this.ct(pick.m.ret!, pick.gmap);
    if (this.outBacks?.length) {
      // out arguments of another number type than the box's: stored into the boxes after the call (left-to-right
      // argument evaluation: the call has run when the later arguments are read)
      if (rt.k === 'void') this.c.error(`${shortName(cm.owner)}.${cm.name} returns nothing: pass an Out<${'T'}> whose T is exactly the C# out parameter's type`, node);
      for (const b of this.outBacks) call = `global::BdvEngine.Js.JsOut.After(${call}, ${b.box}, ${b.code})`;
      this.outBacks = null;
    }
    if (pick.m.ret === 'dynamic') return { c: `((object)${call})`, t: OBJ, clrDyn: true };
    return { c: call, t: rt.k === 'void' ? VOID : rt };
  }
  /** Out arguments written back after the call being emitted (see emitArgs0). */
  outBacks: { box: string; code: string }[] | null = null;

  genDefault(m: Pick['m'], i: number): CT {
    const cons = m.genCons?.[i];
    if (cons && cons.length) return this.ct(cons[0]);
    return OBJ;
  }

  /** The arguments of a derived class's base call to an engine constructor (`super(geo, mat)` in `class P extends
   *  THREE.Mesh`): the engine overload picked from the arguments, like `new Mesh(geo, mat)` (null when none fits). */
  baseArgs(full: string, args: Arg[], node: ts.Node): string | null {
    const ti = this.api.types.get(full);
    const cands = (ti?.ctors ?? []).map(c => ({ ps: c.ps, owner: full, name: '.ctor' }));
    if (!cands.length) return null;
    const pick = this.pick(cands, args, new Map(), node, `super(…) → ${shortName(full)}`);
    if (!pick) {
      // graceful gap: the engine constructor with the most parameters the arguments can fill (extra arguments dropped, like
      // JS), each argument converted at run time (a TypeError when one really cannot be converted)
      const site = this.c.gap(this.pickFail, node, { kind: 'overload', member: `${shortName(full)} constructor`, text: shortName(full) });
      if (!site) return null;
      const exprs = args.filter(a => a.kind !== 'spread');
      const fit = cands.filter(c => c.ps.filter(p => !p.opt && !p.params).length <= exprs.length).sort((a, b) => b.ps.length - a.ps.length)[0]
        ?? cands.slice().sort((a, b) => a.ps.length - b.ps.length)[0];
      return fit.ps.map((p, i) => {
        const P = ttCt(this.api, parseTT(p.params ? parseTTEl(p.t) : p.t), new Map());
        if (i >= exprs.length) return p.opt ? this.defLiteral(p, P) : `default(${ctText(P)})`;
        return `global::BdvEngine.Js.JsGaps.Coerce<${ctText(P)}>(${site}, ${this.dynArg(exprs[i])})`;
      }).join(', ');
    }
    return this.emitArgs(pick, args, node, cands).join(', ');
  }

  /** `new X(…)` of an engine type. */
  newObj(t: CT, node: ts.NewExpression): E {
    const full = this.fullOf(t);
    // (lib.dom's `new Worker(url)` only: the engine class from 'bdv' — `new WebAudio.JsWorker(scope => …)` — is a plain constructor)
    let wsym = this.e.symOf(node.expression);
    if (wsym && wsym.flags & ts.SymbolFlags.Alias) { try { wsym = this.checker.getAliasedSymbol(wsym); } catch { } }
    if (full === 'BdvEngine.WebAudio.JsWorker' && originOf(this.c, wsym?.declarations?.[0]) !== 'bdv') {
      // new Worker(new URL('./w.ts', import.meta.url), opts): the compiled worker script's entry
      const u = this.c.workerUrl(node);
      const target = u ? this.c.resolveModule(u, node.getSourceFile().fileName) : null;
      const idx = target ? [...this.c.workerModules].indexOf(target) : -1;
      if (idx < 0) {
        // graceful gap: a worker script tsnet cannot resolve at compile time fails when it is created
        const site = this.c.gap('new Worker(…) needs `new URL(\'./module.ts\', import.meta.url)` naming a project module', node, { kind: 'new', member: 'Worker', text: 'Worker' });
        return { c: site ? `global::BdvEngine.Js.JsGaps.Throw<${ctText(t)}>(${site}, "tsnet: the worker script is not a project module known at compile time")` : 'null', t };
      }
      const opts = node.arguments!.length > 1 ? this.e.exAs(node.arguments![1], OBJ) : 'null';
      return { c: `new global::BdvEngine.WebAudio.JsWorker(global::${this.c.nsOfScriptsProgram()}.__Program.Worker${idx}, (object)${paren(opts)})`, t };
    }
    // script projects: `new Signal<int>()` — type arguments written with numeric aliases are those C# types
    if (t.k === 'clr' && t.args.length && node.typeArguments?.length && this.c.scriptMode) {
      const r = aliasedArgs(this.c, node.typeArguments, t.args);
      if (r) t = { ...t, args: r };
    }
    const ti = full ? this.api.types.get(full) : undefined;
    // graceful gaps (docs/TSNET.md §12): constructed at run time (a constructor found by reflection, the arguments
    // converted), else `TypeError: X is not a constructor` when it runs
    const gapNew = (msg: string, ctor: string, rt: CT, args?: Arg[]): E => {
      const site = this.c.gap(msg, node, { kind: 'new', member: full ? shortName(full) : this.e.desc(t), text: v8Text(node.expression) });
      if (!site) return { c: rt.k === 'obj' ? 'null' : `default(${ctText(rt)})`, t: rt };
      const da = args ? this.dynArgs(args) : this.e.dynArgs(node.arguments ?? []);
      const call = `global::BdvEngine.Js.JsGaps.Construct(${site}, ${ctor}${da.map(a => ', ' + a).join('')})`;
      return rt.k === 'obj' ? { c: call, t: OBJ } : { c: `((${ctText(rt)})${call})`, t: rt };
    };
    if (!ti) return gapNew(`new ${this.e.desc(t)}: no engine type`, 'null', OBJ);
    if (ti.abstract || ti.static || ti.kind === 'interface') return gapNew(`new ${shortName(full!)}: the engine type is ${ti.static ? 'static' : 'abstract'}`, `typeof(${ctText(t)})`, t);
    const args = this.classify(node.arguments ?? []);
    const cands = (ti.ctors ?? []).map(c => ({ ps: c.ps, owner: full!, name: '.ctor' }));
    const pick = this.pick(cands, args, this.typeArgMap(t), node, `new ${shortName(full!)}`);
    if (!pick) return gapNew(this.pickFail, `typeof(${ctText(t)})`, t, args);
    return { c: `new ${ctText(t)}(${this.emitArgs(pick, args, node, cands).join(', ')})`, t };
  }

  classify(nodes: readonly ts.Expression[]): Arg[] {
    const out: Arg[] = [];
    for (const n0 of nodes) {
      const n = skipParens(n0);
      if (ts.isSpreadElement(n)) {
        // a fixed-length tuple spread (`new Vector3(...xyz)`): positional arguments, the tuple bound once
        const st = this.e.typeAt(n.expression);
        if (this.checker.isTupleType(st)) {
          const tr = st as ts.TypeReference;
          const flags = (tr.target as ts.TupleType).elementFlags ?? [];
          if (!flags.some(f => f & (ts.ElementFlags.Rest | ts.ElementFlags.Variadic | ts.ElementFlags.Optional))) {
            const targs = this.checker.getTypeArguments(tr);
            const k = targs.length;
            let se = this.e.ex(n.expression);
            const tv = this.e.tmp('sp');
            if (se.t.k !== 'arr') {
              // a union value narrowed to the tuple (stored as object): as a JS array of the tuple's element type
              const ets = targs.map(t => this.e.ct(t));
              const et = ets.length && ets.every(t => ctEq(t, ets[0])) ? ets[0] : OBJ;
              se = { c: this.e.conv(se, { k: 'arr', t: et }, n.expression), t: { k: 'arr', t: et } };
            }
            const el = se.t.k === 'arr' ? se.t.t : OBJ;
            for (let i = 0; i < k; i++) out.push({ kind: 'expr', node: n.expression, e: { c: i === 0 ? `global::BdvEngine.Js.JsArgs.Bind(${se.c}, out var ${tv})[0d]` : `${tv}[${i}d]`, t: el } });
            continue;
          }
        }
        // the last argument spreading an array of unknown length into optional parameters (`new Vector3(...pal.core)` with
        // `core: number[]`): one argument per remaining parameter of the signature TS resolved, undefined past the end
        const call = n.parent;
        if (n0 === nodes[nodes.length - 1] && (ts.isCallExpression(call) || ts.isNewExpression(call))) {
          const sig = this.checker.getResolvedSignature(call);
          const se0 = this.e.ex(n.expression);
          const pos = out.length;
          const rest = sig ? sig.parameters.length - pos : 0;
          const lastRest = !!sig?.declaration && ts.isFunctionLike(sig.declaration) && sig.declaration.parameters.some(p => !!p.dotDotDotToken);
          if (sig && !lastRest && rest > 0 && rest <= 16 && unNull(se0.t).k === 'arr') {
            const el = (unNull(se0.t) as { k: 'arr'; t: CT }).t;
            const tv = this.e.tmp('sp');
            const nl = isValueType(el) ? `(${ctText(nullable(el))})` : '';
            for (let i = 0; i < rest; i++) {
              const arr = i === 0 ? `global::BdvEngine.Js.JsArgs.Bind(${se0.c}, out var ${tv})` : tv;
              out.push({ kind: 'expr', node: n.expression, e: { c: `(${arr}.Count > ${i} ? ${nl}${tv}[${i}d] : null)`, t: nullable(el) } });
            }
            continue;
          }
        }
      }
      out.push(...this.classify1([n0]));
    }
    return out;
  }
  classify1(nodes: readonly ts.Expression[]): Arg[] {
    return nodes.map(n0 => {
      const n = skipParens(n0);
      if (ts.isSpreadElement(n)) return { kind: 'spread', node: n, e: this.e.ex(n.expression) } as Arg;   // (fixed tuples are expanded below)
      if (ts.isArrowFunction(n) || ts.isFunctionExpression(n)) {
        const sig = this.checker.getSignatureFromDeclaration(n);
        const own = sig ? this.c.types.sigCt(sig) : null;
        return { kind: 'lambda', node: n, n: n.parameters.length, ps: own && own.k === 'fn' ? own.params : [] } as Arg;
      }
      if (ts.isObjectLiteralExpression(n)) return { kind: 'obj', node: n } as Arg;
      if (ts.isArrayLiteralExpression(n)) return { kind: 'arr', node: n } as Arg;
      if (n.kind === SK.NullKeyword) return { kind: 'null', node: n } as Arg;
      if (ts.isIdentifier(n) && n.text === 'undefined' && this.e.isUndefinedSym(n)) return { kind: 'undef', node: n } as Arg;
      // an integer literal written as one (`3`, `-1`; not `3.0`): an int, so `SetUniform('u_mode', 2)` picks the int overload
      // like C# would; other numbers prefer float / double parameters (convCost)
      const lit = ts.isPrefixUnaryExpression(n) && n.operator === SK.MinusToken ? n.operand : n;
      if (ts.isNumericLiteral(lit) && /^(\d+|0[xX][0-9a-fA-F]+)$/.test(lit.getText()) && /^\d{1,9}$/.test(lit.text)) return { kind: 'expr', node: n0, e: { c: (lit === n ? '' : '-') + lit.text, t: INT } } as Arg;
      return { kind: 'expr', node: n0, e: this.e.ex(n0) } as Arg;
    });
  }

  pick(cands: Pick['m'][], args: Arg[], tgm: Map<string, CT>, node: ts.Node, what: string): Pick | null {
    let best: Pick | null = null;
    const tried: string[] = [];
    for (const m of cands) {
      for (const expanded of [false, true]) {
        const ps = m.ps;
        const last = ps[ps.length - 1];
        if (expanded && !(last && last.params)) continue;
        const fixed = expanded ? ps.length - 1 : ps.length;
        const required = ps.filter((p, i) => !p.opt && !(p.params && i === ps.length - 1)).length;
        const hasSpread = args.some(a => a.kind === 'spread');
        if (args.length < required && !hasSpread) continue;
        if (!expanded && args.length > ps.length) continue;
        const gmap = new Map(tgm);
        let cost = expanded ? 0.5 : 0;
        if (m.gen?.length) cost += 0.25;
        let ok = true;
        for (let i = 0; i < args.length && ok; i++) {
          const a = args[i];
          let pt: string;
          if (i < fixed) pt = ps[i].t;
          else if (expanded) pt = parseTTEl(last.t);
          else { ok = false; break; }
          if (a.kind === 'spread') {
            // a spread feeds a params array (or a trailing list parameter)
            if (!(i >= fixed - (expanded ? 0 : 1) && (expanded || last?.params))) { ok = false; break; }
            const el = a.e.t.k === 'arr' ? a.e.t.t : OBJ;
            const c = this.cost({ kind: 'expr', node: a.node.expression, e: { c: '', t: el } }, expanded ? pt : parseTTEl(last.t), gmap, m);
            if (c >= INF) ok = false; else cost += c;
            continue;
          }
          const prm = i < fixed ? ps[i] : null;
          const c = prm && (prm.out || prm.ref) ? this.outCost(a, pt, gmap, !!prm.ref) : this.cost(a, pt, gmap, m);
          if (c >= INF) ok = false; else cost += c;
        }
        if (!ok) continue;
        if (!best || cost < best.cost) best = { m, gmap, cost, expanded };
      }
      tried.push(`(${m.ps.map(p => p.t + (p.opt ? '?' : '')).join(', ')})`);
    }
    if (!best) {
      const got = args.map(a => a.kind === 'expr' ? this.e.desc(a.e.t) : a.kind).join(', ');
      this.pickFail = `no overload of ${what} accepts (${got}); engine has ${tried.join(' | ') || 'none'}`;
    }
    return best;
  }
  /** Why the last `pick` found no overload (its callers report the gap). */
  pickFail = '';

  /** Arguments as dynamic values (no overload fits: the call is made at run time by name). */
  dynArgs(args: Arg[]): string[] {
    if (args.some(a => a.kind === 'spread'))
      return [`global::BdvEngine.Js.JsArgs.Build(${args.map(a => a.kind === 'spread'
        ? `global::BdvEngine.Js.JsClr.ToArray<object>(${this.e.iterOf(a.e, a.node.expression, OBJ)})`
        : `new object[] { ${this.dynArg(a)} }`).join(', ')})`];
    return args.map(a => this.dynArg(a));
  }
  dynArg(a: Arg): string {
    switch (a.kind) {
      case 'expr': return this.e.conv(a.e, OBJ, a.node);
      case 'undef': return 'null';
      case 'spread': return 'null';
      default: return this.e.exAs(a.node, OBJ);
    }
  }

  /** Cost of passing an argument to a parameter of C# type `pts` (INF = impossible). Binds generic parameters. */
  cost(a: Arg, pts: string, gmap: Map<string, CT>, m: Pick['m']): number {
    const gens = new Set(m.gen ?? []);
    const ptt = parseTT(pts);
    // a bare generic parameter: bind it
    if (gens.has(ptt.name) && !ptt.args.length) {
      if (a.kind === 'expr') { if (!gmap.has(ptt.name)) gmap.set(ptt.name, a.e.t.k === 'int' ? DOUBLE : unNull(a.e.t)); return 1; }
      if (a.kind === 'null' || a.kind === 'undef') return 1;
      return 3;
    }
    const P = ttCt(this.api, ptt, gmap);
    switch (a.kind) {
      case 'undef': return isValueType(P) && P.k !== 'nullable' ? INF : 0;
      case 'null': return isValueType(P) && P.k !== 'nullable' ? INF : 0;
      case 'obj': {
        if (P.k === 'obj') return 1;
        if (P.k === 'clr' && this.objLitTarget(P)) return 3;
        if (P.k === 'rec') return 2;
        return INF;
      }
      case 'arr': {
        if (P.k === 'arr' || clrListEl(P)) return 1;
        if (P.k === 'ext' && P.name.startsWith('BdvEngine.Three.')) return 3;
        if (P.k === 'obj') return 4;
        return INF;
      }
      case 'lambda': {
        // a generic delegate parameter (Action<T>): bind T from the lambda's own parameter types
        if (ptt.name === 'System.Action' || ptt.name === 'System.Func') {
          const pargs = ptt.name === 'System.Func' ? ptt.args.slice(0, -1) : ptt.args;
          if (a.n > pargs.length) return INF;
          let c = a.n === pargs.length ? 0 : 1;
          pargs.forEach((pa, i) => {
            // (a lambda parameter typed `any` — `(e: any) => …` for addEventListener<T> where T : Event — takes the
            // constraint: the lambda then reads its argument dynamically)
            if (gens.has(pa.name) && !pa.args.length && !gmap.has(pa.name) && a.ps[i]) gmap.set(pa.name, a.ps[i].k === 'obj' && m.genCons?.[m.gen!.indexOf(pa.name)]?.length ? this.genDefault(m, m.gen!.indexOf(pa.name)) : a.ps[i]);
          });
          if (ptt.name === 'System.Func') { const r = ptt.args[ptt.args.length - 1]; if (gens.has(r.name) && !gmap.has(r.name)) gmap.set(r.name, OBJ); }
          const P2 = ttCt(this.api, ptt, gmap);
          if (P2.k === 'fn') P2.params.forEach((pp, i) => { if (a.ps[i] && i < a.n) c += Math.min(5, this.convCost(pp, a.ps[i])); });
          return c;
        }
        if (P.k === 'fn') return a.n > P.params.length ? INF : a.n === P.params.length ? 0 : 1;
        if (P.k === 'clr' && P.name === 'System.Delegate') return 6;
        if (P.k === 'clr') { const inv = this.api.types.get(this.fullOf(P)!)?.invoke; if (inv) return a.n > (inv.ps?.length ?? 0) ? INF : 2; }
        if (P.k === 'obj') return 8;
        return INF;
      }
      case 'expr': return this.convCost(a.e.t, P);
    }
    return INF;
  }

  /** Cost of passing an `Out<T>` box (bdv.d.ts) to a C# out / ref parameter of type `pts`: the box's own slot when T is
   *  exactly the parameter type, else (numbers) a converted copy written back after the call. */
  outCost(a: Arg, pts: string, gmap: Map<string, CT>, isRef: boolean): number {
    if (a.kind !== 'expr') return INF;
    const bt = unNull(a.e.t);
    if (bt.k !== 'clr' || bt.name !== 'BdvEngine.Out' || bt.args.length !== 1) return INF;
    const P = ttCt(this.api, parseTT(pts), gmap);
    const X = bt.args[0];
    if (ctEq(X, P)) return 0;
    const num = (t: CT) => t.k === 'double' || t.k === 'int' || (t.k === 'clr' && NUMERIC_CLR.has(t.name));
    if (!isRef && num(X) && num(P)) return 2;
    return INF;
  }

  /** Cost of converting a value of CT f to CT P. */
  convCost(f: CT, P: CT): number {
    if (ctEq(f, P)) return 0;
    if (P.k === 'obj') return f.k === 'obj' ? 0 : f.k === 'fn' ? 7 : 6;
    if (f.k === 'obj') return P.k === 'double' || P.k === 'string' ? 9 : 10;
    if (f.k === 'null') return isValueType(P) && P.k !== 'nullable' ? INF : 0;
    if (P.k === 'nullable') return ctEq(unNull(f), P.t) ? 0.5 : this.convCost(unNull(f), P.t) + 0.5;
    if (f.k === 'nullable') return this.convCost(f.t, P) + 0.5;
    // number / string → an engine class built from it (three's ColorRepresentation: `new DirectionalLight(0xffffff)`)
    if ((f.k === 'double' || f.k === 'int' || f.k === 'string') && P.k === 'clr' && !(P as any).value && P.name !== '[]' && this.valueCtor(f, P)) return 3;
    // (an int to float is cheap: `Clamp(x, 0, 1)` with x a double must reach Clamp(float, float, float), not the int one)
    if (f.k === 'int') return P.k === 'double' ? 0.5 : P.k === 'clr' && (P.name === 'float' || P.name === 'decimal') ? 0.6 : P.k === 'clr' && NUMERIC_CLR.has(P.name) ? 2 : INF;
    // a JS number that is not statically an integer: a float / decimal parameter before an integer one (an `int`
    // overload would truncate: `mat.Set('u_t', time)` must reach Set(string, float), not Set(string, int))
    if (f.k === 'double') return P.k === 'clr' && (P.name === 'float' || P.name === 'decimal') ? 1 : P.k === 'int' ? 3 : P.k === 'clr' && NUMERIC_CLR.has(P.name) ? 3.5 : P.k === 'clr' && (P as any).value && this.api.types.get(P.name)?.kind === 'enum' ? 4 : INF;
    if (f.k === 'clr' && NUMERIC_CLR.has(f.name)) return P.k === 'double' ? 1 : P.k === 'int' ? 2 : P.k === 'clr' && NUMERIC_CLR.has(P.name) ? 2 : INF;
    if (f.k === 'clr' && (f as any).value && this.api.types.get(f.name)?.kind === 'enum' && (P.k === 'double' || P.k === 'int')) return 3;
    if (f.k === 'string' || P.k === 'string') return INF;
    if (f.k === 'bool' || P.k === 'bool') return INF;
    if (P.k === 'clr' && P.name === 'System.Delegate') return f.k === 'fn' ? 5 : INF;
    if (f.k === 'fn' && P.k === 'fn') {
      if (f.params.length !== P.params.length) return f.params.length < P.params.length ? 2 : INF;
      let c = 1;
      f.params.forEach((fp, i) => { const x = this.convCost(P.params[i], fp); c += x >= INF ? 4 : Math.min(x, 4); });
      return c;
    }
    // engine classes: up-cast free, down-cast possible (TS typed it so)
    const ff = this.fullOf(f), pf = this.fullOf(P);
    if (ff && pf) {
      const d = this.api.distance(ff, pf);
      if (d >= 0) return 1 + d * 0.1;
      if (this.implicitBetween(f, P)) return 2;
      if (this.api.derives(pf, ff)) return 20;
      return INF;
    }
    // collections
    const pel = clrListEl(P);
    if (f.k === 'arr' && pel) return ctEq(f.t, pel) ? (P.k === 'clr' && (P.name === '[]' || P.name === 'System.Collections.Generic.List') ? 2 : 1) : this.convCost(f.t, pel) < INF ? 4 : INF;
    if (f.k === 'arr' && P.k === 'ext' && P.name === 'IJsNumArray') return 2;
    const fel = clrListEl(f);
    if (fel && P.k === 'arr') return 3;
    if (fel && pel) return ctEq(fel, pel) ? 1 : 4;
    if (f.k === 'user' && P.k === 'clr' && this.userDerives(f, P)) return 1.5;
    if (f.k === 'user' && P.k === 'clr' && this.unionDerives(f, P)) return 1.6;
    if (f.k === 'user' && P.k === 'clr') return STRUCTURAL_BASES.has(P.name) && f.ut.kind === 'iface' && this.c.types.members(f.ut).every(m => !m.method && this.api.members(P.name, m.name).some(x => !x.st && (x.k === 'field' || x.k === 'prop') && !x.ro)) ? 3 : INF;
    if (f.k === 'ext' && P.k === 'ext') return f.name === P.name ? 0 : INF;
    if (f.k === 'ext' && P.k === 'clr' && P.name === 'BdvEngine.Three.TypedArray') return 1;
    if (f.k === 'rec' && P.k === 'rec') return 1;
    if (f.k === 'promise' && P.k === 'promise') return 1;
    return INF;
  }

  /** Arguments converted to the picked overload's parameter types. */
  emitArgs(p: Pick, args: Arg[], node: ts.Node, cands?: Pick['m'][]): string[] {
    const ps = p.m.ps;
    // overloads of the same arity: cast every argument to the picked parameter type so C# binds the same one
    const castAll = !!cands && cands.filter(c => c.ps.length === ps.length).length >= 2;
    const out0 = this.emitArgs0(p, args, node);
    if (!castAll) return out0;
    const fixed = p.expanded ? ps.length - 1 : ps.length;
    return out0.map((a, i) => {
      const pts = i < fixed ? ps[i].t : parseTTEl(ps[ps.length - 1].t);
      const P = ttCt(this.api, parseTT(pts), p.gmap);
      return a.startsWith('global::BdvEngine.Js.JsClr.ToArray') || a.startsWith('global::BdvEngine.Js.JsClr.Params') || /^(out|ref) /.test(a) ? a : `((${ctText(P)})(${a}))`;
    });
  }
  emitArgs0(p: Pick, args: Arg[], node: ts.Node): string[] {
    const ps = p.m.ps;
    const fixed = p.expanded ? ps.length - 1 : ps.length;
    const out: string[] = [];
    // spreads mixed with other arguments in a params array (`el.append(...nodes, last)`): one array of all the parts
    // (C# would otherwise pass each spread array as ONE element of the params array)
    const last = ps[ps.length - 1];
    if (last?.params && args.length - (ps.length - 1) > 1 && args.slice(ps.length - 1).some(a => a.kind === 'spread')) {
      const head = this.emitArgs0({ ...p, m: { ...p.m, ps: ps.slice(0, -1) }, expanded: false } as Pick, args.slice(0, ps.length - 1), node);
      const el = ttCt(this.api, parseTT(parseTTEl(last.t)), p.gmap);
      const parts = args.slice(ps.length - 1).map(a => a.kind === 'spread'
        ? `global::BdvEngine.Js.JsClr.ToArray<${ctText(el)}>(${this.e.iterOf(a.e, a.node.expression, el)})`
        : `new ${ctText(el)}[] { ${this.argTo(a, el, node)} }`);
      return [...head, `global::BdvEngine.Js.JsClr.Params<${ctText(el)}>(${parts.join(', ')})`];
    }
    // one dynamic argument for a `params T[]` parameter (`group.add(p.obj)` with p: any): JS passes one object — an
    // array of it (a C# array value is passed as the array)
    if (last?.params && !p.expanded && args.length === ps.length && args[ps.length - 1].kind === 'expr' && unNull((args[ps.length - 1] as any).e.t).k === 'obj') {
      const head = ps.length > 1 ? this.emitArgs0({ ...p, m: { ...p.m, ps: ps.slice(0, -1) }, expanded: false } as Pick, args.slice(0, ps.length - 1), node) : [];
      const el = ttCt(this.api, parseTT(parseTTEl(last.t)), p.gmap);
      return [...head, `global::BdvEngine.Js.JsClr.ParamsOne<${ctText(el)}>(${(args[ps.length - 1] as any).e.c})`];
    }
    for (let i = 0; i < args.length; i++) {
      const a = args[i];
      const pts = i < fixed ? ps[i].t : parseTTEl(ps[ps.length - 1].t);
      const P = ttCt(this.api, parseTT(pts), p.gmap);
      const prm = i < fixed ? ps[i] : null;
      if (prm && (prm.out || prm.ref) && a.kind === 'expr') {
        // an Out<T> box: `out box.Value`; a box of another number type: a temporary written back after the call
        const X = (unNull(a.e.t) as Extract<CT, { k: 'clr' }>).args[0];
        const kw = prm.out ? 'out' : 'ref';
        if (ctEq(X, P)) { out.push(`${kw} ${paren(a.e.c)}.Value`); continue; }
        const tv = this.e.tmp('out');
        out.push(`out var ${tv}`);
        (this.outBacks ??= []).push({ box: paren(a.e.c), code: this.e.conv({ c: tv, t: P }, X, node) });
        continue;
      }
      if (a.kind === 'spread') {
        const el = p.expanded || i >= fixed ? P : (clrListEl(P) ?? OBJ);
        out.push(`global::BdvEngine.Js.JsClr.ToArray<${ctText(el)}>(${this.e.iterOf(a.e, a.node.expression, el)})`);
        continue;
      }
      if (a.kind === 'undef') {
        const prm = ps[i];
        if (i < fixed && prm?.opt) {
          if (args.slice(i + 1).every(x => x.kind === 'undef')) break;   // trailing undefined → the C# default
          out.push(this.defLiteral(prm, P));
          continue;
        }
        out.push(this.e.defaultNull(P));
        continue;
      }
      out.push(this.argTo(a, P, node));
    }
    return out;
  }

  defLiteral(p: ClrParam, P: CT): string {
    const d = p.def;
    if (d === undefined || d === null) return P.k === 'clr' && (P as any).value || isValueType(P) ? `default(${ctText(P)})` : `(${ctText(P)})null`;
    if (typeof d === 'boolean') return d ? 'true' : 'false';
    if (typeof d === 'string') return csStr(d);
    if (typeof d === 'number') {
      if (P.k === 'int') return String(d | 0);
      if (P.k === 'clr' && NUMERIC_CLR.has(P.name)) return `(${P.name})${d}`;
      if (P.k === 'clr') return `(${ctText(P)})${d}`;
      return Number.isFinite(d) ? `${d}d` : d > 0 ? 'double.PositiveInfinity' : d < 0 ? 'double.NegativeInfinity' : 'double.NaN';
    }
    return `default(${ctText(P)})`;
  }

  /** One argument converted to C# type P. */
  argTo(a: Arg, P: CT, node: ts.Node): string {
    switch (a.kind) {
      case 'expr': return this.e.conv(a.e, P, a.node);
      case 'null': return P.k === 'obj' ? 'null' : this.e.defaultNull(P);
      case 'lambda': {
        if (P.k === 'fn') return this.e.exAs(a.node, P);
        if (P.k === 'clr' && P.name === 'System.Delegate' || P.k === 'obj') { const l = this.e.lambda(a.node, null); return `((${P.k === 'obj' ? 'object' : 'System.Delegate'})${l.c})`; }
        if (P.k === 'clr') {
          const inv = this.api.types.get(this.fullOf(P)!)?.invoke;
          if (inv) {
            const ft: CT = { k: 'fn', params: (inv.ps ?? []).map(x => this.ct(x.t)), ret: this.ct(inv.ret!) };
            const l = this.e.exAs(a.node, ft);
            return `new ${ctText(P)}(${l})`;
          }
        }
        return this.e.exAs(a.node, P);
      }
      case 'obj': {
        if (P.k === 'clr') return this.objToClr(a.node, P);
        if (P.k === 'obj') return this.e.conv(this.e.ex(a.node), OBJ, a.node);
        return this.e.exAs(a.node, P);
      }
      case 'arr': {
        if (P.k === 'arr' || P.k === 'obj') return this.e.exAs(a.node, P);
        const el = clrListEl(P);
        if (el) {
          const arr = this.e.arrLit(a.node, { k: 'arr', t: el });
          return this.e.conv(arr, P, a.node, undefined, true);
        }
        if (P.k === 'ext') { const arr = this.e.arrLit(a.node, { k: 'arr', t: DOUBLE }); return `new ${P.name}(${arr.c})`; }
        return this.e.exAs(a.node, P);
      }
    }
    return 'null';
  }

  /** A user-defined implicit conversion between two engine types (either side declares op_Implicit). */
  implicitBetween(f: CT, P: CT): boolean {
    const ff = this.fullOf(f), pf = this.fullOf(P);
    if (!ff || !pf) return false;
    for (const owner of [ff, pf]) for (const m of this.api.types.get(owner)?.members?.['op_Implicit'] ?? [])
      if (m.ret && declKey(m.ret) === pf && declKey(m.ps![0].t) === ff) return true;
    return false;
  }

  /** How a number / string converts to engine type P: an implicit operator from that C# type, or a one-argument
   *  constructor taking it (three's `new Color(0xff0000)` semantics), else null. */
  valueCtor(f: CT, P: CT): 'implicit' | 'ctor' | null {
    const full = this.fullOf(P);
    const ti = full ? this.api.types.get(full) : undefined;
    if (!ti) return null;
    const want = f.k === 'string' ? ['string'] : ['double'];
    for (const m of ti.members?.['op_Implicit'] ?? []) if (m.ret && declKey(m.ret) === full && want.includes(m.ps![0].t)) return 'implicit';
    for (const c of ti.ctors ?? []) if (c.ps.length >= 1 && want.includes(c.ps[0].t) && c.ps.slice(1).every(p => p.opt)) return 'ctor';
    if (f.k === 'string') return null;
    for (const m of ti.members?.['op_Implicit'] ?? []) if (m.ret && declKey(m.ret) === full && m.ps![0].t === 'int') return 'implicit';
    return null;
  }

  /** A CLR class that an object literal can initialise (`{ x: 1, y: 2 }` → `new Vector2 { x = 1, y = 2 }`). */
  objLitTarget(P: CT): boolean {
    const full = this.fullOf(P);
    const ti = full ? this.api.types.get(full) : undefined;
    return !!ti && ti.kind === 'class' && !ti.abstract && !ti.static && (ti.ctors ?? []).some(c => c.ps.every(p => p.opt));
  }

  objToClr(node: ts.ObjectLiteralExpression, P: CT): string {
    const full = this.fullOf(P)!;
    const parts: string[] = [];
    // string-keyed engine dictionaries: { a: x } → new D { ["a"] = x }
    const dv = clrDictVal(this.api, P);
    if (dv) {
      const nt = (P as any).name === 'System.Collections.Generic.IDictionary' ? `global::System.Collections.Generic.Dictionary<string, ${ctText(dv)}>` : ctText(P);
      if (node.properties.some(ts.isSpreadAssignment)) {
        // `{ ...src, k: v }`: entries in source order (spreads copy a JS object's / engine dictionary's entries)
        let code = `new ${nt}()`;
        for (const p of node.properties) {
          if (ts.isSpreadAssignment(p)) code = `global::BdvEngine.Js.JsClr.DictMerge<${ctText(dv)}>(${code}, ${this.e.exAs(p.expression, OBJ)})`;
          else if (ts.isPropertyAssignment(p)) code = `global::BdvEngine.Js.JsClr.DictPut<${ctText(dv)}>(${code}, ${ts.isComputedPropertyName(p.name) ? this.e.keyExpr(p.name.expression) : csStr(this.e.propName(p.name))}, ${this.e.exAs(p.initializer, dv)})`;
          else if (ts.isShorthandPropertyAssignment(p)) code = `global::BdvEngine.Js.JsClr.DictPut<${ctText(dv)}>(${code}, ${csStr(p.name.text)}, ${this.e.conv(this.e.ident(p.name), dv, p)})`;
          else { const site = this.c.gap(`object literal member of kind ${SK[p.kind]} for the engine dictionary ${shortName(full)}`, p, { kind: 'literal', member: shortName(full) }); if (site) code = `global::BdvEngine.Js.JsGaps.At(${site}, ${code})`; }
        }
        return `((${nt})${code})`;
      }
      let sites: string[] = [];
      for (const p of node.properties) {
        if (ts.isPropertyAssignment(p)) parts.push(`[${ts.isComputedPropertyName(p.name) ? this.e.keyExpr(p.name.expression) : csStr(this.e.propName(p.name))}] = ${this.e.exAs(p.initializer, dv)}`);
        else if (ts.isShorthandPropertyAssignment(p)) parts.push(`[${csStr(p.name.text)}] = ${this.e.conv(this.e.ident(p.name), dv, p)}`);
        else { const site = this.c.gap(`object literal member of kind ${SK[p.kind]} for the engine dictionary ${shortName(full)}`, p, { kind: 'literal', member: shortName(full) }); if (site) sites.push(site); }
      }
      let code = `new ${nt}() { ${parts.join(', ')} }`;
      for (const site of sites) code = `global::BdvEngine.Js.JsGaps.At(${site}, ${code})`;
      return code;
    }
    if (!this.objLitTarget(P)) {
      // graceful gap: the literal as a JS object, converted at run time (a TypeError when the engine type cannot be made from it)
      const site = this.c.gap(`object literal for the engine type ${shortName(full)} (no parameterless constructor)`, node, { kind: 'literal', member: shortName(full) });
      return site ? `global::BdvEngine.Js.JsGaps.Coerce<${ctText(P)}>(${site}, ${this.e.exAs(node, OBJ)})` : `default(${ctText(P)})`;
    }
    // keys the engine type lacks (or holds read-only): expando properties of the created object, set after it (JS keeps them)
    const extras: { site: string; key: string; value: string }[] = [];
    for (const p of node.properties) {
      let name: string | null = null, valNode: ts.Expression | null = null;
      if (ts.isPropertyAssignment(p) && !ts.isComputedPropertyName(p.name)) { name = this.e.propName(p.name); valNode = p.initializer; }
      else if (ts.isShorthandPropertyAssignment(p)) { name = p.name.text; valNode = p.name; }
      if (!name || !valNode) {
        const site = this.c.gap(`object literal member of kind ${SK[p.kind]} for engine type ${shortName(full)}`, p, { kind: 'literal', member: shortName(full) });
        if (!site) continue;
        if (ts.isSpreadAssignment(p)) extras.push({ site, key: '', value: this.e.exAs(p.expression, OBJ) });
        else extras.push({ site, key: '\u0000', value: 'null' });
        continue;
      }
      const m = this.api.members(full, name).find(x => !x.st && (x.k === 'field' || x.k === 'prop') && !x.ro);
      if (!m) {
        // a key the engine class takes through its string indexer (a Web Animations Keyframe's CSS properties)
        const ix = this.api.members(full, '[]').find(x => !x.st && x.ps?.length === 1 && x.ps[0].t === 'string' && !x.ro);
        if (ix) { parts.push(`[${csStr(name)}] = ${this.e.exAs(valNode, this.memberCt(ix))}`); continue; }
        const site = this.c.gap(`${shortName(full)}.${name} (object literal key) is missing or read-only`, p, { kind: 'literal', member: `${shortName(full)}.${name}` });
        if (site) extras.push({ site, key: name, value: this.e.exAs(valNode, OBJ) });
        continue;
      }
      parts.push(`${clrId(name)} = ${this.e.exAs(valNode, this.memberCt(m))}`);
    }
    let code = `new ${ctText(P)}() { ${parts.join(', ')} }`;
    for (const x of extras) code = x.key === '\u0000' ? `global::BdvEngine.Js.JsGaps.At(${x.site}, ${code})`
      : x.key === '' ? `global::BdvEngine.Js.JsGaps.Spread(${x.site}, ${code}, ${x.value})`
      : `global::BdvEngine.Js.JsGaps.Put(${x.site}, ${code}, ${csStr(x.key)}, ${x.value})`;
    return code;
  }

  // ════════════════════════════════════════════════════════════════════════════════════════════
  //  conversions
  // ════════════════════════════════════════════════════════════════════════════════════════════

  /** Conversion code when either side is an engine type (null → not handled here). */
  conv(e: E, to: CT, node?: ts.Node | null): string | null {
    const f = e.t;
    if (f.k !== 'clr' && to.k !== 'clr' && !(f.k === 'ext' && f.name.startsWith('__clr'))) return null;
    if (f.k === 'ext' && f.name === '__clrtype') {
      if (to.k === 'obj' || (to.k === 'ext' && to.name === '__clrtype')) return e.c;
      // graceful gap: as a constructor function (`(…a) => new X(…a)`), else the class value converted at run time
      const site = this.c.gap('an engine class used as a value', node ?? null, { kind: 'value', member: e.clrType ? this.e.desc(e.clrType) : 'class', text: node ? v8Text(node) : 'class' });
      if (!site) return 'null';
      if (to.k === 'fn') {
        const ps = to.params.map(() => this.e.tmp('a'));
        const call = `global::BdvEngine.Js.JsGaps.Construct(${site}, (object)${e.c}${ps.map(p => `, (object)${p}`).join('')})`;
        return `((${ctText(to)})((${to.params.map((p, i) => `${ctText(p)} ${ps[i]}`).join(', ')}) => ${to.ret.k === 'void' ? `{ _ = ${call}; }` : `global::BdvEngine.Js.JsDyn.Coerce<${ctText(to.ret)}>(${call})`}))`;
      }
      return `global::BdvEngine.Js.JsGaps.Coerce<${ctText(to)}>(${site}, (object)${e.c})`;
    }
    if (f.k === 'ext' && f.name === '__clrmethod') {
      if (to.k === 'fn' && e.clrMethod) return this.methodGroup(e, to, node ?? null);
      // graceful gap: a function calling the engine method by name at run time
      const cm = e.clrMethod;
      const site = this.c.gap('an engine method used as a value', node ?? null, { kind: 'value', member: cm ? `${shortName(cm.owner)}.${cm.name}` : 'method', text: node ? v8Text(node) : 'method' });
      if (!site || !cm) return 'null';
      const recv = cm.recv === null ? `(object)typeof(global::${cm.owner})` : `(object)${paren(cm.recv)}`;
      const fn = `global::BdvEngine.Js.JsGaps.Method(${site}, ${recv}, ${csStr(cm.name)})`;
      return to.k === 'obj' ? `(object)${fn}` : `global::BdvEngine.Js.JsDyn.Coerce<${ctText(to)}>((object)${fn})`;
    }
    // numbers
    if (to.k === 'clr' && NUMERIC_CLR.has(to.name)) {
      if (f.k === 'double' || f.k === 'int' || (f.k === 'clr' && NUMERIC_CLR.has(f.name))) return `((${to.name})(${e.c}))`;
      if (f.k === 'nullable') return `((${to.name})(${this.e.conv(e, DOUBLE, node)}))`;
      if (f.k === 'obj') return `((${to.name})global::BdvEngine.Js.JsDyn.ToNumber(${e.c}))`;
    }
    if (f.k === 'clr' && NUMERIC_CLR.has(f.name)) {
      if (to.k === 'double') return `((double)(${e.c}))`;
      if (to.k === 'int') return `((int)(${e.c}))`;
      if (to.k === 'obj') return `((object)(double)(${e.c}))`;
      if (to.k === 'nullable') return `((${ctText(to)})(${this.e.conv({ c: `(double)(${e.c})`, t: DOUBLE }, to.t, node)}))`;
      if (to.k === 'string') return `global::BdvEngine.Js.Js.ToStr((double)(${e.c}))`;
      if (to.k === 'bool') return `((${e.c}) != 0)`;
    }
    // enums
    if (to.k === 'clr' && (to as any).value && this.api.types.get(to.name)?.kind === 'enum') {
      if (f.k === 'double' || f.k === 'int') return `((${ctText(to)})(int)(${e.c}))`;
    }
    if (f.k === 'clr' && (f as any).value && this.api.types.get(f.name)?.kind === 'enum') {
      if (to.k === 'double') return `((double)(int)(${e.c}))`;
      if (to.k === 'int') return `((int)(${e.c}))`;
      if (to.k === 'obj') return `((object)(double)(int)(${e.c}))`;
    }
    // engine tasks → JS promises
    if (f.k === 'clr' && f.name === 'System.Threading.Tasks.Task') {
      const el = f.args[0] ?? OBJ;
      const pr = `global::BdvEngine.Js.JsClr.FromTask${f.args.length ? '<' + ctText(el) + '>' : ''}(${e.c})`;
      const pt: CT = { k: 'promise', t: f.args.length ? el : OBJ };
      return this.e.conv({ c: pr, t: pt }, to, node);
    }
    if (to.k === 'obj') {
      if (f.k === 'clr' && (f as any).value) return `((object)(${e.c}))`;
      return e.c;
    }
    if ((f.k === 'double' || f.k === 'int' || f.k === 'string') && to.k === 'clr') {
      const how = this.valueCtor(f, to);
      if (how === 'implicit') return `((${ctText(to)})(${e.c}))`;
      if (how === 'ctor') return `new ${ctText(to)}(${f.k === 'int' ? `(double)(${e.c})` : e.c})`;
    }
    if (to.k === 'bool' && f.k === 'clr') return (f as any).value ? 'true' : `(${e.c} != null)`;
    if (to.k === 'string' && f.k === 'clr') return `global::BdvEngine.Js.Js.ToStr((object)(${e.c}))`;
    if (f.k === 'obj' && to.k === 'clr') return `global::BdvEngine.Js.JsClr.As<${ctText(to)}>(${e.c})`;
    if (f.k === 'null') return to.k === 'clr' && (to as any).value ? `default(${ctText(to)})` : `((${ctText(to)})null)`;
    // engine class ↔ engine class
    const ff = this.fullOf(f), tf = this.fullOf(to);
    if (ff && tf) {
      if (ff === tf || this.api.derives(ff, tf)) return e.c;
      return `((${ctText(to)})${paren(e.c)})`;
    }
    if (f.k === 'ext' && tf && this.implicitBetween(f, to)) return `((${ctText(to)})(${e.c}))`;
    if (ff && to.k === 'ext' && this.implicitBetween(f, to)) return `((${to.name})(${e.c}))`;
    // collections
    const tel = clrListEl(to);
    if (f.k === 'arr' && tel) {
      const same = ctEq(f.t, tel);
      const tn = (to as any).name as string;
      if (same && (tn === 'System.Collections.Generic.IList' || tn === 'System.Collections.Generic.IEnumerable' || tn === 'System.Collections.Generic.IReadOnlyList' || tn === 'System.Collections.Generic.ICollection' || tn === 'System.Collections.Generic.IReadOnlyCollection')) return e.c;
      const p = this.e.tmp('x');
      const conv = same ? null : `(${ctText(f.t)} ${p}) => ${this.e.conv({ c: p, t: f.t }, tel, node)}`;
      if (tn === '[]') return conv ? `global::BdvEngine.Js.JsClr.ToArray<${ctText(f.t)}, ${ctText(tel)}>(${e.c}, ${conv})` : `global::BdvEngine.Js.JsClr.ToArray<${ctText(tel)}>(${e.c})`;
      return conv ? `global::BdvEngine.Js.JsClr.ToList<${ctText(f.t)}, ${ctText(tel)}>(${e.c}, ${conv})` : `global::BdvEngine.Js.JsClr.ToList<${ctText(tel)}>(${e.c})`;
    }
    const fel = clrListEl(f);
    if (fel && to.k === 'arr') {
      if (ctEq(fel, to.t)) return `global::BdvEngine.Js.JsClr.ToJs<${ctText(fel)}>(${e.c})`;
      const p = this.e.tmp('x');
      return `global::BdvEngine.Js.JsClr.ToJs<${ctText(fel)}, ${ctText(to.t)}>(${e.c}, (${ctText(fel)} ${p}) => ${this.e.conv({ c: p, t: fel }, to.t, node)})`;
    }
    if (fel && tel) {
      if (ctEq(fel, tel)) return `global::BdvEngine.Js.JsClr.ToList<${ctText(tel)}>(${e.c})`;
    }
    if (f.k === 'arr' && to.k === 'clr' && to.name === 'BdvEngine.Three.TypedArray') return `new global::BdvEngine.Three.Float32Array(${e.c})`;
    if (f.k === 'ext' && to.k === 'clr') return `((${ctText(to)})(object)(${e.c}))`;
    if (f.k === 'clr' && to.k === 'ext') return `((${ctText(to)})(object)(${e.c}))`;
    if (f.k === 'fn' && to.k === 'clr') {
      const inv = this.api.types.get(this.fullOf(to) ?? '')?.invoke;
      if (inv) { const ft: CT = { k: 'fn', params: (inv.ps ?? []).map(x => this.ct(x.t)), ret: this.ct(inv.ret!) }; return `new ${ctText(to)}(${this.e.conv(e, ft, node)})`; }
      if (to.name === 'System.Delegate') return `((System.Delegate)(${e.c}))`;
    }
    if (f.k === 'clr' && to.k === 'rec' && this.fullOf(f) === 'BdvEngine.Dom.Window') {
      // the global object seen as a record (`globalThis as Record<string, unknown>`): its own JS properties, live
      if (to.t.k === 'obj') return `((JsRecord<object>)global::BdvEngine.Js.JsGlobal.Props)`;
      this.c.deviation(`the global object as a Record<string, ${this.e.desc(to.t)}> is a snapshot of its properties`, node ?? null);
      return `JsDyn.Coerce<${ctText(to)}>((object)global::BdvEngine.Js.JsGlobal.Props)`;
    }
    if (f.k === 'clr' && to.k === 'rec') {
      const dv = clrDictVal(this.api, f);
      if (dv) { const p = this.e.tmp('x'); return `global::BdvEngine.Js.JsClr.ToRecord<${ctText(dv)}, ${ctText(to.t)}>(${e.c}, (${ctText(dv)} ${p}) => ${this.e.conv({ c: p, t: dv }, to.t, node)})`; }
    }
    if ((f.k === 'rec' || f.k === 'map') && to.k === 'clr') {
      // a JS record stored into an engine string-keyed dictionary (geometry.attributes, material.uniforms): a new
      // dictionary of the engine's type with the record's entries
      const dv = clrDictVal(this.api, to);
      const full = this.fullOf(to);
      if (full === 'BdvEngine.Three.Uniforms') return `global::BdvEngine.Three.Uniforms.From((object)(${e.c}))`;
      const ti = full ? this.api.types.get(full) : undefined;
      const nt = (to as any).name === 'System.Collections.Generic.IDictionary' ? `global::System.Collections.Generic.Dictionary<string, ${dv ? ctText(dv) : 'object'}>` : ctText(to);
      const newable = (to as any).name === 'System.Collections.Generic.IDictionary' || (to as any).name === 'System.Collections.Generic.Dictionary' || (!!ti && ti.kind === 'class' && !ti.abstract && (ti.ctors ?? []).some(c => c.ps.every(p => p.opt)));
      if (dv && newable) return `(${e.c} is {} __rd ? (${ctText(to)})(${nt})global::BdvEngine.Js.JsClr.DictMerge<${ctText(dv)}>(new ${nt}(), __rd) : null)`.replace(/__rd/g, this.e.tmp('rd'));
    }
    if (f.k === 'user' && to.k === 'clr' && this.userDerives(f, to)) return e.c;   // a script class seen as its engine base (upcast)
    if (f.k === 'user' && to.k === 'clr' && this.unionDerives(f, to)) return `((${ctText(to)})(object)(${e.c}))`;   // a union of such classes
    if (f.k === 'clr' && to.k === 'user' && this.userDerives(to, f)) return `((${ctText(to)})(${e.c}))`;   // engine base → the script class (TS narrowed it)
    if (f.k === 'user' && to.k === 'clr') {
      // a TS object shape used as an engine object of a plain data class (three's `{ value: x }` uniforms): the shape's
      // class derives from the engine class, so the same object is both
      if (this.markBase(f, to)) return `global::BdvEngine.Js.JsClr.Unview<${ctText(to)}>((object)(${e.c}))`;
      // a TS interface value that views an engine object (an engine object seen through a structural type — a generic
      // constraint `T extends { texture: { premultiplyAlpha: boolean } }`, a shape parameter — and handed back): the
      // engine object it views
      if (f.ut.kind === 'iface' || f.ut.kind === 'union') return `global::BdvEngine.Js.JsClr.Unview<${ctText(to)}>((object)(${e.c}))`;
      return this.gapConv(`a TS object (${this.e.desc(f)}) passed where the engine expects ${this.e.desc(to)}`, e, to, node ?? null)
        ?? `((${ctText(to)})(object)(${e.c}))`;
    }
    if (f.k === 'clr' && to.k === 'user') {
      // an engine object seen through a TS interface (structural): a forwarding view
      return this.c.clrView(this.e, e, to, node ?? null);
    }
    if (to.k === 'clr' && (to as any).value && f.k !== 'clr') return this.gapConv(`${this.e.desc(f)} → engine value type ${this.e.desc(to)}`, e, to, node ?? null) ?? `default(${ctText(to)})`;
    return this.gapConv(`conversion ${this.e.desc(f)} → ${this.e.desc(to)}`, e, to, node ?? null) ?? `((${ctText(to)})(object)(${e.c}))`;
  }

  /** A conversion tsnet cannot make statically (graceful gap, docs/TSNET.md §12): made at run time by `JsDyn.Coerce`
   *  (implicit operators, numbers, views, delegates) — a TypeError when the value really cannot be one. */
  gapConv(msg: string, e: E, to: CT, node: ts.Node | null): string | null {
    const site = this.c.gap(msg, node, { kind: 'conversion', member: `${this.e.desc(e.t)} → ${this.e.desc(to)}`, text: node ? v8Text(node) : '' });
    if (!site) return null;
    return `global::BdvEngine.Js.JsGaps.Coerce<${ctText(to)}>(${site}, ${this.e.conv(e, OBJ, node)})`;
  }

  /** An engine method used as a function value: a delegate of the wanted type over the overload with that arity. */
  methodGroup(e: E, to: { k: 'fn'; params: CT[]; ret: CT }, node: ts.Node | null): string {
    const cm = e.clrMethod!;
    const cands = this.api.members(cm.owner, cm.name).filter(m => m.k === 'method' && (cm.recv === null ? m.st : !m.st));
    const ps = to.params.map(() => this.e.tmp('a'));
    const args: Arg[] = to.params.map((p, i) => ({ kind: 'expr', node: node as ts.Expression, e: { c: ps[i], t: p } }));
    const pick = this.pick(cands.map(m => ({ ps: m.ps!, gen: m.gen, genCons: m.genCons, ret: m.ret, owner: m.owner, name: m.name, st: m.st })), args, new Map(), node ?? this.e.frame.node, `${shortName(cm.owner)}.${cm.name}`);
    if (!pick) {
      // graceful gap: no overload has this function type — a function calling the method by name at run time
      const site = this.c.gap(this.pickFail, node, { kind: 'overload', member: `${shortName(cm.owner)}.${cm.name}`, text: node ? v8Text(node) : cm.name });
      if (!site) return 'null';
      const recv = cm.recv === null ? `(object)typeof(global::${cm.owner})` : `(object)${paren(cm.recv)}`;
      return `global::BdvEngine.Js.JsDyn.Coerce<${ctText(to)}>((object)global::BdvEngine.Js.JsGaps.Method(${site}, ${recv}, ${csStr(cm.name)}))`;
    }
    const call = `${cm.recv ?? 'global::' + pick.m.owner}.${clrId(cm.name)}(${this.emitArgs(pick, args, node ?? this.e.frame.node).join(', ')})`;
    const rt = this.ct(pick.m.ret!, pick.gmap);
    const decl = to.params.map((p, i) => `${ctText(p)} ${ps[i]}`).join(', ');
    const body = to.ret.k === 'void' ? (rt.k === 'void' ? call : `{ _ = ${call}; }`) : this.e.conv({ c: call, t: rt }, to.ret, node);
    return `((${ctText(to)})((${decl}) => ${body}))`;
  }
}

function parseTTEl(s: string): string {
  const t = parseTT(s);
  if (t.name === '[]') return ttTextLocal(t.args[0]);
  if (t.args.length === 1) return ttTextLocal(t.args[0]);
  return 'object';
}
function ttTextLocal(t: TT): string {
  if (t.name === '[]') return ttTextLocal(t.args[0]) + '[]';
  if (t.name === '?') return ttTextLocal(t.args[0]) + '?';
  return t.name + (t.args.length ? '<' + t.args.map(ttTextLocal).join(', ') + '>' : '');
}
export function shortName(full: string) { return full.replace(/^BdvEngine\.(Three\.|Dom\.|WebAudio\.)?/, '').replace(/`\d+$/, ''); }
