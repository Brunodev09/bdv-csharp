// command-line style parser: quoted args with escapes, flags, key=value, numbers; error messages
interface Cmd { name: string; args: (string | number)[]; flags: Record<string, string | boolean> }
function tokenize(line: string): string[] {
  const out: string[] = []; let cur = '', q: string | null = null, has = false;
  for (let i = 0; i < line.length; i++) {
    const c = line[i];
    if (c === '\\' && i + 1 < line.length) { cur += line[++i]; has = true; continue; }
    if (q) { if (c === q) q = null; else cur += c; continue; }
    if (c === '"' || c === "'") { q = c; has = true; continue; }
    if (c === ' ') { if (has || cur) out.push(cur); cur = ''; has = false; continue; }
    cur += c;
  }
  if (q) throw new Error(`unterminated quote ${q}`);
  if (has || cur) out.push(cur);
  return out;
}
function parse(line: string): Cmd {
  const [name = '', ...rest] = tokenize(line);
  const cmd: Cmd = { name, args: [], flags: {} };
  for (const t of rest) {
    if (t.startsWith('--')) { const eq = t.indexOf('='); if (eq > 0) cmd.flags[t.slice(2, eq)] = t.slice(eq + 1); else cmd.flags[t.slice(2)] = true; }
    else if (t.startsWith('-') && t.length > 1 && isNaN(Number(t))) for (const f of t.slice(1)) cmd.flags[f] = true;
    else cmd.args.push(t !== '' && !isNaN(Number(t)) ? Number(t) : t);
  }
  return cmd;
}
const lines = ['spawn orc 3 --hp=12.5 -fv', 'say "hello world" \'single q\' esc\\ aped', 'tp -1.5 2e2 --relative', 'give "" 0x10 --item="magic sword"', 'noop', 'bad "unterminated'];
for (const l of lines) { try { console.log(JSON.stringify(parse(l))); } catch (e) { console.log('error:', (e as Error).message); } }
