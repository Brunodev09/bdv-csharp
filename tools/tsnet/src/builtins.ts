// JS built-ins: Math, JSON, console, Object/Array/Number/String statics, and methods of arrays, strings, maps, sets,
// numbers, promises, iterators, regexps. Each maps onto the BdvEngine.Js runtime.
import ts from 'typescript';
import { type CT, DOUBLE, BOOL, STRING, VOID, OBJ, INT, NULLT, nullable, isValueType, unNull, ctEq, ctText } from './model.ts';
import { csStr } from './util.ts';
import type { FnEmitter, E } from './emit.ts';
import { paren, skipParens, v8Text } from './emit.ts';
import { originOf, clrListEl } from './clr.ts';
import { thisParam } from './decls.ts';

const SK = ts.SyntaxKind;
const MATH = 'global::BdvEngine.Three.JsMath';
const MATH_FNS = new Set(['abs', 'acos', 'acosh', 'asin', 'asinh', 'atan', 'atan2', 'atanh', 'cbrt', 'ceil', 'clz32', 'cos', 'cosh', 'exp', 'expm1', 'floor', 'fround', 'hypot', 'imul', 'log', 'log10', 'log1p', 'log2', 'max', 'min', 'pow', 'random', 'round', 'sign', 'sin', 'sinh', 'sqrt', 'tan', 'tanh', 'trunc']);

/** Array methods that mutate the array or compare element identities (see Builtins.method: a dynamic receiver). */
const ALIAS_ARRAY_METHODS = new Set(['push', 'pop', 'shift', 'unshift', 'splice', 'indexOf', 'lastIndexOf', 'includes', 'sort', 'reverse', 'fill', 'copyWithin']);
/** Map / Set methods that write the collection or look a key up (a dynamic receiver: the real collection, see method). */
const ALIAS_MAP_METHODS = new Set(['set', 'delete', 'clear', 'get', 'has']);
const ALIAS_SET_METHODS = new Set(['add', 'delete', 'clear', 'has']);

export class Builtins {
  e: FnEmitter;
  constructor(e: FnEmitter) { this.e = e; }
  get c() { return this.e.c; }
  get checker() { return this.e.checker; }

  isLib(node: ts.Node): boolean {
    const s = this.checker.getSymbolAtLocation(node);
    return !!s && this.c.types.isLibSymbol(s);
  }

  // ── global values & static properties ───────────────────────────────────────────────────────
  globalValue(name: string, id: ts.Node): E | null {
    switch (name) {
      // conversion functions used as values: arr.filter(Boolean), arr.map(Number), arr.map(String)
      case 'Boolean': return { c: '((Func<object, bool>)Js.Truthy)', t: { k: 'fn', params: [OBJ], ret: BOOL } };
      case 'Number': return { c: '((Func<object, double>)Js.ToNumber)', t: { k: 'fn', params: [OBJ], ret: DOUBLE } };
      case 'String': return { c: '((Func<object, string>)Js.ToStr)', t: { k: 'fn', params: [OBJ], ret: STRING } };
      case 'parseFloat': return { c: '((Func<string, double>)JsNumber.parseFloat)', t: { k: 'fn', params: [STRING], ret: DOUBLE } };
      case 'isNaN': return { c: '((Func<object, bool>)JsNumber.isNaNAny)', t: { k: 'fn', params: [OBJ], ret: BOOL } };
      case 'globalThis': return { c: 'global::BdvEngine.Js.JsGlobal.This', t: OBJ };
      // the namespace objects as values (`[Math, JSON]`, `const m = Math`, `use(console)`): read dynamically
      case 'Math': return { c: 'global::BdvEngine.Js.JsBuiltinNs.Math', t: OBJ };
      case 'Symbol': return { c: '((Func<object, object>)global::BdvEngine.Js.JsSymbol.Make)', t: { k: 'fn', params: [OBJ], ret: OBJ } };
      case 'JSON': return { c: 'global::BdvEngine.Js.JsBuiltinNs.JSON', t: OBJ };
      case 'console': return { c: 'global::BdvEngine.Js.JsBuiltinNs.Console', t: OBJ };
      case 'Reflect': return { c: 'global::BdvEngine.Js.JsBuiltinNs.Reflect', t: OBJ };
      // built-in constructors as values (`x.constructor === Object`, `[Map, Set]`, `new (useMap ? Map : Set)()`)
      case 'Object': case 'Array': case 'Map': case 'Set': case 'Date': case 'RegExp': case 'Promise':
      case 'Error': case 'TypeError': case 'RangeError': case 'SyntaxError': case 'ReferenceError':
        return { c: `global::BdvEngine.Js.JsBuiltinCtor.${name}`, t: OBJ };
    }
    return null;
  }

  staticProp(obj: string, name: string, node: ts.Node): E | null {
    // the well-known symbols as values (`Symbol.iterator in o`, `o[Symbol.toStringTag]`, `[Symbol.hasInstance]`)
    if (obj === 'Symbol' && ['iterator', 'asyncIterator', 'toPrimitive', 'hasInstance', 'toStringTag'].includes(name)) return { c: `global::BdvEngine.Js.JsSymbol.${name}`, t: OBJ };
    if (obj === 'Math') {
      const consts: Record<string, string> = { PI: 'PI', E: 'E', LN2: 'LN2', LN10: 'LN10', LOG2E: 'LOG2E', LOG10E: 'LOG10E', SQRT2: 'SQRT2', SQRT1_2: 'SQRT1_2' };
      if (consts[name]) return { c: `${MATH}.${consts[name]}`, t: DOUBLE };
      if (name === 'random') return { c: `${MATH}.RandomFn`, t: { k: 'fn', params: [], ret: DOUBLE } };
      if (name === "max" || name === "min" || name === "hypot") return { c: `(System.Func<JsArray<double>, double>)(([global::BdvEngine.Js.JsRest] JsArray<double> __xs) => ${MATH}.${name}(__xs.ToArray()))`, t: { k: 'fn', params: [{ k: 'arr', t: DOUBLE }], ret: DOUBLE, rest: true } };
      if (name === 'atan2' || name === 'pow' || name === 'imul') return { c: `(System.Func<double, double, double>)((__a, __b) => ${MATH}.${name}(__a, __b))`, t: { k: 'fn', params: [DOUBLE, DOUBLE], ret: DOUBLE } };
      if (MATH_FNS.has(name)) return { c: `(System.Func<double, double>)(__a => ${MATH}.${name}(__a))`, t: { k: 'fn', params: [DOUBLE], ret: DOUBLE } };
    }
    if (/^(Float32|Float64|Int8|Int16|Int32|Uint8|Uint16|Uint32|Uint8Clamped)Array$/.test(obj) && name === 'BYTES_PER_ELEMENT') {
      const n = /8/.test(obj) ? 1 : /16/.test(obj) ? 2 : /32/.test(obj) ? 4 : 8;
      return { c: `${n}d`, t: DOUBLE };
    }
    // Array.isArray used as a value: `pick(x, Array.isArray, [])`, `xs.filter(Array.isArray)`
    if (obj === 'Array' && name === 'isArray') return { c: '((Func<object, bool>)JsArrayStatic.isArray)', t: { k: 'fn', params: [OBJ], ret: BOOL } };
    if (obj === 'console' && ['log', 'error', 'warn', 'info', 'debug', 'trace'].includes(name))
      return { c: `JsConsole.Fn(${csStr(name)})`, t: { k: 'fn', params: [{ k: 'arr', t: OBJ }], ret: VOID, rest: true } };
    if (obj === 'Number') {
      const consts: Record<string, string> = {
        MAX_SAFE_INTEGER: 'JsNumber.MAX_SAFE_INTEGER', MIN_SAFE_INTEGER: 'JsNumber.MIN_SAFE_INTEGER', EPSILON: 'JsNumber.EPSILON',
        MAX_VALUE: 'double.MaxValue', MIN_VALUE: 'JsNumber.MIN_VALUE', POSITIVE_INFINITY: 'double.PositiveInfinity', NEGATIVE_INFINITY: 'double.NegativeInfinity', NaN: 'double.NaN',
      };
      if (consts[name]) return { c: consts[name], t: DOUBLE };
      // functions used as values: xs.findIndex(Number.isNaN), strs.map(Number.parseFloat)
      if (name === 'isNaN' || name === 'isFinite' || name === 'isInteger' || name === 'isSafeInteger') return { c: `((Func<double, bool>)JsNumber.${name})`, t: { k: 'fn', params: [DOUBLE], ret: BOOL } };
      if (name === 'parseFloat') return { c: '((Func<string, double>)JsNumber.parseFloat)', t: { k: 'fn', params: [STRING], ret: DOUBLE } };
      if (name === 'parseInt') return { c: '((Func<string, double?, double>)((__s, __r) => JsNumber.parseInt(__s, __r ?? double.NaN)))', t: { k: 'fn', params: [STRING, nullable(DOUBLE)], ret: DOUBLE } };
    }
    return null;
  }

  // ── instance properties ────────────────────────────────────────────────────────────────────
  prop(o: E, ot: CT, objT: ts.Type, name: string, node: ts.PropertyAccessExpression): E | null {
    const t = unNull(ot);
    const oc = () => paren(this.e.conv(o, t, node.expression));
    // an ArrayBuffer is the typed array that owns the storage (TypedArray.BufferOf)
    if (name === 'byteLength' && /^(ArrayBuffer|SharedArrayBuffer|ArrayBufferLike)\b/.test(this.checker.typeToString(this.c.nonNullable(objT))))
      return { c: `global::BdvEngine.Three.TypedArray.BufferByteLength(${this.e.conv(o, OBJ, node.expression)})`, t: DOUBLE };
    switch (t.k) {
      case 'arr':
        if (name === 'length') return { c: `${oc()}.length`, t: DOUBLE };
        if (name === 'raw' && this.c.types.libName(this.c.nonNullable(objT)) === 'TemplateStringsArray') return { c: `((JsTemplateStrings)${oc()}).raw`, t: { k: 'arr', t: STRING } };
        break;
      case 'string':
        if (name === 'length') return { c: `(double)${oc()}.Length`, t: DOUBLE };
        break;
      case 'map': case 'set':
        if (name === 'size') return { c: `(double)${oc()}.size`, t: DOUBLE };
        break;
      case 'ext':
        if (t.name.startsWith('BdvEngine.Three.') && name === 'length') return { c: `(double)${oc()}.length`, t: DOUBLE };
        if (t.name.startsWith('BdvEngine.Three.') && name === 'BYTES_PER_ELEMENT') return { c: `(double)${oc()}.BYTES_PER_ELEMENT`, t: DOUBLE };
        if (t.name.startsWith('BdvEngine.Three.') && name === 'byteLength') return { c: `(double)(${oc()}.length * ${oc()}.BYTES_PER_ELEMENT)`, t: DOUBLE };
        if (t.name.startsWith('BdvEngine.Three.') && name === 'byteOffset') return { c: `global::BdvEngine.Three.TypedArray.ByteOffsetOf(${oc()})`, t: DOUBLE };
        if (t.name.startsWith('BdvEngine.Three.') && name === 'buffer') {
          // the typed array that owns the storage stands in for the ArrayBuffer (views over it, transfer lists, identity)
          return { c: `global::BdvEngine.Three.TypedArray.BufferOf(${oc()})`, t: OBJ };
        }
        if (t.name === 'IJsNumArray' && name === 'length') return { c: `${oc()}.length`, t: DOUBLE };
        if (t.name === 'JsIterResult' && name === 'value' && (t as any).args?.[0]) return { c: `${oc()}.value`, t: (t as any).args[0] };   // the C# element type (narrowing converts later)
        if (t.name === 'JsDataView' && (name === 'byteLength' || name === 'byteOffset')) return { c: `${oc()}.${name}`, t: DOUBLE };
        if (t.name === 'JsDataView' && name === 'buffer') return { c: `${oc()}.buffer`, t: OBJ };
        if (t.name.startsWith('JsError') || t.name === 'JsIterResult' || t.name === 'JsRegExp' || t.name === 'JsRegExpMatch' || t.name === 'JsDate') {
          const pt = this.e.ct(this.e.typeAt(node));
          return { c: `${oc()}.${name}`, t: name === 'index' && t.name === 'JsRegExpMatch' ? DOUBLE : pt };
        }
        break;
      case 'clr':
        // a union of typed arrays (`Float32Array | Uint8Array` → the engine's TypedArray): the members every typed array has
        if (t.name === 'BdvEngine.Three.TypedArray') {
          if (name === 'buffer') return { c: `global::BdvEngine.Three.TypedArray.BufferOf(${oc()})`, t: OBJ };
          if (name === 'byteOffset') return { c: `global::BdvEngine.Three.TypedArray.ByteOffsetOf(${oc()})`, t: DOUBLE };
          if (name === 'byteLength') return { c: `(double)(${oc()}.length * ${oc()}.BYTES_PER_ELEMENT)`, t: DOUBLE };
          if (name === 'BYTES_PER_ELEMENT') return { c: `(double)${oc()}.BYTES_PER_ELEMENT`, t: DOUBLE };
          if (name === 'length') return { c: `(double)${oc()}.length`, t: DOUBLE };
        }
        break;
      case 'user':
        if (t.ut.isErrorClass && (name === 'message' || name === 'name' || name === 'stack')) return { c: `${oc()}.${name}`, t: STRING };
        break;
      case 'fn':
        if (name === 'length' || name === 'name') {
          // a function's declared arity (parameters before the first default / rest) / its name — known from its declaration
          let fs = ts.isPropertyAccessExpression(node) ? this.checker.getSymbolAtLocation(node.expression) : undefined;
          if (fs && fs.flags & ts.SymbolFlags.Alias) { try { fs = this.checker.getAliasedSymbol(fs); } catch { } }
          let fd: ts.Node | undefined = fs?.valueDeclaration;
          let declName = fs?.name ?? '';
          if (fd && ts.isVariableDeclaration(fd) && fd.initializer) { let i: ts.Expression = fd.initializer; while (ts.isParenthesizedExpression(i) || ts.isAsExpression(i)) i = i.expression; fd = i; }
          if (fd && (ts.isFunctionDeclaration(fd) || ts.isArrowFunction(fd) || ts.isFunctionExpression(fd) || ts.isMethodDeclaration(fd))) {
            const ps = fd.parameters.filter(p => !(ts.isIdentifier(p.name) && p.name.text === 'this'));
            const k = ps.findIndex(p => !!p.initializer || !!p.dotDotDotToken);
            if (name === 'length') return { c: `${k < 0 ? ps.length : k}d`, t: DOUBLE };
            const nm = (ts.isFunctionDeclaration(fd) || ts.isFunctionExpression(fd)) && fd.name ? fd.name.text : declName;
            return { c: csStr(nm), t: STRING };
          }
          return name === 'length' ? { c: `Js.ToNumber(JsDyn.Get((object)${oc()}, "length"))`, t: DOUBLE } : { c: `Js.ToStr(JsDyn.Get((object)${oc()}, "name"))`, t: STRING };
        }
        break;
    }
    return null;
  }

