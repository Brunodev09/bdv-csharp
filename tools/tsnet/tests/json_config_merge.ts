// realistic config loading: parse, validate, deep-merge with defaults, serialize diffs
type Json = null | boolean | number | string | Json[] | { [k: string]: Json };
const defaults: Json = { gfx: { width: 1280, height: 720, vsync: true, scale: 1 }, audio: { master: 0.8, music: 0.5, mute: false }, keys: { up: 'W', down: 'S' }, mods: [] };
const user = JSON.parse('{"gfx":{"width":1920,"scale":1.5},"audio":{"mute":true,"extra":null},"keys":{"up":"ArrowUp"},"mods":["a","b"],"unknown":42}') as Json;
const isObj = (v: Json): v is { [k: string]: Json } => typeof v === 'object' && v !== null && !Array.isArray(v);
function merge(a: Json, b: Json): Json {
  if (isObj(a) && isObj(b)) { const out: { [k: string]: Json } = { ...a }; for (const k of Object.keys(b)) out[k] = k in a ? merge(a[k], b[k]) : b[k]; return out; }
  return b === null ? a : b;
}
const cfg = merge(defaults, user);
console.log(JSON.stringify(cfg));
function diff(a: Json, b: Json, path = ''): string[] {
  if (isObj(a) && isObj(b)) return [...new Set([...Object.keys(a), ...Object.keys(b)])].flatMap(k => diff(a[k] ?? null, b[k] ?? null, path ? path + '.' + k : k));
  return JSON.stringify(a) === JSON.stringify(b) ? [] : [`${path}: ${JSON.stringify(a)} -> ${JSON.stringify(b)}`];
}
console.log(diff(defaults, cfg).join('\n'));
function count(v: Json): Record<string, number> {
  const r: Record<string, number> = {};
  const walk = (x: Json) => { const t = x === null ? 'null' : Array.isArray(x) ? 'array' : typeof x; r[t] = (r[t] ?? 0) + 1; if (Array.isArray(x)) x.forEach(walk); else if (isObj(x)) Object.values(x).forEach(walk); };
  walk(v);
  return r;
}
console.log(JSON.stringify(count(cfg)));
console.log(JSON.stringify(cfg, null, 1).split('\n').length);
