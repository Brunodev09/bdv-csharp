// Module-level emission: module static class (vars, functions, __init), classes, enums; and the declaration-level
// services the expression emitter relies on (member lookup, signatures, object literals).
import ts from 'typescript';
import path from 'node:path';
import { type CT, type UT, type Member, DOUBLE, BOOL, STRING, VOID, OBJ, NULLT, nullable, isValueType, unNull, ctEq, ctText, ctSubst, utTok, ctKey } from './model.ts';
import { isTopScope, isRuntimeNamespace, nsPrefix } from './ns.ts';
import { csId, csStr, csNum, Writer } from './util.ts';
import type { Compiler } from './compiler.ts';
import { FnEmitter, type E, skipParens, paren, blockMayFallOff } from './emit.ts';
import { defineImpl } from './finalize.ts';
import { ttCt, parseTT, originOf, bdvFullName } from './clr.ts';
import { NUMERIC_ALIASES } from './dts.ts';
import { clrId } from './clremit.ts';

const SK = ts.SyntaxKind;

export const HEADER = [
  '#nullable disable',
  '#pragma warning disable CS0162, CS0164, CS0168, CS0219, CS0414, CS0649, CS8321, CS0108, CS0114, CS0659, CS0661, CS1998, CS0693, CS8981, CS0628, CS0109, CS4014, CS8618, CS0067',
  'using System;',
  'using BdvEngine.Js;',
  'using JsMap = global::BdvEngine.Three.JsMapAlias;',
].slice(0, 4);

// ════════════════════════════════════════════════════════════════════════════════════════════════
//  Compiler services (attached to Compiler.prototype in compiler.ts)
// ════════════════════════════════════════════════════════════════════════════════════════════════

export function isModuleLevel(this: Compiler, decl: ts.Node): boolean {
  if (ts.isSourceFile(decl)) return true;
  if (ts.isBindingElement(decl)) {
    let p: ts.Node = decl;
    while (ts.isBindingElement(p) || ts.isObjectBindingPattern(p) || ts.isArrayBindingPattern(p)) p = p.parent;
    return ts.isVariableDeclaration(p) && this.isModuleLevel(p);
  }
  if (ts.isVariableDeclaration(decl)) {
    const list = decl.parent;
    const st = list?.parent;
    return !!st && ts.isVariableStatement(st) && isTopScope(st.parent);
  }
  // (a runtime namespace's declarations are module-level too: ns.ts)
  if (ts.isFunctionDeclaration(decl) || ts.isClassDeclaration(decl) || ts.isEnumDeclaration(decl)) return isTopScope(decl.parent);
  if (ts.isExportAssignment(decl)) return true;
  return false;
}

export function moduleMemberName(this: Compiler, sym: ts.Symbol): string {
  const decl = sym.valueDeclaration ?? sym.declarations?.[0];
  if (decl && ts.isExportAssignment(decl)) return '@default';
  if (sym.name === 'default' && decl && ts.isFunctionDeclaration(decl) && !decl.name) return '@default';
  let n = csId((decl ? nsPrefix(decl) : '') + (decl && (ts.isFunctionDeclaration(decl) || ts.isVariableDeclaration(decl)) && decl.name && ts.isIdentifier(decl.name) ? decl.name.text : sym.name));
  if (n === '__init' || n === '__inited' || n === '__Module') n = n + '_';
  return n;
}

/** C# type of a module-level variable / function (functions: delegate type, used as a method group). */
export function moduleMemberCt(this: Compiler, sym: ts.Symbol): CT {
  const decl = sym.valueDeclaration ?? sym.declarations?.[0];
  if (decl && ts.isFunctionDeclaration(decl)) {
    const sig = this.checker.getSignatureFromDeclaration(decl);
    return sig ? this.types.sigCt(sig) : OBJ;
  }
  if (decl && ts.isVariableDeclaration(decl) && this.isStaticArrow(decl)) {
    const sig = this.checker.getSignatureFromDeclaration(skipParens(decl.initializer!) as ts.ArrowFunction);
    return sig ? this.types.sigCt(sig) : OBJ;
  }
  // `const C = THREE.ShaderChunk as unknown as Record<string, string>`: the engine dictionary itself (writes reach it)
  if (decl && ts.isVariableDeclaration(decl) && decl.initializer && ts.getCombinedNodeFlags(decl) & ts.NodeFlags.Const) {
    const soft = this.engineDictSoftCast(decl.initializer);
    if (soft) return soft;
  }
  const t = this.ct(this.checker.getTypeOfSymbol(sym));
  return t.k === 'void' || t.k === 'null' ? OBJ : t;
}

/** `const f = (…) => …` at module level, never reassigned → emitted as a static method. */
export function isStaticArrow(this: Compiler, d: ts.VariableDeclaration): boolean {
  if (!d.initializer || !ts.isIdentifier(d.name)) return false;
  if (!(ts.getCombinedNodeFlags(d) & ts.NodeFlags.Const)) return false;
  const init = skipParens(d.initializer);
  if (!ts.isArrowFunction(init) && !ts.isFunctionExpression(init)) return false;
  if (ts.isFunctionExpression(init) && (init.asteriskToken || init.name)) return false;
  if (d.type) return false;   // explicitly typed as a function type: keep a field (the declared type may be wider)
  return true;
}

export function staticName(this: Compiler, sym: ts.Symbol): string {
  const decl = sym.valueDeclaration;
  const cls = decl?.parent;
  let n = csId(sym.name.startsWith('#') ? '_p_' + sym.name.slice(1) : sym.name);
  if (cls && ts.isClassLike(cls)) {
    const ut = cls.name ? this.types.utForDeclared(this.checker.getSymbolAtLocation(cls.name)!) : null;
    if (ut && n === ut.name) n = n + '_';
    // a static and an instance member with the same name
    const inst = cls.members.find(m => m !== decl && m.name && ts.isIdentifier(m.name) && m.name.text === sym.name && !hasStatic(m));
    if (inst) n = n + '_static';
  }
  return n;
}

export function classMemberName(c: Compiler, ut: UT | null, name: string): string {
  let n = csId(name.startsWith('#') ? '_p_' + name.slice(1) : name);
  if (ut && (n === ut.name)) n = n + '_';
  if (n === '__keys' || n === '__tryGet' || n === '__trySet' || n === '__className') n = n + '_';
  return n;
}

function hasStatic(m: ts.Node): boolean { return !!(ts.canHaveModifiers(m) && ts.getModifiers(m)?.some(x => x.kind === SK.StaticKeyword)); }
function hasMod(m: ts.Node, k: ts.SyntaxKind): boolean { return !!(ts.canHaveModifiers(m) && ts.getModifiers(m)?.some(x => x.kind === k)); }

/** Member of a user type as seen from an access site. */
export function memberOf(this: Compiler, ct: { k: 'user'; ut: UT; args: CT[] }, objT: ts.Type, name: string, node: ts.Node | null): Member | null {
  const ut = ct.ut;
  const map = this.types.substMap(ut, ct.args);
  if (ut.kind === 'class') {
    const declared = ut.tsType;
    let prop = this.checker.getPropertyOfType(declared, name);
    if (!prop && name.startsWith('#')) {
      // ES private names are not reachable by name through the type: find the declaring member
      for (let u: UT | undefined = ut; u && !prop; u = u.baseClass?.ut) {
        const cls = u.decl as ts.ClassDeclaration;
        const m = cls?.members.find(x => x.name && ts.isPrivateIdentifier(x.name) && x.name.text === name);
        if (m) prop = this.checker.getSymbolAtLocation(m.name!);
      }
    }
    if (!prop) return null;
    const d = prop.valueDeclaration ?? prop.declarations?.[0];
    const owner = d && d.parent && ts.isClassLike(d.parent) && d.parent.name ? this.types.utForDeclared(this.checker.getSymbolAtLocation(d.parent.name)!) : ut;
    // a member of a generic ancestor: typed as that class declares it, with the type arguments this class gives it (an
    // erased ancestor — Compiler.erasedGenerics — gives object)
    const om = owner && owner !== ut && owner.typeParams.length ? baseTypeArgMap(ut, owner) : null;
    const sub = (x: CT) => ctSubst(om ? ctSubst(x, om) : x, map);
    if (d && (ts.isMethodDeclaration(d) || ts.isMethodSignature(d))) {
      const sig = this.checker.getSignatureFromDeclaration(d as ts.MethodDeclaration);
      const f = sig ? this.types.sigCt(sig) : OBJ;
      const fs = sub(f);
      return { name, cs: classMemberName(this, owner, name), t: fs, optional: false, readonly: false, method: fs.k === 'fn' ? { params: fs.params, ret: fs.ret, optional: false, paramNames: [] } : undefined };
    }
    let t = om && d && (ts.isPropertyDeclaration(d) || ts.isParameter(d)) ? this.ct(this.checker.getTypeAtLocation(d)) : this.ct(this.checker.getTypeOfSymbol(prop));
    if (om) t = ctSubst(t, om);
    const soft = this.softClrField(prop);
    if (soft) t = soft.store;
    if (prop.flags & ts.SymbolFlags.Optional) t = nullable(t);
    if (this.scriptMode && d && ts.isPropertyDeclaration(d)) t = this.fieldStorageCt(d, t);
    if (this.scriptMode && d && (ts.isGetAccessorDeclaration(d) || ts.isSetAccessorDeclaration(d))) {
      const decls = prop.declarations ?? [];
      t = accessorStorageCt(this, { get: decls.find(ts.isGetAccessorDeclaration), set: decls.find(ts.isSetAccessorDeclaration) }, t);
    }
    return { name, cs: classMemberName(this, owner, name), t: ctSubst(t, map), optional: false, readonly: false };
  }
  const ms = this.types.members(ut);
  const m = ms.find(x => x.name === name);
  if (!m) {
    // a member not on the C# interface (e.g. narrowed union): fall back to the TS property
    return null;
  }
  return { ...m, t: ctSubst(m.t, map) };
}

/** For a union interface: constituents that declare `name`. */
export function unionMembersHaving(this: Compiler, ut: UT, name: string): UT[] | null {
  if (ut.kind !== 'union' || !ut.unionOf) return null;
  return ut.unionOf.filter(u => !!this.checker.getPropertyOfType(u.tsType, name));
}

/** C# parameter type: optional / defaulted parameters are nullable. */
export function paramCsCt(this: Compiler, p: ts.ParameterDeclaration, t: CT): CT {
  if (t.k === 'void') return OBJ;
  if (p.initializer || p.questionToken) return nullable(t);
  return t;
}

/** Indices of TS type parameters that stay C# generic parameters (primitive-constrained ones are erased). */
export function csTypeParamIndices(this: Compiler, decl: ts.SignatureDeclaration | ts.ClassLikeDeclaration | ts.InterfaceDeclaration): number[] {
  const tps = decl.typeParameters ?? [];
  const out: number[] = [];
  tps.forEach((tp, i) => {
    const t = this.checker.getTypeAtLocation(tp);
    const c = this.ct(t);
    if (c.k === 'tp') out.push(i);
  });
  return out;
}

/** `if (cond) { …; super(args); …; return; }` before a constructor's main super(…): the if, the statements before and after
 *  its super call, else null. */
function earlySuperPath(st: ts.Statement): { ifs: ts.IfStatement; pre: ts.Statement[]; call: ts.CallExpression; post: ts.Statement[] } | null {
  if (!ts.isIfStatement(st) || st.elseStatement) return null;
  const body = ts.isBlock(st.thenStatement) ? [...st.thenStatement.statements] : [st.thenStatement];
  const j = body.findIndex(s => ts.isExpressionStatement(s) && ts.isCallExpression(s.expression) && s.expression.expression.kind === SK.SuperKeyword);
  if (j < 0) return null;
  const last = body[body.length - 1];
  if (!last || !ts.isReturnStatement(last) || last.expression) return null;
  return { ifs: st, pre: body.slice(0, j), call: (body[j] as ts.ExpressionStatement).expression as ts.CallExpression, post: body.slice(j + 1) };
}

/** C# result type of a call to a user function: its declared return type with the C# generic arguments substituted
 * (differs from the instantiated TS type when type parameters are erased, or for generic `T | undefined`). */
export function declReturnCt(this: Compiler, decl: ts.SignatureDeclaration, sig: ts.Signature, node: ts.Node, subst?: Map<string, CT>): CT | null {
  // methods returning `this` (fluent APIs): C# returns the declaring class; the call site casts to the receiver's class
  const dsig0 = this.checker.getSignatureFromDeclaration(decl);
  if (dsig0) {
    const rt0 = this.checker.getReturnTypeOfSignature(dsig0);
    if (rt0.flags & ts.TypeFlags.TypeParameter && (rt0 as any).isThisType && !(decl.modifiers?.some(m => m.kind === SK.AsyncKeyword))) {
      const r = this.ct(rt0);
      if (r.k === 'user') return r;
    }
  }
  const classTps = !!(decl.parent && ts.isClassLike(decl.parent) && decl.parent.typeParameters?.length);
  if ((!decl.typeParameters?.length && !classTps) || !subst || (!decl.typeParameters?.length && !subst.size)) return null;
  const dsig = this.checker.getSignatureFromDeclaration(decl);
  if (!dsig) return null;
  const rt = this.checker.getReturnTypeOfSignature(dsig);
  if (rt.flags & ts.TypeFlags.Void) return VOID;
  let r = this.ct(rt);
  if (r.k === 'void' || r.k === 'null') return null;
  const isGen = !!(decl as ts.FunctionDeclaration).asteriskToken;
  if (isGen && r.k !== 'iter') return null;
  return ctSubst(r, subst);
}

