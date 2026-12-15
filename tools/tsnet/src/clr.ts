// The engine binding (phase 2): TypeScript declarations of `three` (+ `three/examples/jsm`) and lib.dom (DOM, CSSOM,
// Canvas 2D, Web Audio, workers…) are bound to BdvEngine's C# API — calls compile to direct C# member calls.
//
// The C# side is described by `engine-api.json` (TsnetRunner --api-dump: every public type of BdvEngine with its
// constructors, fields, properties, methods, indexers and their C# types). A TS lib type maps to the engine type of the
// same name (search order by origin: three → BdvEngine.Three…, lib.dom → BdvEngine.Dom…) after the rename table below.
// Lib interfaces without an engine type (option bags such as MeshStandardMaterialParameters) stay structural shapes
// (generated literal classes, which the engine's option readers accept as IJsObject).
import ts from 'typescript';
import fs from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import crypto from 'node:crypto';
import { type CT, DOUBLE, BOOL, STRING, VOID, OBJ, INT, nullable, ctKey, CLR_KEYWORD_TYPES } from './model.ts';
import type { Compiler } from './compiler.ts';
import { FRAMEWORK_BY_TS } from './dts.ts';

export interface ClrParam { n: string; t: string; opt?: boolean; def?: unknown; params?: boolean; out?: boolean; ref?: boolean }
export interface ClrMember {
  k: 'field' | 'prop' | 'method' | 'indexer' | 'event'; t?: string; ret?: string; ps?: ClrParam[]; st?: boolean; ro?: boolean; wo?: boolean;
  gen?: string[]; genCons?: string[][]; virt?: boolean; abs?: boolean; const?: boolean; value?: unknown; ext?: boolean;
  /** a C# 14 extension property (`extension(World w) { public WorldEnvironment Environment … }`): the static class declaring it —
   *  read through its accessor implementation (`global::BdvEngine.WorldRendering.get_Environment(w)`), which needs no using */
  extOf?: string;
  /** declaring type (filled when indexed) */
  owner?: string; name?: string;
  /** generic parameters of the declaring type bound by the inheritance chain (`CatmullRomCurve3 : Curve<Vector3>`: T → Vector3) */
  sub?: Record<string, string>;
}
export interface ClrTypeInfo {
  full: string; kind: 'class' | 'struct' | 'interface' | 'enum' | 'delegate'; static?: boolean; abstract?: boolean; sealed?: boolean;
  gen?: string[]; base?: string; ifaces?: string[]; ctors?: { ps: ClrParam[] }[]; members?: Record<string, ClrMember[]>;
  values?: Record<string, number>; invoke?: ClrMember; dynamicObject?: boolean; underlying?: string;
}
/** A parsed C# type reference: `A.B<C, D>`, `T[]` (name '[]'), `T?` (name '?'). */
export interface TT { name: string; args: TT[] }

/** TS lib name → engine type (where the names differ). */
export const RENAMES: Record<string, string> = {
  CanvasRenderingContext2D: 'BdvEngine.Canvas2D',
  OffscreenCanvasRenderingContext2D: 'BdvEngine.Canvas2D',
  OffscreenCanvas: 'BdvEngine.Canvas2D',
  Path2D: 'BdvEngine.CanvasPath',
  Image: 'BdvEngine.Dom.HTMLImageElement',
  IUniform: 'BdvEngine.Three.Uniform',
  Worker: 'BdvEngine.WebAudio.JsWorker',
  MessageEvent: 'BdvEngine.WebAudio.JsMessageEvent',
  DedicatedWorkerGlobalScope: 'BdvEngine.WebAudio.JsWorkerScope',
  WorkerGlobalScope: 'BdvEngine.WebAudio.JsWorkerScope',
  WebGLProgramParametersWithUniforms: 'BdvEngine.Three.ShaderObject',
  WebGLInfo: 'BdvEngine.Three.RendererInfo',
  'dom:Event': 'BdvEngine.Dom.DomEvent',
  'three:Event': 'BdvEngine.Three.Event',
  // [integration] three's RenderTarget (WebGLRenderTarget's base: LightShadow.map, getRenderTarget()) is the port's
  // WebGLRenderTarget; without this the lookup fell through to the engine's own BdvEngine.RenderTarget (frame pipeline)
  'three:RenderTarget': 'BdvEngine.Three.WebGLRenderTarget',
  'dom:EventTarget': 'BdvEngine.Dom.EventTarget',
  NodeListOf: 'BdvEngine.Dom.NodeList`1',
  'three:ShaderChunk': 'BdvEngine.Three.ShaderChunkLibrary',
  'three:ShaderLib': 'BdvEngine.Three.ShaderLibrary',
};