  // ── calls ───────────────────────────────────────────────────────────────────────────────────
  call(node: ts.CallExpression, sig: ts.Signature | null, retCt: CT): E | null {
    const callee = node.expression;
    const decl = sig?.declaration;
    const libDecl = !!decl && this.c.types.isLibDecl(decl);
    if (ts.isIdentifier(callee)) {
      const sym = this.checker.getSymbolAtLocation(callee);
      if (!sym || !this.c.types.isLibSymbol(sym)) return null;
      return this.globalCall(callee.text, node, retCt);
    }
    if (ts.isPropertyAccessExpression(callee)) {
      const name = callee.name.text;
      const objNode = callee.expression;
      // static calls: Math.x, JSON.x, Object.x …
      if (ts.isIdentifier(objNode)) {
        const osym = this.checker.getSymbolAtLocation(objNode);
        if (osym && this.c.types.isLibSymbol(osym)) {
          const r = this.staticCall(objNode.text, name, node, retCt);
          if (r) return r;
        }
      }
      // Object.prototype.toString.call(v): "[object Array]", "[object Math]" …
      if (name === 'call' && ts.isPropertyAccessExpression(objNode) && objNode.name.text === 'toString' && ts.isPropertyAccessExpression(objNode.expression)
        && objNode.expression.name.text === 'prototype' && ts.isIdentifier(objNode.expression.expression) && objNode.expression.expression.text === 'Object' && node.arguments.length >= 1) {
        const os = this.checker.getSymbolAtLocation(objNode.expression.expression);
        if (os && this.c.types.isLibSymbol(os)) return { c: `global::BdvEngine.Js.JsObjectTag.Of(${this.e.exAs(node.arguments[0], OBJ)})`, t: STRING };
      }
      // Array.prototype.m.call(arrayLike, …) / .apply(arrayLike, args), [].m.call(…): the method on the array-like as an array
      if ((name === 'call' || name === 'apply') && ts.isPropertyAccessExpression(objNode) && node.arguments.length >= 1) {
        const owner = objNode.expression;
        const isArrProto = (ts.isPropertyAccessExpression(owner) && owner.name.text === 'prototype' && ts.isIdentifier(owner.expression) && owner.expression.text === 'Array'
          && !!this.checker.getSymbolAtLocation(owner.expression) && this.c.types.isLibSymbol(this.checker.getSymbolAtLocation(owner.expression)!))
          || (ts.isArrayLiteralExpression(skipParens(owner)) && (skipParens(owner) as ts.ArrayLiteralExpression).elements.length === 0);
        if (isArrProto) {
          const recv = `global::BdvEngine.Js.JsArgs.ArrayLike(${this.e.exAs(node.arguments[0], OBJ)})`;
          const rest = node.arguments.slice(1);
          const args = name === 'call' ? rest.map(x => ', ' + this.e.exAs(x, OBJ)).join('') : rest.length ? `, global::BdvEngine.Js.JsArgs.Spread(${this.e.exAs(rest[0], OBJ)})` : '';
          return { c: `JsDyn.CallMethod(${recv}, ${csStr(objNode.name.text)}${args})`, t: OBJ };
        }
      }
      // Object.prototype.hasOwnProperty.call(o, k)
      if (name === 'call' && ts.isPropertyAccessExpression(objNode) && objNode.name.text === 'hasOwnProperty' && node.arguments.length === 2) {
        const recv = this.e.ex(node.arguments[0]);
        if (unNull(recv.t).k === 'rec') return { c: `${paren(recv.c)}.has(${this.e.exAs(node.arguments[1], STRING)})`, t: BOOL };
        return { c: `JsDyn.HasOwn(${this.e.conv(recv, OBJ)}, ${this.e.exAs(node.arguments[1], OBJ)})`, t: BOOL };
      }
      // `buffer.slice(begin?, end?)` of an ArrayBuffer (tsnet: the typed array that owns the storage stands in for it): a
      // copy of those bytes, itself a buffer
      if (name === 'slice' && /^(ArrayBuffer|SharedArrayBuffer|ArrayBufferLike)\b/.test(this.checker.typeToString(this.c.nonNullable(this.e.typeAt(objNode)))))
        return { c: `global::BdvEngine.Three.TypedArray.BufferSlice(${this.e.exAs(objNode, OBJ)}${node.arguments.map(x => ', ' + this.e.exAs(x, DOUBLE)).join('')})`, t: OBJ };
      if (!libDecl && !this.isLib(callee.name)) return null;
      // a user member holding a built-in function (`protected rr = Math.random; … this.rr()`): a call of the member's value
      { const ms = this.checker.getSymbolAtLocation(callee.name); if (ms && ms.declarations?.length && !this.c.types.isLibSymbol(ms)) return null; }
      // methods declared by three / lib.dom: engine calls (clremit.ts), not JS built-ins
      const og = decl ? originOf(this.c, decl) : null;
      if (og === 'three' || og === 'dom' || og === 'bdv') return null;
      const fused = this.mapFilterBoolean(node, objNode, name, retCt);
      if (fused) return fused;
      // method on a value
      const objT = this.e.typeAt(objNode);
      const sub = this.e.subst.get(objNode);
      let o = sub ?? this.e.ex(objNode);
      const ot = unNull(this.e.ct(objT));
      // an engine number (float, long…) with JS number methods (`v.X.toFixed(2)`): as a JS number
      if (o.t.k === 'clr' && ot.k === 'double') o = { c: this.e.numOfE(o, objNode), t: DOUBLE };
      const lel = clrListEl(unNull(o.t));
      if (lel && ot.k === 'arr') return this.listMethod(o, lel, ot, objT, name, node, retCt);
      // a union of typed arrays (the engine's abstract TypedArray): the typed-array built-ins
      if (unNull(o.t).k === 'clr' && (unNull(o.t) as { name: string }).name === 'BdvEngine.Three.TypedArray' && !o.clrType) {
        const ta = this.typedArrayMethod(paren(this.e.conv(o, unNull(o.t), objNode)), unNull(o.t), name, node, retCt);
        if (ta) return ta;
      }
      if (unNull(o.t).k === 'clr' || o.clrType) return null;
      return this.method(o, ot, objT, name, node, retCt);
    }
    return null;
  }

  /** `xs.map(f).filter(Boolean)` → one pass without the intermediate array (`mapKeep`): the mapped array is never
   * observable and `Boolean` has no effects, so the result and every call of `f` are the same. */
  private mapFilterBoolean(node: ts.CallExpression, objNode: ts.Expression, name: string, retCt: CT): E | null {
    const e = this.e;
    const a = node.arguments;
    if (name !== 'filter' || a.length !== 1 || !ts.isIdentifier(a[0]) || a[0].text !== 'Boolean' || !this.isLib(a[0]) || e.subst.get(objNode)) return null;
    const inner = skipParens(objNode);
    if (!ts.isCallExpression(inner) || !ts.isPropertyAccessExpression(inner.expression) || inner.expression.name.text !== 'map' || inner.arguments.length !== 1 || ts.isSpreadElement(inner.arguments[0]) || !this.isLib(inner.expression.name)) return null;
    const mrecv = inner.expression.expression;
    if (e.subst.get(mrecv) || e.subst.get(inner)) return null;
    let mt = unNull(e.ct(e.typeAt(mrecv)));
    const mapT = e.ct(e.typeAt(inner));
    if (mt.k !== 'arr' || mapT.k !== 'arr' || retCt.k !== 'arr' || !ctEq(retCt.t, mapT.t)) return null;
    const mo = e.ex(mrecv);
    if (mo.t.k === 'arr' && !ctEq(mo.t.t, mt.t) && mo.t.t.k === 'obj') mt = mo.t;
    const at = mt as { k: 'arr'; t: CT };
    const r = paren(e.conv(mo, at, mrecv));
    const R = mapT.t;
    const cb = this.callback(inner.arguments[0], [at.t, DOUBLE, at], R);
    const x = e.tmp('x');
    const test = e.truthy({ c: x, t: R });
    return { c: `${r}.mapKeep<${ctText(R)}>(${cb}, (Func<${ctText(R)}, bool>)((${ctText(R)} ${x}) => ${test}))`, t: retCt };
  }

  private args(node: ts.CallExpression, wants: CT[]): string[] {
    return node.arguments.map((a, i) => this.e.exAs(a, wants[i] ?? OBJ));
  }

  /** Console args: boxed, with null-typed values marked so they print `null`. */
  private consoleArgs(node: ts.CallExpression): string {
    const parts: string[] = [];
    for (const a of node.arguments) {
      if (ts.isSpreadElement(a)) {
        const s = this.e.ex(a.expression);
        parts.push(`/*spread*/ ${this.c.spreadToObjects(this.e, s)}`);
        continue;
      }
      const t = this.e.typeAt(a);
      const ex = this.e.exMaybe(a);
      const nk = this.c.types.nullKind(t);
      if (ex.t.k === 'null') { parts.push(nk === 'null' || skipParens(a).kind === SK.NullKeyword ? 'JsNull.Value' : 'null'); continue; }
      let c = this.e.conv(ex, OBJ, a, t);
      if (nk === 'null' && ex.t.k !== 'obj' && !c.startsWith('JsNull')) c = `JsNull.Of(${c})`;
      parts.push(c);
    }
    if (parts.some(p => p.startsWith('/*spread*/'))) {
      return `JsArgs.Build(${parts.map(p => p.startsWith('/*spread*/') ? p.slice(11) : `new object[] { ${p} }`).join(', ')})`;
    }
    return parts.join(', ');
  }