export function enumRef(this: Compiler, sym: ts.Symbol): string {
  const decl = sym.declarations!.find(d => ts.isEnumDeclaration(d))!;
  return `global::${this.nsOfFile(decl.getSourceFile())}.${this.enumName(sym)}`;
}
export function enumName(this: Compiler, sym: ts.Symbol): string {
  let n = this.enumNames.get(sym);
  if (!n) {
    const decl = sym.declarations!.find(d => ts.isEnumDeclaration(d))!;
    n = this.types.uniqueName(this.nsOfFile(decl.getSourceFile()), csId(sym.name));
    this.enumNames.set(sym, n);
  }
  return n;
}
export function enumMember(this: Compiler, sym: ts.Symbol, name: string, node: ts.Node): E {
  const decl = sym.declarations!.find(d => ts.isEnumDeclaration(d)) as ts.EnumDeclaration;
  const m = decl.members.find(x => x.name.getText().replace(/^['"]|['"]$/g, '') === name);
  if (!m) { this.error(`unknown enum member ${name}`, node); return { c: '0d', t: DOUBLE }; }
  const v = this.checker.getConstantValue(m);
  return { c: `${this.enumRef(sym)}.${csId(name)}`, t: typeof v === 'string' ? STRING : DOUBLE };
}

// ── signatures & bodies ─────────────────────────────────────────────────────────────────────────

export interface SigParts { header: string; bare: string; pre: string[]; frame: any; ret: CT; isAsync: boolean; isGen: boolean; }

/** C# header (without modifiers for locals) for a function-like declaration, plus parameter prologue. */
export function signatureParts(this: Compiler, fe: FnEmitter, decl: ts.SignatureDeclaration, sig: ts.Signature, name: string, isMember: boolean, overrideParams?: CT[] | null, overrideRet?: CT | null, engineParams?: CT[]): SigParts {
  const isAsync = !!(ts.canHaveModifiers(decl) && ts.getModifiers(decl)?.some(m => m.kind === SK.AsyncKeyword));
  const isGen = !!(decl as ts.FunctionDeclaration).asteriskToken;
  const rt = this.checker.getReturnTypeOfSignature(sig);
  let ret = this.ct(rt);
  if (rt.flags & ts.TypeFlags.Void || (rt.isUnion() && rt.types.every(x => x.flags & (ts.TypeFlags.Void | ts.TypeFlags.Undefined)))) ret = VOID;
  // an override returning another shape than the base: build the value in its own type, convert at return
  const ownRet = overrideRet && !isAsync && !isGen && ret.k !== 'void' ? ret : null;
  if (overrideRet) ret = overrideRet;
  let csRet = ret;
  let innerRet = ret;
  if (isAsync) {
    innerRet = ret.k === 'promise' ? ret.t : OBJ;
    csRet = { k: 'promise', t: innerRet };
  }
  if (isGen && isAsync) {
    // async function*: an async generator object (JsAsyncGen<T>)
    const a0 = ret.k === 'ext' && (ret.name === 'JsAsyncGen' || ret.name === 'IJsAsyncIter') ? ret.args?.[0] : undefined;
    innerRet = a0 && a0.k !== 'void' ? a0 : OBJ;
    csRet = { k: 'ext', name: 'JsAsyncGen', args: [innerRet] };
  } else if (isGen) {
    innerRet = ret.k === 'iter' && ret.t.k !== 'void' ? ret.t : OBJ;
    csRet = { k: 'iter', t: innerRet };
  }
  const pre: string[] = [];
  const ps: string[] = [];
  const thisOff = thisParam(decl) ? 1 : 0;
  decl.parameters.forEach((p, i0) => {
    if (ts.isIdentifier(p.name) && p.name.text === 'this') return;
    const i = i0 - thisOff;
    const psym = sig.parameters[i];
    let pt = psym ? this.ct(this.checker.getTypeOfSymbol(psym)) : OBJ;
    if (overrideParams && overrideParams[i]) pt = overrideParams[i];
    // an engine callback's argument where the TS declares a shape: the engine object itself (see engineCallbackParams)
    if (engineParams?.[i] && unNull(engineParams[i]).k === 'clr' && (pt.k === 'user' || pt.k === 'obj') && ts.isIdentifier(p.name) && !p.initializer) {
      const ep = unNull(engineParams[i]);
      const nm = fe.declare(fe.declSym(p), p.name.text);
      fe.ctOverride.set(fe.declSym(p)!, ep);
      ps.push(`${ctText(ep)} ${nm}`);
      return;
    }
    if (p.dotDotDotToken) {
      const at: CT = pt.k === 'arr' ? pt : { k: 'arr', t: OBJ };
      const hasOptionalBefore = decl.parameters.slice(0, i).some(q => q.initializer || q.questionToken);
      if (ts.isIdentifier(p.name)) {
        const nm = fe.declare(fe.declSym(p), p.name.text);
        // [JsRest]: a dynamic call (JsDyn.CallMethod) packs the remaining arguments into it
        if (hasOptionalBefore) { ps.push(`[global::BdvEngine.Js.JsRest] ${ctText(at)} ${nm} = null`); pre.push(`${nm} ??= new ${ctText(at)}();`); }
        else ps.push(`[global::BdvEngine.Js.JsRest] ${ctText(at)} ${nm}`);
      } else {
        const raw = fe.declare(undefined, '_rest');
        ps.push(`${ctText(at)} ${raw}${hasOptionalBefore ? ' = null' : ''}`);
        if (hasOptionalBefore) pre.push(`${raw} ??= new ${ctText(at)}();`);
        const out: string[] = [];
        fe.bindPattern(p.name, { c: raw, t: at }, this.checker.getTypeAtLocation(p), out);
        pre.push(...out);
      }
      return;
    }
    const csPt = overrideParams?.[i] ?? this.paramCsCt(p, pt);
    // (a C# default only when no required parameter follows: `f(mm: Partial<M> = {}, has: H)` — callers pass every
    // argument before the last required one anyway)
    const optional = (!!(p.initializer || p.questionToken) || pt.k === 'void') && !decl.parameters.slice(i + 1).some(q => !q.initializer && !q.questionToken && !q.dotDotDotToken && !(ts.isIdentifier(q.name) && q.name.text === 'this'));
    if (ts.isIdentifier(p.name)) {
      if (p.initializer) {
        const raw = fe.declare(undefined, '_' + p.name.text);
        // `rim: number | null = null`: the parameter can still hold null after its default applies — keep it nullable
        const declT = this.checker.getTypeAtLocation(p);
        const keepsNull = (declT.isUnion() && declT.types.some(t => t.flags & ts.TypeFlags.Null)) || p.initializer.kind === SK.NullKeyword;
        const own = keepsNull ? this.ct(declT) : unNull(this.ct(declT));
        const nm = fe.declare(fe.declSym(p), p.name.text);
        fe.ctOverride.set(fe.declSym(p)!, own);
        pre.push(`\u0003${ctText(own)} ${nm} = \u0004${raw}\u0005${p.initializer.pos}`);
        // (the raw parameter's C# type: an override keeps its base's, which may differ from this parameter's own)
        ((fe as any).rawParamCt ??= new Map<string, CT>()).set(raw, csPt);
        ps.push(`${ctText(csPt)} ${raw}${optional ? ' = ' + defaultLit(csPt) : ''}`);
      } else {
        const nm = fe.declare(fe.declSym(p), p.name.text);
        if (overrideParams?.[i] && !ctEq(overrideParams[i], this.ct(this.checker.getTypeAtLocation(p)))) {
          // override with a wider base signature: re-declare with the derived type
          const raw = nm;
          const own = this.ct(this.checker.getTypeAtLocation(p));
          const nm2 = fe.declare(fe.declSym(p), p.name.text + '_');
          fe.ctOverride.set(fe.declSym(p)!, own);
          pre.push(`${ctText(own)} ${nm2} = ${fe.conv({ c: raw, t: csPt }, own, p)};`);
        } else fe.ctOverride.set(fe.declSym(p)!, csPt);
        ps.push(`${ctText(csPt)} ${nm}${optional ? ' = ' + defaultLit(csPt) : ''}`);
      }
    } else {
      const raw = fe.declare(undefined, '_p' + i);
      ps.push(`${ctText(csPt)} ${raw}${optional ? ' = ' + defaultLit(csPt) : ''}`);
      const out: string[] = [];
      fe.bindPattern(p.name, { c: raw, t: csPt }, this.checker.getTypeAtLocation(p), out, p.initializer);
      pre.push(...out);
    }
  });
  // an override declaring fewer parameters than the base (JS ignores the extra arguments): pad the C# signature
  if (overrideParams && overrideParams.length > decl.parameters.filter(p => !(ts.isIdentifier(p.name) && p.name.text === 'this')).length) {
    // (optional: callers that see this method's own signature pass fewer arguments)
    for (let i = decl.parameters.length; i < overrideParams.length; i++) ps.push(`${ctText(overrideParams[i])} ${fe.declare(undefined, '_unused' + i)} = default`);
  }
  const tpIdx = decl.typeParameters ? this.csTypeParamIndices(decl) : [];
  const tps = tpIdx.map(i => csId(decl.typeParameters![i].name.text));
  const where = tpIdx.map(i => {
    const tp = this.checker.getTypeAtLocation(decl.typeParameters![i]) as ts.TypeParameter;
    const cc = this.types.constraintOf(tp);
    if (cc && cc.k === 'user') { if (cc.ut.kind === 'class') this.constraintClassIds.add(cc.ut.id); return ` where ${csId(decl.typeParameters![i].name.text)} : ${ctText(cc)}`; }
    return '';
  }).join('');
  const bare = `${name}${tps.length ? '<' + tps.join(', ') + '>' : ''}(${ps.join(', ')})${where}`;
  const header = `${isAsync && !isGen ? 'async ' : ''}${ctText(isGen || isAsync ? csRet : ret)} ${bare}`;
  const frame: any = { ret: innerRet, isAsync, isGen, thisRef: fe.frame.thisRef, thisCt: fe.frame.thisCt, node: decl, srcRet: ownRet ?? undefined };
  // a function declaration reading `this` without a `this:` parameter: the receiver its caller passes (JsThis)
  if (((ts.isFunctionDeclaration(decl) && !thisParam(decl)) || ts.isFunctionExpression(decl)) && !fe.frame.thisRef && decl.body && fe.usesThis(decl.body)) {
    const v = fe.dynThis(decl);
    pre.unshift(v.line);
    frame.thisRef = v.ref; frame.thisCt = v.ct;
  }
  // `arguments` in the body: the parameters as passed, captured before their defaults apply
  const av = argumentsLocal(fe, decl, ps);
  if (av) { pre.unshift(av.line); frame.argumentsVar = av.name; }
  return { header, bare, pre, frame, ret: csRet, isAsync, isGen };
}

/** Does this function's body use `arguments` (its own: arrow functions inside see it, nested functions have theirs)? */
export function usesArguments(decl: ts.Node): boolean {
  let found = false;
  const visit = (n: ts.Node) => {
    if (found) return;
    if (ts.isIdentifier(n) && n.text === 'arguments' && !(ts.isPropertyAccessExpression(n.parent) && n.parent.name === n)) { found = true; return; }
    if ((ts.isFunctionLike(n) && !ts.isArrowFunction(n)) || ts.isClassLike(n)) return;
    ts.forEachChild(n, visit);
  };
  const body = (decl as ts.FunctionLikeDeclaration).body;
  if (body) visit(body);
  return found;
}
/** The `arguments` local of a function using it: `var __arguments = JsArgs.Arguments(required, rest, p0, p1, …)` over its
 * C# parameters (`ps`: "Type name[ = default]"). */
export function argumentsLocal(fe: FnEmitter, decl: ts.Node, ps: string[]): { name: string; line: string } | null {
  if (ts.isArrowFunction(decl) || !usesArguments(decl)) return null;
  const params = ((decl as ts.FunctionLikeDeclaration).parameters ?? []).filter(p => !(ts.isIdentifier(p.name) && p.name.text === 'this'));
  const names = ps.map(p => p.replace(/^\[[^\]]*\]\s*/, '').split('=')[0].trim().split(/\s+/).pop()!);
  const n = Math.min(names.length, params.length);
  const rest = n > 0 && !!params[n - 1].dotDotDotToken;
  let required = 0;
  for (let i = 0; i < n; i++) { const p = params[i]; if (p.questionToken || p.initializer || p.dotDotDotToken) break; required++; }
  const name = fe.declare(undefined, '_arguments');
  return { name, line: `var ${name} = global::BdvEngine.Js.JsArgs.Arguments(${required}, ${rest}${names.slice(0, n).map(x => ', (object)' + x).join('')});` };
}

function defaultLit(t: CT): string {
  if (t.k === 'nullable') return 'null';
  if (isValueType(t) || t.k === 'tp') return 'default';
  return 'null';
}

/** Emit a function body (after the header) — parameter prologue, generator wrapper, statements. */
export function emitFunctionBody(this: Compiler, fe: FnEmitter, decl: ts.FunctionLikeDeclaration, pre: string[], w: Writer) {
  const frame = fe.frame;
  const profNm = (decl as any).name?.getText?.(decl.getSourceFile()) ?? '<fn>';
  if (this.opts.profile && decl.body && !frame.isGen && !frame.isAsync && (!this.opts.profileOnly || this.opts.profileOnly.includes(profNm))) {
    const sf = decl.getSourceFile();
    const ln = sf.getLineAndCharacterOfPosition(decl.getStart(sf)).line + 1;
    const nm = profNm;
    const id = `__prof${this.profIds.length}`;
    this.profIds.push(`${path.relative(this.rootDir, sf.fileName)}:${ln} ${nm}`);
    w.line(`JsProf.Enter(global::${this.rootNs}.__Prof.${id});`);
    w.line('try');
    w.line('{');
    w.indent();
    emitFunctionBodyInner.call(this, fe, decl, pre, w);
    w.dedent();
    w.line('}');
    w.line('finally { JsProf.Exit(); }');
    return;
  }
  emitFunctionBodyInner.call(this, fe, decl, pre, w);
}

/** Must this generator body be a coroutine (JsGenCo) rather than a C# iterator method? Yes when a `yield` is used as a
 *  value (two-way generators), for `yield*` (next / throw / return are forwarded to the inner generator and it has a
 *  value), and for yields inside a try that has a catch clause or inside catch / finally blocks (C# iterators can't
 *  yield there). Generators of plain `yield x;` statements stay iterator methods: next(v) has nothing to deliver, and
 *  throw(e) / return(v) can only run their finally blocks — what disposing the iterator does. */
export function genNeedsCo(body: ts.Node): boolean {
  let need = false;
  const visit = (n: ts.Node, inTry: boolean) => {
    if (need || ts.isFunctionLike(n) || ts.isClassLike(n)) return;
    if (ts.isYieldExpression(n)) {
      let p = n.parent;
      while (ts.isParenthesizedExpression(p)) p = p.parent;
      if (n.asteriskToken || inTry || !ts.isExpressionStatement(p)) { need = true; return; }
    }
    if (ts.isTryStatement(n)) {
      if (n.finallyBlock && hasReturn(n.finallyBlock)) { need = true; return; }
      visit(n.tryBlock, inTry || !!n.catchClause);
      if (n.catchClause) visit(n.catchClause, true);
      if (n.finallyBlock) visit(n.finallyBlock, true);
      return;
    }
    ts.forEachChild(n, c => visit(c, inTry));
  };
  ts.forEachChild(body, c => visit(c, false));
  return need;
}

function hasReturn(n: ts.Node): boolean {
  let f = false;
  const v = (x: ts.Node) => { if (f || ts.isFunctionLike(x) || ts.isClassLike(x)) return; if (ts.isReturnStatement(x)) { f = true; return; } ts.forEachChild(x, v); };
  ts.forEachChild(n, v);
  return f;
}

/** Is this `yield` inside a try statement (of its own function) whose finally block must run when the generator is
 *  closed there (in the try block or a catch clause)? */
export function yieldInFinallyScope(y: ts.Node): boolean {
  for (let c: ts.Node = y, p: ts.Node = y.parent; p; c = p, p = p.parent) {
    if (ts.isFunctionLike(p) || ts.isClassLike(p) || ts.isSourceFile(p)) break;
    if (ts.isTryStatement(p) && p.finallyBlock && c !== p.finallyBlock) return true;
  }
  return false;
}

/** Does a function body contain `return <expr>` (outside nested functions)? */
function hasValueReturn(body: ts.Node): boolean {
  let found = false;
  const visit = (n: ts.Node) => {
    if (found) return;
    if (ts.isReturnStatement(n) && n.expression) { found = true; return; }
    if (ts.isFunctionLike(n)) return;
    ts.forEachChild(n, visit);
  };
  ts.forEachChild(body, visit);
  return found;
}

function emitFunctionBodyInner(this: Compiler, fe: FnEmitter, decl: ts.FunctionLikeDeclaration, pre: string[], w: Writer) {
  const frame = fe.frame;
  if (this.opts.traceCalls && decl.body) {
    const sf = decl.getSourceFile();
    const ln = sf.getLineAndCharacterOfPosition(decl.getStart(sf)).line + 1;
    const nm = (decl as any).name?.getText?.(sf) ?? '<fn>';
    w.line(`JsTrace.Enter(${csStr(`${path.relative(this.rootDir, sf.fileName)}:${ln} ${nm}`)});`);
  }
  // a function on a call-graph cycle: runaway recursion is a RangeError (recursion.ts)
  if (decl.body && !frame.isGen && this.mayRecurse(decl)) w.line('JsStack.Check();');
  // parameter defaults (deferred so the default expressions are emitted inside the frame)
  const prologue = pre.map(p => {
    const m = /^\u0003(.*) = \u0004(.*)\u0005(\d+)$/.exec(p);
    if (!m) return p;
    const param = decl.parameters.find(x => x.initializer && x.initializer.pos === +m[3])!;
    const declT = this.checker.getTypeAtLocation(param);
    const keepsNull = (declT.isUnion() && declT.types.some(t => t.flags & ts.TypeFlags.Null)) || param.initializer!.kind === SK.NullKeyword;
    const own = unNull(this.ct(declT));
    if (keepsNull && isValueType(own)) {
      // `rim: number | null = null`: undefined takes the default (which may be null itself), null stays null
      const init = param.initializer!.kind === SK.NullKeyword ? 'null' : fe.exAs(param.initializer!, nullable(own));
      return `${m[1]} = ${m[2]} ?? ${init};`;
    }
    const rawT: CT = (fe as any).rawParamCt?.get(m[2]) ?? nullable(own);
    return `${m[1]} = ${fe.coalesce({ c: m[2], t: rawT.k === 'obj' || rawT.k === 'user' || rawT.k === 'nullable' ? rawT : nullable(own) }, param.initializer!, own)};`;
  });
  const body = decl.body;
  if (frame.isGen) {
    for (const l of prologue) w.line(l);
    if (body && ts.isBlock(body) && (frame.isAsync || genNeedsCo(body))) {
      // a coroutine generator (JsGenCo; JsAsyncGen for async function*): the body is an async lambda; `yield` awaits the
      // generator, which resumes it with what next(v) / throw(e) / return(v) bring
      const co = fe.declare(undefined, '_co');
      frame.co = co;
      w.line(`var ${co} = new ${frame.isAsync ? 'JsAsyncGen' : 'JsGenCo'}<${ctText(frame.ret)}>();`);
      w.line(`${co}.__Start(async () =>`);
      w.line('{');
      w.indent();
      fe.block(body.statements, w);
      w.dedent();
      w.line('});');
      w.line(frame.isAsync ? `return ${co};` : `return JsIterator.Co(${co});`);
      return;
    }
    const inner = fe.declare(undefined, '_gen');
    if (body && hasValueReturn(body)) {
      // `return x` in a generator: the value is the final {value: x, done: true}
      const it = fe.declare(undefined, '_it');
      frame.genIt = it;
      w.line(`JsIterator<${ctText(frame.ret)}> ${it} = null;`);
      w.line(`${it} = JsIterator.Gen(${inner}());`);
      w.line(`return ${it};`);
    } else w.line(`return JsIterator.Gen(${inner}());`);
    w.line(`System.Collections.Generic.IEnumerable<${ctText(frame.ret)}> ${inner}()`);
    w.line('{');
    w.indent();
    if (body && ts.isBlock(body)) fe.block(body.statements, w);
    w.line('yield break;');
    w.dedent();
    w.line('}');
    return;
  }
  for (const l of prologue) w.line(l);
  if (!body) return;
  if (ts.isBlock(body)) {
    fe.block(body.statements, w);
    if (frame.isAsync && frame.ret.k !== 'void' && !endsWithReturn(body)) w.line('return default;');
    else if (!frame.isAsync && frame.ret.k !== 'void' && !endsWithReturn(body) && mayFallOff(body)) w.line(`return ${fe.defaultNull(frame.ret)};`);
  } else {
    // expression body (arrow)
    if (frame.ret.k === 'void' && !frame.isAsync) fe.exprStatement(body, w);
    else if (frame.isAsync && frame.ret.k === 'obj' && this.ct(this.typeAt(body)).k === 'void') { fe.exprStatement(body, w); w.line('return null;'); }
    else w.line(`return ${fe.exAs(body, frame.ret)};`);
  }
}

function endsWithReturn(b: ts.Block): boolean {
  const last = b.statements[b.statements.length - 1];
  return !!last && (ts.isReturnStatement(last) || ts.isThrowStatement(last));
}
function mayFallOff(b: ts.Block): boolean {
  const last = b.statements[b.statements.length - 1];
  if (!last) return true;
  if (ts.isReturnStatement(last) || ts.isThrowStatement(last)) return false;
  if (ts.isWhileStatement(last) && last.expression.kind === SK.TrueKeyword) return false;
  if (ts.isForStatement(last) && !last.condition) return false;
  if (ts.isSwitchStatement(last)) return true;
  if (ts.isIfStatement(last) && last.elseStatement) {
    const t = ts.isBlock(last.thenStatement) ? !mayFallOff(last.thenStatement) : (ts.isReturnStatement(last.thenStatement) || ts.isThrowStatement(last.thenStatement));
    const e = ts.isBlock(last.elseStatement) ? !mayFallOff(last.elseStatement) : ts.isIfStatement(last.elseStatement) ? !mayFallOff(ts.factory.createBlock([last.elseStatement])) : (ts.isReturnStatement(last.elseStatement) || ts.isThrowStatement(last.elseStatement));
    return !(t && e);
  }
  if (ts.isTryStatement(last)) return mayFallOff(last.tryBlock) || (!!last.catchClause && mayFallOff(last.catchClause.block));
  if (ts.isBlock(last)) return mayFallOff(last);
  return true;
}

// ── object literals ────────────────────────────────────────────────────────────────────────────

export function emitObjectLiteral(this: Compiler, fe: FnEmitter, node: ts.ObjectLiteralExpression, target: { k: 'user'; ut: UT; args: CT[] }): E {
  const ut = target.ut;
  if (ut.kind === 'union' && node.properties.length && ts.isSpreadAssignment(node.properties[0])) {
    // `{ ...shape, k: v }` of a union of object types: a copy of the value's own runtime class, then the other members in order
    let code = `global::BdvEngine.Js.JsMaterialize.Copy(${fe.exAs((node.properties[0] as ts.SpreadAssignment).expression, OBJ)})`;
    for (const p of node.properties.slice(1)) {
      if (ts.isSpreadAssignment(p)) code = `JsObj.Assign(${code}, ${fe.exAs(p.expression, OBJ)})`;
      else if (ts.isPropertyAssignment(p) && (ts.isIdentifier(p.name) || ts.isStringLiteralLike(p.name))) code = `global::BdvEngine.Js.JsMaterialize.With(${code}, ${csStr(p.name.text)}, ${fe.exAs(p.initializer, OBJ)})`;
      else if (ts.isShorthandPropertyAssignment(p)) code = `global::BdvEngine.Js.JsMaterialize.With(${code}, ${csStr(p.name.text)}, ${fe.exAs(p.name, OBJ)})`;
      else { this.error(`object literal member of kind ${SK[p.kind]} for the union type ${ut.name}`, p); return { c: 'null', t: target }; }
    }
    return { c: `JsDyn.Coerce<${ctText(target)}>(${code})`, t: target };
  }
  if (ut.kind !== 'iface') { this.error(`object literal for ${ut.kind} type ${ut.name}`, node); return { c: 'null', t: target }; }
  ut.litUsed = true;
  const map = this.types.substMap(ut, target.args);
  const members = this.types.members(ut).map(m => ({ ...m, t: ctSubst(m.t, map) }));
  const byName = new Map(members.map(m => [m.name, m]));
  const isDynKey = (p: ts.ObjectLiteralElementLike) => !!p.name && ts.isComputedPropertyName(p.name) && !ts.isStringLiteralLike(p.name.expression)
    && !this.typeAt(p.name.expression).isStringLiteral() && !this.typeAt(p.name.expression).isNumberLiteral();
  const usesThis = node.properties.some(p => (ts.isMethodDeclaration(p) || ts.isGetAccessorDeclaration(p) || ts.isSetAccessorDeclaration(p) || ts.isPropertyAssignment(p) && ts.isFunctionExpression(skipParens(p.initializer))) && fe.usesThis(p))
    || node.properties.some(isDynKey);
  // assignments in source order; last writer of a member wins (C# object initialisers cannot assign twice)
  const assigns: { m: Member; code: () => string; src: ts.Node; dyn?: boolean; cond?: { test: string; val: () => string } }[] = [];
  let needSeq = false;
  const spreads: { idx: number; e: E; tv: string; node: ts.Node }[] = [];
  // decided below (needSeq can only be known after scanning spreads)
  let selfVar: string | null = usesThis ? fe.declare(undefined, '_self') : null;
  const litTok = utTok(ut, 'lit') + (target.args.length ? '<' + target.args.map(ctText).join(', ') + '>' : '');
  const selfCt: CT = target;
  for (const p of node.properties) {
    if (ts.isSpreadAssignment(p)) {
      if (!isSimple(p.expression) && assigns.some(a => !isSimple(a.src))) needSeq = true;   // keep JS evaluation order
      // `...(x ?? {})` / `...(x || {})`: spreading {} adds nothing — spread x when present (a typed {} would claim every member)
      let spreadExpr = p.expression;
      let guardNull = false;
      { const x = skipParens(spreadExpr);
        if (ts.isBinaryExpression(x) && (x.operatorToken.kind === SK.QuestionQuestionToken || x.operatorToken.kind === SK.BarBarToken)
            && ts.isObjectLiteralExpression(skipParens(x.right)) && (skipParens(x.right) as ts.ObjectLiteralExpression).properties.length === 0) { spreadExpr = x.left; guardNull = true; } }
      // `...o.paint` with `paint?: …`: spreading undefined / null adds nothing either
      { const rawT = this.typeAt(spreadExpr); if (rawT.isUnion() && rawT.types.some(t => t.flags & (ts.TypeFlags.Undefined | ts.TypeFlags.Null))) guardNull = true; }
      const se = fe.ex(spreadExpr);
      const tv = fe.tmp('s');
      spreads.push({ idx: assigns.length, e: se, tv, node: p });
      const st = unNull(se.t);
      const sT = this.nonNullable(this.typeAt(spreadExpr));
      // an array (or a string) spreads its indices: `{ ...[a, b] }` is `{ 0: a, 1: b }` — keys only known at run time
      if (st.k === 'rec' || st.k === 'obj' || st.k === 'arr' || st.k === 'string') {
        // a record / dynamic object: its keys are only known at run time — copy every own key (undeclared ones go to the
        // literal's extra-key bag) and record them in the key order
        needSeq = true;
        const sk = fe.tmp('sk');
        assigns.push({ m: { name: '\u0000dyn' + assigns.length, cs: '', t: OBJ, optional: false, readonly: false }, dyn: true, src: p, dynKey: sk,
          code: () => `var ${sk} = JsObj.SpreadInto((object)${selfVar}, (object)${tv})` } as any);
        continue;
      }
      // copy in the source's key order (the declared order of its type), so the result's JS key order matches
      const srcOrder = this.checker.getPropertiesOfType(sT).map(x => x.name);
      const rank = (m: Member) => { const i = srcOrder.indexOf(m.name); return i < 0 ? 1e9 : i; };
      const inSrcOrder = members.map((m, i) => ({ m, i })).sort((a, b) => rank(a.m) - rank(b.m) || a.i - b.i).map(x => x.m);
      for (const m of inSrcOrder) {
        let v: E | null = null;
        let optional = true;
        if (st.k === 'user') {
          const sm = this.memberOf(st, sT, m.name, p);
          if (sm) { v = { c: `${tv}.${sm.cs}`, t: sm.t }; optional = sm.optional || !!this.checker.getPropertyOfType(sT, m.name)?.flags && !!(this.checker.getPropertyOfType(sT, m.name)!.flags & ts.SymbolFlags.Optional); }
        } else if (st.k === 'obj' || st.k === 'rec') {
          v = st.k === 'rec' ? { c: `${tv}.getAny(${csStr(m.name)})`, t: OBJ } : { c: `JsDyn.Get(${tv}, ${csStr(m.name)})`, t: OBJ };
        }
        if (!v) continue;
        const vv = v;
        // the result is a data property even when the target member is an accessor: store a constant getter
        if (m.accessor) { assigns.push({ m, code: () => `JsObj.Getter<${ctText(m.t)}>(${fe.conv(vv, m.t, p)})`, src: p }); continue; }
        // a required member of an object-literal type may still be absent at run time (a materialised copy of JSON that
        // lacks it: JsObj.Gone) — then the earlier value stays, like JS
        const mayBeAbsent = st.k === 'user' && st.ut.kind !== 'class' && !m.method && !m.accessor && !optional;
        if (!guardNull && !mayBeAbsent && (!optional || (isValueType(vv.t) && vv.t.k !== 'nullable'))) { assigns.push({ m, code: () => fe.conv(vv, m.t, p), src: p }); continue; }
        const plainGuard = guardNull && (!optional || (isValueType(vv.t) && vv.t.k !== 'nullable'));   // copied whenever x is there (null values too)
        // an optional member is copied only when present (JS copies own properties): keep the earlier value otherwise
        const fo = (mm: Member) => mm.method && !mm.optional ? '__m_' + mm.cs : mm.cs;
        let prevIdx = -1;
        for (let k = assigns.length - 1; k >= 0; k--) if (!assigns[k].dyn && fo(assigns[k].m) === fo(m)) { prevIdx = k; break; }
        const prev = prevIdx >= 0 ? assigns[prevIdx] : null;
        if (prev && !isSimple(prev.src)) needSeq = true;
        const vt = fe.tmp('v');
        const presentT: CT = vv.t.k === 'nullable' ? vv.t.t : vv.t;
        const absentT = mayBeAbsent ? `!JsObj.Gone(${tv}, ${csStr(m.name)})` : '';
        const test = mayBeAbsent ? (guardNull ? `${tv} != null && ${absentT}` : absentT)
          : plainGuard ? `${tv} != null` : `${guardNull ? `${tv} != null && ` : ''}${vv.c} is {} ${vt}`;
        const val = () => plainGuard || mayBeAbsent ? fe.conv(vv, m.t, p) : fe.conv({ c: vt, t: presentT }, m.t, p);
        assigns.push({ m, src: p, cond: { test, val },
          code: () => `(${test} ? ${fe.castTo(val(), m.t)} : ${prev ? fe.castTo(prev.code(), m.t) : fe.defaultNull(m.t)})` });
      }
      // the source's own keys beyond its declared members (an excess property of its literal, a property added later):
      // JS copies those too
      if (st.k === 'user') {
        needSeq = true;
        const sk = fe.tmp('sk');
        const declared = `new string[] { ${srcOrder.map(n => csStr(n)).join(', ')} }`;
        assigns.push({ m: { name: '\u0000dyn' + assigns.length, cs: '', t: OBJ, optional: false, readonly: false }, dyn: true, src: p, dynKey: sk,
          code: () => `var ${sk} = JsObj.SpreadExtras((object)${selfVar}, (object)${tv}, ${declared})` } as any);
      }
      continue;
    }
    let name: string;
    if (ts.isPropertyAssignment(p) || ts.isShorthandPropertyAssignment(p) || ts.isMethodDeclaration(p)) {
      if (ts.isComputedPropertyName(p.name) && !ts.isStringLiteralLike(p.name.expression)) {
        // a computed name whose type is a single string literal (a const) is still a static member name
        const kt = this.typeAt(p.name.expression);
        if (kt.isStringLiteral()) name = kt.value;
        else if (kt.isNumberLiteral()) name = String(kt.value);
        else if (ts.isPropertyAssignment(p)) {
          // a key only known at run time: stored in the object's extra-key bag, in source order
          const keyE = p.name.expression, valE = p.initializer;
          const kt = fe.tmp('dk');
          assigns.push({ m: { name: '\u0000dyn' + assigns.length, cs: '', t: OBJ, optional: false, readonly: false }, dyn: true, src: p, dynKey: kt,
            code: () => `var ${kt} = JsKeys.Key((object)${fe.keyExpr(keyE)}); JsDyn.Set((object)${selfVar}, ${kt}, ${fe.exAs(valE, OBJ)})` } as any);
          continue;
        }
        else if (p.name.expression.getText() === 'Symbol.iterator' && (ts.isMethodDeclaration(p) || ts.isPropertyAssignment(p))) {
          // `[Symbol.iterator]() { … }`: the literal class is iterable (IEnumerable<T> over the function's iterator)
          const el = this.types.iterableElement(ut) ?? OBJ;
          const fnT: CT = { k: 'fn', params: [], ret: { k: 'iter', t: el } };
          const im: Member = { name: '\u0000iterator', cs: '__iter', t: fnT, optional: false, readonly: false };
          const pp = p;
          assigns.push({ m: im, code: () => ts.isMethodDeclaration(pp) ? objMethod(this, fe, pp, im, selfVar, selfCt) : fe.exAs((pp as ts.PropertyAssignment).initializer, fnT), src: p });
          continue;
        }
        else { this.error('computed method names in object literals need a constant key', p); continue; }
      } else name = fe.propName(p.name);
    } else if (ts.isGetAccessorDeclaration(p)) {
      name = fe.propName(p.name);
      const m = byName.get(name);
      if (!m) { this.warn(`object literal getter '${name}' is not part of ${ut.name} (dropped)`, p); continue; }
      // a getter for a plain interface property: the literal class gets a hybrid property (getter or stored value)
      if (!m.accessor) { const om = this.types.members(ut).find(x => x.name === name); if (om) (om as any).hybrid = true; }
      const gm: Member = { ...m, accessor: true };
      assigns.push({ m: gm, code: () => objMethod(this, fe, p as any, { ...m, t: { k: 'fn', params: [], ret: m.t } }, selfVar, selfCt), src: p });
      continue;
    } else if (ts.isSetAccessorDeclaration(p)) {
      name = fe.propName(p.name);
      const m = byName.get(name);
      if (!m) { this.warn(`object literal setter '${name}' is not part of ${ut.name} (dropped)`, p); continue; }
      if (!m.accessor) { const om = this.types.members(ut).find(x => x.name === name); if (om) (om as any).hybrid = true; }
      const sm: Member = { ...m, accessor: true, setter: true } as any;
      assigns.push({ m: sm, code: () => objMethod(this, fe, p as any, { ...m, t: { k: 'fn', params: [m.t], ret: VOID } }, selfVar, selfCt), src: p });
      continue;
    } else { this.error('unsupported member in an object literal', p); continue; }
    const m = byName.get(name);
    if (!m && (ts.isPropertyAssignment(p) || ts.isShorthandPropertyAssignment(p))) {
      // a property the type does not declare (an excess property: `{ air: h, value: 1, float: true }` as SpawnOpts & { lane?:
      // number }): JS keeps it — stored in the object's extra-key bag, in source order (read back dynamically)
      needSeq = true;
      const pn = p;
      assigns.push({ m: { name: '\u0000dyn' + assigns.length, cs: '', t: OBJ, optional: false, readonly: false }, dyn: true, src: p, dynKey: csStr(name),
        code: () => `JsDyn.Set((object)${selfVar}, ${csStr(name)}, ${ts.isPropertyAssignment(pn) ? fe.exAs(pn.initializer, OBJ) : fe.conv(fe.ident(pn.name), OBJ)})` } as any);
      continue;
    }
    if (!m) { this.warn(`object literal property '${name}' is not part of ${ut.name} (dropped)`, p); continue; }
    if (ts.isPropertyAssignment(p) && ts.isFunctionExpression(skipParens(p.initializer)) && fe.usesThis(skipParens(p.initializer))) {
      // `m: function () { … this … }` behaves like a method
      const fn = skipParens(p.initializer) as ts.FunctionExpression;
      assigns.push({ m, code: () => objMethod(this, fe, fn as any, m, selfVar, selfCt), src: p });
    } else if (ts.isPropertyAssignment(p)) {
      const init = p.initializer;
      if (m.method && !m.optional) assigns.push({ m, code: () => fe.exAs(init, m.method!.gen ? OBJ : m.t), src: p });
      else assigns.push({ m, code: () => fe.exAs(init, m.t, m.tsType), src: p });
    } else if (ts.isShorthandPropertyAssignment(p)) {
      assigns.push({ m, code: () => fe.conv(fe.ident(p.name), m.t, p, m.tsType), src: p });
    } else if (ts.isMethodDeclaration(p)) {
      // a generic method (Member.method.gen): its function value with the type parameters erased, in an object slot
      const mm = m.method?.gen ? { ...m, t: this.types.sigCt(this.checker.getSignatureFromDeclaration(p)!) } : m;
      assigns.push({ m, code: () => objMethod(this, fe, p, mm, selfVar, selfCt), src: p });
    }
  }
  // last writer wins (per C# field: a getter and a setter of one name are two fields)
  const fieldOf = (m: Member) => m.method && !m.optional ? '__m_' + m.cs.replace(/^@/, '') : (m as any).setter ? '__set_' + m.cs.replace(/^@/, '') : m.accessor ? '__get_' + m.cs.replace(/^@/, '') : m.cs;
  const final = new Map<string, number>();
  assigns.forEach((a, i) => final.set(a.dyn ? a.m.name : fieldOf(a.m), i));
  const isFinal = (a: typeof assigns[number], i: number) => final.get(a.dyn ? a.m.name : fieldOf(a.m)) === i;
  // JS key order = the literal's order; record it when it differs from the declared member order
  const litOrder: string[] = [];
  for (const a of assigns) if (!a.dyn && !litOrder.includes(a.m.name) && !a.m.name.startsWith('\u0000')) litOrder.push(a.m.name);
  const declOrder = members.map(m => m.name).slice(0, litOrder.length);
  let koInit: string | null = null;
  if (litOrder.join('\u0000') !== declOrder.join('\u0000')) {
    const orders = (ut as any).koOrders ??= [] as string[][];
    let idx = orders.findIndex((o: string[]) => o.join('\u0000') === litOrder.join('\u0000'));
    if (idx < 0) { orders.push(litOrder); idx = orders.length - 1; }
    koInit = `__ko = ${litTok}.__ko${idx}`;
  }
  if (needSeq && !selfVar) selfVar = fe.declare(undefined, '_self');
  if (selfVar) {
    // sequential form: every property in source order (spread members copied only when present)
    const w: string[] = [];
    w.push(`var ${selfVar} = new ${litTok}()${koInit ? ` { ${koInit} }` : ''};`);
    let si = 0;
    assigns.forEach((a, i) => {
      while (si < spreads.length && spreads[si].idx <= i) { w.push(`var ${spreads[si].tv} = ${spreads[si].e.c};`); si++; }
      if (a.dyn) { w.push(`${a.code()};`); return; }
      if (a.cond) { w.push(`if (${a.cond.test}) ${selfVar}.${fieldOf(a.m)} = ${a.cond.val()};`); return; }
      if (!isFinal(a, i) && !assigns.slice(i + 1).some(b => b.cond && fieldOf(b.m) === fieldOf(a.m))) return;
      w.push(`${selfVar}.${fieldOf(a.m)} = ${a.code()};`);
    });
    while (si < spreads.length) { w.push(`var ${spreads[si].tv} = ${spreads[si].e.c};`); si++; }
    if (assigns.some(a => a.dyn)) {
      // computed keys interleave with the static ones: record the real key order
      const seq: string[] = [];
      const seen = new Set<string>();
      for (const a of assigns) {
        if (a.dyn) { seq.push((a as any).dynKey); continue; }
        if (seen.has(a.m.name)) continue;
        seen.add(a.m.name); seq.push(csStr(a.m.name));
      }
      // JsKeys.Order: a computed key naming a declared member (or a key a record spread copied) keeps its first position
      w.push(`${selfVar}.__ko = JsKeys.Order(${seq.join(', ')});`);
    }
    w.push(`return ${selfVar};`);
    return { c: `((Func<${litTok}>)(() => { ${w.join(' ')} }))()`, t: target };
  }
  const inits: string[] = [];
  assigns.forEach((a, i) => { if (isFinal(a, i)) inits.push(`${fieldOf(a.m)} = ${a.code()}`); });
  if (koInit) inits.push(koInit);
  let code = `new ${litTok} { ${inits.join(', ')} }`;
  if (inits.length === 0) code = `new ${litTok}()`;
  for (const s of [...spreads].reverse()) {
    code = `(${s.e.c} is var ${s.tv} ? ${code} : null)`;
  }
  return { c: code, t: target };
}

/** An expression whose evaluation can be moved without observable effect. */
function isSimple(n: ts.Node): boolean {
  if (ts.isShorthandPropertyAssignment(n)) return true;
  if (ts.isPropertyAssignment(n)) n = n.initializer;
  const e = n as ts.Expression;
  if (ts.isIdentifier(e) || ts.isLiteralExpression(e) || e.kind === SK.TrueKeyword || e.kind === SK.FalseKeyword || e.kind === SK.NullKeyword) return true;
  if (ts.isPrefixUnaryExpression(e) && ts.isNumericLiteral(e.operand)) return true;
  if (ts.isPropertyAccessExpression(e)) return isSimple(e.expression);
  if (ts.isArrowFunction(e) || ts.isFunctionExpression(e)) return true;
  return false;
}

export function objMethod(c: Compiler, fe: FnEmitter, p: ts.MethodDeclaration | ts.FunctionExpression, m: Member, selfVar: string | null, selfCt: CT): string {
  const sig = c.checker.getSignatureFromDeclaration(p)!;
  const f = (m.t.k === 'fn' ? m.t : c.types.sigCt(sig)) as { k: 'fn'; params: CT[]; ret: CT };
  const isAsync = !!p.modifiers?.some(x => x.kind === SK.AsyncKeyword);
  // `*range() { … }`: a coroutine generator (JsGenCo) over the method's body
  const isGen = !!p.asteriskToken;
  const innerRet = isGen && isAsync ? (f.ret.k === 'ext' && f.ret.args?.[0] && f.ret.args[0].k !== 'void' ? f.ret.args[0] : OBJ)
    : isGen ? (f.ret.k === 'iter' && f.ret.t.k !== 'void' ? f.ret.t : OBJ) : isAsync ? (f.ret.k === 'promise' ? f.ret.t : OBJ) : f.ret;
  const co = isGen ? fe.declare(undefined, '_co') : undefined;
  fe.frames.push({ ret: innerRet, isAsync, isGen, co, thisRef: selfVar, thisCt: selfCt, node: p });
  const pre: string[] = [];
  const ps = f.params.map((pt, i) => p.parameters[i] ? fe.lambdaParam(p.parameters[i], pt, pre) : `${ctText(pt)} ${fe.declare(undefined, '_p' + i)}`);
  const w = new Writer();
  w.ind = 1;
  for (const l of pre) w.line(l);
  if (isGen) {
    w.line(`var ${co} = new ${isAsync ? 'JsAsyncGen' : 'JsGenCo'}<${ctText(innerRet)}>();`);
    w.line(`${co}.__Start(async () =>`);
    w.line('{');
    w.indent();
    if (p.body) fe.block(p.body.statements, w);
    w.dedent();
    w.line('});');
    w.line(isAsync ? `return ${co};` : `return JsIterator.Co(${co});`);
  } else if (p.body) fe.block(p.body.statements, w);
  if (isGen) { /* returned above */ }
  else if (isAsync && innerRet.k !== 'void') w.line('return default;');
  else if (!isAsync && innerRet.k !== 'void' && (!p.body || blockMayFallOff(p.body))) w.line(`return ${fe.defaultNull(innerRet)};`);
  fe.frames.pop();
  return `(${ctText(isGen && isAsync ? { k: 'fn', params: f.params, ret: { k: 'ext', name: 'JsAsyncGen', args: [innerRet] } } : f)})(${isAsync && !isGen ? 'async ' : ''}(${ps.join(', ')}) =>\n{\n${w.toString()}\n})`;
}

/** Spread args for console.log(...xs): an object[] */
export function spreadToObjects(this: Compiler, fe: FnEmitter, e: E): string {
  return `System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Select(${fe.iterOf(e, null as any, OBJ)}, __o => (object)__o))`;
}

// ════════════════════════════════════════════════════════════════════════════════════════════════
//  Module emitter
// ════════════════════════════════════════════════════════════════════════════════════════════════

export class ModuleEmitter {
  c: Compiler;
  sf: ts.SourceFile;
  ns: string;
  constructor(c: Compiler, sf: ts.SourceFile) { this.c = c; this.sf = sf; this.ns = c.nsOfFile(sf); }

  emit(): string {
    const c = this.c;
    c.currentNs = this.ns;
    const w = new Writer();
    w.line(`// <auto-generated> tsnet from ${path.relative(c.rootDir, this.sf.fileName)} </auto-generated>`);
    for (const h of HEADER) w.line(h);
    w.line(`namespace ${this.ns}`);
    w.line('{');
    w.indent();
    const mod = new Writer();
    mod.ind = w.ind;
    mod.line(`public static partial class __Module`);
    mod.line('{');
    mod.indent();
    const types = new Writer();
    types.ind = w.ind;
    // (enums declared inside functions are written with the module's types: FnEmitter.stmt → localEnum)
    const localEnums = new Writer();
    localEnums.ind = types.ind;
    (c as any).localEnumSink = { me: this, types: localEnums };
    this.rootTypes = new Writer();
    this.rootTypes.ind = 1;
    const init = new Writer();
    init.ind = mod.ind + 1;
    const initFe = new FnEmitter(c, this.sf, null, null, VOID, this.sf);
    // top-level await: the module body is an async method (finishModule)
    if (c.tlaModule(this.sf)) initFe.frames[0].isAsync = true;
    c.pools = [];
    // block-scoped module code whose locals a nested class captures: the module's environment
    initFe.makeEnv(this.sf, init);
    for (const st of this.sf.statements) {
      c.currentNode = st;
      try { this.topStatement(st, mod, types, init, initFe); }
      catch (e) { if (process.env.TSNET_ICE_STACK) console.error((e as Error).stack?.split('\n').filter((l, i, a) => i < 40 || i > a.length - 30).join('\n')); c.error(`internal compiler error: ${(e as Error).message} (${((e as Error).stack ?? '').split('\n')[1]?.trim()})`, c.currentNode ?? st); }
    }
    // classes nested in functions (nested.ts): compiled once at module level, with their class-value classes, and the
    // environments of the functions whose locals they capture
    for (const nc of c.nested.all()) {
      if (nc.cls.getSourceFile() !== this.sf) continue;
      c.currentNode = nc.cls;
      try { this.cls(nc.cls as unknown as ts.ClassDeclaration, types, init, initFe); }
      catch (e) { c.error(`internal compiler error: ${(e as Error).message} (${((e as Error).stack ?? '').split('\n')[1]?.trim()})`, nc.cls); }
    }
    // mixins (mixins.ts): the mixin's body once per base class it is applied to, as a module-level class
    for (const sp of c.mixins.forFile(this.sf)) {
      c.currentNode = sp.mixin;
      const prev = c.mixins.current;
      c.mixins.current = sp;
      try { this.cls(sp.mixin as unknown as ts.ClassDeclaration, types, init, initFe, sp.ut); }
      catch (e) { c.error(`internal compiler error: ${(e as Error).message} (${((e as Error).stack ?? '').split('\n')[1]?.trim()})`, sp.mixin); }
      finally { c.mixins.current = prev; }
    }
    for (const env of c.nested.allEnvs()) {
      if (env.fn.getSourceFile() !== this.sf) continue;
      types.line(`/// <summary>The locals of a function that classes nested in it capture (one per call).</summary>`);
      types.line(`public sealed class ${env.cls}`);
      types.line('{');
      for (const [sym] of env.vars) {
        const r = c.nested.envOf(sym)!;
        types.line(`    public ${ctText(r.ct)} ${r.field}${r.ct.k === 'double' ? ' = double.NaN' : ''};`);
      }
      types.line('}');
    }
    for (const l of localEnums.lines) types.raw(l);
    this.finishModule(w, mod, types, init);
    let text = w.toString() + '\n';
    if (c.pools.length) text += `namespace ${this.ns}\n{\n    internal static class __Pools\n    {\n${c.pools.map(p => '        ' + p).join('\n')}\n    }\n}\n`;
    // script projects: the module's exported classes (and enums) in the project's root namespace, next to its C# scripts
    if (this.rootTypes.lines.length) text += `namespace ${c.csharpNs()}\n{\n${this.rootTypes.toString()}\n}\n`;
    return text;
  }
  /** Script projects: types placed in the project's root namespace (Compiler.isRootClass, rootEnum). */
  rootTypes = new Writer();
  /** cls(): the class-value class text of a nested class, written after the class (nested.ts). */
  nestedCv: Writer | null = null;
  nestedCvOut: string[] = [];

  topStatement(st: ts.Statement, mod: Writer, types: Writer, init: Writer, initFe: FnEmitter) {
    const c = this.c;
    {
      if (ts.isImportDeclaration(st) || ts.isImportEqualsDeclaration(st) || ts.isInterfaceDeclaration(st) || ts.isTypeAliasDeclaration(st)) return;
      if (ts.isExportDeclaration(st)) return;
      if (ts.isModuleDeclaration(st)) {
        // a runtime namespace: its statements are module-level ones (ns.ts), run here in order
        if (!isRuntimeNamespace(st)) return;
        let body: ts.ModuleBody | undefined = st.body;
        while (body && ts.isModuleDeclaration(body)) body = body.body;
        if (body && ts.isModuleBlock(body)) for (const s2 of body.statements) this.topStatement(s2, mod, types, init, initFe);
        return;
      }
      if (hasMod(st, SK.DeclareKeyword)) return;
      if (ts.isFunctionDeclaration(st)) { if (st.body) this.func(st, mod); return; }
      if (ts.isClassDeclaration(st)) { this.cls(st, types, init, initFe); return; }
      if (ts.isEnumDeclaration(st)) { this.enumDecl(st, types, init, initFe); return; }
      if (ts.isVariableStatement(st)) {
        // `const X = class { … }`: the class is declared like `class X { … }` (X is an alias of it)
        for (const d of st.declarationList.declarations) {
          let ini = d.initializer;
          while (ini && (ts.isParenthesizedExpression(ini) || ts.isAsExpression(ini) || ts.isSatisfiesExpression(ini))) ini = ini.expression;
          if (ini && ts.isClassExpression(ini) && c.isAliasDeclaration(d)) this.cls(ini as unknown as ts.ClassDeclaration, types, init, initFe);
        }
        this.moduleVars(st, mod, init, initFe);
        return;
      }
      if (ts.isExportAssignment(st)) {
        const t = c.ct(c.typeAt(st.expression));
        const tt = t.k === 'void' || t.k === 'null' ? OBJ : t;
        mod.line(`public static ${ctText(tt)} @default;`);
        initFe.line(init, st);
        init.line(`@default = ${initFe.exAs(st.expression, tt)};`);
        return;
      }
      // top-level statement → __init
      initFe.stmt(st, init);
    }
  }

  finishModule(w: Writer, mod: Writer, types: Writer, init: Writer) {
    const c = this.c;
    const tla = c.tlaModule(this.sf);
    mod.line('private static bool __inited;');
    if (c.asyncModule(this.sf)) {
      // evaluated asynchronously (top-level await here or in a module it imports): after its async dependencies, once
      mod.line('private static JsPromise<object> __evaluation;');
      mod.line('/// <summary>Evaluate this module once its asynchronous dependencies (their evaluations) have finished.</summary>');
      mod.line(`public static JsPromise<object> __evaluate(params JsPromise<object>[] deps) => __evaluation ??= global::BdvEngine.Js.JsTla.After(deps, ${tla ? '__body' : '() => { __init(); return null; }'});`);
    }
    mod.line('/// <summary>Evaluate this module\'s top-level code (called once, in ES-module order).</summary>');
    if (tla) {
      mod.line('public static void __init() { _ = __evaluate(); }');
      mod.line('private static async JsPromise<object> __body()');
      mod.line('{');
      mod.indent();
      mod.line('if (__inited) return null;');
    } else {
      mod.line('public static void __init()');
      mod.line('{');
      mod.indent();
      mod.line('if (__inited) return;');
    }
    mod.line('__inited = true;');
    for (const l of init.lines) mod.raw(l);
    if (!c.opts.noLines) mod.raw('#line default');
    if (tla) mod.line('return null;');
    mod.dedent();
    mod.line('}');
    mod.dedent();
    mod.line('}');
    // a module a Worker script imports: its state is per thread (Compiler.workerClosure)
    if (c.workerClosure().has(this.sf))
      for (let i = 0; i < mod.lines.length; i++) {
        const m = /^(\s*)((?:public|private|internal) static (?!readonly )(?!class )[^(){}=]*;)$/.exec(mod.lines[i]);
        if (m) mod.lines[i] = `${m[1]}[System.ThreadStatic] ${m[2]}`;
      }
    for (const l of mod.lines) w.raw(l);
    for (const l of types.lines) w.raw(l);
    w.dedent();
    w.line('}');
  }

  /** Module-level function → static method. */
  func(st: ts.FunctionDeclaration, mod: Writer) {
    const c = this.c;
    // `export default function (…) { … }`: its symbol is the module's `default` export
    const sym = st.name ? c.checker.getSymbolAtLocation(st.name) : (st as any).symbol as ts.Symbol | undefined;
    if (!sym) { c.error('anonymous default-exported function', st); return; }
    const sig = c.checker.getSignatureFromDeclaration(st)!;
    // overloads: only the implementation is emitted
    // `function f(this: T, …)`: `this` is an explicit first C# parameter (callers pass the receiver)
    const thisP = thisParam(st);
    const thisCt = thisP ? c.ct(c.checker.getTypeAtLocation(thisP)) : null;
    const fe = new FnEmitter(c, this.sf, thisP ? '__this' : null, thisCt, VOID, st);
    const name = c.moduleMemberName(sym);
    const parts = c.signatureParts(fe, st, sig, name, true, null, null, thisP ? c.engineCallbackParams().get(sym) : c.enginePlainParams().get(sym) as CT[] | undefined);
    fe.frames.push(parts.frame);
    fe.line(mod, st);
    const header = thisP ? parts.header.replace(`${name}(`, `${name}(${ctText(thisCt!)} __this${st.parameters.length > 1 ? ', ' : ''}`) : parts.header;
    mod.line(`public static ${header}`);
    mod.line('{');
    mod.indent();
    c.emitFunctionBody(fe, st, parts.pre, mod);
    mod.dedent();
    mod.line('}');
    if (!c.opts.noLines) mod.raw('#line default');
  }

  moduleVars(st: ts.VariableStatement, mod: Writer, init: Writer, fe: FnEmitter) {
    const c = this.c;
    for (const d of st.declarationList.declarations) {
      if (c.isAliasDeclaration(d)) continue;   // `const C = THREE.Color` / `const { sqrt } = Math`: uses compile to the target
      if (!ts.isIdentifier(d.name)) {
        // destructuring at module level: declare each binding as a static field
        if (!d.initializer) continue;
        const names: ts.Identifier[] = [];
        const collect = (b: ts.BindingName) => { if (ts.isIdentifier(b)) names.push(b); else for (const el of b.elements) if (!ts.isOmittedExpression(el)) collect(el.name); };
        collect(d.name);
        for (const id of names) {
          const sym = c.checker.getSymbolAtLocation(id)!;
          const t = c.moduleMemberCt(sym);
          mod.line(`public static ${ctText(t)} ${c.moduleMemberName(sym)};`);
        }
        fe.line(init, st);
        const src = fe.ex(d.initializer);
        const out: string[] = [];
        // bind into temps, then assign the statics
        fe.bindPattern(d.name, src, c.typeAt(d.initializer), out);
        init.line('{');
        for (const l of out) init.line('    ' + l);
        for (const id of names) {
          const sym = c.checker.getSymbolAtLocation(id)!;
          init.line(`    ${c.modClass(this.sf)}.${c.moduleMemberName(sym)} = ${fe.names.get(sym)};`);
          fe.names.delete(sym);
        }
        init.line('}');
        continue;
      }
      const sym = c.checker.getSymbolAtLocation(d.name)!;
      const name = c.moduleMemberName(sym);
      const ns = c.nsObject(sym);
      if (ns) { this.nsObjectDecl(ns, mod, init, fe); continue; }
      if (c.isStaticArrow(d)) {
        // const f = (…) => … → static method
        const fn = skipParens(d.initializer!) as ts.ArrowFunction;
        const sig = c.checker.getSignatureFromDeclaration(fn)!;
        const ffe = new FnEmitter(c, this.sf, null, null, VOID, fn);
        const parts = c.signatureParts(ffe, fn, sig, name, true);
        ffe.frames.push(parts.frame);
        ffe.line(mod, d);
        mod.line(`public static ${parts.header}`);
        mod.line('{');
        mod.indent();
        c.emitFunctionBody(ffe, fn, parts.pre, mod);
        mod.dedent();
        mod.line('}');
        if (!c.opts.noLines) mod.raw('#line default');
        continue;
      }
      const t = c.moduleMemberCt(sym);
      mod.line(`public static ${ctText(t)} ${name};`);
      if (d.initializer) {
        fe.line(init, d);
        init.line(`${name} = ${fe.exAs(d.initializer, t, c.checker.getTypeOfSymbol(sym))};`);
      } else if (t.k === 'double') {
        // `let x: number;` reads undefined (NaN in arithmetic) until assigned
        init.line(`${name} = double.NaN;`);
      }
    }
  }

  /** A namespace object → nested static class of static methods / fields. */
  nsObjectDecl(ns: NsObj, mod: Writer, init: Writer, fe: FnEmitter) {
    const c = this.c;
    fe.line(mod, ns.decl);
    mod.line(`public static partial class ${ns.csName}`);
    mod.line('{');
    mod.indent();
    fe.line(init, ns.decl);
    for (const [key, p] of ns.members) {
      const cs = csId(key);
      c.currentNode = p;
      if (isFnValue(p)) {
        const fn = (ts.isMethodDeclaration(p) ? p : skipParens((p as ts.PropertyAssignment).initializer)) as ts.FunctionLikeDeclaration;
        const sig = c.checker.getSignatureFromDeclaration(fn)!;
        const ffe = new FnEmitter(c, this.sf, null, null, VOID, fn);
        const parts = c.signatureParts(ffe, fn, sig, cs, true);
        ffe.frames.push(parts.frame);
        ffe.line(mod, p);
        mod.line(`public static ${parts.header}`);
        mod.line('{');
        mod.indent();
        c.emitFunctionBody(ffe, fn, parts.pre, mod);
        mod.dedent();
        mod.line('}');
        continue;
      }
      const psym = c.checker.getPropertyOfType(c.typeAt(ns.lit), key);
      let t = psym ? c.ct(c.checker.getTypeOfSymbol(psym)) : OBJ;
      if (t.k === 'void' || t.k === 'null') t = OBJ;
      mod.line(`public static ${ctText(t)} ${cs};`);
      const val = ts.isPropertyAssignment(p) ? fe.exAs(p.initializer, t, psym ? c.checker.getTypeOfSymbol(psym) : undefined)
        : ts.isShorthandPropertyAssignment(p) ? fe.conv(fe.ident(p.name), t, p) : 'default';
      init.line(`${ns.csName}.${cs} = ${val};`);
    }
    if (!c.opts.noLines) mod.raw('#line default');
    mod.dedent();
    mod.line('}');
  }

  enumDecl(st: ts.EnumDeclaration, w: Writer, init: Writer, initFe: FnEmitter) {
    const c = this.c;
    const sym = c.checker.getSymbolAtLocation(st.name)!;
    const name = c.enumName(sym);
    // script projects: an exported integer enum is also a C# enum in the root namespace — the type exported fields store
    // (the inspector's dropdown, scene files by member name, C# scripts)
    const re = c.rootEnum(sym);
    if (re) {
      c.currentNode = st;
      const rw = this.rootTypes;
      rw.line(`/// <summary>The TypeScript enum ${sym.name} (${path.relative(c.rootDir, this.sf.fileName)}) as a C# enum.</summary>`);
      rw.line(`public enum ${re.name}`);
      rw.line('{');
      for (const [n, v] of re.values) rw.line(`    ${csId(n)} = ${v},`);
      rw.line('}');
    }
    w.line(`public static class ${name}`);
    w.line('{');
    w.indent();
    const entries: { n: string; v: string | number }[] = [];
    // computed members (`X = 'x'.length`, `Y = X + 10`, `Z = f()`): numbers evaluated with the module's code, in order
    const computed = new Set<string>();
    for (const m of st.members) {
      const v = c.checker.getConstantValue(m);
      const n = m.name.getText().replace(/^['"]|['"]$/g, '');
      if (v === undefined) {
        if (!m.initializer) { c.error('enum members must be constant', m); continue; }
        computed.add(n);
        entries.push({ n, v: NaN });
        w.line(`public static double ${csId(n)} = double.NaN;`);
        initFe.line(init, m);
        init.line(`${name}.${csId(n)} = ${initFe.exAs(m.initializer, DOUBLE)};`);
        continue;
      }
      entries.push({ n, v });
      if (typeof v === 'string') w.line(`public const string ${csId(n)} = ${csStr(v)};`);
      else w.line(`public const double ${csId(n)} = ${csNum(v).replace(/^\((.*)\)$/, '$1')};`);
    }
    const nums = entries.filter(e => typeof e.v === 'number');
    w.line('/// <summary>Reverse mapping E[value] → name (numeric members).</summary>');
    w.line('public static string __name(double v)');
    w.line('{');
    w.indent();
    for (const e of [...nums].reverse()) w.line(`if (v == ${computed.has(e.n) ? csId(e.n) : csNum(e.v as number)}) return ${csStr(e.n)};`);
    w.line('return null;');
    w.dedent();
    w.line('}');
    if (computed.size) {
      // the keys of computed values are only known at run time: the enum object is built after its members
      w.line(`public static JsArray<string> __keys() => __object.keys();`);
      w.line(`public static JsArray<object> __values() => __object.values();`);
      w.line(`public static JsArray<JsArray<object>> __entries() => __object.entries<object>();`);
      w.line('/// <summary>The enum as a JS object (Object.keys / for…in / JSON.stringify / key in E).</summary>');
      w.line('public static JsObject __object = new JsObject();');
      for (const e of entries) {
        const val = computed.has(e.n) ? `${name}.${csId(e.n)}` : typeof e.v === 'string' ? csStr(e.v) : csNum(e.v);
        init.line(`${name}.__object.set(${csStr(e.n)}, (object)${val});`);
        if (typeof e.v === 'number') init.line(`${name}.__object.set(JsNumber.ToString(${val}), ${csStr(e.n)});`);
      }
      w.dedent();
      w.line('}');
      return;
    }
    // Object.keys(E): numeric members contribute their value keys first (integer-like keys sort first), then names
    const keyList: string[] = [];
    const valList: string[] = [];
    const objKeys: [string, string][] = [];
    for (const e of entries) {
      objKeys.push([e.n, typeof e.v === 'string' ? csStr(e.v) : `(object)${csNum(e.v)}`]);
      if (typeof e.v === 'number') objKeys.push([String(e.v), csStr(e.n)]);
    }
    const isIdx = (k: string) => /^(0|[1-9]\d*)$/.test(k) && +k < 4294967295;
    const ordered = [...objKeys.filter(k => isIdx(k[0])).sort((a, b) => +a[0] - +b[0]), ...objKeys.filter(k => !isIdx(k[0]))];
    const dedup = new Map<string, string>();
    for (const [k, v] of ordered) dedup.set(k, v);
    w.line(`public static JsArray<string> __keys() => JsArray<string>.Of(${[...dedup.keys()].map(csStr).join(', ')});`);
    w.line(`public static JsArray<object> __values() => JsArray<object>.Of(${[...dedup.values()].join(', ')});`);
    w.line(`public static JsArray<JsArray<object>> __entries() => JsArray<JsArray<object>>.Of(${[...dedup.entries()].map(([k, v]) => `JsArray<object>.Of(${csStr(k)}, ${v})`).join(', ')});`);
    w.line('/// <summary>The enum as a JS object (Object.keys / for…in / JSON.stringify / key in E).</summary>');
    w.line(`public static readonly JsObject __object = JsObject.Of(${[...dedup.entries()].map(([k, v]) => `${csStr(k)}, ${v}`).join(', ')});`);
    w.dedent();
    w.line('}');
  }

  // ── classes ───────────────────────────────────────────────────────────────────────────────
  cls(st: ts.ClassDeclaration, w0: Writer, init: Writer, initFe: FnEmitter, specUt?: UT) {
    const c = this.c;
    const sym = (st.name ? c.checker.getSymbolAtLocation(st.name) : (st as any).symbol as ts.Symbol | undefined)!;
    if (!sym) { c.error('anonymous classes are not supported', st); return; }
    // (a mixin spec: the mixin's body as a class of its own base — mixins.ts)
    const ut = specUt ?? c.types.utForDeclared(sym)!;
    // script projects: exported classes go to the project's root namespace (written after the module's namespace)
    const w = ut.ns !== this.ns ? this.rootTypes : w0;
    const attrs = c.scriptMode ? bdvAttributes(c, st) : [];
    if (attrs.length) { initFe.line(w, st); for (const a of attrs) w.line(a); }
    const selfCt: CT = { k: 'user', ut, args: ut.typeParams.map(n => ({ k: 'tp', name: n }) as CT) };
    const tps = ut.typeParams.length ? '<' + ut.typeParams.join(', ') + '>' : '';
    const isAbstract = hasMod(st, SK.AbstractKeyword);
    const duck = c.isDuck(ut);
    const sealed = !isAbstract && !c.hasSubclasses(ut) && !duck;
    const nc = c.nested.info(st);
    // (a generic nested class: one C# generic class; its class value is not generic — `new N<T>(…)` passes it)
    // a nested class: statics go to its class value (one per evaluation), written after the class
    const cvW = new Writer();
    cvW.ind = (w0 === this.rootTypes ? 1 : w0.ind) + 1;
    this.nestedCv = nc ? cvW : null;
    // (a user-shape constraint is a token: a parameter only ever bound to one class gets that class — see resolveTokens)
    const where = (ut.tpConstraints ?? []).map((cc, i) => cc ? ` where ${ut.typeParams[i]} : ${cc.k === 'user' && !cc.args.length ? `\u0001K${ut.id * 64 + i}\u0002` : ctText(cc)}` : '').join('');
    initFe.line(w, st);
    w.line(`public ${isAbstract ? 'abstract ' : sealed ? `\u0001S${ut.id}\u0002` : ''}partial class ${ut.name}${tps}\u0001H${ut.id}\u0002${where}`);
    w.line('{');
    w.indent();
    const fieldInits: { name: string; t: CT; init: ts.Expression | undefined; node: ts.Node; owner: 'field' }[] = [];
    const paramProps: { name: string; t: CT; param: ts.ParameterDeclaration }[] = [];
    const staticInit = new Writer();
    staticInit.ind = 0;
    const sfe = new FnEmitter(c, this.sf, nc ? 'this' : `${utTok(ut, 'C')}${tps}`, null, VOID, st);
    if (nc) {
      w.line(`/// <summary>The class value (evaluation of the class declaration) this instance was made from.</summary>`);
      w.line(`public ${nc.cvClass} ${nc.cv};`);
      w.line(`global::BdvEngine.Js.JsClassValue global::BdvEngine.Js.IJsNestedInstance.__jsClass => ${nc.cv};`);
    }
    // methods reached through the prototype (`CardBatch.prototype.setColorAt = function …`): class-wide slots
    for (const name of (ut.sym ? c.protoMethods().get(ut.sym) : undefined) ?? []) this.protoPatch(ut, st, name, w, initFe);
    const ctor = st.members.find(m => ts.isConstructorDeclaration(m) && m.body) as ts.ConstructorDeclaration | undefined;
    // parameter properties first (JS defines them before other fields)
    if (ctor) for (const p of ctor.parameters) {
      if (ts.isParameterPropertyDeclaration(p, ctor) && ts.isIdentifier(p.name)) {
        const psym = c.checker.getSymbolAtLocation(p.name)!;
        let t = c.ct(c.checker.getTypeOfSymbol(psym));
        if (p.questionToken) t = nullable(t);
        const nm = classMemberName(c, ut, p.name.text);
        paramProps.push({ name: nm, t, param: p });
        if (c.scriptMode && ts.getCombinedModifierFlags(p) & (ts.ModifierFlags.Private | ts.ModifierFlags.Protected)) w.line('[global::System.ComponentModel.Browsable(false)]');
        if (!c.overridesBaseField(ut, p.name.text)) w.line(`public ${ctText(t)} ${nm};`);
      }
    }
    const fields: string[] = [];
    const definable: { name: string; cs: string; t: CT }[] = [];
    if (c.scriptMode) {
      // a script / resource class is created by the scene loader by type name: it needs a parameterless constructor
      const icb = inheritedClrBase(ut);
      const engineBase = icb && icb.k === 'clr' && (c.clrApi().derives(icb.name, 'BdvEngine.NodeScript') || c.clrApi().derives(icb.name, 'BdvEngine.Resource'));
      if (engineBase && ctor && ctor.parameters.some(p => !p.initializer && !p.questionToken)) c.error(`${ut.name}: a script / resource class needs a constructor without required parameters (the scene loader creates it by type name)`, ctor);
      // the modules' top-level code runs before the first use of a script class (its static constructor)
      if (ut.ns !== this.ns && !ut.typeParams.length) w.line(`static ${ut.name}() { global::${c.nsOfScriptsProgram()}.__Program.Init(); }`);
    }
    for (const m of st.members) {
      c.currentNode = m;
      // static blocks run interleaved with the static field initialisers, in source order (like JS)
      if (ts.isClassStaticBlockDeclaration(m)) { sfe.block(m.body.statements, staticInit); continue; }
      if (ts.isPropertyDeclaration(m)) {
        const name = c.memberKeyName(m.name);
        const isStatic = hasStatic(m);
        const psym = c.checker.getSymbolAtLocation(m.name);
        let t = psym ? c.ct(c.checker.getTypeOfSymbol(psym)) : OBJ;
        // (an engine-class field filled with an unrelated engine class through an assertion: the common base — softClrField)
        const soft = !isStatic ? c.softClrField(psym) : null;
        if (soft) t = soft.store;
        if (m.questionToken) t = nullable(t);
        if (t.k === 'void' || t.k === 'null') t = OBJ;
        if (c.scriptMode) {
          t = c.fieldStorageCt(m, t);
          const fa = bdvAttributes(c, m);
          if (fa.length) { initFe.line(w, m); for (const a of fa) w.line(a); }
          // private / protected / #private TS members stay public in C# (generated code reaches them), hidden from the
          // editor like a C# script's privates
          if (!isStatic && isNonPublic(m)) w.line('[global::System.ComponentModel.Browsable(false)]');
        }
        if (isStatic) {
          const nm = c.staticName(psym!);
          if (nc) cvW.line(`public ${ctText(t)} ${nm}${t.k === 'double' ? ' = double.NaN' : ''};`);
          else w.line(`public static ${ctText(t)} ${nm};`);
          if (m.initializer) {
            sfe.line(staticInit, m);
            staticInit.line(`${nm} = ${sfe.exAs(m.initializer, t, psym ? c.checker.getTypeOfSymbol(psym) : undefined)};`);
          }
          continue;
        }
        const nm = classMemberName(c, ut, name);
        if (hasMod(m, SK.AbstractKeyword)) { w.line(`public abstract ${ctText(t)} ${nm} { get; set; }`); continue; }
        // `declare uniforms: SpriteUniforms & …` over a member the engine base class has: no storage of its own — the
        // engine's member is the property (emit.propAccessCore reads it through the binding)
        if (hasMod(m, SK.DeclareKeyword) && declaresEngineMember(c, ut, name)) continue;
        const ov = c.overridesBaseField(ut, name);
        // a field redeclared with a narrower type (`declare view: RigView` over the base's `view: CharacterView | null`): one
        // storage (the base field), seen from this class as its own type
        const bf = ov === 'field' ? baseFieldCt(c, ut, name) : null;
        if (bf && !ctEq(bf.t, t) && !ctEq(unNull(bf.t), unNull(t))) {
          const own = classMemberName(c, bf.ut, name);
          w.line(`public new ${ctText(t)} ${nm} { get => ${initFe.conv({ c: `base.${own}`, t: bf.t }, t)}; set => base.${own} = ${initFe.conv({ c: 'value', t }, bf.t)}; }`);
        }
        if (ov === 'prop') w.line(`public override ${ctText(t)} ${nm} { get; set; }`);
        else if (!ov && c.definableDecls.has(m)) {
          // Object.defineProperty may turn it into an accessor: get / set slots + the stored value (IJsDefine)
          const b = nm.replace(/^@/, ''), T = ctText(t);
          w.line(`public System.Func<${T}> __get_${b};`);
          w.line(`public System.Action<${T}> __set_${b};`);
          w.line(`private ${T} __v_${b};`);
          w.line(`public ${T} ${nm} { get => __get_${b} != null ? __get_${b}() : __v_${b}; set { if (__set_${b} != null) __set_${b}(value); else if (__get_${b} != null) throw new JsError.TypeError("Cannot set property ${name} of #<${ut.name}> which has only a getter"); else __v_${b} = value; } }`);
          definable.push({ name, cs: nm, t });
        }
        else if (!ov) w.line(`public ${ctText(t)} ${nm};`);
        if (!hasMod(m, SK.DeclareKeyword)) fieldInits.push({ name: nm, t, init: m.initializer, node: m, owner: 'field' });
      }
    }
    if (definable.length) {
      const inherited = c.ancestorDefinable(ut);
      defineImpl(w, definable, inherited ? 'public override' : sealed ? 'public' : 'public virtual', inherited ? 'base.__define(key, __g, __s, __hv, __val)' : null);
    }
    // constructor
    this.ctor(st, ut, selfCt, ctor, fieldInits, paramProps, w);
    // methods & accessors
    const accessors = new Map<string, { get?: ts.GetAccessorDeclaration; set?: ts.SetAccessorDeclaration }>();
    for (const m of st.members) {
      c.currentNode = m;
      if (ts.isMethodDeclaration(m)) { this.method(st, ut, selfCt, m, nc && hasStatic(m) ? cvW : w); continue; }
      if (ts.isGetAccessorDeclaration(m) || ts.isSetAccessorDeclaration(m)) {
        const key = (hasStatic(m) ? 'static:' : '') + c.memberKeyName(m.name);
        const e = accessors.get(key) ?? {};
        if (ts.isGetAccessorDeclaration(m)) e.get = m; else e.set = m;
        accessors.set(key, e);
        continue;
      }
      if (ts.isClassStaticBlockDeclaration(m)) continue;   // (emitted with the static fields, above)
      // (an index signature: keys beyond the declared members live in the instance's extra-key table — JsExpando)
      if (ts.isSemicolonClassElement(m)) continue;
    }
    for (const [key, acc] of accessors) this.accessor(st, ut, selfCt, key, acc, nc && key.startsWith('static:') ? cvW : w);
    if (duck) this.duckClass(st, ut, w);
    if (nc) {
      // the class value: environments, statics (fields, methods, accessors) and their initialisation, construction /
      // instanceof / name for the class used as a value
      const cvLines: string[] = [];
      const ps: string[] = [], as: string[] = [];
      nc.envs.forEach((e, i) => { cvLines.push(`public global::${e.ns}.${e.cls} ${e.local};`); ps.push(`global::${e.ns}.${e.cls} __e${i}`); as.push(`this.${e.local} = __e${i};`); });
      if (nc.baseNested) { cvLines.push(`public ${nc.baseNested.cvClass} __base;`); ps.push(`${nc.baseNested.cvClass} __b`); as.push('this.__base = __b;'); }
      const ector = c.effectiveCtor(ut);
      const cfe = new FnEmitter(c, this.sf, null, null, VOID, st);
      // (a generic class constructed through its class value: its type parameters are object)
      const tpObj = new Map<string, CT>(ut.typeParams.map(n => [n, OBJ] as [string, CT]));
      const cargs = ector ? ector.parameters.map((p, i) => {
        const pt = ctSubst(c.paramCsCt(p, c.ct(c.checker.getTypeAtLocation(p))), tpObj);
        const opt = !!(p.initializer || p.questionToken);
        if (p.dotDotDotToken) { const el = pt.k === 'arr' ? pt.t : OBJ; return `new JsArray<${ctText(el)}>(System.Linq.Enumerable.Select(System.Linq.Enumerable.Skip(__a, ${i}), __x => JsDyn.Coerce<${ctText(el)}>(__x)))`; }
        return opt ? `(__a.Length > ${i} ? JsDyn.Coerce<${ctText(pt)}>(__a[${i}]) : default)` : `JsDyn.Coerce<${ctText(pt)}>(__a.Length > ${i} ? __a[${i}] : null)`;
      }) : [];
      void cfe;
      const self = ut.name + (ut.typeParams.length ? '<' + ut.typeParams.map(() => 'object').join(', ') + '>' : '');
      this.nestedCvOut.push([
        `/// <summary>A class value of ${self} (one per evaluation of the class: its statics and captured environments).</summary>`,
        `public sealed partial class ${nc.cvName} : global::BdvEngine.Js.JsClassValue`,
        '{',
        ...cvLines.map(l => '    ' + l),
        `    public ${nc.cvName} ${nc.cv} => this;`,
        ...cvW.lines.map(l => l),
        `    public ${nc.cvName}(${ps.join(', ')})`,
        '    {',
        ...as.map(l => '        ' + l),
        ...staticInit.lines.map(l => l.startsWith('#') ? l : '        ' + l),
        ...(c.opts.noLines ? [] : ['#line default']),
        '    }',
        `    public override string name => ${csStr(nc.cls.name ? nc.cls.name.text : nestedAnonName(nc.cls))};`,
        ut.typeParams.length ? `    public override bool IsInstance(object o) => o is global::BdvEngine.Js.IJsNestedInstance __x && __x.__jsClass == this;`
          : `    public override bool IsInstance(object o) => o is ${self} __x && __x.${nc.cv} == this;`,
        ut.abstract ? `    public override object Construct(object[] __a) => throw new JsError.TypeError("Cannot construct an abstract class");`
          : `    public override object Construct(object[] __a) => new ${self}(${['this', ...cargs].join(', ')});`,
        '}',
      ].join('\n'));
    }
    // members named by a symbol (`[KEY] = 1`, `[KEY]() {…}`): their keys are evaluated when the class is defined (before
    // its static initialisers); dynamic reads / writes match them by key (finalize: jsObjectImpl), fields are own symbol keys
    if (!nc) {
      const symMembers: { cs: string; key: string; ct: CT; method: boolean }[] = [];
      const pre: string[] = [];
      const seenGet = new Set<string>();
      for (const m of st.members) {
        if (!(ts.isPropertyDeclaration(m) || ts.isMethodDeclaration(m) || ts.isGetAccessorDeclaration(m)) || hasStatic(m) || !m.name || !ts.isComputedPropertyName(m.name)) continue;
        const kx = m.name.expression;
        // (iterator / asyncIterator members compile to the iteration interfaces; toPrimitive / toStringTag are matched
        // by key like any symbol: Js.ToNumber / ToStr / JsObjectTag ask for them)
        if (/^Symbol\.(iterator|asyncIterator|hasInstance)$/.test(kx.getText())) continue;
        if (!(c.typeAt(kx).flags & ts.TypeFlags.ESSymbolLike)) continue;
        if (ts.isMethodDeclaration(m) && !m.body) continue;
        if (ts.isGetAccessorDeclaration(m)) {
          const cs = classMemberName(c, ut, c.memberKeyName(m.name));
          if (seenGet.has(cs)) continue;
          seenGet.add(cs);
          const key = `__symk_${cs.replace(/^@/, '')}`;
          w.line(`public static string ${key};`);
          pre.push(`${key} = global::BdvEngine.Js.JsSymbol.KeyOf(${sfe.exAs(kx, OBJ)});`);
          const psym = c.checker.getSymbolAtLocation(m.name);
          const ct = psym ? c.ct(c.checker.getTypeOfSymbol(psym)) : OBJ;
          symMembers.push({ cs, key, ct: ct.k === 'void' || ct.k === 'null' ? OBJ : ct, method: false, getter: true } as any);
          continue;
        }
        const cs = classMemberName(c, ut, c.memberKeyName(m.name));
        const key = `__symk_${cs.replace(/^@/, '')}`;
        w.line(`public static string ${key};`);
        pre.push(`${key} = global::BdvEngine.Js.JsSymbol.KeyOf(${sfe.exAs(kx, OBJ)});`);
        const psym = c.checker.getSymbolAtLocation(m.name);
        const ct = ts.isMethodDeclaration(m) ? c.types.sigCt(c.checker.getSignatureFromDeclaration(m)!) : (psym ? c.ct(c.checker.getTypeOfSymbol(psym)) : OBJ);
        symMembers.push({ cs, key, ct: ct.k === 'void' || ct.k === 'null' ? OBJ : ct, method: ts.isMethodDeclaration(m) });
      }
      const fieldKeys = symMembers.filter(x => !x.method && !(x as any).getter).map(x => x.key);
      if (fieldKeys.length) pre.push(`global::BdvEngine.Js.JsSymbols.DeclareFields(typeof(${utTok(ut, 'C')}${ut.typeParams.length ? '<' + ut.typeParams.map(() => ',').join('').slice(1) + '>' : ''}), ${fieldKeys.join(', ')});`);
      if (pre.length) staticInit.lines.unshift(...pre.map(l => '    '.repeat(staticInit.ind) + l));
      (ut as any).symMembers = symMembers;
    }
    if (staticInit.lines.length && !nc) {
      w.line('public static void __static_init()');
      w.line('{');
      w.indent();
      for (const l of staticInit.lines) w.raw(l);
      if (!c.opts.noLines) w.raw('#line default');
      w.dedent();
      w.line('}');
      init.line(`${utTok(ut, 'C')}${ut.typeParams.length ? '<' + ut.typeParams.map(() => 'object').join(', ') + '>' : ''}.__static_init();`);
    }
    if (!c.opts.noLines) w.raw('#line default');
    w.line(`\u0001X${ut.id}\u0002`);
    w.dedent();
    w.line('}');
    if (nc) { for (const t of this.nestedCvOut.splice(0)) for (const l of t.split('\n')) w.raw(' '.repeat(w.ind * 4) + l); this.nestedCv = null; }
    c.classFields.set(ut, { paramProps: paramProps.map(p => p.name), fields: fieldInits.map(f => f.name), tsNames: [...paramProps.map(p => (p.param.name as ts.Identifier).text), ...fieldInits.map(f => c.memberKeyName((f.node as ts.PropertyDeclaration).name))] });
  }

  ctor(st: ts.ClassDeclaration, ut: UT, selfCt: CT, ctor: ts.ConstructorDeclaration | undefined, fieldInits: { name: string; t: CT; init: ts.Expression | undefined; node: ts.Node }[], paramProps: { name: string; t: CT; param: ts.ParameterDeclaration }[], w: Writer) {
    const c = this.c;
    // a nested class (nested.ts): the class value is the constructor's hidden first parameter (and the nested base's)
    const nc = c.nested.info(st);
    const withCv = (h: string) => { if (!nc) return h; const i = h.indexOf('('); return h.slice(0, i + 1) + `${nc.cvClass} ${nc.cv}` + (h[i + 1] === ')' ? '' : ', ') + h.slice(i + 1); };
    const baseCv = (b: string) => {
      if (!nc?.baseNested) return b;
      if (!b) return ` : base(${nc.cv}.__base)`;
      return ` : base(${nc.cv}.__base` + (b.startsWith(' : base()') ? '' : ', ') + b.slice(' : base('.length);
    };
    const cvAssign = (body: Writer) => { if (nc) body.line(`this.${nc.cv} = ${nc.cv};`); };
    const fe = new FnEmitter(c, this.sf, 'this', selfCt, VOID, ctor ?? st);
    const emitInits = (body: Writer) => {
      for (const f of fieldInits) {
        if (!f.init) {
          if (f.t.k === 'double') body.line(`this.${f.name} = double.NaN;`);
          continue;
        }
        fe.line(body, f.node);
        const psym = c.checker.getSymbolAtLocation((f.node as ts.PropertyDeclaration).name);
        body.line(`this.${f.name} = ${fe.exAs(f.init, f.t, psym ? c.checker.getTypeOfSymbol(psym) : undefined)};`);
      }
    };
    if (!ctor) {
      // implicit constructor: forward to the base constructor (or none)
      const baseCtor = c.effectiveCtor(ut.baseClass?.ut ?? null);
      if (ut.baseClass && baseCtor) {
        const sig = c.checker.getSignatureFromDeclaration(baseCtor)!;
        const parts = c.signatureParts(fe, baseCtor, sig, ut.name, true);
        const header = parts.bare;
        const fwd = baseCtor.parameters.map(p => fe.names.get(fe.declSym(p)!) ?? '').map((n, i) => {
          const p = baseCtor.parameters[i];
          // forward the raw (nullable) value for defaulted params
          const raw = parts.header.match(new RegExp(`\\b(_+${(p.name as ts.Identifier).text})\\b`));
          return p.initializer && raw ? raw[1] : n;
        });
        w.line(`public ${withCv(header.replace(/^async /, ''))}${baseCv(` : base(${fwd.join(', ')})`)}`);
      } else if (ut.isErrorClass) {
        w.line(`public ${ut.name}(string message = null) : base(message)`);
      } else if (ut.clrBase && !ut.baseClass && c.clrApi().types.get(fe.clr.fullOf(ut.clrBase) ?? '')?.ctors?.some(k => k.ps.length > 0)) {
        // an engine base class (`class Batch extends THREE.InstancedMesh { … }` without a constructor): JS passes the
        // arguments through — one forwarding constructor per engine constructor (`new Batch(…)` picks it like the engine's)
        const api = c.clrApi();
        const lit = (v: unknown, t: CT) => v === null || v === undefined ? 'default' : typeof v === 'boolean' ? String(v) : typeof v === 'number' ? (t.k === 'double' ? csNum(v) : String(v)) : typeof v === 'string' ? csStr(v) : 'default';
        for (const k of api.types.get(fe.clr.fullOf(ut.clrBase)!)!.ctors!) {
          const ps = k.ps.map((p, i) => { const t = ttCt(api, parseTT(p.t)); return `${p.params ? 'params ' : ''}${ctText(t)} p${i}${p.opt ? ' = ' + lit(p.def, t) : ''}`; });
          w.line(`public ${withCv(`${ut.name}(${ps.join(', ')})`)}${baseCv(` : base(${k.ps.map((_, i) => 'p' + i).join(', ')})`)}`);
          w.line('{');
          w.indent();
          cvAssign(w);
          emitInits(w);
          w.dedent();
          w.line('}');
        }
        return;
      } else {
        w.line(`public ${withCv(`${ut.name}()`)}${baseCv('')}`);
      }
      w.line('{');
      w.indent();
      cvAssign(w);
      if (ut.isErrorClass && !ut.baseClass) w.line(`this.name = "Error";`);
      emitInits(w);
      w.dedent();
      w.line('}');
      return;
    }
    // `constructor(...args: any[]) { super(...args); … }` (mixins, pass-through subclasses): the constructor takes the base
    // constructor's parameters and forwards them; `args` holds them for the rest of the body
    {
      const st0 = ctor.body?.statements[0];
      const rp = ctor.parameters.length === 1 && ctor.parameters[0].dotDotDotToken && ts.isIdentifier(ctor.parameters[0].name) ? ctor.parameters[0] : null;
      const sc = st0 && ts.isExpressionStatement(st0) && ts.isCallExpression(st0.expression) && st0.expression.expression.kind === SK.SuperKeyword ? st0.expression : null;
      const baseCtor = ut.baseClass ? c.effectiveCtor(ut.baseClass.ut) : null;
      if (rp && sc && ut.baseClass && isPassThroughCtor(ctor)) {
        const bsig = baseCtor ? c.checker.getSignatureFromDeclaration(baseCtor)! : null;
        const bparts = baseCtor ? c.signatureParts(fe, baseCtor, bsig!, ut.name, true) : null;
        const fwd = baseCtor ? baseCtor.parameters.map(p => fe.names.get(fe.declSym(p)!) ?? '').map((n, i) => {
          const p = baseCtor.parameters[i];
          const raw = bparts!.header.match(new RegExp(`\\b(_+${(p.name as ts.Identifier).text})\\b`));
          return p.initializer && raw ? raw[1] : n;
        }) : [];
        w.line(`public ${withCv(bparts ? bparts.bare.replace(/^async /, '') : `${ut.name}()`)}${baseCv(baseCtor ? ` : base(${fwd.join(', ')})` : '')}`);
        w.line('{');
        w.indent();
        cvAssign(w);
        fe.frames.push({ ...(bparts?.frame ?? fe.frame), ret: VOID, thisRef: 'this', thisCt: selfCt });
        const an = fe.declare(fe.declSym(rp), (rp.name as ts.Identifier).text);
        w.line(`var ${an} = global::BdvEngine.Js.JsArgs.Arguments(0, false${fwd.map(f => ', (object)' + f).join('')});`);
        emitInits(w);
        for (const s2 of ctor.body!.statements.slice(1)) fe.stmt(s2, w);
        fe.frames.pop();
        w.dedent();
        w.line('}');
        return;
      }
    }
    const sig = c.checker.getSignatureFromDeclaration(ctor)!;
    const parts = c.signatureParts(fe, ctor, sig, ut.name, true);
    fe.frames.push({ ...parts.frame, ret: VOID, thisRef: 'this', thisCt: selfCt });
    const header = parts.bare;
    const stmts = ctor.body!.statements;
    let superIdx = stmts.findIndex(s => ts.isExpressionStatement(s) && ts.isCallExpression(s.expression) && s.expression.expression.kind === SK.SuperKeyword);
    let baseCall = '';
    if (superIdx >= 0) {
      const call = (stmts[superIdx] as ts.ExpressionStatement).expression as ts.CallExpression;
      const ssig = c.checker.getResolvedSignature(call);
      const sdecl = ssig?.declaration;
      if (superIdx > 0 && sdecl && ts.isConstructorDeclaration(sdecl) && sdecl.parameters.length > 0) {
        // statements before super(...): run them (and compute the super arguments) in a static helper whose out
        // parameters carry the arguments and the locals the rest of the constructor uses
        const hw = new Writer();
        hw.ind = w.ind + 1;
        const prologueW = new Writer();
        prologueW.ind = hw.ind;
        c.emitFunctionBody(fe, { ...ctor, body: undefined } as any, parts.pre, prologueW);
        for (const l of prologueW.lines) hw.raw(l);
        fe.frames.push({ ...parts.frame, ret: VOID, thisRef: null, thisCt: null });
        const locals: { name: string; t: CT }[] = [];
        // early super paths (`if (!o) { super(); return; }` before the main super(…): three's clone() calls
        // `new this.constructor()`): the helper reports which path ran (__path) with that path's super arguments, the
        // constructor body runs that path's statements after its super call
        const early: { k: number; post: readonly ts.Statement[]; lines: string[] }[] = [];
        for (let i = 0; i < superIdx; i++) {
          const ep = earlySuperPath(stmts[i]);
          if (ep) {
            const k = early.length + 1;
            const esig = c.checker.getResolvedSignature(ep.call);
            const edecl = esig?.declaration;
            if (!esig || !edecl || !ts.isConstructorDeclaration(edecl) || edecl.parameters.length !== sdecl.parameters.length) { c.error('super(...) calls on different paths must reach the same base constructor', ep.call); continue; }
            hw.line(`if (${fe.cond(ep.ifs.expression)})`);
            hw.line('{');
            hw.indent();
            for (const b of ep.pre) fe.stmt(b, hw);
            const eargs = fe.argList(ep.call.arguments, esig, edecl);
            early.push({ k, post: ep.post, lines: eargs });
            hw.line(`__path = ${k};`);
            hw.line(`/*EARGS_${k}*/`);
            hw.line('/*LOCALS*/');
            hw.line('return true;');
            hw.dedent();
            hw.line('}');
            continue;
          }
          fe.stmt(stmts[i], hw);
          if (ts.isVariableStatement(stmts[i])) for (const d of (stmts[i] as ts.VariableStatement).declarationList.declarations) {
            const ids: ts.Identifier[] = [];
            const collect = (b: ts.BindingName) => { if (ts.isIdentifier(b)) ids.push(b); else for (const el of b.elements) if (!ts.isOmittedExpression(el)) collect(el.name); };
            collect(d.name);
            for (const id of ids) {
              const sym = c.checker.getSymbolAtLocation(id)!;
              const nm = fe.names.get(sym);
              if (nm) locals.push({ name: nm, t: fe.symCt(sym) });
            }
          }
        }
        // (an engine base class: the arguments keep their own types here; the base call picks the engine overload —
        // `super(geo, mat)` reaches Mesh(BufferGeometry, Material), not a `Material | Material[]` object)
        const clrFull = ut.clrBase && !ut.baseClass && originOf(c, sdecl) !== 'user' ? fe.clr.fullOf(ut.clrBase) : null;
        const natural = clrFull ? call.arguments.map(a => { const e = fe.ex(a); return e.t.k === 'null' || e.t.k === 'void' ? { c: fe.conv(e, OBJ), t: OBJ } : e; }) : null;
        const sargs = natural ? natural.map(e => e.c) : fe.argList(call.arguments, ssig!, sdecl);
        fe.frames.pop();
        const sTypes = natural ? natural.map(e => e.t) : sdecl.parameters.map((p, i) => c.paramCsCt(p, c.ct(c.checker.getTypeOfSymbol(ssig!.parameters[i]))));
        const helper = fe.tmp('preSuper');
        const plist = header.slice(header.indexOf('(') + 1, header.lastIndexOf(')'));
        const pnames = splitParams(plist).map(p => p.replace(/\s*=.*$/, '').trim().split(/\s+/).pop()!);
        const outs = [...sargs.map((_, i) => `out ${ctText(sTypes[i] ?? OBJ)} __a${i}`), ...locals.map(l => `out ${ctText(l.t)} __o_${l.name.replace(/^@/, '')}`), ...(early.length ? ['out int __path'] : [])];
        // (an early path returns before the main path's locals exist: they leave the helper as defaults)
        const localDefaults = locals.map(l => `__o_${l.name.replace(/^@/, '')} = default!;`).join(' ');
        hw.lines = hw.lines.map(l => {
          if (l.trim() === '/*LOCALS*/') return l.replace('/*LOCALS*/', localDefaults);
          const m = /\/\*EARGS_(\d+)\*\//.exec(l);
          if (!m) return l;
          // that path's super arguments in the main super's parameter slots (an omitted one: undefined)
          const ea = early.find(x => x.k === +m[1])!.lines;
          return l.replace(m[0], sargs.map((_, j) => `__a${j} = ${j < ea.length ? ea[j] : fe.defaultNull(sTypes[j] ?? OBJ)};`).join(' '));
        });
        // (every argument is passed explicitly: the parameters' default values are dropped — `out`s follow them)
        const plistNoDefaults = plist.trim() ? splitParams(plist).map(p => p.replace(/\s*=.*$/, '').trim()).join(', ') : '';
        w.line(`private static bool ${helper}(${[plistNoDefaults, ...outs].filter(Boolean).join(', ')})`);
        w.line('{');
        for (const l of hw.lines) w.raw(l);
        sargs.forEach((a, i) => w.line(`    __a${i} = ${a};`));
        locals.forEach(l => w.line(`    __o_${l.name.replace(/^@/, '')} = ${l.name};`));
        if (early.length) w.line('    __path = 0;');
        w.line('    return true;');
        w.line('}');
        const callArgs = [...pnames, ...sargs.map((_, i) => `out var __a${i}`), ...locals.map(l => `out var ${l.name}`), ...(early.length ? ['out var __path'] : [])].join(', ');
        (fe as any).earlySuper = early;
        const slots = sargs.map((_, i) => i === 0 ? `${helper}(${callArgs}) ? __a0 : __a0` : `__a${i}`);
        const viaClr = natural && clrFull ? fe.clr.baseArgs(clrFull, natural.map((e, i) => ({ kind: 'expr' as const, node: call.arguments[i], e: { c: slots[i], t: e.t } })), call) : null;
        baseCall = ` : base(${viaClr ?? slots.join(', ')})`;
        (fe as any).preSuperDone = superIdx;
      } else {
      for (let i = 0; i < superIdx; i++) {
        c.error('statements before super() with a parameterless base constructor are not supported (move them after super())', stmts[i]);
      }
      }
      // defaulted params referenced in super args: use the coalesced value inline
      const savedNames = new Map(fe.names);
      for (const p of ctor.parameters) {
        if (p.initializer && ts.isIdentifier(p.name)) {
          const psym = fe.declSym(p)!;
          const rawMatch = parts.header.match(new RegExp(`\\b(_+${p.name.text}(_\\d+)?)\\b`));
          if (rawMatch) {
            const own = unNull(c.ct(c.checker.getTypeAtLocation(p)));
            fe.names.set(psym, fe.coalesce({ c: rawMatch[1], t: nullable(own) }, p.initializer, own));
          }
        }
      }
      // super({ body: s => this.f(s) }): JS lets functions in the arguments use `this` once they run (after super returns);
      // C# base-call arguments cannot see `this`, so they read it from a box the constructor fills first thing
      const thisInArgs = call.arguments.some(a => { let f = false; const v = (n: ts.Node) => { if (n.kind === SK.ThisKeyword) f = true; else if (!f && !ts.isClassLike(n) && !ts.isFunctionDeclaration(n) && !ts.isFunctionExpression(n)) ts.forEachChild(n, v); }; v(a); return f; });
      if ((fe as any).preSuperDone) { /* base call built above */ }
      else if (ut.isErrorClass && !ut.baseClass) {
        baseCall = ` : base(${call.arguments.length ? fe.toStr(fe.ex(call.arguments[0]), c.typeAt(call.arguments[0])) : 'null'})`;
      } else if (sdecl && ts.isConstructorDeclaration(sdecl) && thisInArgs) {
        fe.frames.push({ ...fe.frame, thisRef: `((${ctText(selfCt)})__self.V)`, thisCt: selfCt });
        baseCall = ` : base(${fe.args(call.arguments, ssig!, sdecl)})`;
        fe.frames.pop();
        (fe as any).selfBox = true;
      } else if (sdecl && ts.isConstructorDeclaration(sdecl) && ut.clrBase && !ut.baseClass && originOf(c, sdecl) !== 'user' && fe.clr.fullOf(ut.clrBase)) {
        // an engine base class: the engine constructor overload for the arguments (as `new` of it would pick)
        const a = fe.clr.baseArgs(fe.clr.fullOf(ut.clrBase)!, fe.clr.classify(call.arguments), call);
        baseCall = ` : base(${a ?? fe.args(call.arguments, ssig!, sdecl)})`;
      } else if (sdecl && ts.isConstructorDeclaration(sdecl)) baseCall = ` : base(${fe.args(call.arguments, ssig!, sdecl)})`;
      else if (call.arguments.length) baseCall = ` : base(${call.arguments.map(a => fe.exN(a).c).join(', ')})`;
      fe.names = savedNames;
    } else if (ut.baseClass) {
      c.error('derived class constructor without super(...)', ctor);
    }
    fe.line(w, ctor);
    if ((fe as any).selfBox) {
      const h = header.replace(/^async /, '');
      const plist = h.slice(h.indexOf('(') + 1, h.lastIndexOf(')'));
      const ps = plist.trim() ? splitParams(plist).map(p => p.replace(/\s*=.*$/, '').trim()) : [];
      const pnames = ps.map(p => p.split(/\s+/).pop()!);
      const name = h.slice(0, h.indexOf('('));
      w.line(`public ${h} : this(${[...pnames, 'new global::BdvEngine.Js.JsSelf()'].join(', ')}) { }`);
      w.line(`private ${name}(${[...ps, 'global::BdvEngine.Js.JsSelf __self'].join(', ')})${baseCall}`);
    } else w.line(`public ${withCv(header.replace(/^async /, ''))}${baseCv(baseCall)}`);
    w.line('{');
    w.indent();
    cvAssign(w);
    if ((fe as any).selfBox) w.line('__self.V = this;');
    if (ut.isErrorClass && !ut.baseClass) w.line(`this.name = "Error";`);
    // JS order: (super) → field initialisers → parameter properties → body
    emitInits(w);
    const pre = parts.pre;
    // parameter defaults first (they were evaluated before super in JS; their values are needed below)
    const prologueW = new Writer();
    c.emitFunctionBody(fe, { ...ctor, body: undefined } as any, pre, prologueW);
    for (const l of prologueW.lines) w.raw(l);
    for (const pp of paramProps) {
      const psym = fe.declSym(pp.param)!;
      w.line(`this.${pp.name} = ${fe.conv({ c: fe.names.get(psym)!, t: fe.ctOverride.get(psym) ?? pp.t }, pp.t)};`);
    }
    const skip = (fe as any).preSuperDone ?? -1;
    for (const ep of ((fe as any).earlySuper ?? []) as { k: number; post: readonly ts.Statement[] }[]) {
      w.line(`if (__path == ${ep.k})`);
      w.line('{');
      w.indent();
      fe.block(ep.post, w);
      w.dedent();
      w.line('}');
    }
    fe.block(stmts.filter((_, i) => i !== superIdx && !(i < skip)), w);
    w.dedent();
    w.line('}');
    fe.frames.pop();
  }

  /** The class-wide slot of a method reached through `C.prototype.m` (Compiler.protoMethods): `__proto_m` (the assigned
   *  function, null = the original), `__proto_orig_m` (the original as a function of the receiver JsThis gives it). A
   *  method of the class itself: decls.method emits it as a dispatcher over `__pbody_m`. A method inherited from an
   *  engine class: an override (or a hiding `new` method, for a non-virtual engine method) dispatching to the slot or
   *  the engine's implementation (`__base_m`). */
  protoPatch(ut: UT, st: ts.ClassDeclaration, name: string, w: Writer, fe: FnEmitter) {
    const c = this.c;
    const FnT = c.protoFnCt(ut.sym!, name);
    if (FnT.k !== 'fn') { c.error(`${ut.name}.prototype.${name}: an overloaded method through the prototype is not supported`, st); return; }
    const b = csId(name).replace(/^@/, '');
    const T = ctText(FnT);
    const X = utTok(ut, 'C');
    const ps = c.checker.getPropertyOfType(c.checker.getDeclaredTypeOfSymbol(ut.sym!), name)!;
    const own = st.members.find(m => ts.isMethodDeclaration(m) && !hasStatic(m) && !!m.body && c.memberKeyName(m.name) === name) as ts.MethodDeclaration | undefined;
    const userDecl = (ps.declarations ?? []).some(d => originOf(c, d) === 'user');
    const fps = FnT.params.map((t, i) => `${ctText(t)} a${i}`).join(', ');
    w.line(`public static ${T} __proto_${b};`);
    if (own) {
      const call = `((${X})global::BdvEngine.Js.JsThis.Take()).__pbody_${b}(${FnT.params.map((_, i) => 'a' + i).join(', ')})`;
      w.line(`public static readonly ${T} __proto_orig_${b} = (${T})((${fps}) => ${FnT.ret.k === 'void' ? `{ ${call}; }` : call});`);
      return;
    }
    if (userDecl) { c.error(`${ut.name}.prototype.${name}: patching a method ${ut.name} inherits from another TS class through the prototype is not supported`, st); return; }
    const cb = inheritedClrBase(ut);
    const full = cb ? fe.clr.fullOf(cb) : null;
    const api = c.clrApi();
    const ms = full ? api.members(full, name).filter(m => m.k === 'method' && !m.st && !m.gen?.length) : [];
    const m0 = ms.find(m => (m.ps?.length ?? 0) === FnT.params.length) ?? ms[0];
    if (!m0) { c.error(`${ut.name}.prototype.${name}: no engine method ${name} to patch`, st); return; }
    const cps = (m0.ps ?? []).map(p => ttCt(api, parseTT(p.t)));
    const cret = m0.ret ? ttCt(api, parseTT(m0.ret)) : VOID;
    const pdecl = cps.map((t, i) => `${ctText(t)} p${i}`).join(', ');
    const pn = cps.map((_, i) => 'p' + i).join(', ');
    const R = cret.k === 'void' ? 'void' : ctText(cret);
    w.line(`public ${R} __base_${b}(${pdecl}) => base.${clrId(name)}(${pn});`);
    const toFn = FnT.params.map((t, i) => i < cps.length ? fe.conv({ c: 'p' + i, t: cps[i] }, t) : fe.defaultNull(t)).join(', ');
    const mod = m0.virt || m0.abs ? 'public override' : 'public new';
    if (cret.k === 'void') w.line(`${mod} void ${clrId(name)}(${pdecl}) { var __pp = __proto_${b}; if (__pp != null) { global::BdvEngine.Js.JsThis.Run(this, () => { ${FnT.ret.k === 'void' ? '' : '_ = '}__pp(${toFn}); }); return; } base.${clrId(name)}(${pn}); }`);
    else {
      const res = FnT.ret.k === 'void' ? `default(${R})` : fe.conv({ c: `global::BdvEngine.Js.JsThis.Run(this, () => __pp(${toFn}))`, t: FnT.ret }, cret);
      const pre = FnT.ret.k === 'void' ? `global::BdvEngine.Js.JsThis.Run(this, () => { __pp(${toFn}); }); return ${res};` : `return ${res};`;
      w.line(`${mod} ${R} ${clrId(name)}(${pdecl}) { var __pp = __proto_${b}; if (__pp != null) { ${pre} } return base.${clrId(name)}(${pn}); }`);
    }
    const toC = cps.map((t, i) => i < FnT.params.length ? fe.conv({ c: 'a' + i, t: FnT.params[i] }, t) : fe.defaultNull(t)).join(', ');
    const ocall = `((${X})global::BdvEngine.Js.JsThis.Take()).__base_${b}(${toC})`;
    const obody = FnT.ret.k === 'void' ? `{ ${ocall}; }` : cret.k === 'void' ? `{ ${ocall}; return ${fe.defaultNull(FnT.ret)}; }` : fe.conv({ c: ocall, t: cret }, FnT.ret);
    w.line(`public static readonly ${T} __proto_orig_${b} = (${T})((${fps}) => ${obody});`);
  }

  method(st: ts.ClassDeclaration, ut: UT, selfCt: CT, m: ts.MethodDeclaration, w: Writer) {
    const c = this.c;
    const isStatic = hasStatic(m);
    const name = c.memberKeyName(m.name);
    const psym = c.checker.getSymbolAtLocation(m.name)!;
    const isAbstract = hasMod(m, SK.AbstractKeyword);
    const stub = !m.body && !isAbstract && !isStatic && c.isOptionalStub(psym);
    if (stub && m !== psym.declarations![0]) return;
    if (!m.body && !isAbstract && !stub) return;   // overload signature
    const sig = c.checker.getSignatureFromDeclaration(m)!;
    const nestedStatic = isStatic && !!c.nested.info(st);
    // a static method using `this` in a class with subclasses: `this` is the class it is called on (a hidden parameter)
    const poly = isStatic && !nestedStatic && c.polyStatic(m);
    const thisRef = poly ? '__this' : nestedStatic ? 'this' : isStatic ? `${utTok(ut, 'C')}${ut.typeParams.length ? '<' + ut.typeParams.join(', ') + '>' : ''}` : 'this';
    const fe = new FnEmitter(c, this.sf, thisRef, isStatic ? null : selfCt, VOID, m);
    const csName = isStatic ? c.staticName(psym) : classMemberName(c, ut, name);
    // override: use the base method's C# signature
    const base = isStatic ? null : c.baseMethod(ut, name);
    let overrideParams: CT[] | null = null, overrideRet: CT | null = null;
    if (base) {
      const bsig = c.checker.getSignatureFromDeclaration(base.decl)!;
      // (a generic base class — `class BuildScreen extends MenuScreen<{ tab?: string }, string>` — gives its type
      // parameters this class's type arguments)
      const bmap = baseTypeArgMap(ut, base.ut);
      const bparts = bsig.parameters.map((p, i) => ctSubst(c.paramCsCt(base.decl.parameters[i], c.ct(c.checker.getTypeOfSymbol(p))), bmap));
      const own = sig.parameters.map((p, i) => c.paramCsCt(m.parameters[i], c.ct(c.checker.getTypeOfSymbol(p))));
      if (bparts.length !== own.length || !bparts.every((b, i) => ctEq(b, own[i]))) overrideParams = bparts;
      const bret = ctSubst(c.ct(c.checker.getReturnTypeOfSignature(bsig)), bmap);
      const oret = c.ct(c.checker.getReturnTypeOfSignature(sig));
      if (!ctEq(bret, oret)) overrideRet = bret;
      if (bparts.length < own.length) c.error(`override of '${name}' with more parameters than the base method`, m);
    }
    // a class deriving from an engine class (`extends Pass`): a method of a virtual engine method's name overrides it with
    // the engine's C# signature (extra engine parameters are accepted and ignored, like JS)
    let engineOverride = false;
    const icb = inheritedClrBase(ut);
    if (!base && !isStatic && icb && icb.k === 'clr') {
      const own = sig.parameters.length;
      const vms = c.clrApi().members(icb.name, name).filter(x => x.k === 'method' && !x.st && (x.virt || x.abs) && (x.ps?.length ?? 0) >= own)
        .sort((a, b) => (a.ps?.length ?? 0) - (b.ps?.length ?? 0));
      if (vms.length) {
        const vm = vms[0];
        overrideParams = (vm.ps ?? []).map(p => ttCt(c.clrApi(), parseTT(p.t)));
        overrideRet = vm.ret ? ttCt(c.clrApi(), parseTT(vm.ret)) : VOID;
        engineOverride = true;
      }
    }
    // an async override of a method returning void (`async alt()` over `alt() {}`): C# keeps the base's void signature,
    // which starts the async body (a separate method returning the promise) and drops its promise, as a void caller would
    const asyncOverVoid = !!base && !isStatic && !isAbstract && !!m.body && !!overrideRet && overrideRet.k === 'void' && !!m.modifiers?.some(x => x.kind === SK.AsyncKeyword) && !m.asteriskToken;
    const parts = asyncOverVoid ? c.signatureParts(fe, m, sig, `__async_${csName.replace(/^@/, '')}`, true, overrideParams, null) : c.signatureParts(fe, m, sig, csName, true, overrideParams, overrideRet);
    if (asyncOverVoid) {
      const inner = parts.bare.slice(parts.bare.indexOf('(') + 1, parts.bare.lastIndexOf(')'));
      const ps = inner.trim() ? splitParams(inner).map(p => p.trim()) : [];
      const pnames = ps.map(p => p.split('=')[0].trim().split(/\s+/).pop()!);
      fe.line(w, m);
      w.line(`public override void ${csName}(${ps.join(', ')}) { _ = __async_${csName.replace(/^@/, '')}(${pnames.join(', ')}); }`);
      fe.frames.push({ ...parts.frame, thisRef, thisCt: selfCt });
      w.line(`public ${parts.header}`);
      w.line('{');
      w.indent();
      c.emitFunctionBody(fe, m, parts.pre, w);
      w.dedent();
      w.line('}');
      fe.frames.pop();
      return;
    }
    if (poly) {
      const ins = (h: string) => { const i = h.indexOf('('); return h.slice(0, i + 1) + '[global::BdvEngine.Js.JsThisClass] object __this' + (h[i + 1] === ')' ? '' : ', ') + h.slice(i + 1); };
      parts.header = ins(parts.header); parts.bare = ins(parts.bare);
    }
    fe.frames.push({ ...parts.frame, thisRef, thisCt: isStatic ? null : selfCt });
    const mods = nestedStatic ? 'public ' : isStatic ? 'public static ' : isAbstract ? 'public abstract ' : base || engineOverride ? 'public override ' : c.isOverridden(ut, name) || c.isDuck(ut) ? 'public virtual ' : 'public ';
    fe.line(w, m);
    // a method instances may replace (`obj.m = …`, see Compiler.reassignedMethods): the topmost declaration owns the slot
    // and the dispatcher; every implementation (this one, overrides) is `__orig_m`
    const patchable = !isStatic && !stub && !engineOverride && !parts.isAsync && !parts.isGen && c.reassignedMethods().has(psym);
    const patchedBase = patchable && !!base && c.reassignedMethods().has(c.checker.getSymbolAtLocation(base.decl.name)!);
    // an implementation of a method a base class only declares optionally (`update?(dt: number): void;` in Entity, a body in
    // Actor): the root's dispatcher calls the slot when set, else this body (`__orig_m`); read as a value (`e.update && …`)
    // the root sees it through `__pv_m` — JS finds it on the prototype
    const stubBase = !isStatic && !stub && !!base && !!m.body && !parts.isAsync && !parts.isGen && !engineOverride
      && c.isOptionalStub(c.checker.getSymbolAtLocation(base.decl.name));
    const pvLine = () => {
      if (!stubBase) return;
      const bsig = c.checker.getSignatureFromDeclaration(base!.decl)!;
      const bt = ctSubst(c.types.sigCt(bsig), baseTypeArgMap(ut, base!.ut));
      w.line(`public override ${ctText(bt)} __pv_${csName.replace(/^@/, '')} => __orig_${csName.replace(/^@/, '')};`);
    };
    const protoDispatch = () => {
      if (isStatic || !ut.sym || !c.protoMethods().get(ut.sym)?.has(name) || c.protoFnCt(ut.sym, name).k !== 'fn') return;
      // a method reached through the prototype (protoPatch): the class-wide slot when set, else the body — which lives in
      // `__pbody_m` (non-virtual: `C.prototype.m.call(x, …)` runs C's own implementation)
      const b = csName.replace(/^@/, '');
      const FnT = c.protoFnCt(ut.sym, name) as { k: 'fn'; params: CT[]; ret: CT };
      const inner = parts.bare.slice(parts.bare.indexOf('(') + 1, parts.bare.lastIndexOf(')'));
      const pnames = inner.trim() ? splitParams(inner).map(p => p.split('=')[0].trim().split(/\s+/).pop()!) : [];
      const pc = pnames.slice(0, FnT.params.length).join(', ');
      if (parts.isAsync) w.lines[w.lines.length - 1] = w.lines[w.lines.length - 1].replace(/\basync /, '');
      if (parts.isAsync || parts.isGen || FnT.ret.k !== 'void') w.line(`{ var __pp = ${utTok(ut, 'C')}.__proto_${b}; if (__pp != null) return global::BdvEngine.Js.JsThis.Run(this, () => __pp(${pc})); return __pbody_${b}(${pnames.join(', ')}); }`);
      else w.line(`{ var __pp = ${utTok(ut, 'C')}.__proto_${b}; if (__pp != null) { global::BdvEngine.Js.JsThis.Run(this, () => __pp(${pc})); return; } __pbody_${b}(${pnames.join(', ')}); }`);
      w.line(`public ${parts.header.replace(csName + '(', `__pbody_${b}(`)}`);
    };

    if (patchable && (isAbstract || !base || !patchedBase)) {
      const fnT = c.types.sigCt(sig) as { k: 'fn'; params: CT[]; ret: CT };
      const slotT = overrideParams || overrideRet ? { k: 'fn' as const, params: overrideParams ?? fnT.params, ret: overrideRet ?? fnT.ret } : fnT;
      const b = csName.replace(/^@/, '');
      const slot = `__slot_${b}`, orig = `__orig_${b}`;
      const inner = parts.bare.slice(parts.bare.indexOf('(') + 1, parts.bare.lastIndexOf(')'));
      const pnames = inner.trim() ? splitParams(inner).map(p => p.split('=')[0].trim().split(/\s+/).pop()!) : [];
      w.line(`public ${ctText(slotT)} ${slot};`);
      w.line(`${base ? 'public override ' : 'public '}${parts.header}`);
      if (slotT.ret.k === 'void') w.line(`{ if (${slot} != null) ${slot}(${pnames.join(', ')}); else ${orig}(${pnames.join(', ')}); }`);
      else w.line(`{ return ${slot} != null ? ${slot}(${pnames.join(', ')}) : ${orig}(${pnames.join(', ')}); }`);
      if (isAbstract) { w.line(`public abstract ${parts.header.replace(csName + '(', orig + '(')};`); fe.frames.pop(); return; }
      w.line(`${c.isOverridden(ut, name) ? 'public virtual ' : 'public '}${parts.header.replace(csName + '(', orig + '(')}`);
    } else if ((patchable && patchedBase) || (stubBase && !patchable)) {
      // an override of a replaceable method: overrides the original implementation, the base's dispatcher stays
      if (isAbstract) { w.line(`public abstract override ${parts.header.replace(/^async /, '').replace(csName + '(', `__orig_${csName.replace(/^@/, '')}(`)};`); fe.frames.pop(); return; }
      pvLine();
      w.line(`public override ${parts.header.replace(csName + '(', `__orig_${csName.replace(/^@/, '')}(`)}`);
    }
    if (patchable || stubBase) {
      protoDispatch();
      w.line('{');
      w.indent();
      c.emitFunctionBody(fe, m, parts.pre, w);
      w.dedent();
      w.line('}');
      fe.frames.pop();
      if (name === 'toString' && m.parameters.length === 0) c.toStringClasses.add(ut);
      if (name === 'valueOf' && m.parameters.length === 0) c.valueOfClasses.add(ut);
      return;
    }
    if (isAbstract) { w.line(`${mods}${parts.header.replace(/^async /, '')};`); fe.frames.pop(); return; }
    if (stub) {
      // `m?(…): R;` assigned at run time: the slot holds the function; calling it unset is JS's "is not a function"
      const fnT = c.types.sigCt(sig) as { k: 'fn'; params: CT[]; ret: CT };
      const slot = `__slot_${csName.replace(/^@/, '')}`;
      const inner = parts.bare.slice(parts.bare.indexOf('(') + 1, parts.bare.lastIndexOf(')'));
      const pnames = inner.trim() ? splitParams(inner).map(p => p.split('=')[0].trim().split(/\s+/).pop()!) : [];
      const b = csName.replace(/^@/, '');
      w.line(`public ${ctText(fnT)} ${slot};`);
      w.line(`${mods}${parts.header.replace(/^async /, '')}`);
      if (fnT.ret.k === 'void') w.line(`{ if (${slot} != null) ${slot}(${pnames.join(', ')}); else __orig_${b}(${pnames.join(', ')}); }`);
      else w.line(`{ return ${slot} != null ? ${slot}(${pnames.join(', ')}) : __orig_${b}(${pnames.join(', ')}); }`);
      // the implementation subclasses give (`__orig_m` overrides); none here: calling it is JS's TypeError
      w.line(`public virtual ${parts.header.replace(/^async /, '').replace(/^(?:public |virtual |override )*/, '').replace(csName + '(', `__orig_${b}(`)}`);
      w.line(`{ throw new JsError.TypeError(${csStr('this.' + name + ' is not a function')}); }`);
      // the method a subclass's prototype holds, as a value (null: none — `e.update && …` reads undefined)
      w.line(`public virtual ${ctText(fnT)} __pv_${b} => null;`);
      fe.frames.pop();
      return;
    }
    if (!isStatic && (c.reassignedMethods().has(psym) || c.nameSlot(ut.tsType, name)) && !parts.isAsync && !parts.isGen) {
      // a method some code replaces (`impl.dispose = () => { …; old(); }`): the method calls the replacement when set,
      // reading it as a value gives the current one, and the original body lives on as __orig_<name>
      const fnT = c.types.sigCt(sig) as { k: 'fn'; params: CT[]; ret: CT };
      const slot = `__slot_${csName.replace(/^@/, '')}`, orig = `__orig_${csName.replace(/^@/, '')}`;
      const inner = parts.bare.slice(parts.bare.indexOf('(') + 1, parts.bare.lastIndexOf(')'));
      const pnames = inner.trim() ? splitParams(inner).map(p => p.split('=')[0].trim().split(/\s+/).pop()!) : [];
      w.line(`public ${ctText(fnT)} ${slot};`);
      w.line(`${mods}${parts.header}`);
      // (an override padded to its base's parameters passes the slot only the function's own)
      const sn = pnames.slice(0, fnT.params.length).join(', ');
      if (fnT.ret.k === 'void') w.line(`{ if (${slot} != null) ${slot}(${sn}); else ${orig}(${pnames.join(', ')}); }`);
      else w.line(`{ return ${slot} != null ? ${slot}(${sn}) : ${orig}(${pnames.join(', ')}); }`);
      w.line(`public ${parts.header.replace(csName + '(', orig + '(')}`);
    } else w.line(`${mods}${parts.header}`);
    protoDispatch();
    w.line('{');
    w.indent();
    c.emitFunctionBody(fe, m, parts.pre, w);
    w.dedent();
    w.line('}');
    fe.frames.pop();
    if (!isStatic && name === 'toString' && m.parameters.length === 0) c.toStringClasses.add(ut);
    if (!isStatic && name === 'valueOf' && m.parameters.length === 0) c.valueOfClasses.add(ut);
  }

  /** The `__Duck` subclass of a class object literals are asserted to (see Compiler.duckClasses): every instance method
   * calls the object's function member of that name; fields keep their defaults (the base constructor does not run). */
  duckClass(st: ts.ClassDeclaration, ut: UT, w: Writer) {
    const c = this.c;
    w.line(`/// <summary>An object literal used as a ${ut.name} (\`{ … } as unknown as ${ut.name}\`): methods call its function members.</summary>`);
    w.line(`public sealed class __Duck : ${ut.name}, global::BdvEngine.Js.IJsDuck, IJsObject`);
    w.line('{');
    w.indent();
    w.line('public object __o;');
    w.line('object global::BdvEngine.Js.IJsDuck.__o => __o;');
    // a plain object: no class name when logged (`{ x: 1, y: 2 }`, not `Point { … }`)
    w.line('string IJsObject.__className => null;');
    // its keys are the literal's (in the literal's order); values are read through the instance (its fields hold the data)
    w.line('void IJsObject.__keys(System.Collections.Generic.List<string> into) { if (__o is IJsObject j) j.__keys(into); else base.__keys(into); }');
    // never run (instances come from GetUninitializedObject), but C# wants the base constructor named
    let cls: ts.ClassLikeDeclaration | undefined = st;
    let ctor: ts.ConstructorDeclaration | undefined;
    while (cls && !ctor) {
      ctor = cls.members.find((m): m is ts.ConstructorDeclaration => ts.isConstructorDeclaration(m) && !!m.body);
      const ext = cls.heritageClauses?.find(h => h.token === SK.ExtendsKeyword)?.types[0];
      const bsym = ext && c.checker.getTypeAtLocation(ext.expression).getSymbol();
      cls = !ctor && bsym?.valueDeclaration && ts.isClassLike(bsym.valueDeclaration) ? bsym.valueDeclaration : undefined;
    }
    const required = ctor ? ctor.parameters.filter(p => !p.questionToken && !p.initializer && !p.dotDotDotToken).length : 0;
    if (required) w.line(`private __Duck() : base(${Array(required).fill('default').join(', ')}) { }`);
    // the literal's data members become the instance's fields (`{ rng: this.k.rng, seed } as unknown as Kit`: k.rng())
    w.line(`public static ${ut.name} __Make(object o)`);
    w.line('{');
    w.line('    var d = (__Duck)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(__Duck));');
    w.line('    d.__o = o;');
    w.line('    global::BdvEngine.Js.JsDucks.Fill(d, o);');
    w.line('    return d;');
    w.line('}');
    for (const m of st.members) {
      if (!ts.isMethodDeclaration(m) || !m.body || hasStatic(m) || m.asteriskToken || hasMod(m, SK.AsyncKeyword) || ts.isPrivateIdentifier(m.name)) continue;
      const psym = c.checker.getSymbolAtLocation(m.name);
      if (!psym || c.reassignedMethods().has(psym) || c.isOptionalStub(psym)) continue;
      const sig = c.checker.getSignatureFromDeclaration(m)!;
      const name = c.memberKeyName(m.name);
      const csName = classMemberName(c, ut, name);
      const fe = new FnEmitter(c, this.sf, 'this', { k: 'user', ut, args: [] }, VOID, m);
      const parts = c.signatureParts(fe, m, sig, csName, true);
      const fnT = c.types.sigCt(sig) as { k: 'fn'; params: CT[]; ret: CT };
      const inner = parts.bare.slice(parts.bare.indexOf('(') + 1, parts.bare.lastIndexOf(')'));
      const pnames = inner.trim() ? splitParams(inner).map(p => p.split('=')[0].trim().split(/\s+/).pop()!) : [];
      // (a rest parameter's array is spread: the literal's function gets the JS arguments)
      const restLast = m.parameters.length > 0 && !!m.parameters[m.parameters.length - 1].dotDotDotToken && pnames.length === m.parameters.length;
      const call = restLast
        ? `JsDyn.CallMethod(__o, ${csStr(name)}, global::BdvEngine.Js.JsArgs.Spread((object)${pnames[pnames.length - 1]}${pnames.slice(0, -1).map(p => ', (object)' + p).join('')}))`
        : `JsDyn.CallMethod(__o, ${csStr(name)}${pnames.map(p => ', (object)' + p).join('')})`;
      w.line(`public override ${parts.header.replace(/^async /, '')} { ${fnT.ret.k === 'void' ? call + ';' : `return JsDyn.Coerce<${ctText(fnT.ret)}>(${call});`} }`);
    }
    w.dedent();
    w.line('}');
  }

  accessor(st: ts.ClassDeclaration, ut: UT, selfCt: CT, key: string, acc: { get?: ts.GetAccessorDeclaration; set?: ts.SetAccessorDeclaration }, w: Writer) {
    const c = this.c;
    const isStatic = key.startsWith('static:');
    const name = isStatic ? key.slice(7) : key;
    const any = (acc.get ?? acc.set)!;
    const psym = c.checker.getSymbolAtLocation(any.name)!;
    let t = c.ct(c.checker.getTypeOfSymbol(psym));
    if (t.k === 'void') t = OBJ;
    if (c.scriptMode && !isStatic) {
      // an exported accessor (`@Export get Speed()`): the attribute, and the C# number type fields get
      t = accessorStorageCt(c, acc, t);
      const attrs = [...(acc.get ? bdvAttributes(c, acc.get) : []), ...(acc.set ? bdvAttributes(c, acc.set) : [])];
      for (const a of attrs) w.line(a);
      if (isNonPublic(any)) w.line('[global::System.ComponentModel.Browsable(false)]');
    }
    const nestedStatic = isStatic && !!c.nested.info(st);
    const thisRef = nestedStatic ? 'this' : isStatic ? `${utTok(ut, 'C')}` : 'this';
    const csName = isStatic ? c.staticName(psym) : classMemberName(c, ut, name);
    const base = isStatic ? null : c.baseAccessor(ut, name);
    const isAbstract = hasMod(any, SK.AbstractKeyword);
    const mods = nestedStatic ? 'public ' : isStatic ? 'public static ' : isAbstract ? 'public abstract ' : base ? 'public override ' : c.isOverridden(ut, name) ? 'public virtual ' : 'public ';
    if (isAbstract) { w.line(`${mods}${ctText(t)} ${csName} { ${acc.get ? 'get; ' : ''}${acc.set ? 'set; ' : ''}}`); return; }
    w.line(`${mods}${ctText(t)} ${csName}`);
    w.line('{');
    w.indent();
    if (acc.get) {
      const fe = new FnEmitter(c, this.sf, thisRef, isStatic ? null : selfCt, t, acc.get);
      fe.line(w, acc.get);
      w.line('get');
      w.line('{');
      w.indent();
      if (acc.get.body) {
        fe.block(acc.get.body.statements, w);
        if (mayFallOffBlock(acc.get.body)) w.line(`return ${fe.defaultNull(t)};`);
      }
      w.dedent();
      w.line('}');
    } else if (base?.get) {
      w.line(`get => base.${csName};`);
    }
    if (acc.set) {
      const fe = new FnEmitter(c, this.sf, thisRef, isStatic ? null : selfCt, VOID, acc.set);
      const p = acc.set.parameters[0];
      fe.line(w, acc.set);
      w.line('set');
      w.line('{');
      w.indent();
      if (ts.isIdentifier(p.name)) {
        const psym2 = fe.declSym(p)!;
        const nm = fe.declare(psym2, p.name.text === 'value' ? 'value_' : p.name.text);
        const pt = c.ct(c.checker.getTypeOfSymbol(psym2));
        w.line(`${ctText(pt)} ${nm} = ${fe.conv({ c: 'value', t }, pt)};`);
      }
      if (acc.set.body) fe.block(acc.set.body.statements, w);
      w.dedent();
      w.line('}');
    } else if (base?.set) {
      w.line(`set => base.${csName} = value;`);
    }
    w.dedent();
    w.line('}');
  }
}

/** JS's name of an anonymous class expression: the variable / property it initialises (NamedEvaluation), else ''. */
function nestedAnonName(cls: ts.ClassLikeDeclaration): string {
  let p: ts.Node = cls.parent;
  while (ts.isParenthesizedExpression(p) || ts.isAsExpression(p) || ts.isSatisfiesExpression(p)) p = p.parent;
  if ((ts.isVariableDeclaration(p) || ts.isPropertyAssignment(p) || ts.isPropertyDeclaration(p)) && ts.isIdentifier(p.name)) return p.name.text;
  if (ts.isBinaryExpression(p) && p.operatorToken.kind === SK.EqualsToken && ts.isIdentifier(p.left)) return p.left.text;
  return '';
}

/** Split a C# parameter list at top-level commas. */
function splitParams(s: string): string[] {
  const out: string[] = [];
  let depth = 0, cur = '';
  for (const ch of s) {
    if (ch === '<' || ch === '(' || ch === '[') depth++;
    else if (ch === '>' || ch === ')' || ch === ']') depth--;
    if (ch === ',' && depth === 0) { out.push(cur); cur = ''; continue; }
    cur += ch;
  }
  if (cur.trim()) out.push(cur);
  return out;
}

function mayFallOffBlock(b: ts.Block): boolean {
  const last = b.statements[b.statements.length - 1];
  return !last || !(ts.isReturnStatement(last) || ts.isThrowStatement(last));
}

// ── class hierarchy queries (attached to Compiler) ─────────────────────────────────────────────

export function hasSubclasses(this: Compiler, ut: UT): boolean {
  this.ensureHierarchy();
  return this.subclassOf.has(ut);
}
export function ensureHierarchy(this: Compiler) {
  if (this.hierarchyDone) return;
  this.hierarchyDone = true;
  // mixin specs (mixins.ts): subclasses of their bases, overriding what the mixin declares
  for (const sp of this.mixins.all()) {
    this.subclassOf.add(sp.base);
    for (let b: UT | undefined = sp.base; b; b = b.baseClass?.ut)
      for (const m of sp.mixin.members) if (m.name && (ts.isMethodDeclaration(m) || ts.isGetAccessorDeclaration(m) || ts.isSetAccessorDeclaration(m) || ts.isPropertyDeclaration(m)))
        this.overridden.add(b.id + ':' + this.memberKeyName(m.name));
  }
  for (const sf of this.program.getSourceFiles()) {
    if (sf.isDeclarationFile || sf.fileName.includes('/node_modules/')) continue;
    const visit = (n: ts.Node) => {
      if (ts.isClassDeclaration(n) && n.name) {
        const ut = this.types.utForDeclared(this.checker.getSymbolAtLocation(n.name)!);
        if (ut?.baseClass) this.subclassOf.add(ut.baseClass.ut);
        // methods overridden somewhere below
        let b = ut?.baseClass?.ut;
        while (b && ut) {
          for (const m of n.members) if (m.name && (ts.isMethodDeclaration(m) || ts.isGetAccessorDeclaration(m) || ts.isSetAccessorDeclaration(m) || ts.isPropertyDeclaration(m))) {
            const key = b.id + ':' + this.memberKeyName(m.name);
            this.overridden.add(key);
          }
          b = b.baseClass?.ut;
        }
      }
      ts.forEachChild(n, visit);
    };
    visit(sf);
  }
}
export function isOverridden(this: Compiler, ut: UT, name: string): boolean {
  this.ensureHierarchy();
  return this.overridden.has(ut.id + ':' + name);
}
/** The C# parameter types a class method is emitted with when it overrides a base method whose C# signature differs
 *  (decls.method keeps the base's signature: `onDeath(info: any)` over `onDeath(info: DamageInfo)`), else null. */
export function csOverrideParams(this: Compiler, m: ts.MethodDeclaration): CT[] | null {
  if (!m.name || !m.parent || !ts.isClassLike(m.parent) || !m.parent.name || hasStatic(m)) return null;
  const cs = this.checker.getSymbolAtLocation(m.parent.name);
  const ut = cs ? this.types.utForDeclared(cs) : null;
  if (!ut || ut.kind !== 'class') return null;
  const base = this.baseMethod(ut, this.memberKeyName(m.name));
  if (!base) return null;
  const sig = this.checker.getSignatureFromDeclaration(m), bsig = this.checker.getSignatureFromDeclaration(base.decl);
  if (!sig || !bsig) return null;
  const bmap = baseTypeArgMap(ut, base.ut);
  const bparts = bsig.parameters.map((p, i) => ctSubst(this.paramCsCt(base.decl.parameters[i], this.ct(this.checker.getTypeOfSymbol(p))), bmap));
  const own = sig.parameters.map((p, i) => this.paramCsCt(m.parameters[i], this.ct(this.checker.getTypeOfSymbol(p))));
  return bparts.length !== own.length || !bparts.every((b, i) => ctEq(b, own[i])) ? bparts : null;
}
/** The type arguments `ut` gives the type parameters of its ancestor class `target` (in ut's own terms). */
export function baseTypeArgMap(ut: UT, target: UT): Map<string, CT> {
  let map = new Map<string, CT>();
  for (let cur: UT = ut; cur.baseClass && cur !== target;) {
    const b = cur.baseClass;
    const next = new Map<string, CT>();
    b.ut.typeParams.forEach((n, i) => next.set(n, b.args[i] ? ctSubst(b.args[i], map) : OBJ));
    map = next;
    cur = b.ut;
  }
  return map;
}
export function baseMethod(this: Compiler, ut: UT, name: string): { decl: ts.MethodDeclaration; ut: UT } | null {
  let b = ut.baseClass?.ut;
  while (b) {
    const cls = b.decl as ts.ClassDeclaration;
    const m = cls.members.find(x => ts.isMethodDeclaration(x) && !hasStatic(x) && this.memberKeyName(x.name!) === name) as ts.MethodDeclaration | undefined;
    if (m) {
      // the root declaration defines the C# signature
      const deeper = this.baseMethod(b, name);
      return deeper ?? { decl: m, ut: b };
    }
    b = b.baseClass?.ut;
  }
  return null;
}
export function baseAccessor(this: Compiler, ut: UT, name: string): { get: boolean; set: boolean } | null {
  let b = ut.baseClass?.ut;
  while (b) {
    const cls = b.decl as ts.ClassDeclaration;
    const ms = cls.members.filter(x => (ts.isGetAccessorDeclaration(x) || ts.isSetAccessorDeclaration(x)) && !hasStatic(x) && this.memberKeyName(x.name!) === name);
    if (ms.length) return { get: ms.some(ts.isGetAccessorDeclaration), set: ms.some(ts.isSetAccessorDeclaration) };
    b = b.baseClass?.ut;
  }
  return null;
}
/** 'field' when a base class declares a field of this name (re-declaration is skipped), 'prop' when it is abstract / an accessor. */
/** Does the engine class `ut` (or its TS base classes) derives from have an instance member `name`? */
export function declaresEngineMember(c: Compiler, ut: UT, name: string): boolean {
  const cb = inheritedClrBase(ut);
  return !!cb && cb.k === 'clr' && c.clrApi().members(cb.name, name).some(x => !x.st);
}
/** The C# type of the base-class field `name` a subclass redeclares (in the subclass's terms), and its class. */
function baseFieldCt(c: Compiler, ut: UT, name: string): { t: CT; ut: UT } | null {
  for (let b = ut.baseClass?.ut; b; b = b.baseClass?.ut) {
    const cls = b.decl as ts.ClassDeclaration;
    const map = baseTypeArgMap(ut, b);
    for (const x of cls.members) {
      if (!x.name || hasStatic(x) || c.memberKeyName(x.name) !== name || !ts.isPropertyDeclaration(x) || hasMod(x, SK.DeclareKeyword)) continue;
      const ps = c.checker.getSymbolAtLocation(x.name);
      let t = ps ? c.ct(c.checker.getTypeOfSymbol(ps)) : OBJ;
      if (x.questionToken) t = nullable(t);
      if (t.k === 'void' || t.k === 'null') t = OBJ;
      return { t: ctSubst(t, map), ut: b };
    }
  }
  return null;
}
export function overridesBaseField(this: Compiler, ut: UT, name: string): false | 'field' | 'prop' {
  let b = ut.baseClass?.ut;
  while (b) {
    const cls = b.decl as ts.ClassDeclaration;
    for (const x of cls.members) {
      if (!x.name || hasStatic(x) || this.memberKeyName(x.name) !== name) continue;
      if (ts.isPropertyDeclaration(x)) return hasMod(x, SK.AbstractKeyword) ? 'prop' : 'field';
      if (ts.isGetAccessorDeclaration(x) || ts.isSetAccessorDeclaration(x)) return 'prop';
    }
    const ctor = cls.members.find(m => ts.isConstructorDeclaration(m)) as ts.ConstructorDeclaration | undefined;
    if (ctor) for (const p of ctor.parameters) if (ts.isParameterPropertyDeclaration(p, ctor) && ts.isIdentifier(p.name) && p.name.text === name) return 'field';
    b = b.baseClass?.ut;
  }
  return false;
}
export function effectiveCtor(this: Compiler, ut: UT | null): ts.ConstructorDeclaration | null {
  while (ut) {
    const cls = ut.decl as ts.ClassDeclaration;
    const ctor = cls.members.find(m => ts.isConstructorDeclaration(m) && m.body) as ts.ConstructorDeclaration | undefined;
    // (a pass-through `constructor(...args) { super(...args); … }` takes its base constructor's parameters)
    if (ctor && !(ut.baseClass && isPassThroughCtor(ctor))) return ctor;
    ut = ut.baseClass?.ut ?? null;
  }
  return null;
}
/** `constructor(...args) { super(...args); … }`: a constructor forwarding whatever it gets to its base's. */
export function isPassThroughCtor(ctor: ts.ConstructorDeclaration): boolean {
  const rp = ctor.parameters.length === 1 && ctor.parameters[0].dotDotDotToken && ts.isIdentifier(ctor.parameters[0].name) ? ctor.parameters[0] : null;
  const st0 = ctor.body?.statements[0];
  const sc = st0 && ts.isExpressionStatement(st0) && ts.isCallExpression(st0.expression) && st0.expression.expression.kind === SK.SuperKeyword ? st0.expression : null;
  return !!rp && !!sc && sc.arguments.length === 1 && ts.isSpreadElement(sc.arguments[0]) && ts.isIdentifier(sc.arguments[0].expression)
    && sc.arguments[0].expression.text === (rp.name as ts.Identifier).text;
}
export function memberKeyName(this: Compiler, n: ts.PropertyName | ts.Node): string {
  if (ts.isIdentifier(n) || ts.isStringLiteral(n) || ts.isNumericLiteral(n)) return n.text;
  if (ts.isPrivateIdentifier(n)) return n.text;
  if (ts.isComputedPropertyName(n) && ts.isStringLiteralLike(n.expression)) return n.expression.text;
  if (ts.isComputedPropertyName(n) && n.expression.getText() === 'Symbol.iterator') return '__iterator';
  if (ts.isComputedPropertyName(n) && n.expression.getText() === 'Symbol.asyncIterator') return '__asyncIterator';
  return n.getText();
}

// ── namespace objects: module-level `const X = { f() {…}, g: (…) => …, K: 3 }` used only as `X.member` ──────────
// They compile to a nested static class (static methods — generic ones too — and static fields), so calls are
// direct C# calls instead of delegate invocations, and generic members work.

export interface NsObj { decl: ts.VariableDeclaration; lit: ts.ObjectLiteralExpression; members: Map<string, ts.ObjectLiteralElementLike>; csName: string; }

function nsCandidate(c: Compiler, d: ts.VariableDeclaration): ts.ObjectLiteralExpression | null {
  if (!ts.isIdentifier(d.name) || !d.initializer || d.type) return null;
  if (!(ts.getCombinedNodeFlags(d) & ts.NodeFlags.Const)) return null;
  let init = d.initializer;
  while (ts.isParenthesizedExpression(init) || (ts.isAsExpression(init) && init.type.getText() === 'const') || ts.isSatisfiesExpression(init)) init = (init as any).expression;
  if (!ts.isObjectLiteralExpression(init) || init.properties.length === 0) return null;
  for (const p of init.properties) {
    if (ts.isSpreadAssignment(p) || ts.isGetAccessorDeclaration(p) || ts.isSetAccessorDeclaration(p)) return null;
    if (p.name && ts.isComputedPropertyName(p.name)) return null;
    if (ts.isMethodDeclaration(p) && (p.asteriskToken || usesThisDeep(p))) return null;
    if (ts.isPropertyAssignment(p)) {
      const v = skipParens(p.initializer);
      if ((ts.isFunctionExpression(v)) && (v.asteriskToken || usesThisDeep(v))) return null;
    }
  }
  return init;
}
function usesThisDeep(n: ts.Node): boolean {
  let found = false;
  const visit = (x: ts.Node) => { if (found) return; if (x.kind === SK.ThisKeyword) { found = true; return; } if (ts.isClassLike(x)) return; ts.forEachChild(x, visit); };
  ts.forEachChild(n, visit);
  return found;
}
export function isFnValue(p: ts.ObjectLiteralElementLike): boolean {
  if (ts.isMethodDeclaration(p)) return true;
  if (ts.isPropertyAssignment(p)) { const v = skipParens(p.initializer); return ts.isArrowFunction(v) || ts.isFunctionExpression(v); }
  return false;
}

export function nsObject(this: Compiler, sym: ts.Symbol | undefined): NsObj | null {
  if (!sym) return null;
  if (!this.nsObjects) scanNsObjects(this);
  return this.nsObjects!.get(sym) ?? null;
}

function scanNsObjects(c: Compiler) {
  c.nsObjects = new Map();
  const cands = new Map<ts.Symbol, NsObj>();
  const names = new Set<string>();
  const srcs = c.program.getSourceFiles().filter(sf => !sf.isDeclarationFile && !sf.fileName.includes('/node_modules/'));
  for (const sf of srcs) for (const st of sf.statements) {
    if (!ts.isVariableStatement(st)) continue;
    for (const d of st.declarationList.declarations) {
      const lit = nsCandidate(c, d);
      if (!lit) continue;
      const sym = c.checker.getSymbolAtLocation(d.name)!;
      const members = new Map<string, ts.ObjectLiteralElementLike>();
      for (const p of lit.properties) members.set(c.memberKeyName(p.name!), p);
      cands.set(sym, { decl: d, lit, members, csName: csId((d.name as ts.Identifier).text) });
      names.add((d.name as ts.Identifier).text);
    }
  }
  const bad = new Set<ts.Symbol>();
  // imported under another name (`import { GUMBALL_COLORS as CAT }`): those local names are uses too
  for (const sf of srcs) for (const st of sf.statements) {
    if (!ts.isImportDeclaration(st) || !st.importClause?.namedBindings || !ts.isNamedImports(st.importClause.namedBindings)) continue;
    for (const el of st.importClause.namedBindings.elements) if (el.propertyName && names.has(el.propertyName.text)) names.add(el.name.text);
  }
  // exports of modules whose namespace object is a value (dynamic import(), import.meta.glob, `import * as ns` used as a
  // value): the export table reads every export as a value. `import * as ns` uses are found here (the emitter records
  // them too, but only after this scan)
  const valueMods = new Set(c.nsValueModules);
  for (const sf of srcs) for (const st of sf.statements) {
    if (!ts.isImportDeclaration(st) || !st.importClause?.namedBindings || !ts.isNamespaceImport(st.importClause.namedBindings)) continue;
    const ms = c.checker.getSymbolAtLocation(st.moduleSpecifier);
    const msf = ms?.valueDeclaration;
    if (!msf || !ts.isSourceFile(msf) || valueMods.has(msf)) continue;
    const nsName = st.importClause.namedBindings.name;
    const local = c.checker.getSymbolAtLocation(nsName);
    if (!local) continue;
    let asValue = false;
    const visit = (n: ts.Node) => {
      if (asValue) return;
      if (ts.isIdentifier(n) && n !== nsName && n.text === local.name && c.checker.getSymbolAtLocation(n) === local) {
        let typePos = false;
        for (let q: ts.Node = n; q && !ts.isStatement(q); q = q.parent) if (ts.isTypeNode(q) || ts.isQualifiedName(q)) { typePos = true; break; }
        if (!typePos && !(ts.isPropertyAccessExpression(n.parent) && n.parent.expression === n)) asValue = true;
      }
      ts.forEachChild(n, visit);
    };
    visit(sf);
    if (asValue) valueMods.add(msf);
  }
  for (const m of valueMods) {
    const ms = c.checker.getSymbolAtLocation(m);
    if (!ms) continue;
    for (let e of c.checker.getExportsOfModule(ms)) {
      if (e.flags & ts.SymbolFlags.Alias) { try { e = c.checker.getAliasedSymbol(e); } catch { } }
      if (cands.has(e)) bad.add(e);
    }
  }
  for (const sf of srcs) {
    const visit = (n: ts.Node) => {
      if (ts.isIdentifier(n) && names.has(n.text)) {
        let s = ts.isShorthandPropertyAssignment(n.parent) && n.parent.name === n ? c.checker.getShorthandAssignmentValueSymbol(n.parent) : c.checker.getSymbolAtLocation(n);
        if (s && s.flags & ts.SymbolFlags.Alias) { try { s = c.checker.getAliasedSymbol(s); } catch { } }
        const info = s ? cands.get(s) : undefined;
        if (info && !bad.has(s!) && !nsUseOk(n, info)) bad.add(s!);
      }
      ts.forEachChild(n, visit);
    };
    visit(sf);
  }
  for (const [s, info] of cands) if (!bad.has(s)) c.nsObjects!.set(s, info);
}

function nsUseOk(id: ts.Identifier, info: NsObj): boolean {
  const p = id.parent;
  if (p === info.decl) return true;
  if (ts.isImportSpecifier(p) || ts.isExportSpecifier(p) || ts.isImportClause(p) || ts.isNamespaceImport(p)) return true;
  // type positions: typeof X, X in a type query
  for (let q: ts.Node = id; q; q = q.parent) { if (ts.isTypeQueryNode(q) || ts.isTypeReferenceNode(q) || ts.isExpressionWithTypeArguments(q)) return true; if (ts.isStatement(q) || ts.isSourceFile(q)) break; }
  let access: ts.Node = id;
  // ns.X.member through a namespace import
  if (ts.isPropertyAccessExpression(p) && p.name === id) access = p;
  const pa = access.parent;
  if (!ts.isPropertyAccessExpression(pa) || pa.expression !== access) return false;
  const m = info.members.get(pa.name.text);
  if (!m) return false;
  // writes to a function member would replace the static method
  const g = pa.parent;
  const isWrite = (ts.isBinaryExpression(g) && g.left === pa && g.operatorToken.kind >= SK.FirstAssignment && g.operatorToken.kind <= SK.LastAssignment)
    || ((ts.isPrefixUnaryExpression(g) || ts.isPostfixUnaryExpression(g)) && (g.operator === SK.PlusPlusToken || g.operator === SK.MinusMinusToken));
  if (isWrite && isFnValue(m)) return false;
  return true;
}

/** The explicit `this` parameter of a function declaration, if any. */
export function thisParam(d: ts.SignatureDeclaration): ts.ParameterDeclaration | undefined {
  const p = d.parameters[0];
  return p && ts.isIdentifier(p.name) && p.name.text === 'this' ? p : undefined;
}


// ════════════════════════════════════════════════════════════════════════════════════════════════
//  Script projects (docs/TSNET.md "Script projects")
// ════════════════════════════════════════════════════════════════════════════════════════════════

/** `int` / `float` / `double` … (bdv.d.ts's numeric aliases) named by a type node, else null. */
export function numericAlias(c: Compiler, tn: ts.TypeNode | undefined): string | null {
  if (!tn) return null;
  while (ts.isParenthesizedTypeNode(tn)) tn = tn.type;
  if (ts.isUnionTypeNode(tn)) {
    // `int | null`, `float | undefined`
    const rest = tn.types.filter(x => !(ts.isLiteralTypeNode(x) && x.literal.kind === SK.NullKeyword) && x.kind !== SK.UndefinedKeyword);
    return rest.length === 1 ? numericAlias(c, rest[0]) : null;
  }
  if (!ts.isTypeReferenceNode(tn) || tn.typeArguments?.length) return null;
  let sym = c.checker.getSymbolAtLocation(tn.typeName);
  if (sym && sym.flags & ts.SymbolFlags.Alias) { try { sym = c.checker.getAliasedSymbol(sym); } catch { return null; } }
  const d = sym?.declarations?.[0];
  if (!sym || !d || !ts.isTypeAliasDeclaration(d) || originOf(c, d) !== 'bdv') return null;
  return NUMERIC_ALIASES[sym.name] ?? null;
}

/** Type arguments written with numeric aliases (`Signal<int, float>`): their C# types (null when none is an alias). */
export function aliasedArgs(c: Compiler, targs: readonly ts.TypeNode[], args: CT[]): CT[] | null {
  let any = false;
  const r = args.map((a, i) => {
    const al = targs[i] ? numericAlias(c, targs[i]) : null;
    if (al && (a.k === 'double' || a.k === 'int')) { any = true; return aliasCt(al); }
    // an exported TS enum (`Signal<DoorState>`): its C# enum
    if (targs[i] && a.k === 'double') {
      const es = enumSymOf(c, c.checker.getTypeFromTypeNode(targs[i]));
      const re = es ? c.rootEnum(es) : null;
      if (re) { any = true; return { k: 'clr', name: re.full, args: [], value: true } as CT; }
    }
    return a;
  });
  return any ? r : null;
}

/** C# number type of an alias: int and double are tsnet's own; the others are engine (clr) numbers. */
function aliasCt(a: string): CT {
  if (a === 'int') return { k: 'int' };
  if (a === 'double') return DOUBLE;
  return { k: 'clr', name: a, args: [], value: true };
}

/** Does this declaration carry an engine decorator (`@Export`, `@Range` …)? */
function hasBdvDecorator(c: Compiler, node: ts.Node): boolean {
  const decs = ts.canHaveDecorators(node) ? ts.getDecorators(node) ?? [] : [];
  return decs.some(d => {
    const e = ts.isCallExpression(d.expression) ? d.expression.expression : d.expression;
    let sym = c.checker.getSymbolAtLocation(e);
    if (sym && sym.flags & ts.SymbolFlags.Alias) { try { sym = c.checker.getAliasedSymbol(sym); } catch { return false; } }
    const decl = sym?.declarations?.[0];
    return !!decl && originOf(c, decl) === 'bdv';
  });
}

/** The C# type a script class field is stored as: an explicit numeric alias (`Count: int`), an exported number (a C#
 *  float, the engine's number type), an exported TS enum (its root C# enum); otherwise tsnet's own mapping. Reads and
 *  writes convert (they see the TS type). */
export function fieldStorageCt(this: Compiler, m: ts.PropertyDeclaration, t: CT): CT {
  if (!this.scriptMode) return t;
  const u = unNull(t);
  // `readonly Hit = new Signal<int, float>()` / `Hit: Signal<int>`: the C# type arguments the aliases name
  if (u.k === 'clr' && u.args.length) {
    const tn = m.type && ts.isTypeReferenceNode(m.type) ? m.type : null;
    const init = m.initializer && ts.isNewExpression(skipParens(m.initializer)) ? skipParens(m.initializer) as ts.NewExpression : null;
    const targs = tn?.typeArguments ?? init?.typeArguments;
    const r = targs ? aliasedArgs(this, targs, u.args) : null;
    return r ? (t.k === 'nullable' ? nullable({ ...u, args: r }) : { ...u, args: r }) : t;
  }
  if (u.k !== 'double' && u.k !== 'int') return t;
  let hit = storageCache.get(m);
  if (!hit || hit.c !== this) {
    let r: CT | null = null;
    const alias = numericAlias(this, m.type);
    if (alias) r = aliasCt(alias);
    else if (hasBdvDecorator(this, m)) {
      // an exported TS enum: its C# enum; an exported number: float
      const es = enumSymOf(this, this.checker.getTypeAtLocation(m));
      const re = es ? this.rootEnum(es) : null;
      r = re ? { k: 'clr', name: re.full, args: [], value: true } : { k: 'clr', name: 'float', args: [], value: true };
    }
    hit = { c: this, t: r };
    storageCache.set(m, hit);
  }
  if (!hit.t || ctEq(hit.t, u)) return t;
  return t.k === 'nullable' ? nullable(hit.t) : hit.t;
}
const storageCache = new WeakMap<ts.Node, { c: Compiler; t: CT | null }>();

function enumSymOf(c: Compiler, t: ts.Type): ts.Symbol | null {
  const nn = c.checker.getNonNullableType(t);
  const s = nn.aliasSymbol ?? nn.symbol;
  if (s && s.flags & ts.SymbolFlags.Enum) return s;
  if (s && s.flags & ts.SymbolFlags.EnumMember) { const d = s.valueDeclaration; if (d && ts.isEnumMember(d)) return c.checker.getSymbolAtLocation(d.parent.name) ?? null; }
  return null;
}

/** Script projects: an exported TS enum whose members are all integers, as a C# enum in the root namespace (also
 *  registered in the engine API, so conversions treat it as an engine enum). */
export function rootEnum(this: Compiler, sym: ts.Symbol): { name: string; full: string; values: [string, number][] } | null {
  if (!this.scriptMode) return null;
  const cached = rootEnums.get(sym);
  if (cached !== undefined && cached.c === this) return cached.r;
  let r: { name: string; full: string; values: [string, number][] } | null = null;
  const d = sym.declarations?.find(x => ts.isEnumDeclaration(x)) as ts.EnumDeclaration | undefined;
  if (d && !d.getSourceFile().isDeclarationFile && ts.isSourceFile(d.parent) && d.modifiers?.some(m => m.kind === SK.ExportKeyword)) {
    const values: [string, number][] = [];
    let ok = true;
    for (const m of d.members) {
      const v = this.checker.getConstantValue(m);
      if (typeof v !== 'number' || !Number.isInteger(v) || Math.abs(v) > 2147483647) { ok = false; break; }
      values.push([m.name.getText().replace(/^['"]|['"]$/g, ''), v]);
    }
    if (ok && values.length) {
      const full = this.csharpNs() + '.' + csId(sym.name);
      r = { name: csId(sym.name), full, values };
      const api = this.clrApi();
      if (!api.types.has(full)) api.types.set(full, { full, kind: 'enum', values: Object.fromEntries(values), underlying: 'int' });
    }
  }
  rootEnums.set(sym, { c: this, r });
  return r;
}
const rootEnums = new WeakMap<ts.Symbol, { c: Compiler; r: { name: string; full: string; values: [string, number][] } | null }>();

/** `[Attr(…)]` lines for the engine decorators on a class / member (`@Export({ Min: 0, Max: 5 })` →
 *  `[global::BdvEngine.ExportAttribute(Min = 0f, Max = 5f)]`). Arguments must be constants. */
export function bdvAttributes(c: Compiler, node: ts.Node): string[] {
  const decs = ts.canHaveDecorators(node) ? ts.getDecorators(node) ?? [] : [];
  const out: string[] = [];
  const api = c.clrApi();
  for (const d of decs) {
    let e: ts.Expression = d.expression;
    let args: readonly ts.Expression[] = [];
    if (ts.isCallExpression(e)) { args = e.arguments; e = e.expression; }
    let sym = c.checker.getSymbolAtLocation(e);
    if (sym && sym.flags & ts.SymbolFlags.Alias) { try { sym = c.checker.getAliasedSymbol(sym); } catch { sym = undefined; } }
    const decl = sym?.declarations?.[0];
    if (!sym || !decl || originOf(c, decl) !== 'bdv') { c.error('only the engine\'s decorators are supported in scripts (@Export, @Tool, @Range … — C# attributes)', d); continue; }
    const full = bdvFullName(c, decl, sym.name + 'Attribute', 0);
    const ti = full ? api.types.get(full) : undefined;
    if (!full || !ti) { c.error(`@${sym.name}: no engine attribute ${sym.name}Attribute`, d); continue; }
    // trailing options object → named arguments; the rest → a constructor's positional arguments
    let named: ts.ObjectLiteralExpression | null = null;
    let pos = [...args];
    if (pos.length && ts.isObjectLiteralExpression(skipParens(pos[pos.length - 1]))) named = skipParens(pos.pop()!) as ts.ObjectLiteralExpression;
    const ctor = (ti.ctors ?? [{ ps: [] }]).find(k => k.ps.length >= pos.length && k.ps.slice(pos.length).every(p => p.opt)) ?? null;
    if (!ctor) { c.error(`@${sym.name}: no constructor of ${full} takes ${pos.length} argument(s)`, d); continue; }
    const parts: string[] = [];
    pos.forEach((a, i) => { const v = constArg(c, a, ctor.ps[i].t); if (v !== null) parts.push(v); });
    if (named) for (const p of named.properties) {
      if (!ts.isPropertyAssignment(p) || ts.isComputedPropertyName(p.name)) { c.error(`@${sym.name}: options are \`{ Name: constant }\``, p); continue; }
      const pn = p.name.getText().replace(/^['"]|['"]$/g, '');
      const pm = api.members(full, pn).find(m => (m.k === 'prop' || m.k === 'field') && !m.st && !m.ro);
      if (!pm) { c.error(`@${sym.name}: ${full} has no settable '${pn}'`, p); continue; }
      const v = constArg(c, p.initializer, pm.t!);
      if (v !== null) parts.push(`${pn} = ${v}`);
    }
    out.push(`[global::${full}${parts.length ? '(' + parts.join(', ') + ')' : ''}]`);
  }
  return out;
}

/** A decorator argument as a C# constant of type `cs` (literals, constants, negations, engine enum members). */
function constArg(c: Compiler, a: ts.Expression, cs: string): string | null {
  const t = c.checker.getTypeAtLocation(a);
  const num = (): number | null => {
    if (t.isNumberLiteral()) return t.value;
    const x = skipParens(a);
    if (ts.isPrefixUnaryExpression(x) && x.operator === SK.MinusToken) { const it = c.checker.getTypeAtLocation(x.operand); if (it.isNumberLiteral()) return -it.value; }
    return null;
  };
  switch (cs) {
    case 'float': case 'double': case 'int': case 'long': case 'short': case 'byte': case 'uint': {
      const v = num();
      if (v === null || !Number.isFinite(v)) break;
      if (cs === 'float') return `${v}f`;
      if (cs === 'double') return `${v}d`;
      if (!Number.isInteger(v)) { c.error(`decorator argument ${a.getText()}: an integer is expected`, a); return null; }
      return `${v}`;
    }
    case 'string': if (t.isStringLiteral()) return csStr(t.value); break;
    case 'bool':
      if (t.flags & ts.TypeFlags.BooleanLiteral) return (t as any).intrinsicName === 'true' ? 'true' : 'false';
      break;
    default: {
      const ti = c.clrApi().types.get(cs);
      if (ti?.kind === 'enum') { const v = num(); if (v !== null) return `((global::${cs})${v})`; }
    }
  }
  c.error(`decorator argument ${a.getText()}: a constant ${cs} is expected`, a);
  return null;
}

/** The engine class a class derives from — its own `extends` or a user base class's (`class Probe extends Base`, `class Base
 *  extends NodeScript`). */
export function inheritedClrBase(ut: UT): CT | undefined {
  for (let u: UT | undefined = ut; u; u = u.baseClass?.ut) if (u.clrBase) return u.clrBase;
  return undefined;
}

/** The C# type of a script class accessor: like a field's (fieldStorageCt) — an exported number is a float, a numeric
 *  alias on the getter's return type or the setter's parameter picks the type. */
export function accessorStorageCt(c: Compiler, acc: { get?: ts.GetAccessorDeclaration; set?: ts.SetAccessorDeclaration }, t: CT): CT {
  const u = unNull(t);
  if (u.k !== 'double' && u.k !== 'int') return t;
  const alias = numericAlias(c, acc.get?.type) ?? numericAlias(c, acc.set?.parameters[0]?.type);
  let r: CT | null = alias ? aliasCt(alias) : null;
  if (!r && ((acc.get && hasBdvDecorator(c, acc.get)) || (acc.set && hasBdvDecorator(c, acc.set)))) r = { k: 'clr', name: 'float', args: [], value: true };
  if (!r || ctEq(r, u)) return t;
  return t.k === 'nullable' ? nullable(r) : r;
}

/** A `private` / `protected` / `#name` class member. */
function isNonPublic(m: ts.ClassElement): boolean {
  if (m.name && ts.isPrivateIdentifier(m.name)) return true;
  return !!(ts.getCombinedModifierFlags(m as ts.Declaration) & (ts.ModifierFlags.Private | ts.ModifierFlags.Protected));
}