/** Members declared `dynamic` in C#: the type they really hold (what tsnet reads them as). 'dynamic' = a JS bag. */
export const DYNAMIC_HINTS: Record<string, string> = {
  'BdvEngine.Three.ShaderMaterial.uniforms': 'BdvEngine.Three.Uniforms',
  'BdvEngine.Three.ShaderObject.uniforms': 'BdvEngine.Three.Uniforms',
  'BdvEngine.Three.ShaderPass.uniforms': 'BdvEngine.Three.Uniforms',
  'BdvEngine.Dom.HTMLElement.dataset': 'BdvEngine.Dom.DOMStringMap',
  'BdvEngine.Dom.SVGElement.dataset': 'BdvEngine.Dom.DOMStringMap',
  'BdvEngine.Three.WebGLRenderer.domElement': 'BdvEngine.Dom.HTMLCanvasElement',
  'BdvEngine.Three.WebGLRenderingContext.canvas': 'BdvEngine.Dom.HTMLCanvasElement',
};

const NS_PREFS: Record<string, string[]> = {
  three: ['BdvEngine.Three', 'BdvEngine.Three.Renderers', 'BdvEngine.Three.THREE', 'BdvEngine.Dom', 'BdvEngine'],
  dom: ['BdvEngine.Dom', 'BdvEngine.Dom.Css', 'BdvEngine.Dom.Web', 'BdvEngine.WebAudio', 'BdvEngine', 'BdvEngine.Three', 'BdvEngine.Js'],
};

const SYS_LIST = new Set(['System.Collections.Generic.List', 'System.Collections.Generic.IList', 'System.Collections.Generic.IReadOnlyList',
  'System.Collections.Generic.ICollection', 'System.Collections.Generic.IReadOnlyCollection', 'System.Collections.Generic.IEnumerable', '[]']);

export type Origin = 'three' | 'dom' | 'es' | 'vite' | 'other' | 'user' | 'bdv' | 'npm';

/** npm packages written in JS (no TS source to compile) that the engine implements: package → the engine static class
 *  whose static members are the package's exports (`import { MeshoptSimplifier } from 'meshoptimizer'`). */
export const NPM_MODULES: Record<string, string> = {
  meshoptimizer: 'BdvEngine.Npm.Meshoptimizer',
};
/** The NPM_MODULES package a file belongs to, or null. */
export function npmPackageOf(fileName: string): string | null {
  const m = /\/node_modules\/((?:@[^/]+\/)?[^/]+)\//.exec(fileName.replace(/\\/g, '/'));
  return m && NPM_MODULES[m[1]] ? m[1] : null;
}

export class ClrApi {
  types = new Map<string, ClrTypeInfo>();
  bySimple = new Map<string, string[]>();
  /** extension methods by name */
  ext = new Map<string, ClrMember[]>();
  memberCache = new Map<string, ClrMember[]>();
  file: string;

  /** Script projects: C# type names that are TypeScript script classes (the project's own, compiled in this build) → their
   *  tsnet type (a project C# class's member typed `MyGame.Door` is the TS class Door). */
  userType: ((full: string) => CT | null) | null = null;
  /** Keys of the types merged from a project's project-api.json (its C# classes). */
  projectTypes = new Set<string>();

  constructor(file: string) {
    this.file = file;
    this.add(JSON.parse(fs.readFileSync(file, 'utf8')) as { types: Record<string, Omit<ClrTypeInfo, 'full'>> });
  }

  /** A copy sharing the engine's (immutable) type table, for one build that merges a project's API into it. */
  fork(): ClrApi {
    const c = Object.create(ClrApi.prototype) as ClrApi;
    c.file = this.file;
    c.types = new Map(this.types);
    c.bySimple = new Map([...this.bySimple].map(([k, v]) => [k, [...v]]));
    c.ext = new Map([...this.ext].map(([k, v]) => [k, [...v]]));
    c.memberCache = new Map();
    c.userType = null;
    c.projectTypes = new Set();
    return c;
  }

  /** Merge a project's C# API (project-api.json: the same format as engine-api.json). */
  merge(j: { types: Record<string, Omit<ClrTypeInfo, 'full'>> }) {
    for (const k of Object.keys(j.types ?? {})) this.projectTypes.add(k);
    this.add(j);
    this.memberCache.clear();
  }