  globalCall(name: string, node: ts.CallExpression, retCt: CT): E | null {
    const a = node.arguments;
    switch (name) {
      case 'parseInt': return { c: `JsNumber.parseInt(${this.e.exAs(a[0], STRING)}${a[1] ? ', ' + this.e.exAs(a[1], DOUBLE) : ''})`, t: DOUBLE };
      case 'parseFloat': return { c: `JsNumber.parseFloat(${this.e.exAs(a[0], STRING)})`, t: DOUBLE };
      case 'encodeURIComponent': case 'encodeURI': case 'decodeURIComponent': case 'decodeURI':
        return { c: `JsStr.${name}(${a.length ? this.e.toStr(this.e.exMaybe(a[0]), this.e.typeAt(a[0])) : '"undefined"'})`, t: STRING };
      case 'isNaN': return { c: `double.IsNaN(${this.e.numOf(a[0])})`, t: BOOL };
      case 'isFinite': return { c: `double.IsFinite(${this.e.numOf(a[0])})`, t: BOOL };
      case 'Number': return a.length ? { c: this.e.numOf(a[0]), t: DOUBLE } : { c: '0d', t: DOUBLE };
      case 'String': return a.length ? { c: this.e.toStr(this.e.exMaybe(a[0]), this.e.typeAt(a[0])), t: STRING } : { c: '""', t: STRING };
      case 'Boolean': return a.length ? { c: this.e.cond(a[0]), t: BOOL } : { c: 'false', t: BOOL };
      case 'Array': {
        // Array(n) / Array(a, b) without new: same as new Array(…)
        if (retCt.k !== 'arr') break;
        const T = ctText(retCt.t);
        if (!a.length) return { c: `new JsArray<${T}>()`, t: retCt };
        if (a.length === 1 && this.e.ct(this.e.typeAt(a[0])).k === 'double') return { c: `JsArray<${T}>.WithLength(${this.e.exAs(a[0], DOUBLE)})`, t: retCt };
        return { c: `JsArray<${T}>.Of(${a.map(x => this.e.exAs(x, retCt.t)).join(', ')})`, t: retCt };
      }
      case 'setTimeout': case 'setInterval': {
        const ms = a[1] ? this.e.exAs(a[1], DOUBLE) : '0d';
        // setTimeout(f, ms, a, b): f is called with the extra arguments (evaluated now)
        if (a.length > 2) return { c: `JsTimers.${name}(global::BdvEngine.Js.JsDyn.Bound(${this.e.exAs(a[0], OBJ)}, new object[] { ${a.slice(2).map(x => this.e.exAs(x, OBJ)).join(', ')} }), ${ms})`, t: DOUBLE };
        const cb = this.e.exAs(a[0], { k: 'fn', params: [], ret: VOID });
        return { c: `JsTimers.${name}(${cb}, ${ms})`, t: DOUBLE };
      }
      case 'clearTimeout': case 'clearInterval': case 'cancelAnimationFrame':
        return { c: `JsTimers.${name}(${a[0] ? this.e.exAs(a[0], nullable(DOUBLE)) : 'null'})`, t: VOID };
      case 'requestAnimationFrame': return { c: `JsTimers.requestAnimationFrame(${this.e.exAs(a[0], { k: 'fn', params: [DOUBLE], ret: VOID })})`, t: DOUBLE };
      case 'queueMicrotask': return { c: `JsEventLoop.QueueMicrotask(${this.e.exAs(a[0], { k: 'fn', params: [], ret: VOID })})`, t: VOID };
      case 'structuredClone': return { c: `JsObj.StructuredClone(${this.e.exAs(a[0], retCt)})`, t: retCt };
      case 'btoa': case 'atob': return { c: `JsStr.${name}(${a.length ? this.e.toStr(this.e.exMaybe(a[0]), this.e.typeAt(a[0])) : '"undefined"'})`, t: STRING };
      // Symbol(desc): a new unique symbol (a property key of its own — JsSymbol.Key)
      case 'Symbol': return { c: `global::BdvEngine.Js.JsSymbol.Make(${a[0] ? this.e.exAs(a[0], OBJ) : 'null'})`, t: OBJ };
    }
    return null;
  }

  staticCall(obj: string, name: string, node: ts.CallExpression, retCt: CT): E | null {
    const a = node.arguments;
    const e = this.e;
    switch (obj) {
      case 'Reflect': {
        const fns: Record<string, CT> = { has: BOOL, get: OBJ, set: BOOL, deleteProperty: BOOL, defineProperty: BOOL, ownKeys: { k: 'arr', t: OBJ }, getPrototypeOf: OBJ,
          setPrototypeOf: BOOL, isExtensible: BOOL, preventExtensions: BOOL, apply: OBJ, construct: OBJ, getOwnPropertyDescriptor: OBJ };
        if (!(name in fns)) return null;
        return { c: `global::BdvEngine.Js.JsReflect.${name}(${a.map(x => e.exAs(x, OBJ)).join(', ')})`, t: fns[name] };
      }
      case 'Symbol':
        if (name === 'for') return { c: `global::BdvEngine.Js.JsSymbol.@for(${a[0] ? e.exAs(a[0], OBJ) : 'null'})`, t: OBJ };
        if (name === 'keyFor') return { c: `global::BdvEngine.Js.JsSymbol.keyFor(${a[0] ? e.exAs(a[0], OBJ) : 'null'})`, t: nullable(STRING) };
        return null;
      case 'Math': {
        if (!MATH_FNS.has(name)) return null;
        if ((name === 'max' || name === 'min' || name === 'hypot') && a.some(x => ts.isSpreadElement(x))) {
          const parts = a.map(x => ts.isSpreadElement(x) ? `${e.iterOf(e.ex(x.expression), x.expression, DOUBLE)}` : `new double[] { ${e.numOf(x)} }`);
          return { c: `${MATH}.${name}(System.Linq.Enumerable.ToArray(${parts.length === 1 ? parts[0] : 'JsArgs.Concat<double>(' + parts.join(', ') + ')'}))`, t: DOUBLE };
        }
        if (name === 'max' || name === 'min') {
          if (a.length === 0) return { c: name === 'max' ? 'double.NegativeInfinity' : 'double.PositiveInfinity', t: DOUBLE };
          if (a.length === 1) return { c: `${MATH}.${name}(new double[] { ${e.numOf(a[0])} })`, t: DOUBLE };
        }
        if (name === 'imul') return { c: `(double)${MATH}.imul(${e.numOf(a[0])}, ${e.numOf(a[1])})`, t: DOUBLE };
        if (name === 'clz32') return { c: `(double)System.Numerics.BitOperations.LeadingZeroCount(Js.ToUint32(${e.numOf(a[0])}))`, t: DOUBLE };
        return { c: `${MATH}.${name}(${a.map(x => e.numOf(x)).join(', ')})`, t: DOUBLE };
      }
      case 'JSON':
        if (name === 'stringify') {
          const v = e.exAs(a[0], OBJ, e.typeAt(a[0]));
          const rest = a.slice(1).map(x => e.exAs(x, OBJ));
          // JSON.stringify(undefined / a function) is undefined (TS still types it string)
          const at = e.typeAt(a[0]);
          const mayUndef = !!(at.flags & (ts.TypeFlags.Any | ts.TypeFlags.Unknown | ts.TypeFlags.TypeParameter | ts.TypeFlags.Undefined)) || (at.isUnion() && at.types.some(x => x.flags & ts.TypeFlags.Undefined));
          return { c: `JsJson.stringify(${[v, ...rest].join(', ')})`, t: STRING, mayUndef };
        }
        if (name === 'parse') {
          if (a.length > 1) return { c: `JsJson.parse(${e.exAs(a[0], STRING)}, (System.Delegate)${e.exAs(a[1], OBJ)})`, t: OBJ };
          return { c: `JsJson.parse(${e.exAs(a[0], STRING)})`, t: OBJ };
        }
        return null;
      case 'console': {
        const fn = ['log', 'error', 'warn', 'info', 'debug', 'trace'].includes(name) ? name : null;
        if (!fn) {
          // graceful gap (docs/TSNET.md §12): console.table / group / time / count / assert … approximated at run time
          const site = this.c.gap(`console.${name} is not supported`, node, { kind: 'builtin', member: `console.${name}`, text: `console.${name}` });
          if (!site) return { c: '', t: VOID };
          return { c: `global::BdvEngine.Js.JsGaps.Console(${site}, ${csStr(name)}${this.e.dynArgs(node.arguments).map(x => ', ' + x).join('')})`, t: VOID };
        }
        return { c: `JsConsole.${fn}(${this.consoleArgs(node)})`, t: VOID };
      }
      case 'Object': return this.objectStatic(name, node, retCt);
      case 'Array':
        if (name === 'isArray') return { c: `JsArrayStatic.isArray(${e.exAs(a[0], OBJ)})`, t: BOOL };
        if (name === 'of') {
          const el = retCt.k === 'arr' ? retCt.t : OBJ;
          return { c: `JsArray<${ctText(el)}>.Of(${a.map(x => e.exAs(x, el)).join(', ')})`, t: retCt };
        }
        if (name === 'from') return this.arrayFrom(node, retCt);
        return null;
      case 'Number':
        switch (name) {
          case 'isFinite': case 'isNaN': case 'isInteger': case 'isSafeInteger': {
            const at = e.ct(e.typeAt(a[0]));
            if (at.k !== 'double') { const nv = e.tmp('nv'); return { c: `(${e.exAs(a[0], OBJ)} is double ${nv} && JsNumber.${name}(${nv}))`, t: BOOL }; }
            return { c: `JsNumber.${name}(${e.exAs(a[0], DOUBLE)})`, t: BOOL };
          }
          case 'parseFloat': return { c: `JsNumber.parseFloat(${e.exAs(a[0], STRING)})`, t: DOUBLE };
          case 'parseInt': return { c: `JsNumber.parseInt(${e.exAs(a[0], STRING)}${a[1] ? ', ' + e.exAs(a[1], DOUBLE) : ''})`, t: DOUBLE };
        }
        return null;
      case 'String':
        if (name === 'fromCharCode' || name === 'fromCodePoint') {
          if (a.some(x => ts.isSpreadElement(x))) return { c: `JsStr.${name}(System.Linq.Enumerable.ToArray(${e.restPack(a, { k: 'arr', t: DOUBLE })}))`, t: STRING };
          return { c: `JsStr.${name}(${a.map(x => e.numOf(x)).join(', ')})`, t: STRING };
        }
        return null;
      case 'Date':
        if (name === 'now') return { c: 'JsDate.now()', t: DOUBLE };
        if (name === 'UTC') return { c: `JsDate.UTC(${a.map(x => e.numOf(x)).join(', ')})`, t: DOUBLE };
        return null;
      case 'performance':
        if (name === 'now') return { c: 'JsDate.performanceNow()', t: DOUBLE };
        return null;
      case 'Promise': return this.promiseStatic(name, node, retCt);
      case 'Float32Array': case 'Float64Array': case 'Int8Array': case 'Int16Array': case 'Int32Array': case 'Uint8Array': case 'Uint16Array': case 'Uint32Array': case 'Uint8ClampedArray': {
        if (name !== 'from' && name !== 'of') return null;
        const cls = 'BdvEngine.Three.' + obj;
        if (name === 'of') return { c: `new ${cls}(new double[] { ${a.map(x => e.numOf(x)).join(', ')} })`, t: retCt };
        const arr = this.arrayFrom(node, { k: 'arr', t: DOUBLE });
        return { c: `new ${cls}(${arr.c})`, t: retCt };
      }
    }
    return null;
  }

  arrayFrom(node: ts.CallExpression, retCt: CT): E {
    const e = this.e;
    const a = node.arguments;
    const el = retCt.k === 'arr' ? retCt.t : OBJ;
    const src = skipParens(a[0]);
    // Array.from({ length: n }, (_, i) => …)
    if (ts.isObjectLiteralExpression(src) && src.properties.length === 1) {
      const p = src.properties[0];
      if (ts.isPropertyAssignment(p) && p.name.getText() === 'length') {
        const n = e.exAs(p.initializer, DOUBLE);
        if (a[1]) {
          const fn = e.exAs(a[1], { k: 'fn', params: [OBJ, DOUBLE], ret: el });
          return { c: `JsArrayStatic.fromLength<${ctText(el)}>(${n}, ${fn})`, t: retCt };
        }
        return { c: `JsArrayStatic.fromLength<${ctText(el)}>(${n})`, t: retCt };
      }
    }
    const s = e.ex(a[0]);
    const st = unNull(s.t);
    let srcEl: CT = OBJ;
    let iter: string;
    if (st.k === 'arr' || st.k === 'set' || st.k === 'iter') { srcEl = st.t; iter = s.c; }
    else if (st.k === 'string') { srcEl = STRING; iter = `JsStr.Iterate(${s.c})`; }
    else if (st.k === 'map') { srcEl = { k: 'arr', t: this.c.types.commonCt([st.key, st.val]) }; iter = e.iterOf(s, a[0], srcEl); }
    else { iter = `JsDyn.Iterate(${e.conv(s, OBJ)})`; this.c.fallback('Array.from of a dynamic value', node, 0); }
    if (a[1]) {
      const fnT = e.ct(e.typeAt(a[1]));
      const arity = ts.isArrowFunction(a[1]) || ts.isFunctionExpression(a[1]) ? Math.max(1, a[1].parameters.length) : 1;
      const fn = e.exAs(a[1], { k: 'fn', params: arity >= 2 ? [srcEl, DOUBLE] : [srcEl], ret: el });
      return { c: `JsArrayStatic.from<${ctText(srcEl)}, ${ctText(el)}>(${iter}, ${fn})`, t: retCt };
    }
    if (!ctEq(srcEl, el)) return { c: `new JsArray<${ctText(el)}>(${e.iterOf({ c: iter, t: { k: 'iter', t: srcEl } }, a[0], el)})`, t: retCt };
    return { c: `new JsArray<${ctText(el)}>(${iter})`, t: retCt };
  }

