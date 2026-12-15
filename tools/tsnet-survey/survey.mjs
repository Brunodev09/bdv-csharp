#!/usr/bin/env node
// tsnet API survey: which three.js / DOM / CSS / Canvas2D / WebAudio / browser APIs the TypeScript games use,
// and whether BdvEngine (src/BdvEngine) declares a C# member with the same name and a compatible shape.
//
//   node tools/tsnet-survey/survey.mjs [--games <dir>] [--out <dir>]
//
// Read-only: parses the games with the TypeScript compiler API (type checker resolves every property access, call,
// `new`, identifier and object-literal key to its declaring symbol) and indexes the engine's C# source with a small
// tokenizer/parser (no build). Writes docs/tsnet/api-usage.json and docs/tsnet/api-coverage.md.
import fs from 'node:fs';
import path from 'node:path';
import { createRequire } from 'node:module';

const HOME = process.env.HOME;
const argv = process.argv.slice(2);
const arg = (k, d) => { const i = argv.indexOf(k); return i >= 0 ? argv[i + 1] : d; };
const REPO = path.resolve(path.dirname(new URL(import.meta.url).pathname), '../..');
const ENGINE = path.join(REPO, 'src/BdvEngine');
const GAMES_DIR = arg('--games', path.join(HOME, 'Desktop/Work/bdv-architect'));
const OUT = arg('--out', path.join(REPO, 'docs/tsnet'));
const GAMES = ['netherreign', 'nova-roma', 'darker-below', 'delvehold'];
const require = createRequire(path.join(GAMES_DIR, GAMES[0], 'package.json'));
const ts = require('typescript');

// ════════════════════════════════════════════════════════════════════════════════════════════════════════════
// 1. C# index of the engine
// ════════════════════════════════════════════════════════════════════════════════════════════════════════════

function walkFiles(dir, pred, out = []) {
  for (const e of fs.readdirSync(dir, { withFileTypes: true })) {
    const p = path.join(dir, e.name);
    if (e.isDirectory()) { if (e.name !== 'bin' && e.name !== 'obj' && e.name !== 'node_modules') walkFiles(p, pred, out); }
    else if (pred(p)) out.push(p);
  }
  return out;
}

const PUNCT3 = ['??=', '<<=', '...'];
const PUNCT2 = ['=>', '==', '!=', '<=', '>=', '&&', '||', '??', '+=', '-=', '*=', '/=', '%=', '&=', '|=', '^=', '++', '--', '->', '::', '?.'];

function tokenizeCs(src) {
  const toks = [];
  let i = 0, line = 1, doc = [], bol = true;
  const n = src.length;
  const push = (t, v) => { toks.push({ t, v, line, doc: doc.length ? doc.join(' ') : null }); doc = []; bol = false; };
  // skip a string starting at i (any C# form); returns [endIndex, content]
  const readString = (j) => {
    let dollars = 0, verbatim = false;
    while (src[j] === '$' || src[j] === '@') { if (src[j] === '$') dollars++; else verbatim = true; j++; }
    if (src.startsWith('"""', j)) {                        // raw string literal
      let q = 0; while (src[j + q] === '"') q++;
      const close = '"'.repeat(q);
      const end = src.indexOf(close, j + q);
      const content = src.slice(j + q, end);
      for (const ch of content) if (ch === '\n') line++;
      return [end + q, content];
    }
    j++; // opening quote
    let content = '';
    let depth = 0;
    while (j < n) {
      const ch = src[j];
      if (depth === 0) {
        if (ch === '\n') line++;
        if (verbatim) { if (ch === '"') { if (src[j + 1] === '"') { content += '"'; j += 2; continue; } return [j + 1, content]; } }
        else { if (ch === '\\') { content += src[j + 1]; j += 2; continue; } if (ch === '"') return [j + 1, content]; }
        if (dollars && ch === '{') { if (src[j + 1] === '{') { content += '{'; j += 2; continue; } depth = 1; j++; continue; }
        content += ch; j++;
      } else {                                              // inside an interpolation hole
        if (ch === '\n') line++;
        if (ch === '"' || ((ch === '$' || ch === '@') && (src[j + 1] === '"' || src[j + 1] === '$' || src[j + 1] === '@'))) { const [e] = readString(j); j = e; continue; }
        if (ch === '\'') { j = readChar(j); continue; }
        if (ch === '{') depth++;
        else if (ch === '}') depth--;
        j++;
      }
    }
    return [j, content];
  };
  const readChar = (j) => { j++; while (j < n && src[j] !== '\'') { if (src[j] === '\\') j++; j++; } return j + 1; };
  while (i < n) {
    const c = src[i];
    if (c === '\n') { line++; i++; bol = true; continue; }
    if (c === ' ' || c === '\t' || c === '\r') { i++; continue; }
    if (c === '/' && src[i + 1] === '/') {
      const e = src.indexOf('\n', i); const end = e < 0 ? n : e;
      if (src[i + 2] === '/') doc.push(src.slice(i + 3, end).replace(/<[^>]+>/g, '').trim());
      i = end; continue;
    }
    if (c === '/' && src[i + 1] === '*') { const e = src.indexOf('*/', i + 2); for (let k = i; k < e; k++) if (src[k] === '\n') line++; i = e + 2; continue; }
    if (c === '#' && bol) { const e = src.indexOf('\n', i); i = e < 0 ? n : e; continue; }
    let isStr = c === '"';
    if (!isStr && (c === '$' || c === '@')) { let q = i; while (src[q] === '$' || src[q] === '@') q++; isStr = src[q] === '"'; }
    if (isStr) {
      const l0 = line; const [e, content] = readString(i); const t = { t: 'str', v: content, line: l0, doc: null }; toks.push(t); i = e; bol = false; continue;
    }
    if (c === '\'') { i = readChar(i); push('chr', ''); continue; }
    if (/[A-Za-z_@]/.test(c)) {
      let j = i + 1; while (j < n && /[A-Za-z0-9_]/.test(src[j])) j++;
      push('id', src.slice(c === '@' ? i + 1 : i, j)); i = j; continue;
    }
    if (/[0-9]/.test(c) || (c === '.' && /[0-9]/.test(src[i + 1]))) {
      let j = i + 1; while (j < n && /[0-9A-Za-z_.]/.test(src[j])) { if (src[j] === '.' && !/[0-9]/.test(src[j + 1])) break; j++; }
      push('num', src.slice(i, j)); i = j; continue;
    }
    const p3 = src.substr(i, 3), p2 = src.substr(i, 2);
    if (PUNCT3.includes(p3)) { push('p', p3); i += 3; continue; }
    if (PUNCT2.includes(p2)) { push('p', p2); i += 2; continue; }
    push('p', c); i++;
  }
  return toks;
}

const MODIFIERS = new Set(['public', 'private', 'protected', 'internal', 'static', 'readonly', 'const', 'virtual', 'override', 'abstract',
  'sealed', 'new', 'extern', 'unsafe', 'partial', 'async', 'volatile', 'required', 'event', 'implicit', 'explicit', 'fixed', 'file', 'ref', 'scoped']);
const TYPE_KW = new Set(['class', 'struct', 'interface', 'record', 'enum']);
const OPEN = { '(': ')', '[': ']', '{': '}' };

/** C# index: types by simple name → [{ns, name, full, kind, bases[], members: Map(name → [member])}] */
class CsIndex {
  constructor() { this.types = new Map(); this.strings = new Map(); this.ext = new Map(); }
  addType(t) {
    const key = t.full;
    let ex = this.byFull?.get(key);
    if (!this.byFull) this.byFull = new Map();
    if (ex) { for (const b of t.bases) if (!ex.bases.includes(b)) ex.bases.push(b); ex.files.push(...t.files); if (t.vis === 'public') ex.vis = 'public'; if (t.static) ex.static = true; return ex; }
    this.byFull.set(key, t);
    if (!this.types.has(t.name)) this.types.set(t.name, []);
    this.types.get(t.name).push(t);
    return t;
  }
}