  private add(j: { types: Record<string, Omit<ClrTypeInfo, 'full'>> }) {
    for (const [full, info] of Object.entries(j.types ?? {})) {
      const ti = { ...info, full } as ClrTypeInfo;
      this.types.set(full, ti);
      const simple = full.slice(full.lastIndexOf('.') + 1).replace(/`\d+$/, '');
      const l = this.bySimple.get(simple) ?? [];
      l.push(full);
      this.bySimple.set(simple, l);
      for (const [n, ms] of Object.entries(ti.members ?? {})) for (const m of ms) {
        m.owner = full; m.name = n;
        if (m.ext && m.st) { const e = this.ext.get(n) ?? []; e.push(m); this.ext.set(n, e); }
      }
    }
  }

  /** Engine type by simple name, preferring the origin's namespaces. */
  find(simple: string, origin: Origin): string | null {
    const cands = this.bySimple.get(simple);
    if (!cands) return null;
    const prefs = NS_PREFS[origin] ?? NS_PREFS.dom;
    for (const ns of prefs) {
      const hit = cands.find(c => c.slice(0, c.lastIndexOf('.')) === ns && !/`\d+$/.test(c));
      if (hit) return hit;
    }
    for (const ns of prefs) {
      const hit = cands.find(c => c.slice(0, c.lastIndexOf('.')) === ns);
      if (hit) return hit;
    }
    return null;
  }

  info(t: TT): ClrTypeInfo | undefined { return this.types.get(keyOf(t)); }

  /** Members named `name` of a type and its bases (most derived first; an override hides the base's same signature). */
  members(full: string, name: string): ClrMember[] {
    const ck = full + '::' + name;
    const hit = this.memberCache.get(ck);
    if (hit) return hit;
    const out: ClrMember[] = [];
    const sigs = new Set<string>();
    const seen = new Set<string>();
    const walk = (f: string, sub: Record<string, string> | null) => {
      const base = stripArgs(f);
      if (seen.has(base)) return;
      seen.add(base);
      const ti = this.types.get(base);
      if (!ti) return;
      for (const m of (ti.members && Object.hasOwn(ti.members, name) ? ti.members[name] : undefined) ?? []) {
        const sig = m.k + (m.gen?.length ? '`' + m.gen.length : '') + '(' + (m.ps ?? []).map(p => p.t).join(',') + ')' + (m.st ? 's' : '');
        if (sigs.has(sig)) continue;
        sigs.add(sig);
        out.push(sub ? { ...m, sub } : m);
      }
      // a generic base (`: Curve<Vector3>`): its type parameters bound for the members found there
      const next = (bs: string) => {
        const bt = parseTT(bs);
        const bk = keyOf(bt);
        const bi = this.types.get(bk);
        let bsub: Record<string, string> | null = null;
        if (bi?.gen && bt.args.length === bi.gen.length) {
          bsub = {};
          bi.gen.forEach((g, i) => { bsub![g] = substText(ttText(bt.args[i]), sub); });
        }
        walk(bk, bsub);
      };
      if (ti.base) next(ti.base);
      if (ti.kind === 'interface') for (const i of ti.ifaces ?? []) next(i);
    };
    walk(full, null);
    this.memberCache.set(ck, out);
    return out;
  }

  /** Is engine type `from` (declared key) the same as / derived from / implementing `to`? */
  derives(from: string, to: string): boolean {
    if (from === to) return true;
    const seen = new Set<string>();
    const walk = (f: string): boolean => {
      if (f === to) return true;
      if (seen.has(f)) return false;
      seen.add(f);
      const ti = this.types.get(f);
      if (!ti) return false;
      if (ti.base && walk(declKey(ti.base))) return true;
      for (const i of ti.ifaces ?? []) if (walk(declKey(i))) return true;
      return false;
    };
    return walk(from);
  }
  /** Inheritance distance (0 = same), or -1. */
  distance(from: string, to: string): number {
    let d = 0;
    for (let f: string | undefined = from; f; f = this.types.get(f)?.base ? declKey(this.types.get(f)!.base!) : undefined, d++) if (f === to) return d;
    return this.derives(from, to) ? 8 : -1;
  }
}

// ── C# type strings ─────────────────────────────────────────────────────────────────────────────