  objectStatic(name: string, node: ts.CallExpression, retCt: CT): E | null {
    const e = this.e;
    const a = node.arguments;
    switch (name) {
      case 'keys': case 'values': case 'entries': {
        const s = e.ex(a[0]);
        const st = unNull(s.t);
        const enumSym = e.symOf(a[0]);
        if (enumSym && enumSym.flags & ts.SymbolFlags.Enum) {
          const own: CT = name === 'keys' ? { k: 'arr', t: STRING } : name === 'values' ? { k: 'arr', t: OBJ } : { k: 'arr', t: { k: 'arr', t: OBJ } };
          return { c: e.conv({ c: `${this.c.enumRef(enumSym)}.__${name}()`, t: own }, retCt, node, undefined, true), t: retCt };
        }
        if (st.k === 'rec') {
          if (name === 'entries') {
            const el = retCt.k === 'arr' && retCt.t.k === 'arr' ? retCt.t.t : OBJ;
            return { c: `${paren(s.c)}.entries<${ctText(el)}>()`, t: retCt };
          }
          if (name === 'values') return { c: e.conv({ c: `${paren(s.c)}.values()`, t: { k: 'arr', t: st.t } }, retCt, node, undefined, true), t: retCt };
          return { c: `${paren(s.c)}.${name}()`, t: retCt };
        }
        if (name === 'keys') return { c: `JsObj.Keys(${e.conv(s, OBJ)})`, t: retCt };
        const el = retCt.k === 'arr' ? retCt.t : OBJ;
        if (name === 'values') return { c: `JsObj.Values<${ctText(el)}>(${e.conv(s, OBJ)})`, t: retCt };
        const tel = el.k === 'arr' ? el.t : OBJ;
        return { c: `JsObj.Entries<${ctText(tel)}>(${e.conv(s, OBJ)})`, t: retCt };
      }
      case 'fromEntries': {
        const vt = retCt.k === 'rec' ? retCt.t : OBJ;
        const s = e.ex(a[0]);
        return { c: `JsObj.FromEntries<${ctText(vt)}>(${e.iterOf(s, a[0], { k: 'arr', t: OBJ })})`, t: retCt.k === 'rec' ? retCt : { k: 'rec', t: OBJ } };
      }
      case 'freeze': case 'seal': case 'preventExtensions':
        // recorded (isFrozen / isSealed answer like JS); writes to the object are not blocked
        this.c.deviation(`Object.${name} does not block writes`, node);
        return { c: `JsObj.Mark(${e.exAs(a[0], retCt)}, ${csStr(name)})`, t: retCt };
      case 'isFrozen': case 'isSealed': case 'isExtensible':
        return { c: `JsObj.IsMarked(${e.exAs(a[0], OBJ)}, ${csStr(name)})`, t: BOOL };
      case 'is': return { c: `Js.SameValue(${e.exAs(a[0], OBJ)}, ${e.exAs(a[1], OBJ)})`, t: BOOL };
      case 'assign': {
        const target = e.ex(a[0]);
        // Object.assign(material.uniforms, { uTime: shared.uTime, … }): the `{ value }` objects become the material's
        // uniforms themselves (later `shared.uTime.value = t` reaches the shader) — their shapes derive from Uniform
        if (unNull(target.t).k === 'clr' && (unNull(target.t) as { name: string }).name === 'BdvEngine.Three.Uniforms')
          for (const x of a.slice(1)) {
            const lit = skipParens(x);
            if (!ts.isObjectLiteralExpression(lit)) continue;
            for (const pr of lit.properties) {
              const vn = ts.isPropertyAssignment(pr) ? pr.initializer : ts.isShorthandPropertyAssignment(pr) ? pr.name : null;
              if (!vn) continue;
              const vt = unNull(e.ct(e.typeAt(vn)));
              if (vt.k === 'user') e.clr.markBase(vt, { k: 'clr', name: 'BdvEngine.Three.Uniform', args: [] });
            }
          }
        if (a.slice(1).some(x => ts.isSpreadElement(x))) {
          this.c.fallback('Object.assign (dynamic member copy)', node, 0);
          const parts = a.slice(1).map(x => ts.isSpreadElement(x) ? `JsClr.ToArray<object>(${e.iterOf(e.ex(x.expression), x.expression, OBJ)})` : `new object[] { ${e.exAs(x, OBJ)} }`);
          const tt = target.t.k === 'obj' ? OBJ : target.t;
          return { c: `((${ctText(tt)})JsObj.Assign(${e.conv(target, OBJ)}, JsArgs.Build(${parts.join(', ')})))`, t: tt };
        }
        // (`Object.assign(el.style, { position: 'absolute', … })`: a literal assigned into an engine object is a plain JS object —
        // not an instance of the engine type its contextual type names)
        const litOf = (x: ts.Expression): ts.ObjectLiteralExpression | null => { let y: ts.Expression = skipParens(x); while (ts.isAsExpression(y) || ts.isSatisfiesExpression(y) || ts.isTypeAssertionExpression(y) || ts.isParenthesizedExpression(y)) y = y.expression; return ts.isObjectLiteralExpression(y) ? y : null; };
        const srcs = a.slice(1).map(x => unNull(target.t).k === 'clr' && litOf(x) ? e.dynObjLit(litOf(x)!).c : e.exAs(x, OBJ));
        if (unNull(target.t).k === 'rec' && a.slice(1).every(x => unNull(e.ct(e.typeAt(x))).k === 'rec')) {
          return { c: `${paren(target.c)}${a.slice(1).map(x => `.AssignFrom(${e.exAs(x, target.t)})`).join('')}`, t: target.t };
        }
        this.c.fallback('Object.assign (dynamic member copy)', node, 0);
        // Object.assign returns its target object itself
        const tt = target.t.k === 'obj' ? OBJ : target.t;
        return { c: `((${ctText(tt)})JsObj.Assign(${e.conv(target, OBJ)}${srcs.map(s => ', ' + s).join('')}))`, t: tt };
      }
      case 'defineProperty': case 'defineProperties': {
        // accessors on dynamic objects, and on generated classes whose members the compiler saw targeted (collectDefinable)
        const target = e.ex(a[0]);
        const tt = target.t.k === 'null' ? OBJ : target.t;
        const o = isValueType(unNull(tt)) ? `(object)${paren(target.c)}` : target.c;
        const ot = isValueType(unNull(tt)) ? OBJ : tt;
        if (name === 'defineProperties') return { c: `JsObj.DefineProperties(${o}, ${a[1] ? e.exAs(a[1], OBJ) : 'null'})`, t: ot };
        return { c: `JsObj.DefineProperty(${o}, (object)(${a[1] ? e.exAs(a[1], OBJ) : 'null'}), ${a[2] ? e.exAs(a[2], OBJ) : 'null'})`, t: ot };
      }
      case 'create': {
        // Object.create(C.prototype) (a clone without running the constructor, `Object.assign(h, this)` next): an
        // uninitialised instance of the class; Object.create(null) → an empty dynamic object
        const p0 = a[0] ? skipParens(a[0]) : undefined;
        if (a.length === 1 && p0 && p0.kind === ts.SyntaxKind.NullKeyword) return { c: 'global::BdvEngine.Js.JsProtos.Create(JsNull.Value)', t: OBJ };
        if (a.length === 1 && p0 && ts.isPropertyAccessExpression(p0) && p0.name.text === 'prototype') {
          const cs = e.symOf(p0.expression);
          const ut = cs && cs.flags & ts.SymbolFlags.Class ? this.c.types.utForDeclared(cs) : null;
          if (ut && ut.kind === 'class' && !ut.typeParams.length) {
            const ct: CT = { k: 'user', ut, args: [] };
            return { c: `((${ctText(ct)})System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(${ctText(ct)})))`, t: ct };
          }
        }
        return { c: `global::BdvEngine.Js.JsProtos.Create(${a[0] ? e.exAs(a[0], OBJ) : 'null'}${a[1] ? ', ' + e.exAs(a[1], OBJ) : ''})`, t: OBJ };
      }
      case 'getOwnPropertyDescriptor': return { c: `global::BdvEngine.Js.JsReflect.Descriptor(${e.exAs(a[0], OBJ)}, global::BdvEngine.Js.JsSymbol.KeyOf(${e.exAs(a[1], OBJ)}))`, t: OBJ };
      case 'getOwnPropertySymbols': return { c: `global::BdvEngine.Js.JsSymbols.OwnSymbols(${e.exAs(a[0], OBJ)})`, t: { k: 'arr', t: OBJ } };
      // prototypes (JsProto / JsProtos): getPrototypeOf(x) === C.prototype, Object.create(proto), setPrototypeOf
      case 'getPrototypeOf': return { c: `global::BdvEngine.Js.JsProtos.GetPrototypeOf(${e.exAs(a[0], OBJ)})`, t: OBJ };
      case 'setPrototypeOf': {
        const o = e.ex(a[0]);
        const ot = o.t.k === 'void' || o.t.k === 'null' ? OBJ : o.t;
        return { c: `global::BdvEngine.Js.JsProtos.SetPrototypeOf<${ctText(ot)}>(${e.conv(o, ot)}, ${a[1] ? e.exAs(a[1], OBJ) : 'null'})`, t: ot };
      }
      // (own properties are enumerable here: the documented property-attribute deviation)
      case 'getOwnPropertyNames': return { c: `JsObj.Keys(${e.exAs(a[0], OBJ)})`, t: { k: 'arr', t: STRING } };
      case 'hasOwn': {
        const s = e.ex(a[0]);
        if (unNull(s.t).k === 'rec') return { c: `${paren(s.c)}.has(${e.strKey(a[1])})`, t: BOOL };
        return { c: `JsDyn.HasOwn(${e.conv(s, OBJ)}, ${e.exAs(a[1], OBJ)})`, t: BOOL };
      }
    }
    return null;
  }

  promiseStatic(name: string, node: ts.CallExpression, retCt: CT): E | null {
    const e = this.e;
    const a = node.arguments;
    const pt = retCt.k === 'promise' ? retCt.t : OBJ;
    switch (name) {
      case 'resolve': {
        if (!a.length) return { c: `JsPromise.Resolve<object>(null)`, t: { k: 'promise', t: OBJ } };
        const at = e.ct(e.typeAt(a[0]));
        if (at.k === 'promise') return { c: `JsPromise.Resolve<${ctText(pt)}>(${e.exAs(a[0], { k: 'promise', t: pt })})`, t: retCt };
        if (e.isThenable(a[0])) return { c: `JsPromise<${ctText(pt)}>.FromAny(${e.exAs(a[0], OBJ)})`, t: retCt };
        return { c: `JsPromise.Resolve<${ctText(pt)}>(${e.exAs(a[0], pt)})`, t: retCt };
      }
      case 'reject': return { c: `JsPromise.Reject<${ctText(pt)}>(${a.length ? e.exAs(a[0], OBJ) : 'null'})`, t: retCt };
      case 'all': case 'race': case 'allSettled': case 'any': {
        const s = e.ex(a[0]);
        const st = unNull(s.t);
        if (st.k === 'arr' && st.t.k === 'promise') {
          if (name === 'all') return { c: `JsPromise.All<${ctText(st.t.t)}>(${s.c})`, t: { k: 'promise', t: { k: 'arr', t: st.t.t } } };
          if (name === 'race' || name === 'any') return { c: `JsPromise.${name === 'race' ? 'Race' : 'Any'}<${ctText(st.t.t)}>(${s.c})`, t: { k: 'promise', t: st.t.t } };
          if (name === 'allSettled') {
            // (the engine's result is an array of JsObject records; the declared PromiseSettledResult<T>[] may be typed otherwise)
            const rt = retCt.k === 'promise' ? ctText(retCt.t) : null;
            const as = rt && rt !== 'JsArray<JsObject>' ? `.As<${rt}>()` : '';
            return { c: `JsPromise.AllSettled<${ctText(st.t.t)}>(${s.c})${as}`, t: retCt };
          }
        }
        if (st.k === 'arr') {
          // array of mixed promises / values (tuple) → dynamic
          this.c.fallback(`Promise.${name} over mixed values`, node, 0);
          return { c: e.conv({ c: `JsPromise.${({ all: 'AllDyn', race: 'RaceDyn', allSettled: 'AllSettledDyn', any: 'AnyDyn' } as Record<string, string>)[name]}(${e.conv(s, OBJ)})`, t: { k: 'promise', t: OBJ } }, retCt), t: retCt };
        }
        // graceful gap: an iterable that is not an array (a Set, map.values()) — its elements, dynamically
        const site = this.c.gap(`Promise.${name} of ${e.desc(st)}`, node, { kind: 'builtin', member: `Promise.${name}`, text: `Promise.${name}` });
        if (!site) return { c: 'null', t: retCt };
        const items = `(object)global::BdvEngine.Js.JsGaps.At(${site}, new JsArray<object>(JsDyn.Iterate(${e.conv(s, OBJ)})))`;
        return { c: e.conv({ c: `JsPromise.${({ all: 'AllDyn', race: 'RaceDyn', allSettled: 'AllSettledDyn', any: 'AnyDyn' } as Record<string, string>)[name]}(${items})`, t: { k: 'promise', t: OBJ } }, retCt), t: retCt };
      }
    }
    return null;
  }

  // ── methods on values ───────────────────────────────────────────────────────────────────────
  /** An Array method on an engine list (List<T>, T[], IList<T>): mutating methods run on a JS copy that is written
   * back (exact JS semantics, e.g. V8's sort order), the others on a JS copy. */
  listMethod(o: E, el: CT, ot: CT, objT: ts.Type, name: string, node: ts.CallExpression, retCt: CT): E | null {
    const at: CT = { k: 'arr', t: el };
    const lt = unNull(o.t);
    const src = lt.k === 'clr' && lt.name === '[]' ? 'JsClr.ToJs' : 'JsClr.ToJs';
    if (['push', 'pop', 'shift', 'unshift', 'splice', 'sort', 'reverse', 'fill', 'copyWithin'].includes(name)) {
      if (!(lt.k === 'clr' && (lt.name === 'System.Collections.Generic.List' || lt.name === 'System.Collections.Generic.IList' || lt.name === '[]'))) {
        // graceful gap: called by name at run time (on a JS copy when the collection has no such method: the change is lost)
        const site = this.c.gap(`'${name}' on a read-only engine collection ${this.e.desc(lt)}`, node, { kind: 'builtin', member: `${this.e.desc(lt)}.${name}`, text: v8Text(node.expression) });
        if (site) return { c: `global::BdvEngine.Js.JsGaps.CallMethod(${site}, (object)${paren(o.c)}, ${csStr(name)}${this.e.dynArgs(node.arguments).map(x => ', ' + x).join('')})`, t: OBJ };
      }
      const tv = this.e.tmp('ja');
      const inner = this.method({ c: tv, t: at }, at, objT, name, node, retCt);
      if (!inner) return null;
      const rt = inner.t.k === 'void' ? VOID : inner.t;
      if (rt.k === 'void') return { c: `JsClr.Mutate<${ctText(el)}>(${o.c}, (JsArray<${ctText(el)}> ${tv}) => { ${inner.c}; })`, t: VOID };
      return { c: `JsClr.Mutate<${ctText(el)}, ${ctText(rt)}>(${o.c}, (JsArray<${ctText(el)}> ${tv}) => ${inner.c})`, t: rt };
    }
    return this.method({ c: `${src}<${ctText(el)}>(${o.c})`, t: at }, at, objT, name, node, retCt);
  }

