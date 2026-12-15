// TypeScript declarations of a C# API (engine-api.json, a project's project-api.json) for TypeScript scripts in engine
// projects (docs/TSNET.md "Script projects"):
//
//   * bdv.d.ts — `declare module 'bdv'`: the engine API scripts use (namespace BdvEngine and BdvEngine.Gui, the
//     System.Numerics math types, System.Random), the numeric aliases (`float`, `int`, `double`), `Signal<A, B, C>`,
//     `Out<T>` for out / ref parameters and one decorator per engine attribute (`@Export`, `@Tool`, `@Range(0, 5)` …).
//     tools/tsnet/lib/bdv.d.ts, regenerated whenever the engine changes (`tsnet dts`, or any script build).
//   * csharp.d.ts — `declare module 'bdv:csharp'`: the project's own C# classes (scripts, resources, helpers), so
//     TypeScript scripts can use them; regenerated on every script build from the project's C# sources.
//
// Names are the engine's real names (PascalCase: `Ready()`, `Process(dt)`, `Position`, `Input.GetVector(…)`), so C#,
// TypeScript, the docs and the editor share one vocabulary. tsnet binds every declaration back to its C# member
// (clr.ts: origin 'bdv'), so calls compile to direct C# calls with C#'s overload resolution.
import fs from 'node:fs';
import crypto from 'node:crypto';
import { type ClrApi, type ClrTypeInfo, type ClrMember, type ClrParam, type TT, parseTT, keyOf } from './clr.ts';

/** Framework types declared at the top level of module 'bdv' (C# scripts use them with `using System.Numerics`). */
export const FRAMEWORK_TOP: Record<string, string> = {
  'System.Numerics.Vector2': 'Vector2', 'System.Numerics.Vector3': 'Vector3', 'System.Numerics.Vector4': 'Vector4',
  'System.Numerics.Quaternion': 'Quaternion', 'System.Numerics.Matrix4x4': 'Matrix4x4', 'System.Numerics.Matrix3x2': 'Matrix3x2',
  'System.Numerics.Plane': 'Plane', 'System.Random': 'Random',
};
export const FRAMEWORK_BY_TS: Record<string, string> = Object.fromEntries(Object.entries(FRAMEWORK_TOP).map(([k, v]) => [v, k]));
/** C# namespaces module 'bdv' declares (the first is its top level). */
export const BDV_NAMESPACES = ['BdvEngine', 'BdvEngine.Gui', 'BdvEngine.WebAudio'];
/** Engine runtime types that are JS built-ins in TypeScript (the same C# types tsnet maps the ES globals to): a member
 *  typed with one is declared with the global (`getChannelData(): globalThis.Float32Array`). */
const ES_GLOBALS: Record<string, string> = Object.fromEntries(['Float32Array', 'Float64Array', 'Int8Array', 'Int16Array', 'Int32Array',
  'Uint8Array', 'Uint16Array', 'Uint32Array', 'Uint8ClampedArray'].map(n => ['BdvEngine.Three.' + n, 'globalThis.' + n]));
/** Numeric aliases (`type float = number`): documentation in signatures, and C# field / parameter types in scripts. */
export const NUMERIC_ALIASES: Record<string, string> = { float: 'float', int: 'int', double: 'double', long: 'long', short: 'short', byte: 'byte', uint: 'uint' };

const TS_RESERVED = new Set(('break case catch class const continue debugger default delete do else enum export extends false finally for function if import in ' +
  'instanceof new null return super switch this throw true try typeof var void while with yield let static implements interface package private ' +
  'protected public await arguments eval').split(' '));
const SKIP_STATIC = new Set(['name', 'length', 'caller', 'arguments', 'prototype']);
const LISTS = new Set(['System.Collections.Generic.List', 'System.Collections.Generic.IList', 'System.Collections.Generic.IReadOnlyList',
  'System.Collections.Generic.ICollection', 'System.Collections.Generic.IReadOnlyCollection', 'System.Collections.Generic.IEnumerable']);
const DICTS = new Set(['System.Collections.Generic.Dictionary', 'System.Collections.Generic.IDictionary', 'System.Collections.Generic.IReadOnlyDictionary']);

export interface DtsConfig {
  module: string;
  /** C# namespace of the module's top level. */
  rootNs: string;
  /** Types this file declares (declaration keys, `A.B` / "A.B`1"). */
  declares: (key: string, ti: ClrTypeInfo) => boolean;
  /** TS reference for a type declared elsewhere (csharp.d.ts: engine types as `bdv.X`, TS script classes), or null. */
  external?: (key: string, t: TT) => string | null;
  /** Lines placed at the top of the module body (imports, hand-written declarations). */
  preamble?: string[];
  /** Header comment. */
  header: string[];
  /** Types to leave out even though `declares` accepts them (written by hand in the preamble). */
  skip?: Set<string>;
}