export function parseTT(s: string): TT {
  let i = 0;
  const ws = () => { while (s[i] === ' ') i++; };
  const one = (): TT => {
    ws();
    let name = '';
    while (i < s.length && /[A-Za-z0-9_.]/.test(s[i])) name += s[i++];
    let args: TT[] = [];
    ws();
    if (s[i] === '<') {
      i++;
      for (;;) { args.push(one()); ws(); if (s[i] === ',') { i++; continue; } if (s[i] === '>') { i++; break; } throw new Error('bad type ' + s); }
    }
    let t: TT = { name, args };
    for (;;) {
      ws();
      if (s[i] === '[') { while (s[i] !== ']') i++; i++; t = { name: '[]', args: [t] }; continue; }
      if (s[i] === '?') { i++; t = { name: '?', args: [t] }; continue; }
      if (s[i] === '*') { i++; continue; }
      break;
    }
    return t;
  };
  return one();
}
export function ttText(t: TT): string {
  if (t.name === '[]') return ttText(t.args[0]) + '[]';
  if (t.name === '?') return ttText(t.args[0]) + '?';
  return t.name + (t.args.length ? '<' + t.args.map(ttText).join(', ') + '>' : '');
}
/** Metadata key of a type reference: `A.B` + "`n" for generic types. */
/** Substitute generic parameter names in a C# type string. */
export function substText(s: string, sub: Record<string, string> | null | undefined): string {
  if (!sub) return s;
  return s.replace(/\b[A-Za-z_][A-Za-z0-9_]*\b/g, (w, off: number) => (s[off - 1] === '.' ? w : (sub[w] ?? w)));
}
export function keyOf(t: TT): string { return t.args.length && t.name !== '[]' && t.name !== '?' ? t.name + '`' + t.args.length : t.name; }
/** Declared key of a type string ("X<A, B>" → "X`2"). */
export function declKey(s: string): string { return keyOf(parseTT(s)); }
function stripArgs(s: string) { return s; }

const TYPED = new Set(['Float32Array', 'Float64Array', 'Int8Array', 'Int16Array', 'Int32Array', 'Uint8Array', 'Uint16Array', 'Uint32Array', 'Uint8ClampedArray']);

/** CT of a C# type. `gmap`: generic parameters bound so far (method / type arguments). */
export function ttCt(api: ClrApi, t: TT, gmap?: Map<string, CT>): CT {
  if (gmap && !t.args.length && gmap.has(t.name)) return gmap.get(t.name)!;
  switch (t.name) {
    case 'double': return DOUBLE;
    case 'int': return INT;
    case 'bool': return BOOL;
    case 'string': return STRING;
    case 'void': return VOID;
    case 'object': case 'dynamic': return OBJ;
    case 'float': case 'long': case 'ulong': case 'uint': case 'short': case 'ushort': case 'byte': case 'sbyte': case 'char': case 'decimal':
      return { k: 'clr', name: t.name, args: [], value: true };
    case '?': return nullable(ttCt(api, t.args[0], gmap));
    case '[]': return { k: 'clr', name: '[]', args: [ttCt(api, t.args[0], gmap)] };
    case 'System.Action': {
      const ps = t.args.map(a => ttCt(api, a, gmap));
      return { k: 'fn', params: ps, ret: VOID };
    }
    case 'System.Func': {
      const all = t.args.map(a => ttCt(api, a, gmap));
      return { k: 'fn', params: all.slice(0, -1), ret: all[all.length - 1] };
    }
    case 'BdvEngine.Js.JsArray': return { k: 'arr', t: ttCt(api, t.args[0], gmap) };
    case 'BdvEngine.Three.JsMap': return { k: 'map', key: ttCt(api, t.args[0], gmap), val: ttCt(api, t.args[1], gmap) };
    case 'BdvEngine.Three.JsSet': return { k: 'set', t: ttCt(api, t.args[0], gmap) };
    case 'BdvEngine.Js.JsRecord': return { k: 'rec', t: ttCt(api, t.args[0], gmap) };
    case 'BdvEngine.Js.JsPromise': return { k: 'promise', t: ttCt(api, t.args[0], gmap) };
    case 'BdvEngine.Js.JsIterator': return { k: 'iter', t: ttCt(api, t.args[0], gmap) };
    case 'BdvEngine.Js.JsError': return { k: 'ext', name: 'JsError' };
    case 'BdvEngine.Js.JsRegExp': return { k: 'ext', name: 'JsRegExp' };
    case 'BdvEngine.Js.JsDate': return { k: 'ext', name: 'JsDate' };
    case 'BdvEngine.Js.IJsNumArray': return { k: 'ext', name: 'IJsNumArray' };
  }
  if (t.name.startsWith('BdvEngine.Js.JsError.')) return { k: 'ext', name: 'JsError.' + t.name.slice('BdvEngine.Js.JsError.'.length) };
  if (t.name.startsWith('BdvEngine.Three.') && TYPED.has(t.name.slice(16))) return { k: 'ext', name: t.name };
  if (!t.name.includes('.') && !t.args.length) return { k: 'tp', name: t.name };   // an unbound generic parameter
  if (api.userType && !t.args.length) { const u = api.userType(t.name); if (u) return u; }
  const ti = api.info(t);
  const value = (!!ti && (ti.kind === 'struct' || ti.kind === 'enum')) || t.name.startsWith('System.ValueTuple');   // C# tuples are structs
  if (!ti && /^System\.(Int|UInt|Single|Double|Boolean|Byte)/.test(t.name)) return OBJ;
  const r: CT = { k: 'clr', name: t.name, args: t.args.map(a => ttCt(api, a, gmap)) };
  if (value) (r as any).value = true;
  return r;
}