  method(o: E, ot: CT, objT: ts.Type, name: string, node: ts.CallExpression, retCt: CT): E | null {
    const e = this.e;
    const a = node.arguments;
    // `(xs as number[]).push(…)` on an unknown[]: operate on the real array (a converted copy would lose the call)
    if (o.t.k === 'arr' && ot.k === 'arr' && !ctEq(o.t.t, ot.t) && o.t.t.k === 'obj') ot = o.t;
    // a dynamic value typed as an array (`const a = hooks[k] as Fn[]; a.splice(a.indexOf(fn), 1)`): it may hold another
    // element type — methods that mutate it or compare identities act on the real array, through JsDyn
    // likewise a dynamic value seen as a Map / Set (`if (v instanceof Map) v.set(k, x)` on an unknown: Map<any, any>, while
    // the object is a Map<string, Status>): the calls that write it or look keys up act on the real collection
    if (o.t.k === 'obj' && ((ot.k === 'arr' && !isValueType(ot.t) && ALIAS_ARRAY_METHODS.has(name)) || (ot.k === 'map' && ALIAS_MAP_METHODS.has(name)) || (ot.k === 'set' && ALIAS_SET_METHODS.has(name)))
      && !a.some(x => ts.isSpreadElement(x))) {
      const callN = `JsDyn.CallMethod((object)${paren(o.c)}, ${csStr(name)}${a.map(x => ', ' + e.exAs(x, OBJ)).join('')})`;
      if (retCt.k === 'void') return { c: callN, t: VOID };
      if (retCt.k === 'double' || retCt.k === 'bool' || retCt.k === 'string') return { c: `JsDyn.Coerce<${ctText(retCt)}>(${callN})`, t: retCt };
      return { c: callN, t: OBJ };
    }
    const recv = () => paren(e.conv(o, ot, node));
    switch (ot.k) {
      case 'arr': return this.arrayMethod(recv(), ot, name, node, retCt, objT);
      case 'string': return this.stringMethod(recv(), name, node, retCt);
      case 'double': return this.numberMethod(recv(), name, node);
      case 'bool': if (name === 'toString') return { c: `Js.ToStr(${recv()})`, t: STRING }; if (name === 'valueOf') return { c: recv(), t: BOOL }; break;
      case 'map': return this.mapMethod(recv(), ot, name, node, retCt);
      case 'set': return this.setMethod(recv(), ot, name, node, retCt);
      case 'promise': return this.promiseMethod(recv(), ot, name, node, retCt);
      case 'iter':
        if (name === 'next') return { c: `${recv()}.next(${a.length ? e.exAs(a[0], OBJ) : ''})`, t: { k: 'ext', name: 'JsIterResult', args: [ot.t] } };
        if (name === 'throw') return { c: `${recv()}.@throw(${a.length ? e.exAs(a[0], OBJ) : 'null'})`, t: { k: 'ext', name: 'JsIterResult', args: [ot.t] } };
        if (name === 'return') return { c: `${recv()}.@return(${a.length ? e.exAs(a[0], OBJ) : ''})`, t: { k: 'ext', name: 'JsIterResult', args: [ot.t] } };
        if (name === 'toArray') return { c: `${recv()}.toArray()`, t: { k: 'arr', t: ot.t } };
        break;
      case 'ext': {
        if (ot.name === 'JsAsyncGen' || ot.name === 'IJsAsyncIter') {
          const T = ot.args?.[0] ?? OBJ;
          const rt: CT = { k: 'promise', t: { k: 'ext', name: 'JsIterResult', args: [T] } };
          if (ot.name === 'JsAsyncGen') {
            if (name === 'next') return { c: `${recv()}.next(${a.length ? e.exAs(a[0], OBJ) : ''})`, t: rt };
            if (name === 'return') return { c: `${recv()}.@return(${a.length ? e.exAs(a[0], OBJ) : ''})`, t: rt };
            if (name === 'throw') return { c: `${recv()}.@throw(${a.length ? e.exAs(a[0], OBJ) : 'null'})`, t: rt };
          } else {
            if (name === 'next') return { c: `${recv()}.NextAsync()`, t: rt };
            if (name === 'return') return { c: `(${recv()}.ReturnAsync() ?? JsPromise.Resolve(new JsIterResult<${ctText(T)}>(default, true)))`, t: rt };
          }
        }
        if (ot.name === 'JsRegExp') return this.regexMethod(recv(), name, node, retCt);
        if (ot.name === 'JsRegExpMatch') return this.arrayMethod(`((JsArray<string>)${recv()})`, { k: 'arr', t: STRING }, name, node, retCt, objT);
        if (ot.name.startsWith('BdvEngine.Three.')) return this.typedArrayMethod(recv(), ot, name, node, retCt);
        if (ot.name.startsWith('JsError') && name === 'toString') return { c: `${recv()}.toString()`, t: STRING };
        if (ot.name === 'JsDataView' && /^(get|set)(Int|Uint|Float)(8|16|32|64)$/.test(name))
          return { c: `${recv()}.${name}(${a.map((x, i) => (name.startsWith('set') ? i === 2 : i === 1) ? e.exAs(x, BOOL) : e.numOf(x)).join(', ')})`, t: name.startsWith('set') ? VOID : DOUBLE };
        if (ot.name === 'JsDate') {
          // toLocaleDateString(locales, options): the locale / options objects as values
          if ((name === 'toLocaleDateString' || name === 'toLocaleTimeString') && a.length) return { c: `${recv()}.${name}(${a.map(x => e.exAs(x, OBJ)).join(', ')})`, t: STRING };
          return { c: `${recv()}.${name}(${a.map(x => e.numOf(x)).join(', ')})`, t: retCt };
        }
        break;
      }
      case 'user':
        if (ot.ut.isErrorClass && name === 'toString') return { c: `${recv()}.toString()`, t: STRING };
        break;
      case 'fn': {
        // compiled functions never read a dynamic `this`: bind / call / apply only pass arguments
        // (a JS rest parameter is the delegate's last parameter, a JsArray)
        const f = ot as { k: 'fn'; params: CT[]; ret: CT; rest?: boolean };
        const nFixed = f.rest ? f.params.length - 1 : f.params.length;
        const restT = f.rest ? f.params[f.params.length - 1] as { k: 'arr'; t: CT } : null;
        const R = f.ret.k === 'void' ? VOID : f.ret;
        const fn = () => `((${ctText(ot)})${paren(recv())})`;   // a function declaration is a method group: as a delegate
        if (name === 'toString' && a.length === 0) return { c: `JsDyn.FnToString((object)${paren(o.c)})`, t: STRING };
        // `f.call(self, …)` of a `function f(this: T, …)`: the receiver is its explicit first argument
        {
          const callee = skipParens(node.expression);
          const fnNode = ts.isPropertyAccessExpression(callee) ? skipParens(callee.expression) : null;
          const fsym = fnNode && ts.isIdentifier(fnNode) ? e.symOf(fnNode) : undefined;
          const fd = fsym?.valueDeclaration;
          const tp = fd && ts.isFunctionDeclaration(fd) ? thisParam(fd) : undefined;
          if (fd && ts.isFunctionDeclaration(fd) && tp && name === 'call') {
            const thisT = e.ct(this.checker.getTypeAtLocation(tp));
            const self = a[0] ? e.exAs(a[0], thisT) : 'default';
            const rest = e.args(a.slice(1), this.checker.getSignatureFromDeclaration(fd)!, fd);
            return { c: `${e.symRef(fsym!, fnNode!).c}(${self}${rest ? ', ' + rest : ''})`, t: R };
          }
          if (fd && ts.isFunctionDeclaration(fd) && tp && (name === 'apply' || (name === 'bind' && a.length <= 1))) {
            // (its receiver is the explicit first C# argument)
            const thisT = e.ct(this.checker.getTypeAtLocation(tp));
            const sv = e.tmp('self');
            const ps = f.params.map(() => e.tmp('a'));
            const target = `${e.symRef(fsym!, fnNode!).c}`;
            if (name === 'bind') {
              const self = a[0] ? e.exAs(a[0], thisT) : 'default';
              return { c: `(${self} is var ${sv} | true ? (${ctText(ot)})((${f.params.map((p, i) => `${ctText(p)} ${ps[i]}`).join(', ')}) => ${target}(${[sv, ...ps].join(', ')})) : null)`, t: ot };
            }
            const self = a[0] ? e.exAs(a[0], thisT) : 'default';
            const arr = a[1] ? e.ex(a[1]) : null;
            const tv = e.tmp('ap');
            const el = arr && arr.t.k === 'arr' ? arr.t.t : OBJ;
            const args = f.params.slice(0, nFixed).map((p, i) => arr ? e.conv(isValueType(el) ? { c: `${tv}.getN(${i}d)`, t: nullable(el) } : { c: `${tv}[${i}d]`, t: el }, p) : e.defaultNull(p));
            if (restT) args.push(arr ? e.conv({ c: `${tv}.slice(${nFixed}d)`, t: { k: 'arr', t: el } }, restT, null, undefined, true) : `new JsArray<${ctText(restT.t)}>()`);
            const call = `${target}(${[self, ...args].join(', ')})`;
            if (!arr) return { c: call, t: R };
            return R.k === 'void' ? { c: `((System.Action)(() => { if (${arr.c} is var ${tv}) ${call}; }))()`, t: R } : { c: `(${arr.c} is var ${tv} ? ${call} : default)`, t: R };
          }
        }
        // the receiver of call / apply / bind: for functions reading a dynamic `this` (JsThis); none for null / undefined
        const recvArg = a[0] && !(a[0].kind === ts.SyntaxKind.NullKeyword || (ts.isIdentifier(a[0]) && a[0].text === 'undefined')) ? a[0] : null;
        const withThis = (call: string, self: string) => `global::BdvEngine.Js.JsThis.Run(${self}, () => ${R.k === 'void' ? `{ ${call}; }` : call})`;
        // (the function keeps its own delegate type — an engine callback stays one)
        if (name === 'bind' && a.length <= 1 && recvArg) {
          const bt = o.t.k === 'fn' ? o.t : ot;
          return { c: `global::BdvEngine.Js.JsThis.Bind<${ctText(bt)}>(${o.t.k === 'fn' ? `((${ctText(o.t)})${paren(o.c)})` : fn()}, ${e.exAs(recvArg, OBJ)})`, t: bt };
        }
        if (name === 'bind') {
          if (a.length <= 1) return o.t.k === 'fn' ? { c: `((${ctText(o.t)})${paren(o.c)})`, t: o.t } : { c: fn(), t: ot };
          // partial application: the bound function has the call's TS type; its arguments follow the bound ones
          const rt = retCt.k === 'fn' ? retCt as { k: 'fn'; params: CT[]; ret: CT; rest?: boolean } : null;
          if (!rt) { this.c.error('bind with arguments needs a function-typed result', node); return { c: 'null', t: OBJ }; }
          const ps = rt.params.map(() => e.tmp('b'));
          const all = e.tmp('ba'), fv = e.tmp('bf');
          const parts = [...a.slice(1).map(x => `.__add(${e.exAs(x, OBJ)})`),
            ...rt.params.map((p, i) => rt.rest && i === rt.params.length - 1 ? `.__addAll(System.Linq.Enumerable.Cast<object>(${ps[i]}))` : `.__add(${e.conv({ c: ps[i], t: p }, OBJ)})`)];
          const callArgs = f.params.slice(0, nFixed).map((p, i) => `JsDyn.Coerce<${ctText(p)}>(${all}.getAny(${i}d))`);
          if (restT) callArgs.push(`JsArrayConv.Cast<object, ${ctText(restT.t)}>(${all}.slice(${nFixed}d), __o => JsDyn.Coerce<${ctText(restT.t)}>(__o))`);
          const body = `{ var ${all} = new JsArray<object>()${parts.join('')}; ${rt.ret.k === 'void' ? '' : 'return '}${e.conv({ c: `${fv}(${callArgs.join(', ')})`, t: f.ret }, rt.ret.k === 'void' ? f.ret : rt.ret)}; }`;
          return { c: `(${fn()} is var ${fv} ? (${ctText(rt)})((${rt.params.map((p, i) => `${ctText(p)} ${ps[i]}`).join(', ')}) => ${body}) : null)`, t: rt };
        }
        if (name === 'call') {
          const args = f.params.slice(0, nFixed).map((p, i) => a[i + 1] ? e.exAs(a[i + 1], p) : e.defaultNull(p));
          if (restT) args.push(e.restPack(a.slice(nFixed + 1), restT));
          if (recvArg) return { c: withThis(`${fn()}(${args.join(', ')})`, e.exAs(recvArg, OBJ)), t: R };
          return { c: `${fn()}(${args.join(', ')})`, t: R };
        }
        if (name === 'apply') {
          if (!a[1]) return { c: `${fn()}(${[...f.params.slice(0, nFixed).map(p => e.defaultNull(p)), ...(restT ? [`new JsArray<${ctText(restT.t)}>()`] : [])].join(', ')})`, t: R };
          const arr = e.ex(a[1]);
          const tv = e.tmp('ap');
          const el = arr.t.k === 'arr' ? arr.t.t : OBJ;
          const args = f.params.slice(0, nFixed).map((p, i) => e.conv(isValueType(el) ? { c: `${tv}.getN(${i}d)`, t: nullable(el) } : { c: `${tv}[${i}d]`, t: el }, p));
          if (restT) args.push(e.conv({ c: `${tv}.slice(${nFixed}d)`, t: { k: 'arr', t: el } }, restT, null, undefined, true));
          if (recvArg) return { c: withThis(`${arr.c} is var ${tv} ? ${fn()}(${args.join(', ')}) : default`, e.exAs(recvArg, OBJ)).replace('() => { ', `() => { _ = `), t: R };
          return { c: `(${arr.c} is var ${tv} ? ${fn()}(${args.join(', ')}) : default)`, t: R };
        }
        break;
      }
      case 'rec': case 'obj':
        if (name === 'hasOwnProperty') return { c: ot.k === 'rec' ? `${recv()}.has(${e.exAs(a[0], STRING)})` : `JsDyn.Has(${e.conv(o, OBJ)}, ${e.exAs(a[0], OBJ)})`, t: BOOL };
        if (name === 'toString' && ot.k === 'rec') return { c: '"[object Object]"', t: STRING };
        break;
    }
    if (ot.k === 'obj') return null;   // dynamic call path
    // graceful gap (docs/TSNET.md §12): a built-in method the runtime lacks — called by name at run time (a method found by
    // reflection or stored by the code), else `TypeError: x.f is not a function` when the call runs
    const site = this.c.gap(`unsupported built-in method '${name}' on ${e.desc(ot)}`, node, { kind: 'builtin', member: `${e.desc(ot)}.${name}`, text: v8Text(node.expression) });
    if (!site) return { c: 'default', t: retCt };
    return { c: `global::BdvEngine.Js.JsGaps.CallMethod(${site}, ${e.conv(o, OBJ)}, ${csStr(name)}${e.dynArgs(node.arguments).map(x => ', ' + x).join('')})`, t: OBJ };
  }