interface Ctx { api: ClrApi; cfg: DtsConfig; skipped: number; names: Map<string, string> }

/** C# index parameter types a TS numeric index signature stands for. */
const INT_INDEX = new Set(['int', 'long', 'uint', 'short', 'ushort', 'byte', 'sbyte', 'ulong']);

/** The TS path of a declared type (relative to the module's top level): ['Gui', 'Button'], ['AnimationClip'], …; the
 *  generic arity suffix dropped. */
export function tsPathOf(api: ClrApi, key: string, rootNs: string): string[] {
  if (FRAMEWORK_TOP[key]) return [FRAMEWORK_TOP[key]];
  let rest = key.startsWith(rootNs + '.') ? key.slice(rootNs.length + 1) : key;
  return rest.split('.').map(s => s.replace(/`\d+$/, ''));
}

/** Generate the declaration file text. */
export function generateDts(api: ClrApi, cfg: DtsConfig): { text: string; types: number; skipped: number } {
  const ctx: Ctx = { api, cfg, skipped: 0, names: new Map() };
  const keys = [...api.types.keys()].filter(k => !cfg.skip?.has(k) && cfg.declares(k, api.types.get(k)!) && !isAttribute(api, k)).sort();
  for (const k of keys) ctx.names.set(k, tsPathOf(api, k, cfg.rootNs).join('.'));
  // containers: '' (top level), 'Gui', 'AnimationMixer' (nested types: a namespace merged with the class)
  const byContainer = new Map<string, string[]>();
  for (const k of keys) {
    const p = tsPathOf(api, k, cfg.rootNs);
    const cont = p.slice(0, -1).join('.');
    (byContainer.get(cont) ?? byContainer.set(cont, []).get(cont)!).push(k);
  }
  const out: string[] = [...cfg.header, `declare module '${cfg.module}' {`];
  for (const l of cfg.preamble ?? []) out.push(l ? '  ' + l : '');
  // (an attribute named like a declared type is left out: `[Signal]` marks C# events — a TS signal is a Signal field)
  const typeNames = new Set([...ctx.names.values()]);
  const attrs = [...api.types.keys()].filter(k => cfg.declares(k, api.types.get(k)!) && isAttribute(api, k) && !k.includes('.Editor.') && !k.includes('.Js.')
    && !typeNames.has(k.slice(k.lastIndexOf('.') + 1).replace(/Attribute$/, '')) && !(cfg.preamble ?? []).some(l => l.includes(`class ${k.slice(k.lastIndexOf('.') + 1).replace(/Attribute$/, '')}<`))).sort();
  if (attrs.length) {
    out.push('');
    out.push('  // ── decorators: one per engine attribute (`[Export(Min = 0)]` → `@Export({ Min: 0 })`) ──────────────────');
    for (const a of attrs) out.push(...decorator(ctx, a).map(l => '  ' + l));
  }
  const emitContainer = (cont: string, ind: string) => {
    const list = byContainer.get(cont) ?? [];
    // sub-namespaces that are not types (Gui)
    const subNs = [...byContainer.keys()].filter(c => c && c.split('.').length === (cont ? cont.split('.').length + 1 : 1) && (cont ? c.startsWith(cont + '.') : true)
      && !list.some(k => tsPathOf(api, k, cfg.rootNs).join('.') === c)).sort();
    for (const k of list) {
      const lines = typeDecl(ctx, k);
      if (!lines.length) continue;
      out.push('');
      for (const l of lines) out.push(ind + l);
      const self = tsPathOf(api, k, cfg.rootNs).join('.');
      if (byContainer.has(self)) {
        out.push(`${ind}export namespace ${self.split('.').pop()} {`);
        emitContainer(self, ind + '  ');
        out.push(`${ind}}`);
      }
    }
    for (const ns of subNs) {
      out.push('');
      out.push(`${ind}export namespace ${ns.split('.').pop()} {`);
      emitContainer(ns, ind + '  ');
      out.push(`${ind}}`);
    }
  };
  emitContainer('', '  ');
  out.push('}');
  out.push('');
  return { text: out.join('\n'), types: keys.length, skipped: ctx.skipped };
}

function isAttribute(api: ClrApi, key: string): boolean {
  for (let k: string | undefined = key, i = 0; k && i < 16; i++) {
    const ti = api.types.get(k);
    if (!ti) return false;
    if (ti.base === 'System.Attribute') return true;
    k = ti.base ? keyOf(parseTT(ti.base)) : undefined;
  }
  return false;
}

// ── types ────────────────────────────────────────────────────────────────────────────────────────

/** TS spelling of a C# type string, or null when it has no TS form (the member is left out). */
function tsType(ctx: Ctx, s: string, nul = false, gens: string[] = []): string | null {
  const t = parseTT(s);
  const r = tsOf(ctx, t, gens);
  if (r === null) return null;
  return nul && !r.endsWith('| null') ? `${r} | null` : r;
}

/** The TS type a value passed INTO a C# slot of type `s` may have: the type itself plus every type C# converts to it
 *  implicitly (`op_Implicit` declared on the type: `ctx.fillStyle = '#fff'` assigns a string to a `CanvasStyle`). */
function inType(ctx: Ctx, s: string, nul = false, gens: string[] = []): string | null {
  const t = tsType(ctx, s, nul, gens);
  if (t === null) return null;
  const src = implicitSources(ctx, s);
  if (!src.length) return t;
  return [...new Set([...t.split(' | '), ...src])].join(' | ');
}

function implicitSources(ctx: Ctx, s: string): string[] {
  const tt = parseTT(s);
  if (tt.name === '?' || tt.name === '[]' || tt.args.length) return [];
  const key = keyOf(tt);
  let hit = implicitCache.get(ctx)?.get(key);
  if (hit) return hit;
  hit = [];
  for (const m of ctx.api.types.get(key)?.members?.['op_Implicit'] ?? []) {
    if (!m.st || !m.ret || keyOf(parseTT(m.ret)) !== key || m.ps?.length !== 1) continue;
    const from = tsType(ctx, m.ps[0].t);
    if (from && from !== 'unknown' && !hit.includes(from)) hit.push(from);
  }
  (implicitCache.get(ctx) ?? implicitCache.set(ctx, new Map()).get(ctx)!).set(key, hit);
  return hit;
}
const implicitCache = new WeakMap<Ctx, Map<string, string[]>>();

function tsOf(ctx: Ctx, t: TT, gens: string[]): string | null {
  const { api, cfg } = ctx;
  // (csharp.d.ts names bdv.d.ts's own declarations through `bdv.`)
  const B = cfg.module === 'bdv' ? '' : 'bdv.';
  switch (t.name) {
    case 'void': return 'void';
    case '__this': return 'this';
    case 'float': return B + 'float';
    case 'int': return B + 'int';
    case 'double': return B + 'double';
    case 'long': case 'short': case 'byte': case 'uint': case 'ulong': case 'ushort': case 'sbyte': case 'decimal': return 'number';
    case 'bool': return 'boolean';
    case 'string': return 'string';
    case 'object': case 'dynamic': return 'unknown';
    case 'char': return null;
    case '?': { const i = tsOf(ctx, t.args[0], gens); return i === null ? null : `${wrap(i)} | null`; }
    case '[]': { const i = tsOf(ctx, t.args[0], gens); return i === null ? null : `readonly ${wrap(i)}[]`; }
    case 'System.Action': case 'System.Func': {
      const ps = (t.name === 'System.Func' ? t.args.slice(0, -1) : t.args).map(a => tsOf(ctx, a, gens));
      const r = t.name === 'System.Func' ? tsOf(ctx, t.args[t.args.length - 1], gens) : 'void';
      if (r === null || ps.some(p => p === null)) return null;
      return `((${ps.map((p, i) => `${'abcdefghijklmnop'[i]}: ${p}`).join(', ')}) => ${r})`;
    }
    case 'System.Threading.Tasks.Task': {
      if (!t.args.length) return 'Promise<void>';
      const i = tsOf(ctx, t.args[0], gens);
      return i === null ? null : `Promise<${i}>`;
    }
  }
  if (LISTS.has(t.name) && t.args.length === 1) { const i = tsOf(ctx, t.args[0], gens); return i === null ? null : `readonly ${wrap(i)}[]`; }
  if (DICTS.has(t.name) && t.args.length === 2) {
    if (t.args[0].name !== 'string') return null;
    const v = tsOf(ctx, t.args[1], gens);
    return v === null ? null : `Readonly<Record<string, ${v}>>`;
  }
  if (!t.name.includes('.') && !t.args.length) return gens.includes(t.name) ? t.name : null;   // a generic parameter
  const key = keyOf(t);
  if (ES_GLOBALS[key]) return ES_GLOBALS[key];
  if (key === 'BdvEngine.Js.JsPromise`1') { const i = tsOf(ctx, t.args[0], gens); return i === null ? null : `Promise<${i}>`; }
  if (key === 'BdvEngine.Js.JsArray`1') { const i = tsOf(ctx, t.args[0], gens); return i === null ? null : `${wrap(i)}[]`; }
  const ti = api.types.get(key);
  const args = t.args.map(a => tsOf(ctx, a, gens));
  if (args.some(a => a === null)) return null;
  const argText = args.length ? `<${args.join(', ')}>` : '';
  if ((key === 'BdvEngine.Signal' || /^BdvEngine\.Signal`[123]$/.test(key)) && cfg.module === 'bdv') return `Signal${argText}`;
  if (ti && ti.kind === 'delegate' && ti.invoke) {
    // a custom delegate type: its function type (the C# side converts a lambda with `new D(…)`)
    const ps = (ti.invoke.ps ?? []).map(p => tsType(ctx, p.t, false, gens));
    const r = tsType(ctx, ti.invoke.ret ?? 'void', false, gens);
    if (r === null || ps.some(p => p === null) || ti.gen?.length) return null;
    return `((${(ti.invoke.ps ?? []).map((p, i) => `${pname(p.n, i)}: ${ps[i]}`).join(', ')}) => ${r})`;
  }
  if (ti && cfg.declares(key, ti) && !isAttribute(api, key)) return ctx.names.get(key) + argText;
  const ext = cfg.external?.(key, t);
  if (ext) return ext + argText;
  return null;
}

function wrap(s: string) { return (/[|&=]/.test(s) || s.startsWith('readonly ')) && !/^\(.*\)$/.test(s) ? `(${s})` : s; }
function pname(n: string, i: number) { const s = (n || 'arg' + i).replace(/[^A-Za-z0-9_$]/g, '_'); return TS_RESERVED.has(s) ? s + '_' : s; }

/** `<T extends X, U>` of a generic method / type. */
function genText(ctx: Ctx, gen: string[] | undefined, cons: string[][] | undefined, outer: string[]): string {
  if (!gen?.length) return '';
  return '<' + gen.map((g, i) => {
    const cs = (cons?.[i] ?? []).map(c => tsType(ctx, c, false, [...outer, ...gen])).filter((x): x is string => !!x && x !== 'unknown');
    return cs.length ? `${g} extends ${cs.join(' & ')}` : g;
  }).join(', ') + '>';
}

function params(ctx: Ctx, ps: ClrParam[], gens: string[]): string | null {
  const out: string[] = [];
  for (let i = 0; i < ps.length; i++) {
    const p = ps[i];
    let t: string | null;
    if (p.out || p.ref) { const i2 = tsType(ctx, p.t, !!p.nul, gens); t = i2 === null ? null : `${ctx.cfg.module === 'bdv' ? '' : 'bdv.'}Out<${i2}>`; }
    else if (p.params) {
      const tt = parseTT(p.t);
      const el = tt.name === '[]' ? tsOf(ctx, tt.args[0], gens) : null;
      if (el === null) return null;
      out.push(`...${pname(p.n, i)}: ${wrap(el)}[]`);
      continue;
    }
    else t = inType(ctx, p.t, !!p.nul, gens);
    if (t === null) return null;
    out.push(`${pname(p.n, i)}${p.opt ? '?' : ''}: ${t}`);
  }
  return out.join(', ');
}

function typeDecl(ctx: Ctx, key: string): string[] {
  const { api } = ctx;
  const ti = api.types.get(key)!;
  const path = tsPathOf(api, key, ctx.cfg.rootNs);
  const name = path[path.length - 1];
  const tgen = ti.gen ?? [];
  const tgenText = tgen.length ? '<' + tgen.join(', ') + '>' : '';
  const out: string[] = [];
  const doc = `/** C# \`${key.replace(/`\d+$/, '')}${tgen.length ? '<' + tgen.join(', ') + '>' : ''}\` (${ti.kind}${ti.static ? ', static' : ''}). */`;
  if (ti.kind === 'enum') {
    out.push(doc);
    out.push(`export enum ${name} {`);
    for (const [n, v] of Object.entries(ti.values ?? {})) out.push(`  ${TS_RESERVED.has(n) ? `'${n}'` : n} = ${v},`);
    out.push('}');
    return out;
  }
  if (ti.kind === 'delegate') {
    if (!ti.invoke || tgen.length) return [];
    const ps = params(ctx, ti.invoke.ps ?? [], []);
    const r = tsType(ctx, ti.invoke.ret ?? 'void', !!ti.invoke.rnul);
    if (ps === null || r === null) return [];
    return [doc, `export type ${name} = (${ps}) => ${r};`];
  }
  const isIface = ti.kind === 'interface';
  const head: string[] = [];
  if (!isIface && ti.base) {
    const b = tsType(ctx, ti.base, false, tgen);
    if (b && b !== 'unknown') head.push(`extends ${b}`);
  }
  // (a class: only interfaces none of whose members the class declares publicly — those it implements implicitly, and a
  // merge would clash where the C# signatures differ; members it implements explicitly are reachable through the merge)
  const ifaceMembers = (i: string): string[] => {
    const it = api.types.get(keyOf(parseTT(i)));
    return it ? [...Object.keys(it.members ?? {}), ...(it.ifaces ?? []).flatMap(ifaceMembers)] : [];
  };
  const ifs = (ti.ifaces ?? []).filter(i => isIface || !ifaceMembers(i).some(n => api.members(key, n).some(m => !m.st)))
    .map(i => tsType(ctx, i, false, tgen)).filter((x): x is string => !!x && x !== 'unknown' && !x.startsWith('readonly') && !x.startsWith('Readonly') && !x.startsWith('('));
  // a class's C# interfaces: a merged interface declaration (members C# implements explicitly are not public members, so
  // `implements` would not hold; the merge makes the class assignable to the interface)
  if (ifs.length && isIface) head.push(`extends ${[...new Set(ifs)].join(', ')}`);
  out.push(doc);
  if (ifs.length && !isIface) out.push(`export interface ${name}${tgenText} extends ${[...new Set(ifs)].join(', ')} {}`);
  const abs = ti.abstract && !isIface ? 'abstract ' : '';
  out.push(`export ${isIface ? 'interface' : abs + 'class'} ${name}${tgenText}${head.length ? ' ' + head.join(' ') : ''} {`);
  const body: string[] = [];
  const seen = new Set<string>();
  const add = (line: string) => { if (!seen.has(line)) { seen.add(line); body.push('  ' + line); } };
  if (!isIface) {
    if (ti.static) add('private constructor();');
    else {
      const ctors = ti.ctors ?? [];
      if (ti.kind === 'struct' && !ctors.some(c => c.ps.length === 0)) add('constructor();');
      for (const c of ctors) {
        const ps = params(ctx, c.ps, tgen);
        if (ps === null) { ctx.skipped++; continue; }
        add(`constructor(${ps});`);
      }
      // no public constructor: `new` is refused (subclasses in this file still extend it)
      if (!ctors.length && ti.kind === 'class' && !ti.abstract) add('protected constructor();');
    }
  }
  for (const [mname, own] of Object.entries(ti.members ?? {})) {
    // instance methods: the inherited overloads too (a C# method hiding a base method by name keeps the base's
    // signatures callable, and TypeScript requires the derived member to accept the base's)
    const ms = !isIface && own.some(m => m.k === 'method' && !m.st && !m.ext)
      ? [...own.filter(m => m.k !== 'method' || m.st || m.ext), ...api.members(key, mname).filter(m => m.k === 'method' && !m.st && !m.ext).map(m => bound(m))]
      : own;
    if (mname === '[]' && !isIface) {
      // a C# indexer with one integer parameter: a numeric index signature (`img.data[i] = 255`)
      for (const m of ms) {
        if (m.k !== 'indexer' || m.st || m.wo || m.ps?.length !== 1 || !INT_INDEX.has(m.ps[0].t)) continue;
        const t = tsType(ctx, m.t!, !!m.nul, tgen);
        if (t === null) { ctx.skipped++; continue; }
        add(`${m.ro ? 'readonly ' : ''}[index: number]: ${t};`);
        break;
      }
      continue;
    }
    if (mname === '[]' || mname.startsWith('op_') || mname === 'constructor' || mname === 'GetHashCode' || mname === 'Deconstruct' || mname === 'GetType') continue;
    if (!/^[A-Za-z_$][A-Za-z0-9_$]*$/.test(mname)) continue;
    for (const m of ms) {
      if (m.st && (isIface || SKIP_STATIC.has(mname))) continue;
      // Equals: the typed overloads only (`v.Equals(other)` on a struct), not Equals(object)
      if (mname === 'Equals' && (m.st || (m.ps ?? []).some(p => p.t === 'object'))) continue;
      const st = m.st ? 'static ' : '';
      if (m.k === 'field' || m.k === 'prop') {
        if (m.wo) continue;
        const t = tsType(ctx, m.t!, !!m.nul, tgen);
        if (t === null) { ctx.skipped++; continue; }
        const tin = m.ro || m.const || isIface ? t : inType(ctx, m.t!, !!m.nul, tgen);
        // a settable slot C# converts other types into: read as the type, write any convertible type
        if (tin && tin !== t) { add(`${st}get ${mname}(): ${t};`); add(`${st}set ${mname}(v: ${tin});`); }
        else add(`${st}${m.ro || m.const ? 'readonly ' : ''}${mname}: ${t};`);
      } else if (m.k === 'method') {
        if (m.ext) continue;   // extension methods: declared on the type they extend (below)
        const line = methodLine(ctx, mname, m, tgen, st);
        if (line === null) { ctx.skipped++; continue; }
        for (const l of line) add(l);
      }
    }
  }
  // extension methods of the module's static classes, as instance methods of the type they extend
  if (!isIface) for (const [mname, ms] of ctx.api.ext) {
    for (const m of ms) {
      if (!ctx.cfg.declares(m.owner!, ctx.api.types.get(m.owner!)!)) continue;
      const p0 = m.ps?.[0];
      if (!p0) continue;
      const gi = m.gen?.indexOf(p0.t) ?? -1;
      if (gi >= 0) {
        // `static T Class<T>(this T b, …) where T : Box` (a fluent extension): on the constraint type, returning `this` —
        // unless the type, a base or a derived type has a member of that name (C# member access finds the member first)
        if (!(m.genCons?.[gi] ?? []).some(c => keyOf(parseTT(c)) === key)) continue;
        if (memberNamesAround(ctx, key).has(mname)) continue;
        const T = p0.t;
        const sub = (x: string) => x.replace(new RegExp(`\\b${T}\\b`, 'g'), key.replace(/`\d+$/, ''));
        const gen = m.gen!.filter((_, i) => i !== gi), cons = m.genCons?.filter((_, i) => i !== gi);
        const lines = methodLine(ctx, mname, { ...m, gen: gen.length ? gen : undefined, genCons: cons?.length ? cons : undefined, ps: m.ps!.slice(1).map(p => ({ ...p, t: sub(p.t) })), ret: m.ret === T ? '__this' : sub(m.ret ?? 'void'), st: false }, tgen, '');
        if (lines === null) { ctx.skipped++; continue; }
        for (const l of lines) add(l);
        continue;
      }
      if (keyOf(parseTT(p0.t)) !== key) continue;
      const line = methodLine(ctx, mname, { ...m, ps: m.ps!.slice(1), st: false }, tgen, '');
      if (line === null) { ctx.skipped++; continue; }
      for (const l of line) add(l);
    }
  }
  out.push(...body);
  out.push('}');
  return out;
}

/** Names of the members of a type, its bases and every type deriving from it. */
function memberNamesAround(ctx: Ctx, key: string): Set<string> {
  const hit = aroundCache.get(ctx)?.get(key);
  if (hit) return hit;
  const out = new Set<string>();
  for (const [k, ti] of ctx.api.types) {
    if (k !== key && !ctx.api.derives(k, key) && !ctx.api.derives(key, k)) continue;
    for (const n of Object.keys(ti.members ?? {})) if ((ti.members![n] ?? []).some(m => !m.ext)) out.add(n);
  }
  (aroundCache.get(ctx) ?? aroundCache.set(ctx, new Map()).get(ctx)!).set(key, out);
  return out;
}
const aroundCache = new WeakMap<Ctx, Map<string, Set<string>>>();

/** A member with its generic-base substitution applied (`Curve<Vector3>`'s T → Vector3). */
function bound(m: ClrMember): ClrMember {
  if (!m.sub) return m;
  const sub = (x: string) => x.replace(/\b[A-Za-z_][A-Za-z0-9_]*\b/g, (w, off: number) => (x[off - 1] === '.' ? w : (m.sub![w] ?? w)));
  return { ...m, t: m.t && sub(m.t), ret: m.ret && sub(m.ret), ps: m.ps?.map(p => ({ ...p, t: sub(p.t) })), sub: undefined };
}

function methodLine(ctx: Ctx, mname: string, m: ClrMember, outer: string[], st: string): string[] | null {
  const gens = [...outer, ...(m.gen ?? [])];
  const ps = params(ctx, m.ps ?? [], gens);
  const ret = tsType(ctx, m.ret ?? 'void', !!m.rnul, gens);
  if (ps === null || ret === null) return null;
  const g = genText(ctx, m.gen, m.genCons, outer);
  const lines = [`${st}${mname}${g}(${ps}): ${ret};`];
  // a type parameter only the result mentions (`T Autoload<T>()`): also callable with the class as the first argument
  // (`Tree.Autoload(GameManager)`, the same as `Tree.Autoload<GameManager>()`)
  if (m.gen?.length === 1) {
    const T = m.gen[0];
    const inParams = (m.ps ?? []).some(p => new RegExp(`\\b${T}\\b`).test(p.t));
    if (!inParams && new RegExp(`\\b${T}\\b`).test(m.ret ?? '')) lines.push(`${st}${mname}${g}(type: ${ctx.cfg.module === 'bdv' ? '' : 'bdv.'}Class<${T}>${ps ? ', ' + ps : ''}): ${ret};`);
  }
  return lines;
}

/** `@Name` / `@Name(args, { Prop: v })` for an engine attribute class. */
function decorator(ctx: Ctx, key: string): string[] {
  const ti = ctx.api.types.get(key)!;
  const short = key.slice(key.lastIndexOf('.') + 1);
  const name = short.replace(/Attribute$/, '');
  const props: string[] = [];
  for (const [n, ms] of Object.entries(ti.members ?? {})) for (const m of ms) {
    if ((m.k !== 'prop' && m.k !== 'field') || m.st || m.ro || m.const) continue;
    const t = tsType(ctx, m.t!, false);
    if (t) props.push(`${n}?: ${t}`);
  }
  const opts = props.length ? `${name}Options` : null;
  const out: string[] = [];
  out.push(`/** \`[${short.replace(/Attribute$/, '')}]\` (C# ${key}). */`);
  if (opts) out.push(`export interface ${opts} { ${props.join('; ')} }`);
  const ctors = ti.ctors?.length ? ti.ctors : [{ ps: [] }];
  for (const c of ctors) {
    const ps = params(ctx, c.ps, []);
    if (ps === null) continue;
    if (!c.ps.length) out.push(`export function ${name}(target: unknown, context: BdvDecoratorContext): void;`);
    out.push(`export function ${name}(${[ps, opts ? `options?: ${opts}` : ''].filter(Boolean).join(', ')}): BdvDecorator;`);
  }
  return out;
}

/** The hand-written part of bdv.d.ts. */
export const BDV_PREAMBLE = [
  '// numbers: TypeScript has one `number`; these aliases say which C# type a signature uses. In scripts, `int` / `float` /',
  '// `double` on a field or parameter pick its C# type (an exported `number` field is a C# float).',
  'export type float = number;',
  'export type int = number;',
  'export type double = number;',
  'export type long = number;',
  'export type short = number;',
  'export type byte = number;',
  'export type uint = number;',
  '/** A class used as a value: `Tree.Autoload(GameManager)` is `Tree.Autoload<GameManager>()`. */',
  'export type Class<T> = abstract new (...args: any[]) => T;',
  '/** What a decorator factory returns (`@Export({ Min: 0 })`). */',
  'export type BdvDecorator = (target: unknown, context: BdvDecoratorContext) => void;',
  '/** Any decorator context (class, field, method, accessor). */',
  'export type BdvDecoratorContext = { readonly kind: string };',
  '',
  '/** A signal (Godot\'s): `readonly Opened = new Signal();`, `readonly HealthChanged = new Signal<int, int>();` (0–3 arguments) —',
  ' *  `Emit(…)`, `Connect(handler)`, `Disconnect(handler)`. C# `Signal`, `Signal<T1>`, `Signal<T1, T2>`, `Signal<T1, T2, T3>`. */',
  'export class Signal<A = void, B = void, C = void> extends SignalBase {',
  '  constructor();',
  '  constructor(name: string, owner?: unknown);',
  '  Connect(handler: (a: A, b: B, c: C) => void, flags?: ConnectFlags): SignalConnection;',
  '  Disconnect(handler: (a: A, b: B, c: C) => void): boolean;',
  '  Disconnect(connection: SignalConnection): boolean;',
  '  Emit(a: A, b: B, c: C): void;',
  '}',
];

export const BDV_HEADER = [
  '// bdv.d.ts — the BdvEngine API for TypeScript scripts (docs/PROJECTS.md "Scripts in TypeScript", docs/TSNET.md "Script projects").',
  '// GENERATED by tools/tsnet from the engine (engine-api.json): do not edit; regenerated when the engine changes.',
  '//',
  '//   import { NodeScript, Signal, Input, Vector3, Export, float, int } from \'bdv\';',
  '//   export class Door extends NodeScript {',
  '//     @Export({ Min: 0, Max: 5 }) OpenTime = 1;          // [Export(Min = 0, Max = 5)] public float OpenTime = 1f;',
  '//     readonly Opened = new Signal();                      // public readonly Signal Opened = new();',
  '//     override Process(dt: float): void { … }              // public override void Process(float dt)',
  '//   }',
  '//',
  '// * Names are the engine\'s C# names (PascalCase), so C#, TypeScript, the docs and the editor share one vocabulary.',
  '// * Numbers: `float` / `int` / `double` are `number`; tsnet converts at the engine boundary (no boxing).',
  '// * Vectors / quaternions / matrices are C# value types (copied on assignment, like Godot\'s). TypeScript has no',
  '//   operators for them: use the methods (`a.Add(b)`, `v.Mul(2)`, `d.Normalized()`, `p.WithY(0)`, `Vector3.Distance(a, b)`).',
  '//   `this.Position.X = 1` writes the vector back to the property, like C# code that copies, edits and assigns it.',
  '// * Generic methods: `GetNode<Player>("Player")` or `GetNode(Player, "Player")`; `Tree.Autoload<GameManager>()` or',
  '//   `Tree.Autoload(GameManager)`.',
  '// * out / ref parameters take an `Out<T>` box: `const t = new Out<float>(); if (clip.TryGetMarker("hit", t)) use(t.Value);`.',
  '// * C# lists / arrays are read-only arrays here (a copy); change engine collections through their methods.',
  '// * Decorators are the engine\'s attributes: `@Export`, `@Export({ Min: 0, Max: 5, Group: "Movement" })`, `@Tool`,',
  '//   `@Range(0, 1)`, `@Tooltip("…")`, `@Header("…")`.',
];

// ── files ────────────────────────────────────────────────────────────────────────────────────────

const TSNET_DIR = new URL('..', import.meta.url).pathname.replace(/\/$/, '');
/** The engine's declarations for script projects (a project's tsconfig.json includes this file). */
export const BDV_DTS = TSNET_DIR + '/lib/bdv.d.ts';

function nsOfKey(api: ClrApi, k: string): string {
  let ns = k.slice(0, k.lastIndexOf('.'));
  while (api.types.has(ns)) ns = ns.slice(0, ns.lastIndexOf('.'));   // a nested type's declaring type is not a namespace
  return ns;
}

/** Is this engine type declared in bdv.d.ts? */
export function inBdv(api: ClrApi, k: string): boolean { return !!FRAMEWORK_TOP[k] || BDV_NAMESPACES.includes(nsOfKey(api, k)); }

const SIGNALS = new Set(['BdvEngine.Signal', 'BdvEngine.Signal`1', 'BdvEngine.Signal`2', 'BdvEngine.Signal`3']);

/** bdv.d.ts text for an engine API. */
export function bdvDtsText(api: ClrApi): string {
  return generateDts(api, {
    module: 'bdv', rootNs: 'BdvEngine', header: BDV_HEADER, preamble: BDV_PREAMBLE, skip: SIGNALS,
    declares: k => inBdv(api, k) && !api.projectTypes.has(k),
  }).text;
}

/** (Re)write tools/tsnet/lib/bdv.d.ts when the engine API or this generator changed since it was written. The file
 *  names the generator that wrote it (a hash of dts.ts): a long-lived process still running an older generator (a live
 *  host's `tsnet serve` from before an update) may rewrite it, and the current one then writes it again. */
export function writeBdvDts(api: ClrApi, file = BDV_DTS): boolean {
  const gen = new URL(import.meta.url).pathname;
  const genTag = `// generator ${crypto.createHash('sha1').update(fs.readFileSync(gen)).digest('hex').slice(0, 12)}`;
  const stamp = Math.max(fs.statSync(api.file).mtimeMs, fs.statSync(gen).mtimeMs);
  if (fs.existsSync(file) && fs.statSync(file).mtimeMs >= stamp && fs.readFileSync(file, 'utf8').includes('\n' + genTag + '\n')) return false;
  const text = bdvDtsText(api).replace('\n', '\n' + genTag + '\n');
  if (fs.existsSync(file) && fs.readFileSync(file, 'utf8') === text) { const now = new Date(); fs.utimesSync(file, now, now); return false; }
  fs.writeFileSync(file, text);
  return true;
}

/** csharp.d.ts: `declare module 'bdv:csharp'` with the project's C# classes (namespace `ns` and below) — their members
 *  typed with engine types (`bdv.X`) and the project's TS script classes (`import('…/scripts/Door').Door`). Written only
 *  when the text changed (the editor / tsc watch it). */
export function writeCsharpDts(api: ClrApi, ns: string, file: string, tsClasses: { name: string; file: string }[]): boolean {
  const tsByFull = new Map(tsClasses.map(c => [ns + '.' + c.name, c]));
  const rel = (f: string) => {
    let r = pathRelative(dirName(file), f).replace(/\.ts$/, '');
    if (!r.startsWith('.')) r = './' + r;
    return r;
  };
  const text = generateDts(api, {
    module: 'bdv:csharp', rootNs: ns,
    header: [
      `// csharp.d.ts — the C# classes of this project (namespace ${ns}) for its TypeScript scripts: import { GameManager } from 'bdv:csharp';`,
      '// GENERATED by tools/tsnet on every script build (docs/TSNET.md "Script projects"): do not edit.',
    ],
    preamble: ['import * as bdv from \'bdv\';'],
    declares: k => api.projectTypes.has(k) && !tsByFull.has(k) && (k === ns || k.startsWith(ns + '.')),
    external: (k) => {
      const tc = tsByFull.get(k);
      if (tc) return `import('${rel(tc.file)}').${tc.name}`;
      if (inBdv(api, k) && !api.projectTypes.has(k)) {
        if (SIGNALS.has(k)) return 'bdv.Signal';
        return 'bdv.' + tsPathOf(api, k, 'BdvEngine').join('.');
      }
      return null;
    },
  }).text;
  if (fs.existsSync(file) && fs.readFileSync(file, 'utf8') === text) return false;
  fs.mkdirSync(dirName(file), { recursive: true });
  fs.writeFileSync(file, text);
  return true;
}

function dirName(f: string) { return f.slice(0, f.lastIndexOf('/')) || '/'; }
function pathRelative(from: string, to: string): string {
  const a = from.split('/').filter(Boolean), b = to.split('/').filter(Boolean);
  let i = 0;
  while (i < a.length && i < b.length && a[i] === b[i]) i++;
  return [...a.slice(i).map(() => '..'), ...b.slice(i)].join('/');
}