/** Element CT of a CLR list-like type (List<T>, IList<T>, T[], IEnumerable<T>, IReadOnlyList<T> …), else null. */
export function clrListEl(t: CT): CT | null {
  if (t.k !== 'clr') return null;
  if (SYS_LIST.has(t.name) && t.args.length === 1) return t.args[0];
  return null;
}
export function clrIsMutableList(t: CT): boolean { return t.k === 'clr' && (t.name === 'System.Collections.Generic.List' || t.name === 'System.Collections.Generic.IList' || t.name === '[]'); }
export function clrDictVal(api: ClrApi, t: CT): CT | null {
  if (t.k !== 'clr') return null;
  if ((t.name === 'System.Collections.Generic.Dictionary' || t.name === 'System.Collections.Generic.IDictionary' || t.name === 'System.Collections.Generic.IReadOnlyDictionary') && t.args.length === 2 && t.args[0].k === 'string') return t.args[1];
  if (t.name === 'BdvEngine.Three.Uniforms') return { k: 'clr', name: 'BdvEngine.Three.Uniform', args: [] };
  if (t.name === 'System.Dynamic.ExpandoObject') return OBJ;
  // a class deriving from Dictionary<string, V> (BufferAttributes)
  const ti = api.types.get(t.name);
  if (ti?.base) {
    const b = parseTT(ti.base);
    if (b.name === 'System.Collections.Generic.Dictionary' && b.args[0]?.name === 'string') return ttCt(api, b.args[1]);
    return clrDictVal(api, ttCt(api, b));
  }
  return null;
}

/** Where a TS declaration comes from. */
export function originOf(c: Compiler, d: ts.Node | undefined): Origin {
  if (!d) return 'other';
  const sf = d.getSourceFile();
  // the engine's native API for script projects (bdv.d.ts: `declare module 'bdv'`) and the project's C# classes
  // (csharp.d.ts: `declare module 'bdv:csharp'`)
  if (sf.isDeclarationFile && bdvModuleOf(d)) return 'bdv';
  const fn = sf.fileName.replace(/\\/g, '/');
  if (fn.includes('/@types/three/') || fn.includes('/node_modules/three/')) return 'three';
  if (c.program.isSourceFileDefaultLibrary(sf)) {
    const base = path.basename(fn);
    if (base.startsWith('lib.dom') || base.startsWith('lib.webworker')) return 'dom';
    return 'es';
  }
  if (fn.includes('/node_modules/vite/') || fn.endsWith('/vite/client.d.ts')) return 'vite';
  if (npmPackageOf(fn)) return 'npm';
  if (sf.isDeclarationFile || fn.includes('/node_modules/')) return 'other';
  return 'user';
}

/** The ambient module ('bdv' / 'bdv:csharp') a declaration of bdv.d.ts / csharp.d.ts is in, else null. */
export function bdvModuleOf(d: ts.Node): string | null {
  for (let p: ts.Node | undefined = d; p; p = p.parent) {
    if (ts.isModuleDeclaration(p) && ts.isStringLiteral(p.name)) return p.name.text === 'bdv' || p.name.text === 'bdv:csharp' ? p.name.text : null;
    if (ts.isSourceFile(p)) return null;
  }
  return null;
}

/** C# declaration key of a bdv.d.ts / csharp.d.ts declaration (`BdvEngine.Gui.Button`, `System.Numerics.Vector3`,
 *  "BdvEngine.Out`1", `MyGame.GameManager`), or null. `typeArgs`: the number of type parameters (generic arity). */
export function bdvFullName(c: Compiler, decl: ts.Node, name: string, typeArgs: number): string | null {
  const parts = [name];
  let mod: string | null = null;
  for (let p: ts.Node | undefined = decl.parent; p; p = p.parent) {
    if (ts.isModuleDeclaration(p)) {
      if (ts.isStringLiteral(p.name)) { mod = p.name.text; break; }
      parts.unshift(p.name.text);
    }
  }
  if (mod !== 'bdv' && mod !== 'bdv:csharp') return null;
  const api = c.clrApi();
  let full: string;
  if (mod === 'bdv' && parts.length === 1 && FRAMEWORK_BY_TS[name]) full = FRAMEWORK_BY_TS[name];
  else full = (mod === 'bdv' ? 'BdvEngine' : c.csharpNs()) + '.' + parts.join('.');
  if (typeArgs > 0 && api.types.has(full + '`' + typeArgs)) return full + '`' + typeArgs;
  return api.types.has(full) ? full : null;
}

