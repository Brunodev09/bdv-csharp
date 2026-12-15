// Small helpers: C# identifiers, literals, code writer.

const CS_KEYWORDS = new Set(`abstract as base bool break byte case catch char checked class const continue decimal default delegate do double else enum event explicit extern false finally fixed float for foreach goto if implicit in int interface internal is lock long namespace new null object operator out override params private protected public readonly ref return sbyte sealed short sizeof stackalloc static string struct switch this throw true try typeof uint ulong unchecked unsafe ushort using virtual void volatile while`.split(/\s+/));
// contextual keywords that break as plain identifiers in some positions
const CS_CONTEXTUAL = new Set(['var', 'dynamic', 'value', 'await', 'yield', 'nameof', 'async', 'when', 'record', 'with', 'init', 'required', 'scoped', 'file', 'field', 'extension', 'notnull', 'unmanaged', 'managed', 'args', 'global', 'partial', 'add', 'remove', 'get', 'set', 'alias', 'equals', 'select', 'from', 'where', 'join', 'into', 'orderby', 'let', 'on', 'by', 'ascending', 'descending', 'group']);

/** Turn a TS identifier into a valid C# identifier (keywords get '@'). */
export function csId(name: string): string {
  let s = name.replace(/\$/g, '_S_').replace(/[^A-Za-z0-9_À-￿]/g, '_');
  if (/^[0-9]/.test(s)) s = '_' + s;
  if (s.startsWith('__')) s = '_u' + s;      // '__' prefix is reserved for generated names
  if (CS_KEYWORDS.has(s)) return '@' + s;
  if (s === 'var' || s === 'dynamic' || s === 'value' || s === 'await' || s === 'yield' || s === 'nameof' || s === 'args' || s === 'field' || s === 'extension') return '@' + s;
  return s;
}
export function isCsKeyword(s: string) { return CS_KEYWORDS.has(s) || CS_CONTEXTUAL.has(s); }

/** C# string literal for a JS string (non-ASCII printable kept as-is; control chars, line separators, lone surrogates escaped). */
export function csStr(s: string): string {
  let out = '"';
  for (let i = 0; i < s.length; i++) {
    const c = s.charCodeAt(i);
    const ch = s[i];
    if (ch === '"') out += '\\"';
    else if (ch === '\\') out += '\\\\';
    else if (ch === '\n') out += '\\n';
    else if (ch === '\r') out += '\\r';
    else if (ch === '\t') out += '\\t';
    else if (c < 0x20 || c === 0x7f || c === 0x85 || c === 0x2028 || c === 0x2029) out += '\\u' + c.toString(16).padStart(4, '0');
    else if (c >= 0xd800 && c <= 0xdbff) {
      const d = i + 1 < s.length ? s.charCodeAt(i + 1) : 0;
      if (d >= 0xdc00 && d <= 0xdfff) { out += ch + s[i + 1]; i++; }
      else out += '\\u' + c.toString(16).padStart(4, '0');
    }
    else if (c >= 0xdc00 && c <= 0xdfff) out += '\\u' + c.toString(16).padStart(4, '0');
    else out += ch;
  }
  return out + '"';
}

/** Text inside a C# interpolated string ($"..."): like csStr without quotes, plus {{ }}. */
export function csInterpText(s: string): string {
  return csStr(s).slice(1, -1).replace(/\{/g, '{{').replace(/\}/g, '}}');
}

/** C# double literal for a JS number value. */
export function csNum(v: number): string {
  if (Number.isNaN(v)) return 'double.NaN';
  if (v === Infinity) return 'double.PositiveInfinity';
  if (v === -Infinity) return 'double.NegativeInfinity';
  if (Object.is(v, -0)) return '(-0d)';
  const s = String(v);
  return (v < 0 ? '(' + s + 'd)' : s + 'd');
}

/** Line-oriented writer with indentation and #line support. */
export class Writer {
  lines: string[] = [];
  ind = 0;
  line(s = '') { this.lines.push(s.length ? '    '.repeat(this.ind) + s : ''); }
  raw(s: string) { this.lines.push(s); }
  indent() { this.ind++; }
  dedent() { this.ind--; }
  open(s: string) { this.line(s); this.line('{'); this.ind++; }
  close(s = '}') { this.ind--; this.line(s); }
  toString() { return this.lines.join('\n'); }
}

export function hashStr(s: string): string {
  let h = 2166136261 >>> 0;
  for (let i = 0; i < s.length; i++) { h ^= s.charCodeAt(i); h = Math.imul(h, 16777619) >>> 0; }
  return h.toString(36);
}