function parseCsFile(file, idx) {
  const src = fs.readFileSync(file, 'utf8');
  const toks = tokenizeCs(src);
  const rel = path.relative(ENGINE, file);
  const strs = new Set();
  for (const t of toks) if (t.t === 'str' && t.v.length < 200) strs.add(t.v);
  idx.strings.set(rel, strs);
  let i = 0;

  const matchClose = (j) => { // toks[j] is an opener; returns index of its closer
    const open = toks[j].v, close = OPEN[open]; let d = 0;
    for (let k = j; k < toks.length; k++) {
      const v = toks[k].t === 'p' ? toks[k].v : null;
      if (v === open) d++; else if (v === close) { d--; if (d === 0) return k; }
    }
    return toks.length - 1;
  };
  // skip an expression up to `;` at depth 0 (braces/parens/brackets balanced); returns index of the `;`
  const skipToSemi = (j, onComma) => {
    for (let k = j; k < toks.length; k++) {
      const t = toks[k];
      if (t.t === 'p' && OPEN[t.v]) { k = matchClose(k); continue; }
      if (t.t === 'p' && t.v === ';') return k;
      if (t.t === 'p' && t.v === ',' && onComma) onComma(k);
      if (t.t === 'p' && t.v === '}') return k - 1; // malformed; stop before closer
    }
    return toks.length - 1;
  };
  const splitTop = (a, b) => { // split toks[a..b) at depth-0 commas (also angle brackets)
    const parts = []; let s = a, d = 0, ang = 0;
    for (let k = a; k < b; k++) {
      const v = toks[k].t === 'p' ? toks[k].v : null;
      if (v === '(' || v === '[' || v === '{') d++; else if (v === ')' || v === ']' || v === '}') d--;
      else if (v === '<') ang++; else if (v === '>' && ang > 0) ang--;
      else if (v === ',' && d === 0 && ang === 0) { parts.push([s, k]); s = k + 1; }
    }
    if (b > s) parts.push([s, b]);
    return parts;
  };
  const parseParams = (a, b) => { // toks[a] = '(' , toks[b] = ')'
    const ps = splitTop(a + 1, b);
    let min = 0, max = 0, variadic = false, extThis = null; const names = [];
    ps.forEach(([s, e], pi) => {
      let opt = false, isParams = false;
      for (let k = s; k < e; k++) { if (toks[k].v === '=' && toks[k].t === 'p') opt = true; if (toks[k].t === 'id' && toks[k].v === 'params') isParams = true; }
      if (pi === 0 && toks[s].t === 'id' && toks[s].v === 'this') { let k = s + 1; while (k < e && toks[k].t === 'id' && MODIFIERS.has(toks[k].v)) k++; extThis = simpleTypeName(k, e); }
      // name = last id before '=' or end
      let k2 = e - 1; for (let k = s; k < e; k++) if (toks[k].v === '=' && toks[k].t === 'p') { k2 = k - 1; break; }
      names.push(toks[k2]?.v);
      if (isParams) { variadic = true; return; }
      max++; if (!opt) min++;
    });
    if (extThis) { min--; max--; names.shift(); }
    return { min, max: variadic ? Infinity : max, variadic, extThis, names };
  };
  const simpleTypeName = (k, e) => { // first type name at k (skip namespace qualifiers), strip generics
    let name = null;
    for (; k < e; k++) {
      const t = toks[k];
      if (t.t === 'id') { name = t.v; if (toks[k + 1]?.v === '.' ) continue; return name; }
      if (t.v === '.' || t.v === '::') continue;
      break;
    }
    return name;
  };

  const parseEnum = (j, type) => { // j after '{'
    let expectName = true;
    for (; j < toks.length; j++) {
      const t = toks[j];
      if (t.t === 'p' && t.v === '[') { j = matchClose(j); continue; }
      if (t.t === 'p' && t.v === '}') return j + 1;
      if (t.t === 'p' && t.v === ',') { expectName = true; continue; }
      if (expectName && t.t === 'id') { addMember(type, { name: t.v, kind: 'field', vis: 'public', static: true, writable: false, line: t.line, doc: t.doc }); expectName = false; }
      if (t.t === 'p' && (t.v === '(')) j = matchClose(j);
    }
    return j;
  };

  const addMember = (type, m) => {
    m.file = rel;
    if (!type.members.has(m.name)) type.members.set(m.name, []);
    type.members.get(m.name).push(m);
  };

  // parse members of a container. ctx: {ns, type|null, outer: string}
  const parseContainer = (j, ctx) => {
    let hs = j; // header start
    for (; j < toks.length;) {
      const t = toks[j];
      if (t.t === 'p' && t.v === '}' ) return j + 1;
      // find header end
      let k = j, term = null;
      for (; k < toks.length; k++) {
        const x = toks[k];
        if (x.t !== 'p') continue;
        if (x.v === '(' || x.v === '[') { k = matchClose(k); continue; }
        if (x.v === '{' || x.v === ';' || x.v === '=>' || x.v === '=' || x.v === '}') { term = x.v; break; }
      }
      if (term === '}') { return k + 1; }
      if (term === null) return toks.length;
      hs = j;
      const res = handleHeader(hs, k, term, ctx);
      j = res;
      if (j <= hs) j = k + 1; // safety
    }
    return j;
  };

  const handleHeader = (a, b, term, ctx) => { // header toks[a..b), toks[b] = term
    let s = a;
    while (s < b && toks[s].v === '[' && toks[s].t === 'p') s = matchClose(s) + 1; // attributes
    const doc = toks[a]?.doc || toks[s]?.doc || null;
    const ids = []; for (let k = s; k < b; k++) ids.push(toks[k]);
    // namespace
    if (ids[0]?.t === 'id' && ids[0].v === 'namespace') {
      const name = ids.slice(1).map(x => x.v).join('');
      if (term === ';') { ctx.ns = name; return b + 1; }
      if (term === '{') return parseContainer(b + 1, { ns: name, type: null, outer: '' });
    }
    if (ids[0]?.t === 'id' && (ids[0].v === 'using' || ids[0].v === 'extern')) { return term === ';' ? b + 1 : skipToSemi(b) + 1; }
    // type declaration? a type keyword before any top-level '(' and not after ':' / 'where'
    let tk = -1;
    for (let k = s; k < b; k++) {
      const x = toks[k];
      if (x.t === 'p' && x.v === '(') break;
      if (x.t === 'id' && (x.v === 'where' )) break;
      if (x.t === 'id' && TYPE_KW.has(x.v)) { tk = k; break; }
      if (x.t === 'p' && x.v === ':') break;
    }
    const mods = new Set(); for (let k = s; k < b && toks[k].t === 'id' && MODIFIERS.has(toks[k].v); k++) mods.add(toks[k].v);
    const visOf = (dflt) => (mods.has('public') || mods.has('protected')) ? 'public' : (mods.has('internal') || mods.has('private') || mods.has('file')) ? 'internal' : dflt;
    if (tk >= 0) {
      let kw = toks[tk].v, nk = tk + 1;
      if (kw === 'record' && toks[nk]?.t === 'id' && (toks[nk].v === 'struct' || toks[nk].v === 'class')) nk++;
      const name = toks[nk]?.v;
      const bases = [];
      let k = nk + 1;
      if (toks[k]?.v === '<') { let d = 0; for (; k < b; k++) { if (toks[k].v === '<') d++; else if (toks[k].v === '>') { d--; if (d === 0) { k++; break; } } } }
      let primary = null;
      if (toks[k]?.v === '(') { const c = matchClose(k); primary = parseParams(k, c); k = c + 1; }
      if (toks[k]?.v === ':') {
        let e = k + 1; while (e < b && !(toks[e].t === 'id' && toks[e].v === 'where')) e++;
        for (const [ps, pe] of splitTop(k + 1, e)) { let last = null; for (let q = ps; q < pe; q++) { if (toks[q].v === '<' || toks[q].v === '(') break; if (toks[q].t === 'id') last = toks[q].v; } if (last) bases.push(last); }
      }
      const outer = ctx.type ? ctx.type.full + '+' : (ctx.ns ? ctx.ns + '.' : '');
      const type = idx.addType({ ns: ctx.ns, name, full: outer + name, kind: kw, bases, members: new Map(), vis: visOf(ctx.type ? 'internal' : 'internal'), static: mods.has('static'), files: [rel], doc, line: toks[tk].line });
      if (mods.has('public')) type.vis = 'public';
      if (primary) addMember(type, { name: '.ctor', kind: 'ctor', vis: 'public', min: primary.min, max: primary.max, line: toks[tk].line });
      if (kw === 'record' && primary) for (const pn of primary.names) if (pn) addMember(type, { name: pn, kind: 'property', vis: 'public', writable: false, line: toks[tk].line });
      if (term === '{') {
        if (kw === 'enum') return parseEnum(b + 1, type);
        return parseContainer(b + 1, { ns: ctx.ns, type, outer: type.full });
      }
      if (term === ';') return b + 1;
      return skipToSemi(b) + 1;
    }
    if (ids.some(x => x.t === 'id' && x.v === 'delegate') && term === ';' && !ctx.type?.isMethodBody) {
      // delegate type: name before '(' (skip generics)
      let pk = -1; for (let k = s; k < b; k++) if (toks[k].v === '(') { pk = k; break; }
      let nk2 = pk - 1; if (toks[nk2]?.v === '>') { let d = 0; for (; nk2 > s; nk2--) { if (toks[nk2].v === '>') d++; else if (toks[nk2].v === '<') { d--; if (d === 0) { nk2--; break; } } } }
      const name = toks[nk2]?.v;
      if (name) { const outer = ctx.type ? ctx.type.full + '+' : (ctx.ns ? ctx.ns + '.' : ''); idx.addType({ ns: ctx.ns, name, full: outer + name, kind: 'delegate', bases: [], members: new Map(), vis: visOf('internal'), files: [rel], line: toks[s].line }); }
      return b + 1;
    }
    if (!ctx.type) { // global statements / unknown at namespace level
      if (term === '{') return matchClose(b) + 1;
      if (term === ';') return b + 1;
      return skipToSemi(b) + 1;
    }
    const type = ctx.type;
    const dfltVis = type.kind === 'interface' ? 'public' : 'internal';
    const vis = visOf(dfltVis);
    const isStatic = mods.has('static') || mods.has('const');
    const virt = mods.has('virtual') || mods.has('abstract') || mods.has('override') || type.kind === 'interface';
    // find top-level '(' or 'this ['
    let pk = -1, indexer = false, isOperator = false;
    for (let k = s; k < b; k++) {
      const x = toks[k];
      if (x.t === 'id' && x.v === 'operator') isOperator = true;
      if (x.t === 'id' && x.v === 'this' && toks[k + 1]?.v === '[') { indexer = true; break; }
      if (x.t === 'p' && x.v === '(') {
        const pv = toks[k - 1];
        if (k > s && ((pv.t === 'id' && !MODIFIERS.has(pv.v)) || pv.v === '>')) { pk = k; break; }
        k = matchClose(k); continue; // tuple type
      }
      if (x.t === 'p' && x.v === '[') { k = matchClose(k); }
    }
    let member = null, endIdx;
    const after = (m) => { // consume the terminator/body; returns next index
      if (term === ';') return b + 1;
      if (term === '{') {
        const c = matchClose(b);
        if (m) {
          if (c === b + 1) m.emptyBody = true;
          for (let q = b; q < c; q++) if (toks[q].t === 'id' && /^(NotImplementedException|NotSupportedException)$/.test(toks[q].v)) { m.throws = toks[q].v; break; }
          if (m.kind === 'property' || m.kind === 'event') {
            let w = false, d = 0;
            for (let q = b + 1; q < c; q++) {
              const x = toks[q];
              if (x.t === 'p' && (x.v === '{' || x.v === '(' || x.v === '[')) d++;
              else if (x.t === 'p' && (x.v === '}' || x.v === ')' || x.v === ']')) d--;
              else if (d === 0 && x.t === 'id' && (x.v === 'set' || x.v === 'init' || x.v === 'add')) {
                const pv = toks[q - 1];
                if (!(pv.t === 'id' && (pv.v === 'private' || pv.v === 'internal'))) w = true;
              }
            }
            m.writable = w;
          }
        }
        let nx = c + 1;
        if (toks[nx]?.v === '=' && m?.kind === 'property') nx = skipToSemi(nx) + 1; // auto-property initializer
        return nx;
      }
      if (term === '=>') {
        const e = skipToSemi(b + 1);
        if (m && e === b + 2 && ['num', 'str'].includes(toks[b + 1].t) || (m && e === b + 2 && toks[b + 1].t === 'id' && /^(null|true|false|default)$/.test(toks[b + 1].v))) m.constant = toks[b + 1].t === 'str' ? JSON.stringify(toks[b + 1].v) : toks[b + 1].v;
        if (m && m.kind === 'property') m.writable = false;
        if (m) for (let q = b; q < e; q++) if (toks[q].t === 'id' && /^(NotImplementedException|NotSupportedException)$/.test(toks[q].v)) { m.throws = toks[q].v; break; }
        return e + 1;
      }
      return skipToSemi(b) + 1;
    };
    if (isOperator || (ids[0]?.v === '~')) return after(null);
    if (pk >= 0 && term !== '=') {
      let nk = pk - 1;
      if (toks[nk]?.v === '>') { let d = 0; for (; nk > s; nk--) { if (toks[nk].v === '>') d++; else if (toks[nk].v === '<') { d--; if (d === 0) { nk--; break; } } } }
      const name = toks[nk]?.v;
      if (toks[nk - 1]?.v === '.') return after(null); // explicit interface implementation
      const c = matchClose(pk);
      const params = parseParams(pk, c);
      // return type tokens = between modifiers and name
      let rs = s; while (rs < nk && toks[rs].t === 'id' && MODIFIERS.has(toks[rs].v)) rs++;
      const isCtor = name === type.name && rs === nk;
      member = { name: isCtor ? '.ctor' : name, kind: isCtor ? 'ctor' : 'method', vis, static: isStatic, min: params.min, max: params.max, virt, line: toks[nk]?.line, doc, ret: toks.slice(rs, nk).map(x => x.v).join('') };
      if (params.extThis && isStatic) { // extension method → also a member of the extended type
        const em = { ...member, static: false, ext: type.full };
        if (!idx.ext.has(params.extThis)) idx.ext.set(params.extThis, new Map());
        const m2 = idx.ext.get(params.extThis); if (!m2.has(name)) m2.set(name, []); m2.get(name).push(em);
      }
      addMember(type, member);
      return after(member);
    }
    if (indexer) { member = { name: '[]', kind: 'indexer', vis, static: false, line: toks[s].line, doc }; addMember(type, member); return after(member); }
    // property / field / event
    if (term === '{' || term === '=>') {
      let name = null; for (let k = b - 1; k >= s; k--) if (toks[k].t === 'id') { name = toks[k].v; break; }
      if (!name) return after(null);
      let rs = s; while (rs < b && toks[rs].t === 'id' && MODIFIERS.has(toks[rs].v)) rs++;
      member = { name, kind: mods.has('event') ? 'event' : 'property', vis, static: isStatic, writable: term === '{', virt, line: toks[b - 1].line, doc, type: toks.slice(rs, b - 1).map(x => x.v).join('') };
      addMember(type, member);
      return after(member);
    }
    // fields: term ';' or '='
    let rs = s; while (rs < b && toks[rs].t === 'id' && MODIFIERS.has(toks[rs].v)) rs++;
    const writable = !(mods.has('readonly') || mods.has('const'));
    const parts = splitTop(rs, b);
    const typeStr = (() => { const [ps, pe] = parts[0] || [rs, b]; return toks.slice(ps, pe - 1).map(x => x.v).join(''); })();
    const isEvent = mods.has('event');
    for (const [ps, pe] of parts) {
      let name = null; for (let k = pe - 1; k >= ps; k--) if (toks[k].t === 'id') { name = toks[k].v; break; }
      if (name) addMember(type, { name, kind: isEvent ? 'event' : 'field', vis, static: isStatic, writable, virt: false, line: toks[ps].line, doc, type: typeStr });
    }
    if (term === '=') {
      const e = skipToSemi(b + 1, (ck) => {
        const nt = toks[ck + 1], nt2 = toks[ck + 2];
        if (nt?.t === 'id' && (nt2?.v === '=' || nt2?.v === ',' || nt2?.v === ';')) addMember(type, { name: nt.v, kind: isEvent ? 'event' : 'field', vis, static: isStatic, writable, line: nt.line, doc, type: typeStr });
      });
      return e + 1;
    }
    return b + 1;
  };

  const top = { ns: '', type: null, outer: '' };
  while (i < toks.length) { const j = parseContainer(i, top); if (j <= i) i++; else i = j; }
}

function buildCsIndex() {
  const idx = new CsIndex();
  const files = walkFiles(ENGINE, p => p.endsWith('.cs'));
  for (const f of files) {
    try { parseCsFile(f, idx); } catch (e) { console.error('C# parse failed', f, e.message); }
  }
  idx.fileCount = files.length;
  return idx;
}

// ════════════════════════════════════════════════════════════════════════════════════════════════════════════
// 2. TypeScript survey
// ════════════════════════════════════════════════════════════════════════════════════════════════════════════

const usage = new Map();   // id → entry
const ancestorsOf = new Map(); // TS type name → [ancestor names] (lib.dom / three)
const concreteDom = new Set(); // lib.dom interface names that also have a global value (not mixins)
const gameStats = {};
const build = [];          // build-tool feature occurrences
const cssText = new Map(); // css property (kebab) → {game → count}, example
const cssFeatures = new Map();
const shaderIncludes = new Map();
const untyped = {};
let currentGame = null;