/** The engine's assemblies besides BdvEngine.dll, as the API dump reads them from its folder: BdvEngine.Core (the scene
 *  graph, NodeScript, net; 2026-11-17) and the opt-in plugins (2026-12-14: web compatibility and the editor). */
export const ENGINE_COMPANIONS = ['BdvEngine.Core', 'BdvEngine.WebCompat', 'BdvEngine.Editor'];

/** Size + mtime of a BdvEngine.dll and of the engine assemblies beside it: changes when any of them is rebuilt. */
export function engineFilesStamp(engineDll: string): string {
  const dir = path.dirname(engineDll);
  const files = [engineDll, ...ENGINE_COMPANIONS.map(name => path.join(dir, name + '.dll'))];
  return files.map(file => {
    if (!fs.existsSync(file)) return '';
    const stat = fs.statSync(file);
    return `${stat.size}:${stat.mtimeMs}`;
  }).join(':');
}

/** Locate (building when stale) engine-api.json for the engine the runner binds to. */
const apiCache = new Map<string, { mtime: number; api: ClrApi }>();
/** engine-api.json parsed once per process (tsnet serve keeps it across builds), re-read when the file changes. */
function cachedApi(file: string): ClrApi {
  for (let attempt = 0; ; attempt++) {
    const mtime = fs.statSync(file).mtimeMs;
    const hit = apiCache.get(file);
    if (hit && hit.mtime === mtime) return hit.api;
    try {
      const api = new ClrApi(file);
      apiCache.set(file, { mtime, api });
      return api;
    } catch (e) {
      // another process is writing the dump (an older tsnet writes it in place): wait for it and read it again
      if (!(e instanceof SyntaxError) || attempt >= 20) throw e;
      Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 250);
    }
  }
}
/** Dump the engine API to `out` atomically (a temporary file renamed into place: readers never see half a file). */
function dumpApi(args: string[], out: string): ReturnType<typeof spawnSync> {
  const tmp = `${out}.${process.pid}.tmp`;
  const r = spawnSync('dotnet', [...args.map(a => a === out ? tmp : a)], { encoding: 'utf8' });
  if (r.status === 0 && fs.existsSync(tmp)) fs.renameSync(tmp, out);
  else fs.rmSync(tmp, { force: true });
  return r;
}