  /** Callback for an array method: a lambda with the arity the TS callback declares (≥ 1). */
  /** A numeric index argument; when it may be undefined, undefined selects the default (JS "argument absent"). */
  private optIndex(arg: ts.Expression, dflt: string): string {
    const t = this.e.typeAt(arg);
    const mayUndef = !!(t.flags & ts.TypeFlags.Undefined) || (t.isUnion() && t.types.some(x => x.flags & ts.TypeFlags.Undefined));
    if (ts.isIdentifier(arg) && arg.text === 'undefined') return dflt;
    if (!mayUndef) return this.e.exAs(arg, DOUBLE);
    return `(${this.e.exAs(arg, nullable(DOUBLE))} ?? ${dflt})`;
  }

  private callback(arg: ts.Expression, params: CT[], ret: CT, maxArity = params.length): string {
    const e = this.e;
    const inner = skipParens(arg);
    let arity = 1;
    if (ts.isArrowFunction(inner) || ts.isFunctionExpression(inner)) arity = Math.max(1, Math.min(inner.parameters.length, maxArity));
    else {
      // function value: use its declared arity
      const ft = e.ct(e.typeAt(arg));
      if (ft.k === 'fn') arity = Math.max(1, Math.min(ft.params.length, maxArity));
    }
    const t: CT = { k: 'fn', params: params.slice(0, arity), ret };
    return e.cachedThisLambda(arg, e.exAs(arg, t), t);
  }

  arrayMethod(r: string, at: { k: 'arr'; t: CT }, name: string, node: ts.CallExpression, retCt: CT, objT: ts.Type): E | null {
    const e = this.e;
    const a = node.arguments;
    const T = at.t;
    const arrT: CT = at;
    const cbp = [T, DOUBLE, arrT];
    const dbl = (i: number) => e.exAs(a[i], DOUBLE);
    const hasSpread = a.some(x => ts.isSpreadElement(x));
    switch (name) {
      case 'push': case 'unshift':
        if (hasSpread) {
          if (a.length === 1 && ts.isSpreadElement(a[0])) return { c: `${r}.${name === 'push' ? 'pushAll' : 'unshiftAll'}(${e.iterOf(e.ex(a[0].expression), a[0].expression, T)})`, t: DOUBLE };
          return { c: `${r}.${name}(System.Linq.Enumerable.ToArray(${e.restPack(a, arrT)}))`, t: DOUBLE };
        }
        return { c: `${r}.${name}(${a.map(x => e.exAs(x, T)).join(', ')})`, t: DOUBLE };
      case 'pop': case 'shift':
        if (isValueType(T) && retCt.k === 'nullable') return { c: `${r}.${name}N()`, t: nullable(T) };
        return { c: `${r}.${name}()`, t: T };
      case 'slice': return { c: `${r}.slice(${a.map((_, i) => this.optIndex(a[i], i === 0 ? '0d' : 'double.PositiveInfinity')).join(', ')})`, t: arrT };
      case 'splice':
        if (hasSpread) return { c: `${r}.splice(${dbl(0)}, ${dbl(1)}, System.Linq.Enumerable.ToArray(${e.restPack(a.slice(2), arrT)}))`, t: arrT };
        if (a.length === 1) return { c: `${r}.splice(${dbl(0)})`, t: arrT };
        return { c: `${r}.splice(${[dbl(0), dbl(1), ...a.slice(2).map(x => e.exAs(x, T))].join(', ')})`, t: arrT };
      case 'concat': {
        let s = r;
        for (const x of a) {
          const xt = unNull(e.ct(e.typeAt(x)));
          // a.concat(...xs): every element of xs is one argument (arrays flattened one level, other values appended)
          if (ts.isSpreadElement(x)) { s = `${s}.concatSpread(System.Linq.Enumerable.Cast<object>(${e.iterOf(e.ex(x.expression), x.expression, OBJ)}))`; continue; }
          if (xt.k === 'arr') s = `${s}.concat(${e.exAs(x, arrT)})`;
          else s = `${s}.concatItem(${e.exAs(x, T)})`;
        }
        if (a.length === 0) s = `${r}.concat()`;
        return { c: s, t: arrT };
      }
      case 'join': return { c: `${r}.join(${a[0] ? e.exAs(a[0], STRING) : ''})`, t: STRING };
      case 'toString': return { c: `${r}.join()`, t: STRING };
      case 'indexOf': case 'lastIndexOf': case 'includes':
        return { c: `${r}.${name}(${[e.exAs(a[0], T), ...a.slice(1).map((_, i) => dbl(i + 1))].join(', ')})`, t: name === 'includes' ? BOOL : DOUBLE };
      case 'reverse': return { c: `${r}.reverse()`, t: arrT };
      case 'toReversed': return { c: `${r}.toReversed()`, t: arrT };
      case 'fill': return { c: `${r}.fill(${[e.exAs(a[0], T), ...a.slice(1).map((_, i) => dbl(i + 1))].join(', ')})`, t: arrT };
      case 'at': {
        if (isValueType(T)) return { c: `${r}.atN(${dbl(0)})`, t: nullable(T) };
        return { c: `${r}.at(${dbl(0)})`, t: T };
      }
      case 'find': case 'findLast': {
        const cb = this.callback(a[0], cbp, BOOL);
        if (isValueType(T)) return { c: `${r}.${name}N(${cb})`, t: nullable(T) };
        if (retCt.k === 'user' && !ctEq(retCt, T)) return { c: e.conv({ c: `${r}.${name}(${cb})`, t: T }, retCt), t: retCt };
        return { c: `${r}.${name}(${cb})`, t: T };
      }
      case 'findIndex': case 'findLastIndex': case 'some': case 'every':
        return { c: `${r}.${name}(${this.callback(a[0], cbp, BOOL)})`, t: name.startsWith('find') ? DOUBLE : BOOL };
      case 'filter': {
        if (a[0] && ts.isIdentifier(a[0]) && a[0].text === 'Boolean' && this.isLib(a[0])) {
          // arr.filter(Boolean): keep truthy elements, typed (no boxing / adapter)
          const rt = retCt.k === 'arr' ? retCt.t : T;
          const x = e.tmp('x');
          const test = e.truthy({ c: x, t: T });
          if (!ctEq(rt, T)) return { c: `${r}.filterAs<${ctText(rt)}>((Func<${ctText(T)}, bool>)((${ctText(T)} ${x}) => ${test}))`, t: retCt };
          return { c: `${r}.filter((Func<${ctText(T)}, bool>)((${ctText(T)} ${x}) => ${test}))`, t: arrT };
        }
        const cb = this.callback(a[0], cbp, BOOL);
        const rt = retCt.k === 'arr' ? retCt.t : T;
        if (!ctEq(rt, T)) return { c: `${r}.filterAs<${ctText(rt)}>(${cb})`, t: retCt };
        return { c: `${r}.filter(${cb})`, t: arrT };
      }
      case 'map': {
        let R = retCt.k === 'arr' ? retCt.t : OBJ;
        // `const xs: Foo[] = arr.map(… => ({ … }))`: build Foo objects directly (mapping to the literal's own
        // shape and converting the array afterwards would copy every element)
        const ctx = this.checker.getContextualType(node);
        if (ctx && R.k === 'user' && R.ut.kind === 'iface') {
          const nn = this.c.nonNullable(ctx);
          const ce = this.checker.isArrayType(nn) ? this.checker.getTypeArguments(nn as ts.TypeReference)[0] : null;
          const cct = ce ? e.ct(ce) : null;
          if (cct && cct.k === 'user' && cct.ut.kind !== 'union' && cct.ut !== R.ut) R = cct;
        }
        return { c: `${r}.map<${ctText(R)}>(${this.callback(a[0], cbp, R)})`, t: { k: 'arr', t: R } };
      }
      case 'flatMap': {
        const R = retCt.k === 'arr' ? retCt.t : OBJ;
        // a callback returning `x | x[]` (not always an array): flatten at run time
        const cbT = this.checker.getTypeAtLocation(a[0]);
        const cbSig = this.checker.getSignaturesOfType(cbT, ts.SignatureKind.Call)[0];
        const cbRet = cbSig ? this.checker.getReturnTypeOfSignature(cbSig) : null;
        if (cbRet && !this.checker.isArrayType(cbRet) && !this.checker.isTupleType(cbRet)) {
          const cbA = this.callback(a[0], [T, DOUBLE], OBJ, 2);
          return { c: `${r}.flatMapAny<${ctText(R)}>(${cbA})`, t: { k: 'arr', t: R } };
        }
        const cb = this.callback(a[0], [T, DOUBLE], { k: 'arr', t: R }, 2);
        return { c: `${r}.flatMap<${ctText(R)}>(${cb})`, t: { k: 'arr', t: R } };
      }
      case 'flat': {
        const R = retCt.k === 'arr' ? retCt.t : OBJ;
        if (a.length && !(ts.isNumericLiteral(a[0]) && a[0].text === '1'))
          return { c: `JsArrayExt.flatDepth<${ctText(R)}>(${e.conv({ c: r, t: arrT }, OBJ)}, ${dbl(0)})`, t: { k: 'arr', t: R } };
        if (T.k === 'arr') return { c: `JsArrayExt.flat<${ctText(R)}>(${r})`, t: { k: 'arr', t: R } };
        return { c: `JsArrayExt.flatDyn<${ctText(R)}>(${e.conv({ c: r, t: arrT }, OBJ)})`, t: { k: 'arr', t: R } };
      }
      case 'forEach': return { c: `${r}.forEach(${this.callback(a[0], cbp, VOID)})`, t: VOID };
      case 'reduce': case 'reduceRight': {
        if (a.length >= 2) {
          const A = retCt;
          const cb = this.callback(a[0], [A, T, DOUBLE, arrT], A, 4);
          return { c: `${r}.${name}<${ctText(A)}>(${cb}, ${e.exAs(a[1], A)})`, t: A };
        }
        const cb = this.callback(a[0], [T, T, DOUBLE, arrT], T, 4);
        return { c: `${r}.${name}(${cb})`, t: T };
      }
      case 'sort': case 'toSorted':
        if (!a.length) return { c: `${r}.${name}()`, t: arrT };
        return { c: `${r}.${name}(${e.exAs(a[0], { k: 'fn', params: [T, T], ret: DOUBLE })})`, t: arrT };
      case 'keys': return { c: `${r}.keys()`, t: { k: 'iter', t: DOUBLE } };
      case 'values': return { c: `${r}.values()`, t: { k: 'iter', t: T } };
      case 'entries': {
        const U = this.c.types.commonCt([DOUBLE, T]);
        return { c: `JsArrayExt.entries<${ctText(T)}, ${ctText(U)}>(${r})`, t: { k: 'iter', t: { k: 'arr', t: U } } };
      }
      case 'with': return { c: `${r}.with(${dbl(0)}, ${e.exAs(a[1], T)})`, t: arrT };
      case 'toSpliced': return { c: `${r}.toSpliced(${[dbl(0), a[1] ? dbl(1) : 'double.PositiveInfinity', ...a.slice(2).map(x => e.exAs(x, T))].join(', ')})`, t: arrT };
      case 'copyWithin': return { c: `${r}.copyWithin(${a.map((_, i) => dbl(i)).join(', ')})`, t: arrT };
    }
    return null;
  }

