// The C# type model (CT) the compiler maps TS types onto, and the registry of user types.
import ts from 'typescript';

export type CT =
  | { k: 'double' } | { k: 'bool' } | { k: 'string' } | { k: 'void' } | { k: 'obj' } | { k: 'int' } | { k: 'null' }
  | { k: 'nullable'; t: CT }                       // Nullable<value type>
  | { k: 'arr'; t: CT }                            // JsArray<T>
  | { k: 'map'; key: CT; val: CT }                 // JsMap<K, V>
  | { k: 'set'; t: CT }                            // JsSet<T>
  | { k: 'rec'; t: CT }                            // JsRecord<V>
  | { k: 'promise'; t: CT }                        // JsPromise<T>
  | { k: 'iter'; t: CT }                           // JsIterator<T>
  | { k: 'fn'; params: CT[]; ret: CT; rest?: boolean }   // Func<..> / Action<..> (rest: last param is a JS rest array)
  | { k: 'user'; ut: UT; args: CT[] }              // generated class / interface
  | { k: 'tp'; name: string }                      // generic type parameter
  | { k: 'ext'; name: string; args?: CT[]; value?: boolean }    // runtime / external C# type (JsError, JsRegExp, Float32Array…)
  | { k: 'clr'; name: string; args: CT[]; value?: boolean };     // an engine (BdvEngine) type bound from a `three` / lib.dom declaration (clr.ts):
                                                                 // name = C# full name without type arguments ('[]' = array of args[0])

export const DOUBLE: CT = { k: 'double' };
export const BOOL: CT = { k: 'bool' };
export const STRING: CT = { k: 'string' };
export const VOID: CT = { k: 'void' };
export const OBJ: CT = { k: 'obj' };
export const INT: CT = { k: 'int' };
export const NULLT: CT = { k: 'null' };

export function nullable(t: CT): CT { return isValueType(t) ? { k: 'nullable', t } : t; }
export function isValueType(t: CT): boolean { return t.k === 'double' || t.k === 'bool' || t.k === 'int' || ((t.k === 'ext' || t.k === 'clr') && !!t.value); }
export function unNull(t: CT): CT { return t.k === 'nullable' ? t.t : t; }
export function isNumeric(t: CT) { return t.k === 'double' || t.k === 'int'; }

/** A user-defined C# type (TS class, interface/shape, union interface, enum). */
export interface UT {
  id: number;
  kind: 'class' | 'iface' | 'union';
  name: string;              // C# simple name (for ifaces: the class-form name; interface form is I+name)
  ns: string;                // C# namespace
  typeParams: string[];      // C# generic parameter names
  tpConstraints?: (CT | null)[];
  /** Type arguments every instantiation used, per type parameter (ctKey → CT): a parameter only ever bound to one
   *  class gets that class as its C# constraint (direct field access instead of interface calls in shared code). */
  argsSeen?: Map<string, CT>[];
  decl?: ts.Node;            // class/interface/alias declaration
  tsType: ts.Type;           // representative TS type (declared, with type params)
  sym?: ts.Symbol;
  members?: Member[];        // ifaces/unions: resolved lazily
  edgesOut: Set<UT>;         // this type must implement / extend these interfaces
  edgesIn: Set<UT>;
  edgeArgs?: Map<UT, CT[]>;  // type arguments of a generic interface this type implements (`implements Cmp<Version>`)
  unionOf?: UT[];            // union: constituents that implement it
  closed?: boolean;          // iface emitted as a sealed class (nothing else implements it)
  forceIface?: boolean;      // used as a generic constraint / dynamic-cast target: must stay an interface
  group?: string | null;     // module group (entry closure) that created it — finalize re-enters it
  hasIndex?: boolean;         // interface with a string index signature next to its members (extra keys live in __ext)
  litUsed?: boolean;         // object literals of this iface are created
  abstract?: boolean;
  baseClass?: { ut: UT; args: CT[] } | null;   // classes
  isErrorClass?: boolean;    // extends Error (→ JsError)
  file?: ts.SourceFile;
  emittedHeaderToken?: string;
  shapeKey?: string;
  hasMemberNamedLikeType?: boolean;
  /** An engine class this shape's generated class derives from (a TS `{ value: X }` object used as a three uniform:
   *  the object IS the engine's Uniform, so both sides share it). */
  clrBase?: CT;
  /** Sub-interfaces values of this interface are narrowed to (`p as VP`, VP extends this): its object classes implement
   *  them too (finalize: fields for their extra members). */
  downcastTo?: Set<UT>;
}

export interface Member {
  name: string;              // TS name
  cs: string;                // C# member name
  t: CT;                     // C# type of the property (for methods: delegate type)
  optional: boolean;
  readonly: boolean;
  /** gen: the method's own C# type parameters (a generic interface method `shuffle<T>(arr: T[]): T[]`) */
  method?: { params: CT[]; ret: CT; optional: boolean; paramNames: string[]; minArgs?: number; gen?: string[] };
  tsType?: ts.Type;
  nullKind?: 'null' | 'undef' | 'both' | 'none';
  accessor?: boolean;        // object-literal getter (computed on read)
}

let _utId = 1;
export function newUtId() { return _utId++; }