export function loadApi(tsnetDir: string): ClrApi {
  const env = process.env.TSNET_API;
  if (env) return cachedApi(env);
  // script builds name the BdvEngine.dll the game runs with (the live host's, the project's build output): dump its API with
  // the runner as it is — a changed engine does not rebuild the runner
  const engineDll = process.env.TSNET_ENGINE_DLL;
  if (engineDll && fs.existsSync(engineDll)) {
    const runner = path.join(tsnetDir, 'runner/bin/Release/net10.0/TsnetRunner.dll');
    // one dump per engine dll: projects (workspaces) build their own BdvEngine.dll at different times
    const out = path.join(tsnetDir, `.cache/engine-api-${crypto.createHash('sha1').update(path.resolve(engineDll)).digest('hex').slice(0, 10)}.json`);
    const runnerSrc = path.join(tsnetDir, 'runner');
    const runnerStale = !fs.existsSync(runner) || fs.readdirSync(runnerSrc).some(f => (f.endsWith('.cs') || f.endsWith('.csproj')) && fs.statSync(path.join(runnerSrc, f)).mtimeMs > fs.statSync(runner).mtimeMs);
    if (runnerStale) {
      const b = spawnSync('dotnet', ['build', path.join(runnerSrc, 'TsnetRunner.csproj'), '-c', 'Release', '-nologo', '-v', 'q'], { encoding: 'utf8' });
      if (b.status !== 0 && !fs.existsSync(runner)) throw new Error('tsnet: building the runner failed:\n' + b.stdout.split('\n').filter(l => / error /.test(l)).slice(0, 5).join('\n'));
    }
    // the dump is current when it was made from this very dll (size + mtime, and the runner that made it) — recorded
    // next to it; a dll rewritten while it was read (an engine build in progress) is dumped again
    // (2026-11-17: BdvEngine.Core.dll beside it is part of the API — the scene graph, NodeScript, net)
    // (2026-12-14: so are the engine's plugins beside it, BdvEngine.WebCompat and BdvEngine.Editor: engineFilesStamp)
    const stampOf = () => {
      try {
        const runnerTime = fs.existsSync(runner) ? fs.statSync(runner).mtimeMs : 0;
        return `${engineFilesStamp(engineDll)}:${runnerTime}`;
      } catch { return ''; }
    };
    const stampFile = out + '.stamp';
    if (!fs.existsSync(out) || !fs.existsSync(stampFile) || fs.readFileSync(stampFile, 'utf8') !== stampOf()) {
      for (let attempt = 0; ; attempt++) {
        const before = stampOf();
        const r = dumpApi([runner, '--api-dump', out, '--engine', engineDll], out);
        const after = stampOf();
        if (r.status === 0 && before === after) { fs.writeFileSync(stampFile, after); break; }
        if (attempt >= 4) {
          if (!fs.existsSync(out)) throw new Error('tsnet: engine API dump failed:\n' + r.stderr);
          console.error('tsnet: engine API dump failed — using the previous one:\n' + r.stderr);
          break;
        }
        Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 1000);   // the engine dll is being rebuilt: wait, read it again
      }
    }
    return cachedApi(out);
  }
  const runner = path.join(tsnetDir, 'runner/bin/Release/net10.0/TsnetRunner.dll');
  const dll = path.join(path.dirname(runner), 'BdvEngine.dll');
  const out = path.join(tsnetDir, '.cache/engine-api.json');
  // engine sources newer than the runner's copy of BdvEngine.dll: rebuild the runner (and with it the engine) first
  const engineSrc = path.join(tsnetDir, '../../src/BdvEngine');
  const newest = (dir: string): number => {
    let m = 0;
    for (const e of fs.readdirSync(dir, { withFileTypes: true })) {
      if (e.name === 'bin' || e.name === 'obj') continue;
      const p = path.join(dir, e.name);
      if (e.isDirectory()) m = Math.max(m, newest(p));
      else if (e.name.endsWith('.cs') || e.name.endsWith('.csproj')) m = Math.max(m, fs.statSync(p).mtimeMs);
    }
    return m;
  };
  const coreSrc = path.join(tsnetDir, '../../src/BdvEngine.Core');   // (2026-11-17: the engine's renderer-free half)
  // (2026-12-14) the plugins' sources, each against its own dll: a rebuild only rewrites the assemblies that changed
  const pluginStale = ['BdvEngine.WebCompat', 'BdvEngine.Editor'].some(name => {
    const src = path.join(tsnetDir, '../../src', name);
    const built = path.join(path.dirname(runner), name + '.dll');
    return fs.existsSync(src) && (!fs.existsSync(built) || newest(src) > fs.statSync(built).mtimeMs);
  });
  const stale = !fs.existsSync(dll) || (fs.existsSync(engineSrc) && newest(engineSrc) > fs.statSync(dll).mtimeMs)
    || (fs.existsSync(coreSrc) && newest(coreSrc) > fs.statSync(dll).mtimeMs) || pluginStale;
  const newestDll = Math.max(...[dll, ...ENGINE_COMPANIONS.map(name => path.join(path.dirname(dll), name + '.dll'))]
    .filter(file => fs.existsSync(file)).map(file => fs.statSync(file).mtimeMs));
  const fresh = !stale && fs.existsSync(out) && fs.statSync(out).mtimeMs >= newestDll;
  if (!fresh) {
    if (stale) {
      const b = spawnSync('dotnet', ['build', path.join(tsnetDir, 'runner/TsnetRunner.csproj'), '-c', 'Release', '-nologo', '-v', 'q'], { encoding: 'utf8' });
      if (b.status !== 0) {
        // the engine does not build right now (someone is mid-edit): keep binding to the last API dump when there is one
        const errs = b.stdout.split('\n').filter(l => / error /.test(l)).slice(0, 5).join('\n');
        if (fs.existsSync(out)) { console.error(`tsnet: the engine does not build right now — using the previous engine API (${path.relative(process.cwd(), out)}):\n${errs}`); return cachedApi(out); }
        throw new Error('tsnet: building the runner (for the engine API) failed:\n' + errs);
      }
    }
    const r = dumpApi([runner, '--api-dump', out], out);
    if (r.status !== 0) throw new Error('tsnet: engine API dump failed:\n' + r.stderr);
  }
  return cachedApi(out);
}