  stringMethod(r: string, name: string, node: ts.CallExpression, retCt: CT): E | null {
    const e = this.e;
    const a = node.arguments;
    const dbl = (i: number) => e.exAs(a[i], DOUBLE);
    const str = (i: number) => e.exAs(a[i], STRING);
    const isRe = (i: number) => a[i] && (() => { const t = e.ct(e.typeAt(a[i])); return t.k === 'ext' && t.name === 'JsRegExp'; })();
    switch (name) {
      case 'charAt': case 'charCodeAt':
        return { c: `JsStr.${name}(${[r, ...a.map((_, i) => dbl(i))].join(', ')})`, t: name === 'charCodeAt' ? DOUBLE : STRING };
      case 'slice': case 'substring': case 'substr':
        // an index that may be undefined means "absent" (start 0 / to the end), not NaN
        return { c: `JsStr.${name}(${[r, ...a.map((_, i) => this.optIndex(a[i], i === 0 ? '0d' : 'double.PositiveInfinity'))].join(', ')})`, t: STRING };
      case 'codePointAt': return { c: `JsStr.codePointAt(${r}, ${dbl(0)})`, t: nullable(DOUBLE) };
      case 'at': return { c: `JsStr.atRel(${r}, ${dbl(0)})`, t: STRING };
      case 'indexOf': case 'lastIndexOf': case 'includes': case 'startsWith': case 'endsWith':
        return { c: `JsStr.${name}(${[r, str(0), ...a.slice(1).map((_, i) => dbl(i + 1))].join(', ')})`, t: name.endsWith('Of') ? DOUBLE : BOOL };
      case 'toUpperCase': case 'toLowerCase': case 'trim': case 'trimStart': case 'trimEnd': case 'toLocaleUpperCase': case 'toLocaleLowerCase':
        return { c: `JsStr.${name}(${r})`, t: STRING };
      case 'padStart': case 'padEnd': return { c: `JsStr.${name}(${[r, dbl(0), ...(a[1] ? [str(1)] : [])].join(', ')})`, t: STRING };
      case 'repeat': return { c: `JsStr.repeat(${r}, ${dbl(0)})`, t: STRING };
      case 'concat': return { c: `string.Concat(${[r, ...a.map(x => e.toStr(e.ex(x), e.typeAt(x)))].join(', ')})`, t: STRING };
      case 'localeCompare': return { c: `JsStr.localeCompare(${r}, ${str(0)})`, t: DOUBLE };
      case 'normalize': return { c: `JsStr.normalize(${r}${a[0] ? ', ' + str(0) : ''})`, t: STRING };
      case 'toString': case 'valueOf': return { c: r, t: STRING };
      case 'split':
        if (isRe(0)) return { c: `${paren(e.exAs(a[0], { k: 'ext', name: 'JsRegExp' }))}.Split(${r}${a[1] ? ', ' + dbl(1) : ''})`, t: { k: 'arr', t: STRING } };
        return { c: `JsStr.split(${r}${a.length ? ', ' + (a[0] ? str(0) : 'null') : ', null'}${a[1] ? ', ' + dbl(1) : ''})`, t: { k: 'arr', t: STRING } };
      case 'replace': case 'replaceAll': {
        const repT = e.ct(e.typeAt(a[1]));
        if (isRe(0)) {
          const re = paren(e.exAs(a[0], { k: 'ext', name: 'JsRegExp' }));
          if (repT.k === 'fn' || ts.isArrowFunction(a[1]) || ts.isFunctionExpression(a[1])) {
            // the runtime passes [match, p1…pn, offset, input, groups?] as one array: spread it onto the callback
            const uf = e.ex(a[1]);
            const ft = uf.t.k === 'fn' ? uf.t : { k: 'fn', params: [STRING], ret: STRING } as { k: 'fn'; params: CT[]; ret: CT; rest?: boolean };
            const fv = e.tmp('rf'), av = e.tmp('ra');
            let args: string;
            if ((ft as any).rest) args = `${av}`;
            else args = ft.params.map((p, i) => `JsDyn.Coerce<${ctText(p)}>(${av}[${i}d])`).join(', ');
            const call = e.conv({ c: `${fv}(${args})`, t: ft.ret }, STRING);
            return { c: `(${uf.c} is var ${fv} ? ${re}.Replace(${r}, (Func<JsArray<object>, string>)((JsArray<object> ${av}) => ${call}), ${name === 'replaceAll'}) : null)`, t: STRING };
          }
          return { c: `${re}.Replace(${r}, ${str(1)}, ${name === 'replaceAll'})`, t: STRING };
        }
        if (repT.k === 'fn' || ts.isArrowFunction(skipParens(a[1])) || ts.isFunctionExpression(skipParens(a[1]))) {
          // string pattern: the callback gets (match, offset, input)
          const inner = skipParens(a[1]);
          const arity = (ts.isArrowFunction(inner) || ts.isFunctionExpression(inner)) ? inner.parameters.length : repT.k === 'fn' ? repT.params.length : 1;
          const fn = e.exAs(a[1], { k: 'fn', params: arity >= 2 ? [STRING, DOUBLE] : [STRING], ret: STRING });
          return { c: `JsStr.${name}(${r}, ${str(0)}, ${fn})`, t: STRING };
        }
        return { c: `JsStr.${name}(${r}, ${str(0)}, ${str(1)})`, t: STRING };
      }
      case 'match': {
        const re = isRe(0) ? paren(e.exAs(a[0], { k: 'ext', name: 'JsRegExp' })) : `new JsRegExp(${str(0)}, "")`;
        return { c: `${re}.Match(${r})`, t: { k: 'ext', name: 'JsRegExpMatch' } };
      }
      case 'matchAll': {
        const re = paren(e.exAs(a[0], { k: 'ext', name: 'JsRegExp' }));
        return { c: `${re}.MatchAll(${r})`, t: { k: 'iter', t: { k: 'ext', name: 'JsRegExpMatch' } } };
      }
      case 'search': {
        const re = isRe(0) ? paren(e.exAs(a[0], { k: 'ext', name: 'JsRegExp' })) : `new JsRegExp(${str(0)}, "")`;
        return { c: `${re}.Search(${r})`, t: DOUBLE };
      }
    }
    return null;
  }

  numberMethod(r: string, name: string, node: ts.CallExpression): E | null {
    const e = this.e;
    const a = node.arguments;
    switch (name) {
      case 'toFixed': return { c: `JsNumber.toFixed(${r}${a[0] ? ', ' + e.exAs(a[0], DOUBLE) : ''})`, t: STRING };
      case 'toPrecision': return { c: a[0] ? `JsNumber.toPrecision(${r}, ${e.exAs(a[0], DOUBLE)})` : `JsNumber.ToString(${r})`, t: STRING };
      case 'toExponential': return { c: `JsNumber.toExponential(${r}${a[0] ? ', ' + e.exAs(a[0], DOUBLE) : ''})`, t: STRING };
      case 'toString': return { c: a[0] ? `JsNumber.ToString(${r}, ${e.exAs(a[0], DOUBLE)})` : `JsNumber.ToString(${r})`, t: STRING };
      case 'toLocaleString': return { c: `JsNumber.toLocaleString(${r})`, t: STRING };
      case 'valueOf': return { c: r, t: DOUBLE };
    }
    return null;
  }

  mapMethod(r: string, mt: { k: 'map'; key: CT; val: CT }, name: string, node: ts.CallExpression, retCt: CT): E | null {
    const e = this.e;
    const a = node.arguments;
    const K = mt.key, V = mt.val;
    switch (name) {
      case 'get': {
        // a Map whose values may be null: keep null (stored) apart from undefined (absent)
        const callT = e.typeAt(node);
        if (this.c.types.nullKind(callT) === 'both' && (isValueType(unNull(V)) || V.k === 'nullable' || V.k === 'string')) return { c: `${r}.getNull(${e.exAs(a[0], K)})`, t: OBJ };
        if (isValueType(V)) return { c: `${r}.getN(${e.exAs(a[0], K)})`, t: nullable(V) };
        if (V.k === 'tp') return { c: `${r}.getAny(${e.exAs(a[0], K)})`, t: OBJ };   // V may be a value type: undefined stays undefined
        return { c: `${r}.get(${e.exAs(a[0], K)})`, t: V };
      }
      case 'set': return { c: `${r}.set(${e.exAs(a[0], K)}, ${e.exAs(a[1], V)})`, t: mt };
      case 'has': return { c: `${r}.has(${e.exAs(a[0], K)})`, t: BOOL };
      case 'delete': return { c: `${r}.delete(${e.exAs(a[0], K)})`, t: BOOL };
      case 'clear': return { c: `${r}.clear()`, t: VOID };
      case 'keys': return { c: `${r}.keysIt()`, t: { k: 'iter', t: K } };
      case 'values': return { c: `${r}.valuesIt()`, t: { k: 'iter', t: V } };
      case 'entries': {
        const U = this.c.types.commonCt([K, V]);
        return { c: `${r}.entriesIt<${ctText(K)}, ${ctText(V)}, ${ctText(U)}>()`, t: { k: 'iter', t: { k: 'arr', t: U } } };
      }
      case 'forEach': {
        const cb = this.callback(a[0], [V, K, mt], VOID);
        const n = (cb.match(/=>/) ? null : null);
        return { c: `${r}.forEachJs(${this.padCallback(a[0], [V, K, mt])})`, t: VOID };
      }
    }
    return null;
  }

  /** A callback lambda padded to the full arity (for runtime methods with a single delegate shape). */
  private padCallback(arg: ts.Expression, params: CT[]): string {
    return this.e.exAs(arg, { k: 'fn', params, ret: VOID });
  }

  setMethod(r: string, st: { k: 'set'; t: CT }, name: string, node: ts.CallExpression, retCt: CT): E | null {
    const e = this.e;
    const a = node.arguments;
    const T = st.t;
    switch (name) {
      case 'add': return { c: `${r}.add(${e.exAs(a[0], T)})`, t: st };
      case 'has': return { c: `${r}.has(${e.exAs(a[0], T)})`, t: BOOL };
      case 'delete': return { c: `${r}.delete(${e.exAs(a[0], T)})`, t: BOOL };
      case 'clear': return { c: `${r}.clear()`, t: VOID };
      case 'values': case 'keys': return { c: `${r}.valuesIt()`, t: { k: 'iter', t: T } };
      case 'entries': return { c: `${r}.entriesIt()`, t: { k: 'iter', t: { k: 'arr', t: T } } };
      case 'forEach': return { c: `${r}.forEachJs(${this.padCallback(a[0], [T, T, st])})`, t: VOID };
    }
    return null;
  }

  promiseMethod(r: string, pt: { k: 'promise'; t: CT }, name: string, node: ts.CallExpression, retCt: CT): E | null {
    const e = this.e;
    const a = node.arguments;
    const T = pt.t;
    const R = retCt.k === 'promise' ? retCt.t : OBJ;
    const cbRet = (arg: ts.Expression) => {
      const t = e.ct(e.typeAt(arg));
      if (t.k === 'fn' && t.ret.k === 'promise') return { k: 'promise', t: R } as CT;
      return R;
    };
    switch (name) {
      case 'then': {
        const f1 = a[0] ? e.exAs(a[0], { k: 'fn', params: [T], ret: cbRet(a[0]) }) : 'null';
        const f2 = a[1] ? e.exAs(a[1], { k: 'fn', params: [OBJ], ret: cbRet(a[1]) }) : null;
        return { c: `${r}.then<${ctText(R)}>(${f1}${f2 ? ', ' + f2 : ''})`, t: { k: 'promise', t: R } };
      }
      case 'catch': {
        const f = e.exAs(a[0], { k: 'fn', params: [OBJ], ret: cbRet(a[0]) });
        return { c: `${r}.@catch<${ctText(R)}>(${f})`, t: { k: 'promise', t: R } };
      }
      case 'finally': return { c: `${r}.@finally(${e.exAs(a[0], { k: 'fn', params: [], ret: VOID })})`, t: pt };
    }
    return null;
  }

  regexMethod(r: string, name: string, node: ts.CallExpression, retCt: CT): E | null {
    const e = this.e;
    const a = node.arguments;
    switch (name) {
      case 'test': return { c: `${r}.test(${e.exAs(a[0], STRING)})`, t: BOOL };
      case 'exec': return { c: `${r}.exec(${e.exAs(a[0], STRING)})`, t: { k: 'ext', name: 'JsRegExpMatch' } };
      case 'toString': return { c: `${r}.toString()`, t: STRING };
    }
    return null;
  }