export function ctKey(t: CT): string {
  switch (t.k) {
    case 'nullable': return ctKey(t.t) + '?';
    case 'arr': return 'A<' + ctKey(t.t) + '>';
    case 'map': return 'M<' + ctKey(t.key) + ',' + ctKey(t.val) + '>';
    case 'set': return 'S<' + ctKey(t.t) + '>';
    case 'rec': return 'R<' + ctKey(t.t) + '>';
    case 'promise': return 'P<' + ctKey(t.t) + '>';
    case 'iter': return 'I<' + ctKey(t.t) + '>';
    case 'fn': return 'F(' + t.params.map(ctKey).join(',') + ')' + ctKey(t.ret);
    case 'user': return 'U' + t.ut.id + (t.args.length ? '<' + t.args.map(ctKey).join(',') + '>' : '');
    case 'tp': return 'T:' + t.name;
    case 'ext': return 'X:' + t.name + (t.args ? '<' + t.args.map(ctKey).join(',') + '>' : '');
    case 'clr': return 'C:' + t.name + (t.args.length ? '<' + t.args.map(ctKey).join(',') + '>' : '');
    default: return t.k;
  }
}
export function ctEq(a: CT, b: CT) { return ctKey(a) === ctKey(b); }

/** Token for a user type's C# name, resolved after whole-program analysis (iface vs class form). */
export function utTok(ut: UT, form: 'ref' | 'lit' | 'C' = 'ref') { return `\u0001${form === 'ref' ? 'T' : form === 'lit' ? 'L' : 'C'}${ut.id}\u0002`; }

/** C# text of a type argument (void is not a type: object). */
function argText(t: CT): string { return t.k === 'void' ? 'object' : ctText(t); }

/** C# text of a type. */
export function ctText(t: CT): string {
  switch (t.k) {
    case 'double': return 'double';
    case 'bool': return 'bool';
    case 'string': return 'string';
    case 'void': return 'void';
    case 'obj': return 'object';
    case 'null': return 'object';
    case 'int': return 'int';
    case 'nullable': return ctText(t.t) + '?';
    case 'arr': return 'JsArray<' + argText(t.t) + '>';
    case 'map': return 'global::BdvEngine.Three.JsMap<' + argText(t.key) + ', ' + argText(t.val) + '>';
    case 'set': return 'global::BdvEngine.Three.JsSet<' + argText(t.t) + '>';
    case 'rec': return 'JsRecord<' + argText(t.t) + '>';
    case 'promise': return 'JsPromise<' + argText(t.t) + '>';
    case 'iter': return 'JsIterator<' + argText(t.t) + '>';
    case 'fn': {
      const ps = t.params.map(argText);
      if (t.ret.k === 'void') return ps.length ? 'Action<' + ps.join(', ') + '>' : 'Action';
      return 'Func<' + [...ps, ctText(t.ret)].join(', ') + '>';
    }
    case 'user': return utTok(t.ut) + (t.args.length ? '<' + t.args.map(argText).join(', ') + '>' : '');
    case 'tp': return t.name;
    case 'ext': return t.name === '__clrtype' ? 'System.Type' : t.name + (t.args && t.args.length ? '<' + t.args.map(argText).join(', ') + '>' : '');
    case 'clr': return clrText(t);
  }
}

/** C# keyword spellings of CLR value / primitive types (no global:: prefix). */
export const CLR_KEYWORD_TYPES = new Set(['float', 'long', 'ulong', 'uint', 'short', 'ushort', 'byte', 'sbyte', 'char', 'decimal', 'object', 'string', 'double', 'int', 'bool', 'void', 'dynamic']);
function clrText(t: { k: 'clr'; name: string; args: CT[] }): string {
  if (t.name === '[]') return argText(t.args[0]) + '[]';
  if (CLR_KEYWORD_TYPES.has(t.name)) return t.name;
  return 'global::' + t.name + (t.args.length ? '<' + t.args.map(argText).join(', ') + '>' : '');
}

/** Substitute generic parameters by name. */
export function ctSubst(t: CT, map: Map<string, CT>): CT {
  if (map.size === 0) return t;
  switch (t.k) {
    case 'tp': return map.get(t.name) ?? t;
    case 'nullable': { const i = ctSubst(t.t, map); return nullable(i); }
    case 'arr': return { k: 'arr', t: ctSubst(t.t, map) };
    case 'set': return { k: 'set', t: ctSubst(t.t, map) };
    case 'rec': return { k: 'rec', t: ctSubst(t.t, map) };
    case 'promise': return { k: 'promise', t: ctSubst(t.t, map) };
    case 'iter': return { k: 'iter', t: ctSubst(t.t, map) };
    case 'map': return { k: 'map', key: ctSubst(t.key, map), val: ctSubst(t.val, map) };
    case 'fn': return t.rest ? { k: 'fn', params: t.params.map(p => ctSubst(p, map)), ret: ctSubst(t.ret, map), rest: true } : { k: 'fn', params: t.params.map(p => ctSubst(p, map)), ret: ctSubst(t.ret, map) };
    case 'user': return { k: 'user', ut: t.ut, args: t.args.map(a => ctSubst(a, map)) };
    case 'ext': return t.args ? { ...t, args: t.args.map(a => ctSubst(a, map)) } : t;
    case 'clr': return t.args.length ? { ...t, args: t.args.map(a => ctSubst(a, map)) } : t;
    default: return t;
  }
}

export function containsTp(t: CT): boolean {
  switch (t.k) {
    case 'tp': return true;
    case 'nullable': case 'arr': case 'set': case 'rec': case 'promise': case 'iter': return containsTp(t.t);
    case 'map': return containsTp(t.key) || containsTp(t.val);
    case 'fn': return t.params.some(containsTp) || containsTp(t.ret);
    case 'user': return t.args.some(containsTp);
    case 'ext': return !!t.args && t.args.some(containsTp);
    case 'clr': return t.args.some(containsTp);
    default: return false;
  }
}

export function ctDescribe(t: CT): string {
  return ctText(t).replace(/\u0001[TLC](\d+)\u0002/g, (_, id) => 'U' + id);
}
