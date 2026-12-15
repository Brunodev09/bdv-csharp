// Script projects (docs/TSNET.md "Script projects"): an engine project's TypeScript scripts compiled into C# engine
// scripts, next to its C# ones. One build = tsnet's whole-program compile of `scripts/**/*.ts` into `<project>/obj/tsnet/`
// (only changed files are rewritten), with structured errors at TypeScript locations. `tsnet scripts` (MSBuild) and
// `tsnet serve` (the live host: the previous TypeScript program is reused, so unchanged files are not parsed again) use it.
import ts from 'typescript';
import fs from 'node:fs';
import path from 'node:path';
import { Compiler } from './compiler.ts';

export interface ScriptBuildOptions { projectDir: string; out?: string; namespace?: string; csharpApi?: string; strict?: boolean }
export interface ScriptError { file: string; line: number; col: number; code: string; msg: string }
export interface ScriptClass { name: string; file: string; line: number; base: string | null }
export interface ScriptBuildResult {
  ok: boolean; errors: ScriptError[]; written: string[]; files: string[]; out: string; modules: number; ms: number;
  /** graceful engine gaps (docs/TSNET.md §12): compiled to dynamic paths, reported as warnings (code TSNETGAP) */
  warnings: ScriptError[];
  /** exported classes of the scripts: what the editor lists and opens (`.ts` file:line) */
  classes: ScriptClass[];
}

/** The project's C# root namespace: the csproj's `<RootNamespace>`, else its file name as an identifier. */
export function projectNamespace(dir: string): string {
  const csproj = fs.existsSync(dir) ? fs.readdirSync(dir).find(f => f.endsWith('.csproj')) : undefined;
  if (csproj) {
    const m = /<RootNamespace>\s*([^<]+?)\s*<\/RootNamespace>/.exec(fs.readFileSync(path.join(dir, csproj), 'utf8'));
    if (m) return m[1];
    return ident(csproj.replace(/\.csproj$/, ''));
  }
  return ident(path.basename(dir));
}
function ident(s: string): string {
  let r = s.replace(/[^A-Za-z0-9]+(.)?/g, (_, c: string | undefined) => (c ?? '').toUpperCase());
  r = r.charAt(0).toUpperCase() + r.slice(1);
  return /^[A-Za-z_]/.test(r) ? r : 'G' + r;
}

export class ScriptBuilder {
  private programs = new Map<string, ts.Program>();

  build(o: ScriptBuildOptions): ScriptBuildResult {
    const t0 = Date.now();
    const dir = path.resolve(o.projectDir);
    const out = path.resolve(o.out ?? path.join(dir, 'obj', 'tsnet'));
    const ns = o.namespace ?? projectNamespace(dir);
    const c = new Compiler({ project: dir, out, namespace: ns, quiet: true, scripts: { projectDir: dir, csharpApi: o.csharpApi }, oldProgram: this.programs.get(dir), strictGaps: o.strict });
    const errors: ScriptError[] = [];
    let ok = false;
    try { ok = c.build(); }
    catch (e) {
      errors.push({ file: dir, line: 1, col: 1, code: 'TSNET', msg: `internal compiler error${c.currentNode ? ' at ' + c.where(c.currentNode) : ''}: ${(e as Error).stack ?? e}` });
    }
    if (c.program) this.programs.set(dir, c.program);
    errors.push(...c.tsDiags);
    for (const d of c.diags) {
      if (d.kind !== 'error') continue;
      const m = /^(.*):(\d+):(\d+)$/.exec(d.where);
      errors.push(m ? { file: path.resolve(m[1]), line: +m[2], col: +m[3], code: 'TSNET', msg: d.msg } : { file: dir, line: 1, col: 1, code: 'TSNET', msg: d.msg });
    }
    const warnings: ScriptError[] = c.gapSites.map(g => ({ file: g.file, line: g.line, col: g.col, code: 'TSNETGAP', msg: 'engine gap: ' + g.msg }));
    const classes: ScriptClass[] = [];
    if (c.program) for (const [, sym] of c.scriptClassByFull) {
      const d = sym.declarations?.find(x => ts.isClassDeclaration(x)) as ts.ClassDeclaration | undefined;
      if (!d) continue;
      const sf = d.getSourceFile();
      const ext = d.heritageClauses?.find(h => h.token === ts.SyntaxKind.ExtendsKeyword)?.types[0];
      classes.push({ name: sym.name, file: path.resolve(sf.fileName), line: sf.getLineAndCharacterOfPosition(d.getStart(sf)).line + 1, base: ext ? ext.expression.getText(sf) : null });
    }
    return { ok: ok && errors.length === 0, errors, warnings: o.strict ? [] : warnings, written: c.written, files: c.outFiles, out, modules: c.modules.length, ms: Date.now() - t0, classes };
  }
}