  typedArrayMethod(r: string, t: CT, name: string, node: ts.CallExpression, retCt: CT): E | null {
    const e = this.e;
    const a = node.arguments;
    const cls = (t as any).name as string;
    const asArr = `JsTyped.ToArray(${r})`;
    const back = (code: string) => `((${cls})JsTyped.Like(${r}, ${code}))`;
    switch (name) {
      case 'join': case 'includes': case 'indexOf': case 'lastIndexOf': case 'some': case 'every': case 'find': case 'findIndex': case 'findLast': case 'findLastIndex': case 'forEach': case 'reduce': case 'reduceRight': case 'at': case 'toString': case 'keys': case 'values': case 'entries': {
        const res = this.arrayMethod(asArr, { k: 'arr', t: DOUBLE }, name, node, retCt, e.typeAt(node));
        return res;
      }
      case 'map': case 'filter': case 'reverse': case 'sort': case 'toSorted': case 'toReversed': case 'with': {
        // TypedArray#sort without a comparator sorts numerically (not by string form like Array#sort)
        if ((name === 'sort' || name === 'toSorted') && !a.length) {
          const sorted = `${asArr}.sort((Func<double, double, double>)((__x, __y) => __x < __y ? -1 : __x > __y ? 1 : 0))`;
          return name === 'sort' ? { c: `JsTyped.CopyBack(${r}, ${sorted})`, t } : { c: back(sorted), t };
        }
        const res = this.arrayMethod(asArr, { k: 'arr', t: DOUBLE }, name, node, { k: 'arr', t: DOUBLE }, e.typeAt(node));
        if (!res) return null;
        if (name === 'reverse' || name === 'sort') return { c: `JsTyped.CopyBack(${r}, ${res.c})`, t };
        return { c: back(res.c), t };
      }
      case 'fill': return { c: `((${ctText(t)})${r}.fill(${a.map((x, i) => i === 0 ? e.exAs(x, DOUBLE) : `(int)${e.exAs(x, DOUBLE)}`).join(', ')}))`, t };
      case 'set': {
        const st = unNull(e.ct(e.typeAt(a[0])));
        // a dynamic source (`t.terrain.set(d.tiles.terrain)` with d parsed / loaded data): a JS array or a typed array, known
        // at run time
        if (st.k === 'obj' || st.k === 'tp') return { c: `JsTyped.SetFrom(${r}, ${e.exAs(a[0], OBJ)}${a[1] ? ', ' + e.exAs(a[1], DOUBLE) : ''})`, t: VOID };
        const src = st.k === 'arr' ? `${e.exAs(a[0], { k: 'arr', t: DOUBLE })}.ToArray()` : `(BdvEngine.Three.TypedArray)${e.ex(a[0]).c}`;
        return { c: `${r}.set(${src}${a[1] ? ', (int)' + e.exAs(a[1], DOUBLE) : ''})`, t: VOID };
      }
      case 'slice': return { c: `((${ctText(t)})${r}.subarray(${a.map(x => '(int)' + e.exAs(x, DOUBLE)).join(', ')}).Clone())`, t };
      // a live view over [begin, end) of the same storage
      case 'subarray': return { c: `global::BdvEngine.Three.TypedArray.Sub<${ctText(t)}>(${r}${a.map(x => ', ' + e.exAs(x, DOUBLE)).join('')})`, t };
      case 'indexOf': return { c: `JsTyped.indexOf(${r}, ${e.exAs(a[0], DOUBLE)})`, t: DOUBLE };
      case 'copyWithin': return { c: `((${ctText(t)})${r}.copyWithin(${a.map((x, i) => `(int)${e.exAs(x, DOUBLE)}`).join(', ')}))`, t };
    }
    return null;
  }

  // ── new ───────────────────────────────────────────────────────────────────────────────────
  newBuiltin(node: ts.NewExpression, ct: CT): E | null {
    const callee = node.expression;
    if (!ts.isIdentifier(callee)) return null;
    const sym = this.checker.getSymbolAtLocation(callee);
    if (!sym || !this.c.types.isLibSymbol(sym)) return null;
    return this.newBuiltinNamed(callee.text, node, ct);
  }
  /** `new <name>(…node's arguments)` of a JS built-in (typed arrays for `new (c ? A : B)(n)`). */
  newBuiltinNamed(name: string, node: ts.NewExpression, ct: CT): E | null {
    const e = this.e;
    const a = node.arguments ?? [];
    if (/^(Float32|Float64|Int8|Int16|Int32|Uint8|Uint16|Uint32|Uint8Clamped)Array$/.test(name) && ct.k !== 'ext') ct = { k: 'ext', name: 'BdvEngine.Three.' + name };
    switch (name) {
      case 'Map': case 'WeakMap': {
        if (ct.k !== 'map') break;
        const K = ctText(ct.key), V = ctText(ct.val);
        if (!a.length) return { c: `new global::BdvEngine.Three.JsMap<${K}, ${V}>()`, t: ct };
        const s = e.ex(a[0]);
        const st = unNull(s.t);
        if (st.k === 'map') return { c: `JsCollections.CopyMap<${K}, ${V}>(${e.conv(s, ct)})`, t: ct };
        if (st.k === 'arr' && st.t.k === 'arr' && ctEq(st.t.t, ct.key) && ctEq(ct.key, ct.val)) return { c: `JsCollections.NewMapH<${K}>(${s.c})`, t: ct };
        // array literal of tuples: emit pairs directly
        const lit = skipParens(a[0]);
        if (ts.isArrayLiteralExpression(lit) && lit.elements.every(x => ts.isArrayLiteralExpression(x) && x.elements.length === 2)) {
          const pairs = lit.elements.map(x => { const p = x as ts.ArrayLiteralExpression; return `.set(${e.exAs(p.elements[0], ct.key)}, ${e.exAs(p.elements[1], ct.val)})`; });
          return { c: `new global::BdvEngine.Three.JsMap<${K}, ${V}>()${pairs.join('')}`, t: ct };
        }
        return { c: `JsCollections.NewMap<${K}, ${V}>(${e.iterOf(s, a[0], { k: 'arr', t: OBJ })})`, t: ct };
      }
      case 'Set': case 'WeakSet': {
        if (ct.k !== 'set') break;
        const T = ctText(ct.t);
        if (!a.length) return { c: `new global::BdvEngine.Three.JsSet<${T}>()`, t: ct };
        const s = e.ex(a[0]);
        return { c: `JsCollections.NewSet<${T}>(${e.iterOf(s, a[0], ct.t)})`, t: ct };
      }
      case 'Array': {
        if (ct.k !== 'arr') break;
        const T = ctText(ct.t);
        if (!a.length) return { c: `new JsArray<${T}>()`, t: ct };
        if (a.length === 1 && e.ct(e.typeAt(a[0])).k === 'double') return { c: `JsArray<${T}>.WithLength(${e.exAs(a[0], DOUBLE)})`, t: ct };
        return { c: `JsArray<${T}>.Of(${a.map(x => e.exAs(x, ct.t)).join(', ')})`, t: ct };
      }
      case 'Error': case 'TypeError': case 'RangeError': case 'SyntaxError': case 'ReferenceError': case 'EvalError': case 'URIError': {
        const cls = name === 'Error' ? 'JsError' : 'JsError.' + name;
        if (name === 'Error' && a.length > 1) return { c: `new JsError(${e.toStr(e.ex(a[0]), e.typeAt(a[0]))}, ${e.exAs(a[1], OBJ)})`, t: { k: 'ext', name: cls } };
        return { c: `new ${cls}(${a.length ? e.toStr(e.ex(a[0]), e.typeAt(a[0])) : '""'})`, t: { k: 'ext', name: cls } };
      }
      // the ArrayBuffer stand-in: a byte array (typed arrays / DataViews over it share its storage)
      case 'ArrayBuffer': return { c: `((object)new global::BdvEngine.Three.Uint8Array((int)${a.length ? e.exAs(a[0], DOUBLE) : '0d'}))`, t: OBJ };
      case 'DataView': return { c: `new global::BdvEngine.Js.JsDataView(${a.length ? e.exAs(a[0], OBJ) : 'null'}${a.length > 1 ? ', ' + e.exAs(a[1], DOUBLE) : ''}${a.length > 2 ? ', ' + e.exAs(a[2], DOUBLE) : ''})`, t: { k: 'ext', name: 'JsDataView' } };
      case 'Proxy': {
        // `new Proxy(target, { get, set, has, deleteProperty, ownKeys })`: a dynamic object whose property reads / writes run
        // the traps; seen as the target's TS type it is a live view of it (the type stays an interface with a view class)
        const tt = unNull(ct);
        if (tt.k === 'user') tt.ut.forceIface = true;
        const px = `new global::BdvEngine.Js.JsProxy(${a[0] ? e.exAs(a[0], OBJ) : 'null'}, ${a[1] ? e.exAs(a[1], OBJ) : 'null'})`;
        if (tt.k === 'obj') return { c: `((object)${px})`, t: OBJ };
        // a Proxy typed as a Record / array / Map: those C# types cannot be views, the proxy is copied (a reported deviation)
        if (tt.k !== 'user') this.c.deviation(`a Proxy typed ${this.e.desc(tt)} is a snapshot of the target (only proxies of object types / any run their traps live)`, node);
        return { c: `JsDyn.Coerce<${ctText(tt)}>((object)${px})`, t: tt };
      }
      case 'Date': return { c: `new JsDate(${a.map(x => e.numOf(x)).join(', ')})`, t: { k: 'ext', name: 'JsDate' } };
      case 'RegExp': return { c: `new JsRegExp(${e.exAs(a[0], STRING)}, ${a[1] ? e.exAs(a[1], STRING) : '""'})`, t: { k: 'ext', name: 'JsRegExp' } };
      case 'Promise': {
        if (ct.k !== 'promise') break;
        const T = ct.t;
        const fn = e.exAs(a[0], { k: 'fn', params: [{ k: 'fn', params: [T], ret: VOID }, { k: 'fn', params: [OBJ], ret: VOID }], ret: VOID });
        return { c: `new JsPromise<${ctText(T)}>(${fn})`, t: ct };
      }
      case 'Float32Array': case 'Float64Array': case 'Int8Array': case 'Int16Array': case 'Int32Array': case 'Uint8Array': case 'Uint16Array': case 'Uint32Array': case 'Uint8ClampedArray': {
        const cls = 'BdvEngine.Three.' + name;
        if (!a.length) return { c: `new ${cls}(0)`, t: ct };
        const at = e.ct(e.typeAt(a[0]));
        if (at.k === 'double') return { c: `new ${cls}((int)${e.exAs(a[0], DOUBLE)})`, t: ct };
        if (at.k === 'arr') return { c: `((${cls})JsTyped.Like(new ${cls}(0), ${e.exAs(a[0], { k: 'arr', t: DOUBLE })}))`, t: ct };
        if (at.k === 'ext' || (at.k === 'clr' && /TypedArray|Float32Array|Float64Array|Int8Array|Int16Array|Int32Array|Uint8Array|Uint16Array|Uint32Array|Uint8ClampedArray/.test((at as { name: string }).name)))
          return { c: `((${cls})JsTyped.Like(new ${cls}(0), JsTyped.ToArray((BdvEngine.Three.TypedArray)${e.ex(a[0]).c})))`, t: ct };
        // a view over another typed array's storage (`new Uint32Array(u8.buffer)`, `new Uint8Array(a.buffer, a.byteOffset,
        // a.byteLength)`): `.buffer` is the typed array itself, so the view addresses that array's bytes — shared live with it
        // (the same .NET array when the element layout is the same and it covers everything, else a cross-type view)
        const bt = this.checker.typeToString(this.c.nonNullable(e.typeAt(a[0])));
        if (/^(ArrayBuffer|SharedArrayBuffer|ArrayBufferLike)/.test(bt)) {
          const buf = e.exAs(a[0], OBJ);
          const off = a.length > 1 ? e.exAs(a[1], DOUBLE) : '0d';
          const len = a.length > 2 ? `${e.exAs(a[2], { k: 'nullable', t: DOUBLE } as CT)} ?? double.NaN` : 'double.NaN';
          return { c: `global::BdvEngine.Three.TypedArray.FromBuffer<global::${cls}>(${buf}, ${off}, ${len})`, t: ct };
        }
        // an argument known only at run time (any, a union of arrays / typed arrays / numbers): JsTyped.New decides
        return { c: `global::BdvEngine.Js.JsTyped.New<global::${cls}>(${e.exAs(a[0], OBJ)}${a.length > 1 ? ', ' + e.exAs(a[1], OBJ) : ''}${a.length > 2 ? ', ' + e.exAs(a[2], OBJ) : ''})`, t: ct };
      }
      case 'Object': return { c: 'new JsObject()', t: OBJ };
      case 'Function': this.c.error(`'new Function' (a function built from source text at run time) is not supported: tsnet compiles ahead of time`, node); return { c: 'null', t: ct };
    }
    // graceful gap (docs/TSNET.md §12): a built-in constructor the runtime lacks (WeakRef, Intl.*, …) — TypeError when it runs
    const site = this.c.gap(`'new ${name}' is not supported`, node, { kind: 'builtin', member: name, text: v8Text(node.expression) });
    if (!site) return { c: 'null', t: ct };
    return { c: `global::BdvEngine.Js.JsGaps.Construct(${site}, null${e.dynArgs(node.arguments ?? []).map(x => ', ' + x).join('')})`, t: OBJ };
  }
}