/** The engine type of a lib (three / lib.dom) object type, or null (→ a structural shape / not bound). */
export function clrTypeOf(c: Compiler, t: ts.Type, sym: ts.Symbol | undefined, depth = 0): CT | null {
  if (!sym || depth > 6) return null;
  // (a library type the program augments — `declare module 'three' { interface Object3D { … } }` — is the library's)
  const decl = sym.declarations?.find(d => { const o = originOf(c, d); return o === 'three' || o === 'dom' || o === 'bdv'; }) ?? sym.declarations?.[0];
  const origin = originOf(c, decl);
  if (origin === 'bdv') return bdvTypeOf(c, t, sym, decl!);
  if (origin === 'npm') {
    // `export const MeshoptSimplifier: { … }`: the type of the engine class's static member of that name
    if (sym.name === '__type' && decl && ts.isTypeLiteralNode(decl) && decl.parent && ts.isVariableDeclaration(decl.parent) && ts.isIdentifier(decl.parent.name)) {
      const owner = NPM_MODULES[npmPackageOf(decl.getSourceFile().fileName)!];
      const m = c.clrApi().members(owner, decl.parent.name.text).find(x => x.st && (x.k === 'field' || x.k === 'prop'));
      if (m?.t) return ttCt(c.clrApi(), parseTT(m.t));
    }
    return null;
  }
  if (origin !== 'three' && origin !== 'dom') return null;
  const api = c.clrApi();
  let name = sym.name;
  // `export const ShaderChunk: { … }`: an anonymous type literal typing a library const goes by the const's name
  if (name === '__type' && decl && ts.isTypeLiteralNode(decl) && decl.parent && ts.isVariableDeclaration(decl.parent) && ts.isIdentifier(decl.parent.name)) {
    name = decl.parent.name.text;
    if (!RENAMES[origin + ':' + name]) return null;
  }
  const full = RENAMES[origin + ':' + name] ?? RENAMES[name] ?? api.find(name, origin);
  if (full) {
    const ti = api.types.get(full);
    if (ti?.gen?.length) {
      const targs = (t as ts.TypeReference).target ? c.checker.getTypeArguments(t as ts.TypeReference) : [];
      // `NodeListOf<ChildNode>` is lib.dom's type of `childNodes`: the engine's live NodeList (querySelectorAll's
      // NodeListOf<E> is the static NodeList<E>)
      if (name === 'NodeListOf' && targs.length === 1 && targs[0].symbol?.name === 'ChildNode' && api.types.has('BdvEngine.Dom.NodeList'))
        return { k: 'clr', name: 'BdvEngine.Dom.NodeList', args: [] };
      if (targs.length === ti.gen.length) return { k: 'clr', name: full.replace(/`\d+$/, ''), args: targs.map(a => c.ct(a)) };
      return null;
    }
    const r: CT = { k: 'clr', name: full, args: [] };
    if (ti && (ti.kind === 'struct' || ti.kind === 'enum')) (r as any).value = true;
    return r;
  }
  // a DOM class without its own engine type (HTMLDivElement): the nearest engine base class. A DOM mixin interface
  // (no `declare var`: ChildNode, ParentNode — `childNodes: NodeListOf<ChildNode>`) is that base class too, but only
  // when the base is a Node (dictionaries such as `MouseEventInit extends EventModifierInit` stay structural)
  if (origin === 'dom' && sym.flags & ts.SymbolFlags.Interface) {
    const mixin = !(sym.flags & ts.SymbolFlags.Variable);
    const declared = c.checker.getDeclaredTypeOfSymbol(sym) as ts.InterfaceType;
    for (const b of c.checker.getBaseTypes(declared)) {
      const r = clrTypeOf(c, b, b.symbol, depth + 1);
      if (r && (!mixin || (r.k === 'clr' && api.derives(r.name, 'BdvEngine.Dom.Node')))) return r;
    }
  }
  return null;
}

/** The engine / project C# type of a bdv.d.ts / csharp.d.ts declaration (script projects). `Signal<A, B, C>` is C#'s
 *  Signal / Signal<T1> / Signal<T1, T2> / Signal<T1, T2, T3> by the number of leading non-void arguments. */
function bdvTypeOf(c: Compiler, t: ts.Type, sym: ts.Symbol, decl: ts.Node): CT | null {
  const api = c.clrApi();
  const targs = (t as ts.TypeReference).target ? c.checker.getTypeArguments(t as ts.TypeReference) : [];
  if (sym.name === 'Signal' && bdvModuleOf(decl) === 'bdv') {
    let n = 0;
    while (n < targs.length && !(targs[n].flags & ts.TypeFlags.Void)) n++;
    return { k: 'clr', name: 'BdvEngine.Signal', args: targs.slice(0, n).map(a => c.ct(a)) };
  }
  const full = bdvFullName(c, decl, sym.name, targs.length);
  if (!full) return null;
  const ti = api.types.get(full);
  if (ti?.gen?.length) {
    if (targs.length !== ti.gen.length) return null;
    return { k: 'clr', name: full.replace(/`\d+$/, ''), args: targs.map(a => c.ct(a)) };
  }
  const r: CT = { k: 'clr', name: full, args: [] };
  if (ti && (ti.kind === 'struct' || ti.kind === 'enum')) (r as any).value = true;
  return r;
}

export { CLR_KEYWORD_TYPES, ctKey };