function roleOf(rel) {
  if (/^src\/viewer\//.test(rel)) return 'viewer';
  if (/^src\/ui\/dev\//.test(rel) || /(^|\/)(debug|devscene)\.ts$/.test(rel)) return 'dev';
  return 'game';
}

function originOf(fileName) {
  const f = fileName.replace(/\\/g, '/');
  if (/node_modules\/@types\/three\/src\//.test(f) || /node_modules\/three\/src\//.test(f)) return 'three-core';
  if (/node_modules\/@types\/three\/examples\//.test(f) || /node_modules\/three\/examples\//.test(f) || /node_modules\/@types\/three\/addons\//.test(f)) return 'three-addons';
  if (/node_modules\/@types\/three\//.test(f)) return 'three-core';
  if (/typescript\/lib\/lib\.dom/.test(f)) return 'dom-lib';
  if (/typescript\/lib\/lib\./.test(f)) return 'es';
  if (/node_modules\/vite\//.test(f)) return 'build';
  if (/node_modules\/@types\/node\//.test(f)) return 'node';
  const m = f.match(/node_modules\/((?:@[^/]+\/)?[^/]+)\//);
  if (m) return 'npm:' + m[1];
  return 'local';
}

// lib.dom owner → area
const CANVAS_RE = /^(Canvas\w*|CanvasRenderingContext2D|OffscreenCanvas\w*|ImageData|ImageDataSettings|Path2D|TextMetrics|HTMLCanvasElement|ImageBitmap\w*|DOMMatrix\w*|DOMMatrix2DInit|DOMMatrixInit|DOMPoint\w*|CanvasRenderingContext2DSettings)$/;
const AUDIO_RE = /^((Base|Offline)?AudioContext\w*|Audio(Node|Param|Buffer|BufferSourceNode|Listener|ScheduledSourceNode|DestinationNode|Worklet\w*|NodeOptions|BufferOptions|BufferSourceOptions|ParamMap|Timestamp|ProcessingEvent|ContextOptions)|(Gain|Oscillator|BiquadFilter|Convolver|Delay|DynamicsCompressor|StereoPanner|Panner|WaveShaper|Analyser|ChannelSplitter|ChannelMerger|ConstantSource|IIRFilter|MediaElementAudioSource|MediaStreamAudioSource|MediaStreamAudioDestination)(Node|Options)|PeriodicWave\w*|OfflineAudioCompletionEvent\w*|DecodeSuccessCallback|DecodeErrorCallback)$/;
const CSS_RE = /^(CSS\w*|StyleSheet\w*|ElementCSSInlineStyle|MediaList|LinkStyle)$/;
const GLOBAL_RE = /^(\(global\)|Window|WindowOrWorkerGlobalScope|AnimationFrameProvider|WindowEventHandlers|WindowLocalStorage|WindowSessionStorage|Performance\w*|Storage|Location|Navigator\w*|History|Screen|URL|URLSearchParams|Blob|BlobPropertyBag|File|FileReader|Response|Request|Headers|Body|RequestInit|ResponseInit|Worker\w*|AbstractWorker|MessagePort|MessageEvent\w*|StructuredSerializeOptions|Console|Crypto|ResizeObserver\w*|IntersectionObserver\w*|MutationObserver\w*|Image|FontFace\w*|MediaQueryList\w*|Gamepad\w*|Clipboard\w*|BroadcastChannel|DOMParser|XMLSerializer|TextEncoder|TextDecoder|AbortController|AbortSignal|IdleDeadline|IdleRequestOptions|VisualViewport|ScrollToOptions|ScrollOptions|Audio|Option|Notification|Permissions|Storage\w*|CacheStorage|Cache|IDB\w*|Lock\w*|MessageChannel|EventSource|WebSocket|XMLHttpRequest\w*|SpeechSynthesis\w*|ImportMeta)$/;
const CANVAS_MIXINS = new Set(['CanvasCompositing', 'CanvasDrawImage', 'CanvasDrawPath', 'CanvasFillStrokeStyles', 'CanvasFilters', 'CanvasImageData',
  'CanvasImageSmoothing', 'CanvasPath', 'CanvasPathDrawingStyles', 'CanvasRect', 'CanvasSettings', 'CanvasShadowStyles', 'CanvasState', 'CanvasText',
  'CanvasTextDrawingStyles', 'CanvasTransform', 'CanvasUserInterface']);

function domArea(owner) {
  if (CANVAS_RE.test(owner) || CANVAS_MIXINS.has(owner)) return 'canvas2d';
  if (AUDIO_RE.test(owner)) return 'webaudio';
  if (owner === 'CSSStyleDeclaration' || CSS_RE.test(owner)) return 'css';
  if (GLOBAL_RE.test(owner)) return 'globals';
  return 'dom';
}

function ownerOf(decl) {
  let p = decl.parent;
  while (p) {
    if (ts.isClassDeclaration(p) || ts.isInterfaceDeclaration(p) || ts.isClassExpression(p)) return { name: p.name?.text ?? '(anon)', kind: 'type', decl: p };
    if (ts.isEnumDeclaration(p)) return { name: p.name.text, kind: 'enum', decl: p };
    if (ts.isModuleDeclaration(p)) {
      if (ts.isIdentifier(p.name)) { let n = p.name.text, q = p.parent; while (q && !ts.isSourceFile(q)) { if (ts.isModuleDeclaration(q) && ts.isIdentifier(q.name)) n = q.name.text + '.' + n; q = q.parent; } return { name: n, kind: 'ns', decl: p }; }
      return { name: path.basename(p.name.text).replace(/\.(d\.)?[jt]s$/, ''), kind: 'module', decl: p };
    }
    if (ts.isTypeLiteralNode(p)) {
      const q = p.parent;
      if (q && ts.isVariableDeclaration(q) && ts.isIdentifier(q.name)) return { name: q.name.text, kind: 'static', decl: q };
      if (q && ts.isTypeAliasDeclaration(q)) return { name: q.name.text, kind: 'type', decl: q };
      if (q && (ts.isPropertySignature(q) || ts.isPropertyDeclaration(q)) && q.name && ts.isIdentifier(q.name)) { const o = ownerOf(q); return { name: o.name + '.' + q.name.text, kind: 'anon', decl: q }; }
      if (q && ts.isIndexSignatureDeclaration(q)) { const o = ownerOf(q); return { name: o.name + '[key]', kind: 'anon', decl: q }; }
      if (q && (ts.isMethodDeclaration(q) || ts.isMethodSignature(q) || ts.isFunctionDeclaration(q)) && q.name && q.type === p) { const o = ownerOf(q); return { name: (o.kind === 'module' ? threeModuleOwner(o.name) : o.name) + '.' + q.name.getText() + '()', kind: 'anon', decl: q }; }
      if (q && ts.isIntersectionTypeNode(q) && q.parent && ts.isTypeAliasDeclaration(q.parent)) return { name: q.parent.name.text, kind: 'type', decl: q.parent };
      return { name: '(anon)', kind: 'anon', decl: p };
    }
    if (ts.isSourceFile(p)) {
      if (!ts.isExternalModule(p)) return { name: '(global)', kind: 'global', decl: p };
      const base = path.basename(p.fileName).replace(/\.d\.ts$/, '').replace(/\.(m?[jt]s)$/, '');
      return { name: base, kind: 'module', decl: p };
    }
    p = p.parent;
  }
  return { name: '(unknown)', kind: 'anon' };
}

/** three's @types split classes into `class X` + `interface XProperties` (merged): name both X. */
function threeOwner(n) {
  const m = n.match(/^(\w+?)(Properties)$/);
  if (m && threeDecl(m[1])) return m[1];
  return n;
}
function threeModuleOwner(base) { return /^[A-Z]/.test(base) && !/^Three(\.|$)/.test(base) ? base : 'THREE'; }

let checker = null, program = null, curRel = null, curSf = null;
let threeDeclCache = null;

function resolveAlias(sym) {
  if (sym && (sym.flags & ts.SymbolFlags.Alias)) { try { return checker.getAliasedSymbol(sym); } catch { return sym; } }
  return sym;
}

function typeNameOf(type) {
  if (!type) return null;
  const s = type.aliasSymbol && !(type.symbol) ? type.aliasSymbol : type.symbol;
  return s?.name ?? null;
}

function domAncestors(name, sym) {
  if (ancestorsOf.has(name)) return ancestorsOf.get(name);
  const res = [];
  ancestorsOf.set(name, res);
  if (!sym) return res;
  const seen = new Set([name]);
  const visit = (s) => {
    let t; try { t = checker.getDeclaredTypeOfSymbol(s); } catch { return; }
    if (!t || !(t.flags & ts.TypeFlags.Object) || !(t.objectFlags & (ts.ObjectFlags.Class | ts.ObjectFlags.Interface))) return;
    let bases = []; try { bases = checker.getBaseTypes(t) || []; } catch { }
    for (const b of bases) { const bs = b.symbol; if (bs && !seen.has(bs.name)) { seen.add(bs.name); res.push(bs.name); visit(bs); } }
  };
  visit(sym);
  return res;
}

function isConcreteDom(sym) { return !!(sym && (sym.flags & ts.SymbolFlags.Interface) && (sym.flags & ts.SymbolFlags.Variable)); }

function globalSymbol(name) {
  try { return checker.resolveName(name, undefined, ts.SymbolFlags.Type, false); } catch { return undefined; }
}

function recvName(expr) {
  try {
    let t = checker.getNonNullableType(checker.getTypeAtLocation(expr));
    if (t.isUnion()) t = t.types.find(x => x.symbol) ?? t.types[0];
    t = checker.getApparentType(t);
    return typeNameOf(t);
  } catch { return null; }
}

const normCache = new Map();
/** Normalize a lib.dom owner: mixins → the host type of the receiver; redeclared members → topmost declaring ancestor. */
function normalizeDomOwner(ownerName, member, receiverName) {
  const ck = `${ownerName}|${member}|${receiverName}`;
  if (normCache.has(ck)) return normCache.get(ck);
  const r = normalizeDomOwner0(ownerName, member, receiverName);
  normCache.set(ck, r);
  return r;
}
function normalizeDomOwner0(ownerName, member, receiverName) {
  const ownerSym = globalSymbol(ownerName);
  const anc = domAncestors(ownerName, ownerSym);
  // topmost ancestor that declares the member itself (addEventListener on HTMLCanvasElement → EventTarget)
  if (ownerSym && anc.length && /^(add|remove)EventListener$/.test(member)) {
    let best = ownerName;
    for (const a of anc) {
      const as = globalSymbol(a); if (!as) continue;
      const decls = as.declarations || [];
      const declares = decls.some(d => (ts.isInterfaceDeclaration(d) || ts.isClassDeclaration(d)) && d.members.some(m => m.name && m.name.getText?.() === member));
      if (declares && isConcreteDom(as) && domAncestors(a, as).length < domAncestors(best, globalSymbol(best)).length) best = a;
    }
    if (best !== ownerName) return best;
  }
  if (isConcreteDom(ownerSym) || !receiverName) return ownerName;
  // mixin: pick the most general concrete receiver ancestor (incl. receiver) that includes the mixin
  const rs = globalSymbol(receiverName);
  const chain = [receiverName, ...domAncestors(receiverName, rs)];
  let best = null, bestN = Infinity;
  for (const c of chain) {
    const cs = globalSymbol(c);
    if (!isConcreteDom(cs)) continue;
    const ca = domAncestors(c, cs);
    if (ca.includes(ownerName) && ca.length < bestN) { best = c; bestN = ca.length; }
  }
  return best ?? ownerName;
}

function record(origin, owner, member, kind, node, extra = {}) {
  let area;
  if (origin === 'three-core' || origin === 'three-addons') area = origin;
  else if (origin === 'dom-lib') area = owner === 'ImportMeta' ? 'build' : domArea(owner);
  else if (origin === 'es') area = 'es';
  else if (origin === 'build') area = 'build';
  else if (origin === 'node') area = 'node';
  else if (origin.startsWith('npm:')) area = 'npm';
  else return;
  const key = member == null ? owner : member.startsWith('[') ? `${owner}${member}` : `${owner}.${member}`;
  const id = `${area}|${key}|${kind}`;
  let e = usage.get(id);
  if (!e) {
    e = { key, area, owner, member, kind, counts: {}, roles: { game: 0, dev: 0, viewer: 0 }, access: {}, args: {}, values: {}, receivers: {}, examples: {}, total: 0 };
    usage.set(id, e);
  }
  const role = roleOf(curRel);
  e.counts[currentGame] = (e.counts[currentGame] || 0) + 1;
  e.roles[role]++;
  e.total++;
  if (extra.access) e.access[extra.access] = (e.access[extra.access] || 0) + 1;
  if (extra.args != null) e.args[extra.args] = (e.args[extra.args] || 0) + 1;
  if (extra.value != null && Object.keys(e.values).length < 40) e.values[extra.value] = (e.values[extra.value] || 0) + 1;
  if (extra.receiver && extra.receiver !== owner) e.receivers[extra.receiver] = (e.receivers[extra.receiver] || 0) + 1;
  if (!e.examples[role]) {
    const { line } = curSf.getLineAndCharacterOfPosition(node.getStart(curSf));
    e.examples[role] = `${currentGame}/${curRel}:${line + 1}`;
  }
}

function literalOf(node) {
  if (!node) return null;
  if (ts.isStringLiteral(node) || ts.isNoSubstitutionTemplateLiteral(node)) return node.text;
  return null;
}

function accessKind(node) {
  const p = node.parent;
  if (p && ts.isCallExpression(p) && p.expression === node) return 'call';
  if (p && ts.isBinaryExpression(p) && p.left === node) {
    const k = p.operatorToken.kind;
    if (k === ts.SyntaxKind.EqualsToken) return 'set';
    if (k >= ts.SyntaxKind.FirstCompoundAssignment && k <= ts.SyntaxKind.LastCompoundAssignment) return 'getset';
  }
  if (p && (ts.isPrefixUnaryExpression(p) || ts.isPostfixUnaryExpression(p)) && (p.operator === ts.SyntaxKind.PlusPlusToken || p.operator === ts.SyntaxKind.MinusMinusToken)) return 'getset';
  if (p && ts.isDeleteExpression(p)) return 'delete';
  return 'get';
}

function symKind(sym) {
  const f = sym.flags;
  const d0 = sym.valueDeclaration || sym.declarations?.[0];
  if (d0 && (f & ts.SymbolFlags.Property) && (ts.isMethodDeclaration(d0) || ts.isMethodSignature(d0))) return 'method';
  if ((f & ts.SymbolFlags.TypeAlias) && !(f & (ts.SymbolFlags.Class | ts.SymbolFlags.Interface | ts.SymbolFlags.Value))) return 'type-alias';
  if (f & (ts.SymbolFlags.Class | ts.SymbolFlags.Interface | ts.SymbolFlags.TypeAlias | ts.SymbolFlags.Enum)) {
    if (f & ts.SymbolFlags.Variable && !(f & ts.SymbolFlags.Class)) return 'global-ctor'; // lib.dom interface+var merge
    return 'type';
  }
  if (f & (ts.SymbolFlags.Method | ts.SymbolFlags.Function)) return 'method';
  if (f & ts.SymbolFlags.EnumMember) return 'enum-member';
  if (f & (ts.SymbolFlags.Property | ts.SymbolFlags.Accessor | ts.SymbolFlags.Variable)) return 'property';
  if (f & ts.SymbolFlags.Module) return 'namespace';
  return 'other';
}

/** Record a resolved symbol use. receiverExpr is set for member accesses. */
function useSymbol(sym, node, nameNode, receiverExpr) {
  sym = resolveAlias(sym);
  if (!sym) return;
  const decl = sym.valueDeclaration || sym.declarations?.[0];
  if (!decl) return;
  const origin = originOf(decl.getSourceFile().fileName);
  if (origin === 'local') return;
  const name = sym.name;
  let kind = symKind(sym);
  if (kind === 'namespace') return;
  const own = ownerOf(decl);
  const acc = accessKind(node);
  const extra = { access: acc };
  if (acc === 'call') {
    const call = node.parent;
    extra.args = call.arguments.some(a => ts.isSpreadElement(a)) ? 'spread' : call.arguments.length;
    const lit = literalOf(call.arguments[0]);
    if (lit != null && lit.length <= 40) extra.value = lit;
  } else if (acc === 'set') {
    const lit = literalOf(node.parent.right);
    if (lit != null && lit.length <= 40) extra.value = lit;
  }
  // type references: class/interface/enum/alias used by name
  if (kind === 'type' && origin === 'dom-lib' && /(TagNameMap|EventMap)$/.test(name)) kind = 'type-alias'; // keyof-only maps
  if (kind === 'type-alias') { record(origin, origin.startsWith('three') ? threeOwner(name) : name, null, 'type-alias', node); return; }
  if (kind === 'type' || kind === 'global-ctor') {
    if (origin === 'dom-lib' && receiverExpr && ts.isPropertyAccessExpression(node)) {
      const rs = resolveAlias(checker.getSymbolAtLocation(receiverExpr));
      if (!(rs && (rs.flags & ts.SymbolFlags.Module))) { record(origin, '(global)', name, 'ctor-value', node); return; } // window.AudioContext as a value
    }
    if (origin === 'dom-lib' || origin === 'es') { record(origin, name, null, 'type', node); return; }
    if (origin === 'three-core' || origin === 'three-addons') { record(origin, name, null, 'type', node); return; }
    record(origin, name, null, 'type', node); return;
  }
  let owner = own.name;
  if (name === '__index') { // index-signature access: uniforms.uTime, dataset.foo
    const parts = owner.split('.');
    kind = 'index';
    const base = parts.length > 1 ? parts.slice(0, -1).join('.') : owner;
    const prop = parts.length > 1 ? parts[parts.length - 1] : '';
    record(origin, origin.startsWith('three') ? threeOwner(base) : base, prop + '[key]', 'index', node, extra);
    return;
  }
  if (origin === 'three-core' || origin === 'three-addons') {
    if (own.kind === 'module' && name === own.name) { record(origin, name, null, 'type', node); return; } // export const MathUtils: {...}
    if (own.kind === 'module') owner = threeModuleOwner(own.name);
    else owner = threeOwner(owner);
    if (own.kind === 'module' && kind === 'property') kind = 'const';
    if (own.kind === 'module' && kind === 'method') kind = 'function';
    if (receiverExpr && own.kind !== 'module') { const r = recvName(receiverExpr); if (r) extra.receiver = threeOwner(r); }
  } else if (origin === 'dom-lib') {
    const recv = receiverExpr ? recvName(receiverExpr) : null;
    if (own.kind === 'global' && kind === 'property' && ts.isVariableDeclaration(decl) && decl.type && ts.isTypeLiteralNode(decl.type) && decl.type.members.some(m => ts.isConstructSignatureDeclaration(m))) { record(origin, name, null, 'type', node); return; } // Image, Audio, Option
    if (own.kind === 'global') { owner = '(global)'; if (kind === 'property') kind = 'global'; else if (kind === 'method') kind = 'global-fn'; }
    else if (own.kind === 'type') owner = normalizeDomOwner(own.name, name, recv);
    extra.receiver = recv;
  } else if (origin === 'es') {
    if (own.kind === 'global') owner = '(global)';
  } else if (origin === 'build') {
    if (own.kind === 'module' || own.kind === 'global') owner = 'vite';
  }
  record(origin, owner, name, kind, node, extra);
}

function handleNew(node) {
  let callee = node.expression;
  let sym = checker.getSymbolAtLocation(ts.isPropertyAccessExpression(callee) ? callee.name : callee);
  sym = resolveAlias(sym);
  if (!sym) return;
  const decl = sym.valueDeclaration || sym.declarations?.[0];
  if (!decl) return;
  const origin = originOf(decl.getSourceFile().fileName);
  if (origin === 'local') return;
  const args = node.arguments ? (node.arguments.some(a => ts.isSpreadElement(a)) ? 'spread' : node.arguments.length) : 0;
  const lit = literalOf(node.arguments?.[0]);
  record(origin, sym.name, 'constructor', 'ctor', node, { args, access: 'new', value: lit && lit.length <= 40 ? lit : null });
}

function handleObjectLiteral(node) {
  let ctx;
  try { ctx = checker.getContextualType(node); } catch { return; }
  if (!ctx) return;
  const types = ctx.isUnion() ? ctx.types : [ctx];
  for (const p of node.properties) {
    if (!p.name || !(ts.isIdentifier(p.name) || ts.isStringLiteral(p.name))) continue;
    const pname = p.name.text;
    let psym = null;
    for (const t of types) { try { psym = checker.getPropertyOfType(t, pname); } catch { } if (psym) break; }
    if (!psym) continue;
    const decl = psym.valueDeclaration || psym.declarations?.[0];
    if (!decl) continue;
    const origin = originOf(decl.getSourceFile().fileName);
    if (origin === 'local' || origin === 'es') continue;
    const own = ownerOf(decl);
    let lit = ts.isPropertyAssignment(p) ? literalOf(p.initializer) : null;
    const on = origin.startsWith('three') ? threeOwner(own.name) : own.name;
    record(origin, on, pname, 'option', p, { value: lit && lit.length <= 40 ? lit : null });
  }
}

function handleClassHeritage(node) {
  const ext = node.heritageClauses?.find(h => h.token === ts.SyntaxKind.ExtendsKeyword);
  if (!ext || !ext.types[0]) return;
  const bt = ext.types[0].expression;
  let sym = checker.getSymbolAtLocation(ts.isPropertyAccessExpression(bt) ? bt.name : bt);
  sym = resolveAlias(sym);
  const decl = sym?.valueDeclaration || sym?.declarations?.[0];
  if (!decl) return;
  const origin = originOf(decl.getSourceFile().fileName);
  if (origin === 'local') return;
  record(origin, sym.name, '(extends)', 'subclass', node);
  // overrides: members of the subclass that exist on the base type
  let baseType; try { baseType = checker.getTypeAtLocation(ext.types[0]); } catch { return; }
  for (const m of node.members) {
    if (!m.name || ts.isConstructorDeclaration(m)) continue;
    const isMethod = ts.isMethodDeclaration(m) || ts.isGetAccessorDeclaration(m) || ts.isSetAccessorDeclaration(m);
    const mn = m.name.getText(curSf);
    let bp = null; try { bp = checker.getPropertyOfType(baseType, mn); } catch { }
    if (!bp) continue;
    const bd = bp.valueDeclaration || bp.declarations?.[0];
    if (!bd) continue;
    const bo = originOf(bd.getSourceFile().fileName);
    if (bo === 'local') continue;
    if (isMethod) record(bo, threeOwner(ownerOf(bd).name), mn, 'override', m);
    else if (m.initializer) record(bo, threeOwner(ownerOf(bd).name), mn, symKind(bp) === 'method' ? 'method' : 'property', m, { access: 'set' }); // field re-declared with an initializer = assignment
  }
}

const CSS_FEATURES = [
  ['@keyframes', /@keyframes\b/g], ['@media', /@media\b/g], ['@font-face', /@font-face\b/g], ['@import', /@import\b/g], ['@supports', /@supports\b/g],
  ['!important', /!important\b/g], ['var()', /\bvar\(\s*--/g], ['calc()', /\bcalc\(/g], ['min()/max()/clamp()', /\b(?:min|max|clamp)\(/g],
  ['linear-gradient()', /(?<!-)\blinear-gradient\(/g], ['radial-gradient()', /(?<!-)\bradial-gradient\(/g], ['conic-gradient()', /\bconic-gradient\(/g],
  ['repeating-*-gradient()', /\brepeating-(?:linear|radial|conic)-gradient\(/g], ['color-mix()', /\bcolor-mix\(/g], ['hsl()/hsla()', /\bhsla?\(/g],
  ['rgb()/rgba()', /\brgba?\(/g], ['url()', /\burl\(/g], ['cubic-bezier()', /\bcubic-bezier\(/g], ['steps()', /\bsteps\(/g],
  ['repeat() (grid)', /\brepeat\(/g], ['minmax()', /\bminmax\(/g], ['drop-shadow()', /\bdrop-shadow\(/g], ['blur()', /\bblur\(/g],
  ['translate*()', /\btranslate(?:X|Y|Z|3d)?\(/g], ['rotate*()', /\brotate(?:X|Y|Z)?\(/g], ['scale*()', /\bscale(?:X|Y)?\(/g],
  [':hover', /:hover\b/g], [':active', /:active\b/g], [':focus', /:focus\b(?!-)/g], [':focus-visible', /:focus-visible\b/g], [':focus-within', /:focus-within/g],
  [':disabled', /:disabled\b/g], [':checked', /:checked\b/g], [':first-child', /:first-child/g], [':last-child', /:last-child/g],
  [':nth-child()', /:nth-child\(/g], [':nth-of-type()', /:nth-of-type\(/g], [':not()', /:not\(/g], [':is()', /:is\(/g], [':where()', /:where\(/g],
  [':has()', /:has\(/g], ['::before', /::?before\b/g], ['::after', /::?after\b/g], ['::placeholder', /::placeholder/g],
  ['::-webkit-scrollbar', /::-webkit-scrollbar/g], [':root', /:root\b/g], [':empty', /:empty\b/g], ['::selection', /::selection/g],
  ['attribute selector [x]', /\[[a-z-]+(?:[~|^$*]?=[^\]]+)?\](?=[^{}]*\{)/g], ['sibling combinators + ~', /[a-z0-9)\]]\s*[+~]\s*[.#a-z](?=[^{}]*\{)/g],
  ['child combinator >', /[a-z0-9)\]*]\s*>\s*[.#a-z*](?=[^{}]*\{)/g],
];
let CSS_PROPS = null; // kebab-case property names from lib.dom CSSStyleDeclaration

function kebab(s) { return s.replace(/^webkit/, '-webkit-').replace(/^moz/, '-moz-').replace(/[A-Z]/g, c => '-' + c.toLowerCase()); }

function initCssProps() {
  if (CSS_PROPS) return;
  CSS_PROPS = new Set();
  const s = globalSymbol('CSSStyleDeclaration');
  for (const d of s?.declarations ?? []) if (ts.isInterfaceDeclaration(d)) for (const m of d.members) if (m.name && ts.isPropertySignature(m)) { const n = m.name.getText(); if (!/^(length|parentRule|cssText|cssFloat)$/.test(n) && !/^["']/.test(n)) CSS_PROPS.add(kebab(n)); }
  CSS_PROPS.add('float');
}

function scanCss(text, node, fromFile) {
  // declarations "prop: value" in CSS-ish text
  const re = /(?:^|[;{\s"'`(])(--[\w-]+|-?[a-z][a-z-]*)\s*:\s*([^;{}"'`]*)(?=;|}|"|'|`|$)/gm;
  let m, hits = [];
  while ((m = re.exec(text))) {
    const p = m[1];
    if (!fromFile && (p.length <= 2 || (/:/.test(m[2]) && !/url\(|data:/.test(m[2])))) continue; // 'd:lever:base' cache keys, not CSS
    if (p.startsWith('--') || CSS_PROPS.has(p) || (p.startsWith('-webkit-') && CSS_PROPS.has(p))) hits.push(p);
  }
  if (!fromFile && hits.filter(h => !h.startsWith('--')).length < 1) return;
  const where = fromFile ?? (() => { const { line } = curSf.getLineAndCharacterOfPosition(node.getStart(curSf)); return `${currentGame}/${curRel}:${line + 1}`; })();
  const role = fromFile ? 'game' : roleOf(curRel);
  for (const h of hits) {
    const key = h.startsWith('--') ? '--* (custom property)' : h;
    let e = cssText.get(key); if (!e) { e = { counts: {}, roles: { game: 0, dev: 0, viewer: 0 }, example: null }; cssText.set(key, e); }
    e.counts[currentGame] = (e.counts[currentGame] || 0) + 1; e.roles[role]++; if (!e.example || (role === 'game' && e.exampleRole !== 'game')) { e.example = where; e.exampleRole = role; }
  }
  for (const [name, fre] of CSS_FEATURES) {
    fre.lastIndex = 0; const n = (text.match(fre) || []).length; if (!n) continue;
    let e = cssFeatures.get(name); if (!e) { e = { counts: {}, roles: { game: 0, dev: 0, viewer: 0 }, example: null }; cssFeatures.set(name, e); }
    e.counts[currentGame] = (e.counts[currentGame] || 0) + n; e.roles[role] += n; if (!e.example) e.example = where;
  }
}

function addBuild(feature, detail, node, game, rel, role) {
  let where = null;
  if (node && curSf) { const { line } = curSf.getLineAndCharacterOfPosition(node.getStart(curSf)); where = `${game}/${rel}:${line + 1}`; }
  build.push({ feature, detail, game, where: where ?? `${game}/${rel}`, role: role ?? (rel ? roleOf(rel) : 'game') });
}

function visit(node) {
  switch (node.kind) {
    case ts.SyntaxKind.PropertyAccessExpression: {
      const sym = checker.getSymbolAtLocation(node.name);
      if (sym) useSymbol(sym, node, node.name, node.expression);
      else {
        let t; try { t = checker.getTypeAtLocation(node.expression); } catch { }
        if (t && (t.flags & ts.TypeFlags.Any)) untyped[currentGame] = (untyped[currentGame] || 0) + 1;
      }
      if (node.expression.kind === ts.SyntaxKind.MetaProperty) addBuild('import.meta.' + node.name.text, null, node, currentGame, curRel);
      break;
    }
    case ts.SyntaxKind.ElementAccessExpression: {
      if (literalOf(node.argumentExpression) != null) { const sym = checker.getSymbolAtLocation(node.argumentExpression); if (sym) useSymbol(sym, node, node.argumentExpression, node.expression); }
      break;
    }
    case ts.SyntaxKind.QualifiedName: {
      const sym = checker.getSymbolAtLocation(node.right); if (sym) useSymbol(sym, node, node.right, null);
      break;
    }
    case ts.SyntaxKind.Identifier: {
      const p = node.parent;
      if (!p) break;
      if ((ts.isPropertyAccessExpression(p) && p.name === node) || (ts.isQualifiedName(p) && p.right === node)) break;
      if (p.name === node && !ts.isShorthandPropertyAssignment(p)) break; // declaration names, property assignments
      if (ts.isShorthandPropertyAssignment(p)) break;
      if (ts.isImportSpecifier(p) || ts.isImportClause(p) || ts.isNamespaceImport(p) || ts.isExportSpecifier(p)) break;
      if (ts.isPropertyAccessExpression(p) && p.expression === node) { // `THREE` in THREE.x, `document` in document.x
        const s = resolveAlias(checker.getSymbolAtLocation(node)); if (s && (s.flags & ts.SymbolFlags.Module)) break;
      }
      if (ts.isQualifiedName(p) && p.left === node) { const s = resolveAlias(checker.getSymbolAtLocation(node)); if (s && (s.flags & ts.SymbolFlags.Module)) break; }
      if (ts.isLabeledStatement(p) || ts.isBreakOrContinueStatement(p)) break;
      if (ts.isNewExpression(p) && p.expression === node) { /* counted as type ref + ctor */ }
      const sym = checker.getSymbolAtLocation(node);
      if (sym) useSymbol(sym, node, node, null);
      break;
    }
    case ts.SyntaxKind.NewExpression: handleNew(node); break;
    case ts.SyntaxKind.ObjectLiteralExpression: handleObjectLiteral(node); break;
    case ts.SyntaxKind.ClassDeclaration: case ts.SyntaxKind.ClassExpression: handleClassHeritage(node); break;
    case ts.SyntaxKind.ImportDeclaration: {
      const spec = node.moduleSpecifier.text;
      if (spec.startsWith('.') || spec.startsWith('/')) {
        if (/\?(url|raw|inline|worker|sharedworker)$/.test(spec)) addBuild('import ?' + spec.split('?')[1], spec, node, currentGame, curRel);
        else if (/\.(css|scss|less)$/.test(spec)) addBuild('CSS import', spec, node, currentGame, curRel);
        else if (/\.(json)$/.test(spec)) addBuild('JSON import', spec, node, currentGame, curRel);
        else if (/\.(png|jpe?g|svg|webp|gif|wav|mp3|ogg|glb|gltf|ttf|woff2?)$/.test(spec)) addBuild('asset import', spec, node, currentGame, curRel);
      } else if (spec !== 'three' && !spec.startsWith('three/')) addBuild('npm import', spec, node, currentGame, curRel);
      else if (spec.startsWith('three/')) addBuild('three addon import', spec, node, currentGame, curRel);
      break;
    }
    case ts.SyntaxKind.CallExpression: {
      if (node.expression.kind === ts.SyntaxKind.ImportKeyword) addBuild('dynamic import()', literalOf(node.arguments[0]) ?? '(expr)', node, currentGame, curRel);
      break;
    }
    case ts.SyntaxKind.StringLiteral: case ts.SyntaxKind.NoSubstitutionTemplateLiteral: case ts.SyntaxKind.TemplateExpression: {
      const text = ts.isTemplateExpression(node) ? node.head.text + node.templateSpans.map(s => ' ' + s.literal.text).join('') : node.text;
      if (text.includes('#include <')) for (const m of text.matchAll(/#include\s+<(\w+)>/g)) { const e = shaderIncludes.get(m[1]) || { counts: {}, total: 0 }; e.counts[currentGame] = (e.counts[currentGame] || 0) + 1; e.total++; shaderIncludes.set(m[1], e); }
      if (text.length > 6 && text.includes(':') && !/gl_|#include|void main|uniform |varying |vec[234]\b/.test(text)) scanCss(text, node, null);
      if (ts.isTemplateExpression(node)) { ts.forEachChild(node, visit); return; }
      break;
    }
  }
  ts.forEachChild(node, visit);
}

function surveyGame(game) {
  const dir = path.join(GAMES_DIR, game);
  const cfgPath = path.join(dir, 'tsconfig.json');
  const cfg = ts.readConfigFile(cfgPath, ts.sys.readFile);
  const parsed = ts.parseJsonConfigFileContent(cfg.config, ts.sys, dir);
  program = ts.createProgram(parsed.fileNames, parsed.options);
  checker = program.getTypeChecker();
  currentGame = game;
  ancestorsOf.clear(); normCache.clear();
  initCssProps();
  const st = { files: 0, lines: 0, byRole: { game: 0, dev: 0, viewer: 0 }, diagnostics: 0 };
  for (const sf of program.getSourceFiles()) {
    if (sf.isDeclarationFile) continue;
    const rel = path.relative(dir, sf.fileName);
    if (rel.startsWith('..') || rel.includes('node_modules')) continue;
    curSf = sf; curRel = rel;
    st.files++; const lines = sf.getLineStarts().length; st.lines += lines; st.byRole[roleOf(rel)] += lines;
    visit(sf);
  }
  // CSS files, non-TS sources in src/, html entries, scripts
  curSf = null;
  for (const f of walkFiles(path.join(dir, 'src'), p => !p.endsWith('.ts'))) {
    const rel = path.relative(dir, f);
    if (f.endsWith('.css')) { const txt = fs.readFileSync(f, 'utf8'); curRel = rel; scanCss(txt, null, `${game}/${rel}`); addBuild('CSS file', rel, null, game, rel); }
    else if (/\.(mjs|js|cjs)$/.test(f)) {
      const txt = fs.readFileSync(f, 'utf8');
      const mods = [...txt.matchAll(/from\s+['"]([^'"]+)['"]/g)].map(m => m[1]).filter(s => !s.startsWith('.'));
      addBuild('Node-only script in src/', `${rel} (imports: ${mods.join(', ') || 'none'})`, null, game, rel, roleOf(rel));
    } else addBuild('non-TS file in src/', rel, null, game, rel);
  }
  for (const h of fs.readdirSync(dir).filter(f => f.endsWith('.html'))) {
    const txt = fs.readFileSync(path.join(dir, h), 'utf8');
    const ext = [...txt.matchAll(/<link[^>]+href="(https?:[^"]+)"/g)].map(m => m[1].replace(/\?.*$/, ''));
    for (const e of ext) addBuild('HTML <link> to external resource', `${h}: ${e}`, null, game, h, h === 'index.html' ? 'game' : 'dev');
    const styles = [...txt.matchAll(/<style>([\s\S]*?)<\/style>/g)];
    if (styles.length) { curRel = h; const total = styles.reduce((a, m) => a + m[1].length, 0); addBuild('HTML inline <style>', `${h} (${total} chars)`, null, game, h, h === 'index.html' ? 'game' : 'dev'); if (h === 'index.html') for (const s of styles) scanCss(s[1], null, `${game}/${h}`); }
    const scripts = [...txt.matchAll(/<script[^>]*src="([^"]+)"/g)].map(m => m[1]);
    if (scripts.length) addBuild('HTML entry script', `${h}: ${scripts.join(', ')}`, null, game, h, h === 'index.html' ? 'game' : 'dev');
  }
  const scriptsDir = path.join(dir, 'scripts');
  if (fs.existsSync(scriptsDir)) for (const f of walkFiles(scriptsDir, p => /\.(mjs|js|cjs|ts)$/.test(p))) {
    const txt = fs.readFileSync(f, 'utf8');
    const mods = [...new Set([...txt.matchAll(/(?:from\s+|import\()['"]([^'"]+)['"]/g)].map(m => m[1]).filter(s => !s.startsWith('.')))];
    build.push({ feature: 'scripts/ (excluded)', detail: `${path.relative(dir, f)} (imports: ${mods.join(', ') || 'none'})`, game, where: `${game}/${path.relative(dir, f)}`, role: 'tool' });
  }
  const diags = ts.getPreEmitDiagnostics(program).filter(d => d.category === ts.DiagnosticCategory.Error);
  st.diagnostics = diags.length;
  gameStats[game] = st;
  console.error(`${game}: ${st.files} files, ${st.lines} lines, ${diags.length} type errors`);
}

// ════════════════════════════════════════════════════════════════════════════════════════════════════════════
// 3. Engine lookup
// ════════════════════════════════════════════════════════════════════════════════════════════════════════════

const AREA_ROOTS = {
  'three-core': ['Three/'],
  'three-addons': ['Three/'],
  dom: ['Dom/', 'Three/', 'Graphics/Canvas/'],
  css: ['Dom/'],
  globals: ['Dom/', 'Three/', 'WebAudio/', 'Graphics/Canvas/'],
  canvas2d: ['Graphics/Canvas/', 'Dom/', 'Three/'],
  webaudio: ['WebAudio/', 'Dom/', 'Three/'],
};
// TS name → C# type names to try first
const ALIASES = {
  CanvasRenderingContext2D: ['Canvas2D'], OffscreenCanvasRenderingContext2D: ['Canvas2D', 'OffscreenCanvas'], OffscreenCanvas: ['OffscreenCanvas', 'Canvas2D'],
  '(global)': ['DOM', 'THREE', 'Window'], Window: ['Window', 'DOM', 'THREE'], THREE: ['THREE'],
  Console: ['JsConsole'], Performance: ['JsPerformance'],
  IUniform: ['Uniform'], WebGLProgramParametersWithUniforms: ['ShaderObject'], WebGLProgramParameters: ['ShaderObject'], WebGLInfo: ['RendererInfo'],
  ShaderChunk: ['ShaderChunkSource'], Worker: ['JsWorker'], MessageEvent: ['JsMessageEvent'], DedicatedWorkerGlobalScope: ['JsWorkerScope'],
  Image: ['HTMLImageElement'], Path2D: ['CanvasPath'], RenderTarget: ['WebGLRenderTarget'], RenderTargetOptions: ['RenderTargetOptions', 'WebGLRenderTarget'],
};
/** Semantic differences seen by reading the C# source (not derivable from names/arity). */
const KNOWN_NOTES = {
  'Worker.constructor': 'C# JsWorker(Action<JsWorkerScope> main, name): the worker body is a C# delegate, not a module URL; tsnet must compile the worker module and pass its entry point',
  'Worker': 'C# name is JsWorker (WebAudio/JsWorker.cs)',
  'MessageEvent': 'C# name is JsMessageEvent (data only)',
  'ShaderChunk': 'C# ShaderChunkSource is internal; three code reads ShaderChunk.x to splice GLSL',
  'Keyframe': 'C# Dom.Css.Keyframe is the internal @keyframes rule class, unrelated to the Web Animations Keyframe dictionary',
};

function typeInRoots(t, roots) { return t.files.some(f => roots.some(r => f.startsWith(r))); }

function csTypes(name, roots) {
  const all = idx.types.get(name) || [];
  const inArea = all.filter(t => typeInRoots(t, roots));
  return { inArea, outside: all.filter(t => !inArea.includes(t)) };
}

function csMembers(type, name, seen = new Set()) {
  if (seen.has(type.full)) return [];
  seen.add(type.full);
  let res = [...(type.members.get(name) || [])].map(m => ({ ...m, owner: type.full }));
  const ex = idx.ext.get(type.name)?.get(name); if (ex) res.push(...ex.map(m => ({ ...m, owner: m.ext })));
  if (name === '.ctor') return res;
  for (const b of type.bases) for (const bt of idx.types.get(b) || []) res.push(...csMembers(bt, name, seen));
  return res;
}

function candidateOwners(e, via) {
  const out = [];
  let stage = 'owner';
  const add = (n) => { if (!n) return; for (const a of ALIASES[n] || []) if (!out.includes(a)) { out.push(a); via?.set(a, stage); } if (!out.includes(n)) { out.push(n); via?.set(n, stage); } };
  let o = e.owner;
  if (/(Parameters|Properties|Options)$/.test(o) && (e.area === 'three-core' || e.area === 'three-addons')) { add(o); add(o.replace(/(Parameters|Properties|Options)$/, '')); }
  else add(o);
  if (CANVAS_MIXINS.has(o)) add('Canvas2D');
  if (/^(WindowOrWorkerGlobalScope|AnimationFrameProvider|WindowEventHandlers|WindowLocalStorage|WindowSessionStorage)$/.test(o)) { add('Window'); add('DOM'); add('THREE'); }
  stage = 'receiver';
  for (const r of Object.keys(e.receivers || {})) add(r);
  stage = 'ancestor';
  for (const a of e.tsAncestors || []) add(a);
  return out;
}

const SEMANTIC_RE = /(accepted and ignored|silently ignored|are accepted|not supported|unsupported|\bstub\b|approximat\w*|\bTODO\b|not implemented|placeholder|does nothing|always returns|\bsubset\b|simplified|only supports|not yet|ignored\))/i;

function lookup(e) {
  const roots = AREA_ROOTS[e.area];
  if (!roots) return { status: 'n/a' };
  if (e.kind === 'ctor-value') {
    const t = csTypes(e.member, roots).inArea[0] || (ALIASES[e.member] || []).map(n => csTypes(n, roots).inArea[0]).find(Boolean);
    return t ? { status: 'present-but-incompatible', csharp: t.full, notes: [`constructor read as a value (window.${e.member}); C# types are not first-class: tsnet must lower \`new AC()\` to \`new ${t.name}()\` or pass a factory`] }
             : { status: 'missing', typeMissing: true, notes: [`no C# type ${e.member}`] };
  }
  if (e.kind === 'type' || e.kind === 'type-alias') {
    for (const n of candidateOwners({ ...e, tsAncestors: [], receivers: {} })) {
      const { inArea } = csTypes(n, roots);
      if (inArea.length) {
        const t = inArea[0];
        const r = { status: t.vis === 'public' ? 'present' : 'present-but-incompatible', csharp: t.full, notes: t.vis === 'public' ? [] : ['C# type is not public'], file: `${t.files[0]}` };
        if (t.name !== e.owner.replace(/(Parameters|Properties|Options)$/, '') && t.name !== e.owner) { r.renamedTo = t.name; r.notes.push(`C# name differs: ${e.owner} → ${t.name} (tsnet type map)`); }
        return r;
      }
    }
    const { outside } = csTypes(e.owner, roots);
    return { status: 'missing', notes: outside.length ? [`a C# type with this name exists outside the area: ${outside[0].full} (${outside[0].files[0]}), different API`] : [] };
  }
  const memberName = e.kind === 'ctor' ? '.ctor' : e.kind === 'subclass' ? null : e.kind === 'index' ? e.member.replace(/\[key\]$/, '') : e.member;
  if (e.owner.includes('.') && !ALIASES[e.owner]) return lookupPath(e, roots, memberName);
  const primary = candidateOwners({ ...e, tsAncestors: [], receivers: {} });
  const via = new Map();
  const owners = e.kind === 'ctor' ? primary : candidateOwners(e, via);
  const ownerConcrete = (e.area === 'three-core' || e.area === 'three-addons') ? !!threeDecl(e.owner) && ts.isClassDeclaration(threeDecl(e.owner)) : isConcreteDom(globalSymbol(e.owner));
  const primaryExists = primary.some(n => csTypes(n, roots).inArea.length);
  const receiverExists = owners.some(n => via.get(n) === 'receiver' && csTypes(n, roots).inArea.length);
  let typeFound = null;
  for (const n of owners) {
    // a concrete TS type with no C# counterpart (e.g. Path2D, IDBRequest) is missing even if a TS ancestor's C# type has the member
    if (via.get(n) === 'ancestor' && ownerConcrete && !primaryExists && !receiverExists) break;
    const { inArea } = csTypes(n, roots);
    for (const t of inArea) {
      if (primary.includes(n)) typeFound = typeFound || t;
      if (e.kind === 'subclass') {
        return { status: t.static || t.kind === 'struct' ? 'present-but-incompatible' : 'present', csharp: t.full, notes: t.static ? ['C# type is static'] : t.kind === 'struct' ? ['C# type is a struct'] : [], file: t.files[0] };
      }
      let ms = csMembers(t, memberName);
      if (e.kind === 'ctor' && !ms.length && !t.static && t.kind !== 'interface') ms = [{ name: '.ctor', kind: 'ctor', vis: 'public', min: 0, max: 0, owner: t.full, implicit: true, file: t.files[0] }];
      if (e.kind === 'index' && memberName === '') { ms = csMembers(t, '[]'); if (!ms.length) continue; return { status: 'present', csharp: `${t.full}[]`, file: `${ms[0].file}:${ms[0].line}`, notes: [] }; }
      if (!ms.length) continue;
      if (e.kind === 'ctor' && t.name !== e.owner) { const r = judge(e, ms, t); r.renamedTo = t.name; r.notes.push(`C# name differs: ${e.owner} → ${t.name}`); return r; }
      if (e.kind === 'index') {
        const ok = ms.some(m => /dynamic|Dictionary|ExpandoObject|Uniforms|\[\]|JsObject/.test(m.type || '') || m.kind === 'indexer');
        const m0 = ms[0];
        return { status: ok ? 'present' : 'present-but-incompatible', csharp: `${m0.owner}.${m0.name}`, file: `${m0.file}:${m0.line ?? ''}`, notes: ok ? [`C# ${m0.name}: ${m0.type ?? m0.kind}`] : [`indexed with a string key in TS; C# ${m0.name} is ${m0.type ?? m0.kind}`] };
      }
      return judge(e, ms, t);
    }
  }
  const notes = [];
  if (!typeFound) {
    const { outside } = csTypes(e.owner, roots);
    const anc = owners.filter(n => !primary.includes(n) && csTypes(n, roots).inArea.length);
    notes.push(outside.length ? `type ${e.owner} only exists outside the area (${outside[0].files[0]})` : `no C# type ${primary.slice(0, 3).join(' / ')}${anc.length ? ` (nor on ${anc.slice(0, 3).join(', ')})` : ''}`);
    return { status: 'missing', typeMissing: true, notes };
  }
  if (e.kind === 'option') {
    // options parsed from an `object? parameters` by name (switch on property names) — look for the key as a string literal
    const strs = typeFound.files.map(f => idx.strings.get(f)).filter(Boolean);
    if (strs.some(set => set.has(e.member))) return { status: 'present', csharp: typeFound.full, notes: ['read by name from the options object'], file: typeFound.files[0] };
    const ctors = csMembers(typeFound, '.ctor');
    if (ctors.some(c => c.max >= 1)) return { status: 'missing', csharp: typeFound.full, notes: [`${typeFound.name} takes an options object but never reads '${e.member}' (silently ignored)`] };
  }
  return { status: 'missing', csharp: typeFound.full, notes: [`${typeFound.full} has no member '${e.member}'`] };
}

/** Owners that are a property path (`WebGLInfo.render`, `ShaderPass.uniforms[key]`): resolve the C# member's type. */
function lookupPath(e, roots, memberName) {
  const segs = e.owner.replace(/\[key\]/g, '.[key]').replace(/\(\)/g, '').split('.');
  let types = candidateOwners({ ...e, owner: segs[0], tsAncestors: e.tsAncestors, receivers: {} }).flatMap(n => csTypes(n, roots).inArea);
  if (!types.length) return { status: 'missing', typeMissing: true, notes: [`no C# type ${segs[0]}`] };
  const path0 = [types[0].full];
  for (const seg of [...segs.slice(1), memberName]) {
    if (seg === '[key]' || seg == null) continue;
    let found = null;
    for (const t of types) { const ms = csMembers(t, seg).filter(m => m.vis === 'public'); if (ms.length) { found = ms[0]; break; } }
    if (!found) return { status: 'missing', notes: [`${path0.join('.')} has no member '${seg}'`] };
    path0.push(seg);
    const tn = (found.kind === 'method' ? (found.ret || '') : (found.type || '')).replace(/\?$/, '');
    if (tn.startsWith('(')) { // C# tuple: (double width, double height)
      const next = segs[segs.indexOf(seg) + 1] ?? memberName;
      const ok = next == null || new RegExp(`\\b${next}\\)?[,)]`).test(tn.replace(/\s+/g, ' ').replace(/(\w)(\w*)(?=[,)])/g, '$1$2'));
      return { status: ok || tn.includes(next) ? 'present' : 'present-but-incompatible', csharp: path0.join('.') + (next && next !== seg ? '.' + next : ''), notes: [`C# tuple ${tn}`], file: `${found.file}:${found.line}` };
    }
    if (/^(dynamic|object|ExpandoObject|Dictionary<|IDictionary<|Uniforms\b|JsObject)/.test(tn)) return { status: 'present', csharp: path0.join('.'), notes: [`via C# ${tn || found.kind} (dynamic)`], file: `${found.file}:${found.line}` };
    const simple = tn.replace(/<.*$/, '').replace(/\[\]$/, '').split('.').pop();
    types = idx.types.get(simple) || [];
    if (!types.length) return { status: seg === memberName ? 'present' : 'present-but-incompatible', csharp: path0.join('.'), notes: [`C# ${seg}: ${tn}`] };
  }
  return { status: 'present', csharp: path0.join('.'), notes: [] };
}

function judge(e, ms, t) {
  const notes = [];
  const pub = ms.filter(m => m.vis === 'public');
  const m0 = pub[0] || ms[0];
  let status = 'present';
  if (!pub.length) { status = 'present-but-incompatible'; notes.push('C# member is not public'); }
  const sets = (e.access.set || 0) + (e.access.getset || 0) + (e.kind === 'option' ? e.total : 0);
  const calls = (e.access.call || 0) + (e.access.new || 0);
  const isMethodish = pub.some(m => m.kind === 'method' || m.kind === 'ctor');
  const isProp = pub.some(m => m.kind === 'property' || m.kind === 'field' || m.kind === 'event');
  if (calls && e.kind !== 'ctor' && !isMethodish && isProp) {
    const dlg = pub.some(m => /^(Action|Func|Delegate|\w*Callback|\w*Handler|EventHandler)/.test(m.type || '') || m.kind === 'event');
    if (!dlg) { status = 'present-but-incompatible'; notes.push(`called as a method in TS; C# ${m0.kind} ${m0.type ?? ''}`.trim()); }
  }
  if (!calls && (e.access.get || sets) && isMethodish && !isProp && e.kind !== 'override' && e.kind !== 'option') {
    // TS property read/written, C# only has a method of that name: e.g. TS getter vs C# method
    if (e.kind === 'property' || e.kind === 'global') { status = 'present-but-incompatible'; notes.push('TS property; C# declares a method'); }
  }
  if (sets && isProp && e.kind !== 'override') {
    const w = pub.some(m => m.kind === 'event' || m.writable);
    if (!w) { status = 'present-but-incompatible'; notes.push('assigned in TS; C# member is read-only'); }
  }
  if (e.kind === 'override') {
    const v = pub.some(m => m.virt);
    if (!v) { status = 'present-but-incompatible'; notes.push('overridden in a TS subclass; C# member is not virtual/abstract'); }
  }
  // arity
  const argCounts = Object.keys(e.args).filter(k => k !== 'spread').map(Number);
  const callables = pub.filter(m => m.kind === 'method' || m.kind === 'ctor');
  if (argCounts.length && callables.length) {
    const bad = argCounts.filter(n => !callables.some(m => n >= m.min && n <= m.max));
    if (bad.length) {
      status = 'present-but-incompatible';
      const sigs = [...new Set(callables.map(m => m.max === Infinity ? `${m.min}+` : m.min === m.max ? `${m.min}` : `${m.min}-${m.max}`))].join(', ');
      notes.push(`TS passes ${bad.join('/')} arg(s); C# overloads take ${sigs}`);
    }
  }
  // semantic hints
  for (const m of pub.slice(0, 4)) {
    if (m.throws) notes.push(`C# body throws ${m.throws}`);
    else if (m.emptyBody && m.kind === 'method' && !m.virt) notes.push('C# method body is empty (no-op)');
    else if (m.constant != null && m.kind === 'property' && !/^is[A-Z]/.test(m.name)) notes.push(`C# always returns ${m.constant}`);
    else if (m.constant != null && m.kind === 'method') notes.push(`C# returns constant ${m.constant}`);
    if (m.doc && SEMANTIC_RE.test(m.doc)) notes.push('doc: ' + m.doc.slice(0, 160));
  }
  if (m0.implicit) notes.push('implicit default constructor');
  return { status, csharp: `${m0.owner}.${m0.name === '.ctor' ? t.name : m0.name}`, file: `${m0.file}:${m0.line ?? ''}`, notes: [...new Set(notes)] };
}

function engineHasString(area, s, ci = false) {
  const roots = area === 'all' ? [''] : AREA_ROOTS[area] || [''];
  if (ci && !idx.stringsLower) { idx.stringsLower = new Map(); for (const [f, set] of idx.strings) idx.stringsLower.set(f, new Set([...set].map(x => x.toLowerCase()))); }
  const src = ci ? idx.stringsLower : idx.strings;
  const q = ci ? s.toLowerCase() : s;
  for (const [f, set] of src) if (roots.some(r => f.startsWith(r)) && set.has(q)) return true;
  return false;
}

// ════════════════════════════════════════════════════════════════════════════════════════════════════════════
// 4. Run
// ════════════════════════════════════════════════════════════════════════════════════════════════════════════

console.error('indexing C#…');
const idx = buildCsIndex();
console.error(`C#: ${idx.fileCount} files, ${idx.types.size} type names`);
if (arg('--dump-cs')) { // debug: print the indexed members of C# types, e.g. --dump-cs Canvas2D,Vector3
  for (const n of arg('--dump-cs').split(',')) for (const t of idx.types.get(n) || []) {
    console.log(`${t.full} (${t.kind}, ${t.vis}${t.static ? ', static' : ''}) : ${t.bases.join(', ')}  [${t.files.join(', ')}]`);
    for (const [mn, ms] of t.members) for (const m of ms) console.log(`  ${m.vis.padEnd(8)} ${m.kind.padEnd(8)} ${mn}${m.min != null ? `(${m.min}..${m.max})` : ''}${m.writable === false ? ' ro' : ''}${m.virt ? ' virtual' : ''} ${m.type ?? m.ret ?? ''}`);
  }
  process.exit(0);
}
for (const g of GAMES) surveyGame(g);

// TS ancestors for each owner (collected per program; recompute with the last checker — lib.dom/three are identical)
for (const e of usage.values()) {
  if (e.area === 'es' || e.area === 'build' || e.area === 'node' || e.area === 'npm') continue;
  const s = globalSymbol(e.owner);
  if (e.area === 'three-core' || e.area === 'three-addons') {
    // three classes: ancestors by walking the class declarations
    e.tsAncestors = threeAncestors(e.owner);
  } else e.tsAncestors = s ? domAncestors(e.owner, s) : [];
}

function threeAncestors(name) {
  // find the class/interface in @types/three by name via the program
  const out = [];
  let cur = name; const seen = new Set();
  for (let k = 0; k < 10 && cur; k++) {
    seen.add(cur);
    const decl = threeDecl(cur);
    if (!decl || !decl.heritageClauses) break;
    const ext = decl.heritageClauses.find(h => h.token === ts.SyntaxKind.ExtendsKeyword);
    const n = ext?.types[0]?.expression?.getText();
    if (!n || seen.has(n)) break;
    out.push(n.replace(/^THREE\./, '')); cur = n.replace(/^THREE\./, '');
  }
  return out;
}
function threeDecl(name) {
  if (!threeDeclCache) {
    threeDeclCache = new Map();
    for (const sf of program.getSourceFiles()) {
      if (!/@types\/three\//.test(sf.fileName)) continue;
      for (const st of sf.statements) if ((ts.isClassDeclaration(st) || ts.isInterfaceDeclaration(st)) && st.name && !threeDeclCache.has(st.name.text)) threeDeclCache.set(st.name.text, st);
    }
  }
  return threeDeclCache.get(name);
}

const VALUE_CHECK = new RegExp('^(' + [
  'EventTarget\\.(add|remove)EventListener', 'Document\\.createElement', '(HTMLCanvasElement|OffscreenCanvas)\\.getContext',
  'CanvasRenderingContext2D\\.(globalCompositeOperation|textAlign|textBaseline|lineCap|lineJoin|direction|imageSmoothingQuality|fontKerning)',
  '(OscillatorNode|OscillatorOptions|BiquadFilterNode|BiquadFilterOptions)\\.type', 'PannerNode\\.(panningModel|distanceModel)', 'WaveShaperNode\\.oversample',
  'AudioContextOptions\\.latencyHint', 'Element\\.insertAdjacent(HTML|Element|Text)', 'HTML(Input|Button)Element\\.type',
  'CSSStyleDeclaration\\.(display|position|visibility|pointerEvents|cursor|overflow[XY]?|textAlign|whiteSpace|flexDirection|alignItems|justifyContent|userSelect|boxSizing|mixBlendMode|imageRendering|fontStyle|textTransform|borderStyle|flexWrap|alignSelf|objectFit|wordBreak|textOverflow|backgroundRepeat)',
  '(EffectTiming|KeyframeAnimationOptions)\\.(fill|easing|direction)', 'WebGLRendererParameters\\.powerPreference', 'ScrollIntoViewOptions\\.(block|behavior|inline)',
].join('|') + ')$');
const entries = [...usage.values()];
for (const e of entries) {
  e.engine = lookup(e);
  const kn = KNOWN_NOTES[e.key]; if (kn) { e.engine.notes = [...(e.engine.notes || []), kn]; if (e.key === 'Worker.constructor' && e.engine.status === 'present') e.engine.status = 'present-but-incompatible'; if (e.key === 'ShaderChunk' && e.engine.status === 'present') e.engine.status = 'present-but-incompatible'; }
  // literal values: does the engine source contain each enum-like literal?
  const vals = Object.keys(e.values).filter(v => /^[a-z][a-z0-9-]*$/i.test(v) && v.length < 30);
  if (vals.length && AREA_ROOTS[e.area] && e.kind !== 'type' && VALUE_CHECK.test(e.key)) {
    e.valuesMissing = vals.filter(v => !engineHasString('all', v));
  }
  e.gameUse = e.roles.game > 0;
  e.weight = e.total >= 20 ? 'heavy' : e.total >= 5 ? 'moderate' : 'rare';
  e.games = Object.keys(e.counts).length;
}

// CSS property support: engine property names (string literals in Dom/Css)
const engineCss = new Set();
for (const [f, set] of idx.strings) if (f.startsWith('Dom/Css/')) for (const s of set) if (/^-?-?[a-z][a-z-]*$/.test(s)) engineCss.add(s);
const cssIgnored = new Set([...fs.readFileSync(path.join(ENGINE, 'Dom/Css/Properties.cs'), 'utf8').matchAll(/\["([^"]+)"\]\s*=\s*""/g)].map(m => m[1]));
const cssRows = [];
const styleProps = entries.filter(e => e.area === 'css' && e.owner === 'CSSStyleDeclaration' && e.kind === 'property');
const allCssNames = new Set([...cssText.keys(), ...styleProps.map(e => kebab(e.member)).filter(n => CSS_PROPS.has(n))]);
for (const name of allCssNames) {
  const t = cssText.get(name);
  const sp = styleProps.find(e => kebab(e.member) === name && e.member !== 'cssText');
  const counts = {}; for (const g of GAMES) { const n = (t?.counts[g] || 0) + (sp?.counts[g] || 0); if (n) counts[g] = n; }
  const total = Object.values(counts).reduce((a, b) => a + b, 0);
  const supported = name.startsWith('--') ? engineCss.has('--') || [...engineCss].some(s => s.startsWith('--')) || engineHasString('css', 'var') : engineCss.has(name);
  cssRows.push({ property: name, counts, total, inCssText: t ? Object.values(t.counts).reduce((a, b) => a + b, 0) : 0, viaStyleObject: sp?.total || 0, gameUse: (t?.roles.game || 0) + (sp?.roles.game || 0) > 0, example: t?.example || sp?.examples.game || sp?.examples.dev || sp?.examples.viewer, engine: cssIgnored.has(name) ? 'accepted-but-ignored' : supported ? 'present' : 'missing' });
}
cssRows.sort((a, b) => b.total - a.total);
const FEATURE_PROBES = { 'repeating-*-gradient()': 'repeating-linear-gradient', 'min()/max()/clamp()': 'clamp', 'hsl()/hsla()': 'hsl', 'rgb()/rgba()': 'rgba',
  'translate*()': 'translateX', 'rotate*()': 'rotate', 'scale*()': 'scale', 'repeat() (grid)': 'repeat', 'var()': 'var', '::-webkit-scrollbar': '-webkit-scrollbar' };
const cssFeatRows = [...cssFeatures.entries()].map(([name, e]) => {
  const probe = FEATURE_PROBES[name] ?? name.replace(/[()]/g, '').replace(/^::?/, '').replace(/^@/, '').split(/[ /]/)[0].replace(/\*$/, '');
  let present = engineHasString('css', probe, true) || engineHasString('css', ':' + probe, true) || engineHasString('css', '@' + probe, true);
  if (name === '!important') present = engineHasString('css', 'important');
  if (name.startsWith('attribute') || name.includes('combinator')) present = null;
  return { feature: name, counts: e.counts, total: Object.values(e.counts).reduce((a, b) => a + b, 0), gameUse: e.roles.game > 0, example: e.example, engine: present == null ? 'unchecked' : present ? 'present' : 'missing', probe };
}).sort((a, b) => b.total - a.total);

const shaderRows = [...shaderIncludes.entries()].map(([chunk, e]) => {
  const present = [...idx.strings.entries()].some(([f, set]) => f.startsWith('Three/') && set.has(chunk)) || fs.readFileSync(path.join(ENGINE, 'Three/Renderers/ShaderChunks.g.cs'), 'utf8').includes(`"${chunk}"`);
  return { chunk, counts: e.counts, total: e.total, engine: present ? 'present' : 'missing' };
}).sort((a, b) => b.total - a.total);

// ── JSON ──
fs.mkdirSync(OUT, { recursive: true });
const AREAS = ['three-core', 'three-addons', 'dom', 'css', 'canvas2d', 'webaudio', 'globals'];
const json = {
  generated: new Date().toISOString(),
  tool: 'tools/tsnet-survey/survey.mjs',
  typescript: ts.version,
  games: gameStats,
  untypedPropertyAccesses: untyped,
  statusLegend: { present: 'C# member with the same name, compatible shape', 'present-but-incompatible': 'name exists but arity / read-only / visibility / kind differs', missing: 'no C# member (or type) with that name in the area', 'n/a': 'not an engine concern (ES built-ins = language core; vite/node/npm)' },
  members: entries.sort((a, b) => b.total - a.total).map(e => ({
    key: e.key, area: e.area, kind: e.kind, owner: e.owner, member: e.member,
    counts: e.counts, total: e.total, roles: e.roles, gameUse: e.gameUse, weight: e.weight,
    access: e.access, args: e.args, values: Object.keys(e.values).length ? e.values : undefined, receivers: Object.keys(e.receivers).length ? e.receivers : undefined,
    example: e.examples.game || e.examples.dev || e.examples.viewer, examples: e.examples,
    engine: e.engine, valuesMissingInEngine: e.valuesMissing?.length ? e.valuesMissing : undefined,
  })),
  css: { properties: cssRows, features: cssFeatRows },
  shaderChunkIncludes: shaderRows,
  build,
};
fs.writeFileSync(path.join(OUT, 'api-usage.json'), JSON.stringify(json, null, 1));
console.error('wrote', path.join(OUT, 'api-usage.json'), entries.length, 'members');

// ── Markdown ──
writeReport(json);

function pct(a, b) { return b ? (100 * a / b).toFixed(1) + '%' : '—'; }

function cov(list) {
  const r = { members: list.length, present: 0, incompatible: 0, missing: 0, uses: 0, usesPresent: 0, usesIncompatible: 0, usesMissing: 0 };
  for (const e of list) {
    r.uses += e.total;
    if (e.engine.status === 'present') { r.present++; r.usesPresent += e.total; }
    else if (e.engine.status === 'present-but-incompatible') { r.incompatible++; r.usesIncompatible += e.total; }
    else { r.missing++; r.usesMissing += e.total; }
  }
  return r;
}

function suggest(e) {
  const s = e.engine;
  const n = (s.notes || []).join(' ');
  if (e.kind === 'ctor-value') return `tsnet: lower \`const AC = window.${e.member} ?? …; new AC()\` to \`new ${e.member}()\``;
  if (/silently ignored/.test(n)) return `read '${e.member}' in the C# options parser, or document it as a no-op`;
  if (e.key === 'Worker.constructor') return 'tsnet: compile the worker module to a C# entry and emit `new JsWorker(Entry)`';
  if (/^(Animation|EffectTiming|Keyframe|KeyframeAnimationOptions)\b/.test(e.key) || /^Element\.(animate|getAnimations)$/.test(e.key)) return 'add Web Animations (Element.animate → Animation with cancel/finished/onfinish) on top of the CSS animation engine';
  if (/^IDB|indexedDB/.test(e.key)) return 'add an IndexedDB shim over Storage (one object store, put/get/delete, async callbacks)';
  if (/^URLSearchParams/.test(e.key)) return 'add URLSearchParams (parse location.search / command-line args)';
  if (s.status === 'present-but-incompatible') {
    if (/arg\(s\)/.test(n)) return `add the overload(s) matching TS arity (${n.match(/TS passes ([^;]+);/)?.[1]})`;
    if (/read-only/.test(n)) return 'add a setter (copy-into like three, or plain set)';
    if (/not virtual/.test(n)) return 'make the C# member virtual so compiled subclasses can override';
    if (/not public/.test(n)) return 'make the C# member public';
    if (/called as a method/.test(n)) return 'declare as a method (or delegate-typed property) in C#';
    if (/C# declares a method/.test(n)) return 'expose as a C# property (getter), or have tsnet map the access to the method call';
    return 'align signature';
  }
  if (s.typeMissing) {
    if (e.area === 'three-addons') return `port ${e.owner} from three/examples/jsm (or map to an existing engine feature)`;
    if (e.area === 'webaudio') return `add ${e.owner} to WebAudio/`;
    if (e.area === 'canvas2d') return `add ${e.owner} (canvas types live in Graphics/Canvas)`;
    if (e.kind === 'option') return `accept ${e.owner} as an options object/class`;
    return `add type ${e.owner}`;
  }
  if (e.kind === 'option') return `support '${e.member}' in the ${e.owner.replace(/Parameters$/, '')} options/initializer`;
  if (e.kind === 'ctor') return `add a public constructor to ${s.csharp ?? e.owner}`;
  if (e.kind === 'type') return `add type ${e.owner}`;
  return `add ${e.member} to ${s.csharp ?? e.owner}`;
}

function gameCounts(e) { return GAMES.map(g => e.counts[g] || 0).join(' / '); }
function esc(s) { return String(s ?? '').replace(/\|/g, '\\|').replace(/\n/g, ' '); }

function writeReport(J) {
  const L = [];
  const all = J.members;
  const scoped = all.filter(e => AREAS.includes(e.area) && e.kind !== 'type-alias');
  const aliases = all.filter(e => AREAS.includes(e.area) && e.kind === 'type-alias');
  const AREA_NAMES = { 'three-core': 'three core', 'three-addons': 'three addons (examples/jsm)', dom: 'DOM (+ events)', css: 'CSS (CSSStyleDeclaration & co.)', canvas2d: 'Canvas2D', webaudio: 'WebAudio', globals: 'browser globals' };
  L.push('# tsnet API coverage: what the TypeScript games call vs. what BdvEngine implements');
  L.push('');
  L.push(`Generated ${J.generated.slice(0, 10)} by \`node tools/tsnet-survey/survey.mjs\` (TypeScript ${J.typescript} compiler API + type checker; the C# side is a token-level index of \`src/BdvEngine/**/*.cs\`, no build). Machine-readable data: [api-usage.json](api-usage.json).`);
  L.push('');
  L.push('## Scope');
  L.push('');
  L.push('| game | TS files | lines | game / dev / viewer lines | type errors | untyped (`any`) property accesses |');
  L.push('|---|---:|---:|---|---:|---:|');
  for (const g of GAMES) { const s = J.games[g]; L.push(`| ${g} | ${s.files} | ${s.lines} | ${s.byRole.game} / ${s.byRole.dev} / ${s.byRole.viewer} | ${s.diagnostics} | ${J.untypedPropertyAccesses[g] || 0} |`); }
  L.push('');
  L.push('Every property access, call, `new`, identifier, qualified type name and object-literal key in `src/**/*.ts` is resolved to its declaring symbol; uses declared in `@types/three` (three core / `examples/jsm`), `lib.dom.d.ts`, `vite` or npm packages are counted. ES built-ins (`Math`, `Array`, `Map`, typed arrays…) are counted separately as language-core work. **Role**: `viewer` = `src/viewer/**`, `dev` = `src/ui/dev/**`, `debug.ts`, `devscene.ts`; everything else is `game`. **Weight**: heavy ≥ 20 uses, moderate 5–19, rare ≤ 4.');
  L.push('');
  L.push('**Keys.** `Owner.member` is the declaring type: three classes as in three (`Object3D.position`), lib.dom mixins folded into their host (`CanvasRect.fillRect` → `CanvasRenderingContext2D.fillRect`, `ElementCSSInlineStyle.style` → `HTMLElement.style`), members re-declared on many element types folded into the top declarer (`addEventListener` → `EventTarget`). `(global).x` is a bare global (`document`, `requestAnimationFrame`). `X.constructor` is `new X(…)`. `kind=option` is a key of an object literal typed by the API (`new MeshStandardMaterial({ roughness })` → `MeshStandardMaterialParameters.roughness`). `kind=override` is a method of a game class that overrides a member of an API base class (`class Foo extends Pass { render() }`).');
  L.push('');
  L.push('**Engine status.** *present*: a public C# member of that name exists on the mapped type (or its C# base chain / extension methods) and every arity the games use fits an overload. *present-but-incompatible*: the name exists, but an arity is not accepted, the TS code assigns a read-only member, the member is not public, it is a method in one language and a property in the other, or a TS subclass overrides a non-virtual member. *missing*: no such member/type in the area\'s folders (three → `Three/`, DOM/CSS → `Dom/` (+`Three/`, `Graphics/Canvas/`), Canvas2D → `Graphics/Canvas/`, WebAudio → `WebAudio/`). TS→C# type mapping: `CanvasRenderingContext2D` → `Canvas2D`; `(global)` → `DOM`, `THREE`, `Window`; `XxxParameters` → `Xxx`. Semantics are only checked where visible from the source: empty C# bodies, `NotImplemented/NotSupported` throws, constant-returning getters, and doc comments that say "ignored", "approximate", "stub" etc. — listed in the notes.');
  L.push('');
  // headlines
  {
    const c = cov(scoped); const cg = cov(scoped.filter(e => e.gameUse).map(e => ({ ...e, total: e.roles.game })));
    const gapsH = scoped.filter(e => e.engine.status !== 'present');
    const semN = scoped.filter(e => e.engine.status === 'present' && (e.engine.notes || []).some(n => !/^C# \w+: |^via C#|read by name/.test(n))).length;
    L.push('## Headlines');
    L.push('');
    L.push(`- ${c.members} distinct engine-relevant API members, ${c.uses} uses. **${pct(c.present, c.members)} of members and ${pct(c.usesPresent, c.uses)} of uses resolve to a same-named C# member with a compatible arity** (${pct(cg.usesPresent, cg.uses)} of game-code uses).`);
    L.push(`- ${gapsH.filter(e => e.engine.status === 'missing').length} members missing, ${gapsH.filter(e => e.engine.status !== 'missing').length} present-but-incompatible. Per area (uses): ` + AREAS.map(a => { const x = cov(scoped.filter(e => e.area === a)); return `${AREA_NAMES[a].split(' (')[0]} ${pct(x.usesPresent, x.uses)}`; }).join(', ') + '.');
    L.push(`- ${scoped.filter(e => e.engine.renamedTo).length} type/ctor entries need a tsnet type-name map (see *Type renames*); ${semN} present members carry a visible semantic caveat (no-op body, constant result, "accepted and ignored" doc).`);
    L.push(`- ES built-ins (language core, not counted): ${all.filter(e => e.area === 'es').length} members, ${all.filter(e => e.area === 'es').reduce((a, e) => a + e.total, 0)} uses. Untyped (\`any\`) property accesses the checker cannot attribute: ${GAMES.map(g => J.untypedPropertyAccesses[g] || 0).join(' / ')}.`);
    L.push('');
    L.push('**Caveats.** The C# side is a token-level index (no Roslyn, no build): arity is compared by count, not by parameter types; a member is found on the mapped C# type, its C# base chain or a C# extension method, or (only when the TS type itself has a C# counterpart or the receiver does) on a TS ancestor\'s C# type. Semantics are only flagged where the source shows them. CSS support is "the name appears in `Dom/Css`". The engine tree was being edited by other sessions while this ran; numbers are a snapshot.');
    L.push('');
  }
  // overall
  L.push('## Coverage summary');
  L.push('');
  L.push('Distinct = API members; uses = syntactic occurrences across the four games. "uses, game-only" counts only occurrences in game code (excluding `src/viewer/**` and dev code).');
  L.push('');
  L.push('| area | distinct | present | incompat. | missing | **coverage (distinct)** | uses | **coverage (uses)** | coverage (uses, game-only) | present-or-incompat. (uses) |');
  L.push('|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|');
  const rowFor = (name, list) => { const c = cov(list); const cg = cov(list.filter(e => e.gameUse).map(e => ({ ...e, total: e.roles.game }))); return `| ${name} | ${c.members} | ${c.present} | ${c.incompatible} | ${c.missing} | **${pct(c.present, c.members)}** | ${c.uses} | **${pct(c.usesPresent, c.uses)}** | ${pct(cg.usesPresent, cg.uses)} | ${pct(c.usesPresent + c.usesIncompatible, c.uses)} |`; };
  for (const a of AREAS) L.push(rowFor(AREA_NAMES[a], scoped.filter(e => e.area === a)));
  L.push(rowFor('**all engine areas**', scoped));
  L.push('');
  // per kind for three core
  L.push('Coverage by kind (all areas):');
  L.push('');
  L.push('| kind | distinct | present | incompat. | missing | coverage (uses) |');
  L.push('|---|---:|---:|---:|---:|---:|');
  for (const k of [...new Set(scoped.map(e => e.kind))]) { const c = cov(scoped.filter(e => e.kind === k)); L.push(`| ${k} | ${c.members} | ${c.present} | ${c.incompatible} | ${c.missing} | ${pct(c.usesPresent, c.uses)} |`); }
  L.push('');
  // CSS + build summary
  const cssP = J.css.properties; const cssPres = cssP.filter(r => r.engine === 'present');
  const cssUses = cssP.reduce((a, r) => a + r.total, 0), cssUsesP = cssPres.reduce((a, r) => a + r.total, 0);
  L.push(`CSS properties (from \`.css\` files, inline \`<style>\`, CSS text in string/template literals and \`el.style.x\`): ${cssP.length} distinct, ${cssPres.length} known to the engine's style system (${pct(cssPres.length, cssP.length)} distinct, ${pct(cssUsesP, cssUses)} of ${cssUses} uses). CSS features: ${J.css.features.filter(f => f.engine === 'present').length}/${J.css.features.filter(f => f.engine !== 'unchecked').length} found in the engine's CSS code.`);
  L.push('');
  // gap clusters
  const gaps = scoped.filter(e => e.engine.status !== 'present').sort((a, b) => b.roles.game - a.roles.game || b.total - a.total);
  const CLUSTERS = [
    ['Web Animations API', e => /^(Animation|EffectTiming|Keyframe|KeyframeAnimationOptions|ComputedEffectTiming)\b/.test(e.key) || /^Element\.(animate|getAnimations)$/.test(e.key)],
    ['IndexedDB (saves)', e => /^IDB|\.indexedDB$/.test(e.key)],
    ['URLSearchParams / URL', e => /^(URLSearchParams|URL)\b/.test(e.key)],
    ['Web Worker (module URL)', e => /^(Worker|WorkerOptions|MessageEvent)\b|import\.meta|ImportMeta/.test(e.key)],
    ['PMREMGenerator / RoomEnvironment (env maps)', e => /^(PMREMGenerator|RoomEnvironment)\b/.test(e.key)],
    ['BatchedMesh', e => /^BatchedMesh\b/.test(e.key)],
    ['WebGLRenderer options & GL access', e => /^WebGLRendererParameters\.|^WebGLRenderingContext|^WebGLRenderer\.(forceContextLoss|getContext)/.test(e.key)],
    ['three shader internals (UniformsLib, ShaderChunk)', e => /^(UniformsLib|ShaderChunk)\b/.test(e.key)],
    ['Render targets / data textures', e => /^(RenderTargetOptions|DataArrayTexture|DataTextureImageData|Texture\.(addUpdateRange|clearUpdateRanges))\b/.test(e.key)],
    ['Canvas2D (Path2D, willReadFrequently, ImageBitmap)', e => e.area === 'canvas2d'],
    ['Pointer lock', e => /pointerLock|PointerLock/.test(e.key)],
    ['SVG element types', e => /^SVG/.test(e.key)],
    ['GLTFExporter (viewer export)', e => /^GLTFExporter/.test(e.key)],
    ['Streams / Response / TextEncoder (viewer export)', e => /^(ReadableStream|CompressionStream|Response|TextEncoder|Blob\.stream)/.test(e.key)],
    ['atob / btoa', e => /\((global)\)\.(atob|btoa)$/.test(e.key) || /^\(global\)\.(atob|btoa)$/.test(e.key)],
    ['ResizeObserver', e => /^ResizeObserver/.test(e.key)],
  ];
  const clusterOf = (e) => { for (const [n, f] of CLUSTERS) if (f(e)) return n; return 'other'; };
  const cl = new Map();
  for (const e of gaps) { const n = clusterOf(e); const m = cl.get(n) || { game: 0, all: 0, members: 0, games: new Set(), ex: [] }; m.game += e.roles.game; m.all += e.total; m.members++; for (const g of Object.keys(e.counts)) m.games.add(g); if (m.ex.length < 4) m.ex.push(e.key); cl.set(n, m); }
  L.push('## Gaps grouped by feature');
  L.push('');
  L.push('| feature | game uses | all uses | entries | games | examples |');
  L.push('|---|---:|---:|---:|---|---|');
  for (const [n, m] of [...cl.entries()].sort((a, b) => (a[0] === 'other') - (b[0] === 'other') || b[1].game - a[1].game || b[1].all - a[1].all)) L.push(`| ${n} | ${m.game} | ${m.all} | ${m.members} | ${[...m.games].join(', ')} | ${m.ex.map(x => '`' + esc(x) + '`').join(', ')} |`);
  L.push('');
  // Top 50
  L.push('## Top 50 missing or incompatible members (by uses)');
  L.push('');
  L.push('Ranked by uses in **game code** (what a compiled game needs to run), then by total. "game uses" excludes `src/viewer/**` and dev code; the per-game split is netherreign / nova-roma / darker-below / delvehold over all code. A bare type is omitted when its constructor or members are already listed.');
  L.push('');
  L.push('| # | member | area | kind | game uses | all uses (N/NR/DB/DH) | status | why | suggested fix | example |');
  L.push('|---:|---|---|---|---:|---|---|---|---|---|');
  const gapOwners = new Set(gaps.filter(e => e.kind !== 'type').map(e => e.owner));
  const memberGaps = gaps.filter(e => !(e.kind === 'type' && gapOwners.has(e.owner)));
  memberGaps.filter(e => e.roles.game > 0).slice(0, 50).forEach((e, i) => {
    L.push(`| ${i + 1} | \`${esc(e.key)}\` | ${e.area} | ${e.kind} | ${e.roles.game} | ${e.total} (${gameCounts(e)}) | ${e.engine.status === 'missing' ? 'missing' : 'incompat.'} | ${esc((e.engine.notes || []).join('; ').slice(0, 140))} | ${esc(suggest(e))} | ${esc(e.example)} |`);
  });
  L.push('');
  const vgaps = memberGaps.filter(e => e.roles.game === 0).sort((a, b) => b.total - a.total);
  L.push(`Gaps used **only** by viewer/dev code: ${vgaps.length} members, ${vgaps.reduce((a, e) => a + e.total, 0)} uses. Top 15: ` + vgaps.slice(0, 15).map(e => `\`${e.key}\` ${e.total}`).join(' · '));
  L.push('');
  // Missing types summary
  const missingTypes = new Map();
  for (const e of scoped.filter(e => e.engine.status === 'missing' && (e.engine.typeMissing || e.kind === 'type'))) {
    const t = e.kind === 'type' ? e.owner : e.owner;
    const m = missingTypes.get(t) || { area: e.area, uses: 0, members: 0, gameUse: false, example: e.example };
    m.uses += e.total; m.members++; m.gameUse ||= e.gameUse; missingTypes.set(t, m);
  }
  L.push('## Missing types');
  L.push('');
  L.push('Types with no C# counterpart in the area (all their members count as missing above).');
  L.push('');
  L.push('| type | area | uses (all members + refs) | entries | used by game code | example |');
  L.push('|---|---|---:|---:|---|---|');
  for (const [t, m] of [...missingTypes.entries()].sort((a, b) => b[1].uses - a[1].uses)) L.push(`| \`${esc(t)}\` | ${m.area} | ${m.uses} | ${m.members} | ${m.gameUse ? 'yes' : 'no'} | ${esc(m.example)} |`);
  L.push('');
  // per area tables
  for (const a of AREAS) {
    const list = scoped.filter(e => e.area === a).sort((x, y) => y.total - x.total);
    const c = cov(list);
    L.push(`## ${AREA_NAMES[a]}`);
    L.push('');
    L.push(`${c.members} distinct members, ${c.uses} uses. Present ${c.present} (${pct(c.usesPresent, c.uses)} of uses), incompatible ${c.incompatible} (${pct(c.usesIncompatible, c.uses)}), missing ${c.missing} (${pct(c.usesMissing, c.uses)}).`);
    L.push('');
    // gaps first (all), then heavy present members
    const g = list.filter(e => e.engine.status !== 'present');
    if (g.length) {
      L.push(`### Gaps (${g.length})`);
      L.push('');
      L.push('| member | kind | uses (N/NR/DB/DH) | weight | role | status | notes | example |');
      L.push('|---|---|---|---|---|---|---|---|');
      for (const e of g) L.push(`| \`${esc(e.key)}\` | ${e.kind} | ${e.total} (${gameCounts(e)}) | ${e.weight} | ${e.gameUse ? 'game' : 'dev/viewer'} | ${e.engine.status === 'missing' ? 'missing' : 'incompat.'} | ${esc((e.engine.notes || []).join('; ').slice(0, 160))} | ${esc(e.example)} |`);
      L.push('');
    }
    const sem = list.filter(e => e.engine.status === 'present' && (e.engine.notes || []).length);
    if (sem.length) {
      L.push(`### Present, with visible semantic notes (${sem.length})`);
      L.push('');
      L.push('| member | kind | uses | role | C# | notes |');
      L.push('|---|---|---:|---|---|---|');
      for (const e of sem) L.push(`| \`${esc(e.key)}\` | ${e.kind} | ${e.total} | ${e.gameUse ? 'game' : 'dev/viewer'} | ${esc(e.engine.csharp)} | ${esc(e.engine.notes.join('; ').slice(0, 200))} |`);
      L.push('');
    }
    const vm = list.filter(e => e.valuesMissingInEngine?.length);
    if (vm.length) {
      L.push('### String values the games pass that never appear as a string literal in the engine source');
      L.push('');
      L.push('Heuristic (enum-like literals only: event names, `getContext` ids, blend modes, oscillator types…). A miss means the engine may not recognise the value.');
      L.push('');
      L.push('| member | values not found in engine strings |');
      L.push('|---|---|');
      for (const e of vm) L.push(`| \`${esc(e.key)}\` | ${e.valuesMissingInEngine.map(v => '`' + v + '`').join(', ')} |`);
      L.push('');
    }
    const top = list.filter(e => e.engine.status === 'present').slice(0, 25);
    L.push(`### Most-used present members`);
    L.push('');
    L.push(top.map(e => `\`${e.key}\` ${e.total}`).join(' · '));
    L.push('');
  }
  const renamed = scoped.filter(e => e.engine.renamedTo);
  const rmap = new Map();
  for (const e of renamed) { const m = rmap.get(e.owner) || { to: e.engine.renamedTo, area: e.area, uses: 0 }; m.uses += e.total; rmap.set(e.owner, m); }
  L.push('## Type renames tsnet must map');
  L.push('');
  L.push('Types the games name (annotations, `new`, `instanceof`) whose C# class has a different name. Their members keep the JS names, so only the type name needs a tsnet map (or a C# alias). Counted as present.');
  L.push('');
  L.push('| TS type | C# type | area | uses (type refs + ctor) |');
  L.push('|---|---|---|---:|');
  for (const [k, m] of [...rmap.entries()].sort((a, b) => b[1].uses - a[1].uses)) L.push(`| \`${k}\` | \`${m.to}\` | ${m.area} | ${m.uses} |`);
  L.push('');
  L.push('## Type-level names (type aliases)');
  L.push('');
  L.push('TS type aliases have no runtime existence; tsnet must map them to C# types (string-literal unions → string, numeric unions → int, `ColorRepresentation` → Color/string/number overloads). Not counted in the coverage numbers.');
  L.push('');
  L.push('| alias | area | uses | C# type of that name |');
  L.push('|---|---|---:|---|');
  for (const e of aliases.sort((a, b) => b.total - a.total)) L.push(`| \`${esc(e.key)}\` | ${e.area} | ${e.total} | ${e.engine.status === 'present' ? e.engine.csharp : '—'} |`);
  L.push('');
  // CSS detail
  L.push('## CSS properties and features (text)');
  L.push('');
  L.push('Engine support = the property name appears as a string literal in `Dom/Css/*.cs` (the property table / shorthand expanders). Counts merge CSS text and `el.style.x` accesses.');
  L.push('');
  L.push('| property | uses (N/NR/DB/DH) | css text / style obj | role | engine | example |');
  L.push('|---|---|---|---|---|---|');
  for (const r of cssP) L.push(`| \`${r.property}\` | ${r.total} (${GAMES.map(g => r.counts[g] || 0).join(' / ')}) | ${r.inCssText} / ${r.viaStyleObject} | ${r.gameUse ? 'game' : 'dev/viewer'} | ${r.engine} | ${esc(r.example)} |`);
  L.push('');
  L.push('| CSS feature | uses (N/NR/DB/DH) | role | engine (string probe) | example |');
  L.push('|---|---|---|---|---|');
  for (const r of J.css.features) L.push(`| \`${r.feature}\` | ${r.total} (${GAMES.map(g => r.counts[g] || 0).join(' / ')}) | ${r.gameUse ? 'game' : 'dev/viewer'} | ${r.engine} | ${esc(r.example)} |`);
  L.push('');
  // shader chunks
  if (J.shaderChunkIncludes.length) {
    L.push('## three shader chunks referenced from strings (`#include <…>` in onBeforeCompile / ShaderMaterial code)');
    L.push('');
    L.push('| chunk | uses (N/NR/DB/DH) | engine (ShaderChunks.g.cs) |');
    L.push('|---|---|---|');
    for (const r of J.shaderChunkIncludes) L.push(`| \`${r.chunk}\` | ${r.total} (${GAMES.map(g => r.counts[g] || 0).join(' / ')}) | ${r.engine} |`);
    L.push('');
  }
  // build tool features
  L.push('## Build-tool features, npm packages, Node-only code');
  L.push('');
  const bf = new Map();
  for (const b of J.build) { if (b.feature === 'scripts/ (excluded)') continue; const k = b.feature; const m = bf.get(k) || { n: 0, games: new Set(), roles: new Set(), details: new Map() }; m.n++; m.games.add(b.game); m.roles.add(b.role); const d = b.detail ?? ''; m.details.set(d, (m.details.get(d) || 0) + 1); bf.set(k, m); }
  L.push('| feature | occurrences | games | roles | details (count) |');
  L.push('|---|---:|---|---|---|');
  for (const [k, m] of [...bf.entries()].sort((a, b) => b[1].n - a[1].n)) {
    const det = [...m.details.entries()].sort((a, b) => b[1] - a[1]).slice(0, 14).map(([d, n]) => `${esc(d)}${n > 1 ? ' ×' + n : ''}`).join('; ');
    L.push(`| ${esc(k)} | ${m.n} | ${[...m.games].join(', ')} | ${[...m.roles].join(', ')} | ${det}${m.details.size > 14 ? '; …' : ''} |`);
  }
  L.push('');
  L.push('**`scripts/` (excluded from the survey; Node-only tooling):**');
  L.push('');
  L.push('| game | files | non-relative imports |');
  L.push('|---|---:|---|');
  for (const g of GAMES) {
    const sc = J.build.filter(b => b.feature === 'scripts/ (excluded)' && b.game === g);
    const imps = new Set(); for (const b of sc) { const m = b.detail.match(/imports: ([^)]*)\)/); if (m && m[1] !== 'none') for (const x of m[1].split(', ')) imps.add(x); }
    L.push(`| ${g} | ${sc.length} | ${[...imps].sort().join(', ') || '—'} |`);
  }
  L.push('');
  const viteMembers = all.filter(e => e.area === 'build' || e.area === 'npm' || e.area === 'node');
  if (viteMembers.length) {
    L.push('Typed build/npm/Node members:');
    L.push('');
    for (const e of viteMembers) L.push(`- \`${e.key}\` (${e.area}, ${e.kind}) ${e.total} uses — ${e.example}`);
    L.push('');
  }
  // ES built-ins (FYI for language core)
  const es = all.filter(e => e.area === 'es').sort((a, b) => b.total - a.total);
  L.push(`## ES built-ins (language core, not engine; FYI)`);
  L.push('');
  L.push(`${es.length} distinct ES library members, ${es.reduce((a, e) => a + e.total, 0)} uses. Top 60:`);
  L.push('');
  L.push(es.slice(0, 60).map(e => `\`${e.key}\` ${e.total}`).join(' · '));
  L.push('');
  fs.writeFileSync(path.join(OUT, 'api-coverage.md'), L.join('\n'));
  console.error('wrote', path.join(OUT, 'api-coverage.md'));
}
