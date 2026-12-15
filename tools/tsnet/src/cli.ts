// tsnet CLI:
//   tsnet build <ts project dir | tsconfig | file.ts> --out <dir> [--namespace X] [--entry file.ts] [--file f.ts] [--no-lines] [--quiet] [--strict] [--gaps-report g.json]
//   tsnet run <web project dir> [--out <dir>] [--entry src/main.ts] [--html index.html] [--rebuild] [--strict] [host flags] [-- app args]
//     compiles the page's module script (from index.html) to C# (cached; recompiled when sources change), then runs it
//     in the engine's web host (BdvEngine.Web.WebApp through TsnetRunner --web). Host flags: --shot out.png --frames N
//     --size WxH --offscreen --fixed-dt S --nostats --query "a=1&b=2" --input "30:click #id" --vt "…" --dpr N --title T.
//     App args (`-- --quick 1 --seed 7`) become location.search (?quick=1&seed=7). TypeScript errors are compiled through
//     (like Vite, which never type-checks), and so are engine gaps — what the engine / runtime lacks becomes a dynamic path
//     with JS semantics, a warning, logged when it runs (docs/TSNET.md §12; --gaps-report g.json); --strict makes both fatal.
import fs from 'node:fs';
import ts from 'typescript';
import path from 'node:path';
import crypto from 'node:crypto';
import { spawnSync } from 'node:child_process';
import { Compiler } from './compiler.ts';
import { ScriptBuilder, projectNamespace } from './scripts.ts';
import { writeBdvDts, BDV_DTS } from './dts.ts';
import { loadApi } from './clr.ts';
import { importGame, buildWebProject, readWebProject, isWebProject } from './webproject.ts';

const TSNET_DIR = path.dirname(path.dirname(new URL(import.meta.url).pathname));
const ENGINE_ROOT = path.resolve(TSNET_DIR, '../..');

function usage(): never {
  console.error('usage: tsnet build <ts project dir | tsconfig.json | file.ts> --out <dir> [--namespace X] [--entry file.ts] [--no-lines] [--quiet] [--allow-ts-errors] [--strict] [--gaps-report out.json]');
  console.error('       tsnet scripts <engine project dir> [--out <dir>] [--namespace X] [--csharp-api project-api.json] [--msbuild]   (TS scripts → C# engine scripts)');
  console.error('       tsnet dts                                  (regenerate tools/tsnet/lib/bdv.d.ts from the engine)');
  console.error('       tsnet serve                                (script builds over stdin/stdout, JSON lines: the live host)');
  console.error('       tsnet run <web project dir> [--out <dir>] [--entry src/main.ts] [--html index.html] [--rebuild] [--strict] [--gaps-report out.json] [--shot out.png --frames N …] [-- app args]');
  console.error('       tsnet import <web game dir> [--name N] [--into <projects dir>] [--copy | --in-place] [--args "--quick 1"] [--force] [--json]   (an engine project for a web game)');
  console.error('       tsnet webproject <engine project dir> [--out <dir>] [--msbuild] [--strict] [--quiet]   (build a web project: what dotnet build runs)');
  process.exit(2);
}

const argv = process.argv.slice(2);
const cmd = argv.shift();
if (cmd === 'run') process.exit(run(argv));
if (cmd === 'dts') process.exit(dts(argv));
if (cmd === 'scripts') process.exit(scripts(argv));
if (cmd === 'import') process.exit(importCmd(argv));
if (cmd === 'webproject') process.exit(webprojectCmd(argv));
if (cmd === 'serve') { serve(); }
else {
if (cmd !== 'build') usage();
let project = '', out = '', ns: string | undefined, entry: string | undefined, noLines = false, quiet = false, traceCalls = false, noStackCheck = false, profile = false, profileOnly: string[] | undefined, noInt = false, noPool = false, noVersion = false, allowTsErrors = false, strictGaps = false, gapsReport: string | undefined;
const files: string[] = [];
for (let i = 0; i < argv.length; i++) {
  const a = argv[i];
  if (a === '--out') out = argv[++i];
  else if (a === '--namespace') ns = argv[++i];
  else if (a === '--entry') entry = argv[++i];
  else if (a === '--file') files.push(argv[++i]);
  else if (a === '--no-lines') noLines = true;
  else if (a === '--quiet') quiet = true;
  else if (a === '--trace-calls') traceCalls = true;
  else if (a === '--no-stack-check') noStackCheck = true;
  else if (a === '--profile') profile = true;
  else if (a === '--no-int') noInt = true;
  else if (a === '--no-pool') noPool = true;
  else if (a === '--no-version') noVersion = true;
  else if (a === '--allow-ts-errors') allowTsErrors = true;
  else if (a === '--strict') strictGaps = true;   // engine gaps are errors (default: graceful, docs/TSNET.md §12)
  else if (a === '--gaps-report') gapsReport = argv[++i];
  else if (a === '--profile-only') { profile = true; profileOnly = argv[++i].split(','); }   // instrument only these function names
  else if (!project) project = a;
  else usage();
}
if (!project || !out) usage();
process.exit(build({ project, out, namespace: ns, entry, noLines, quiet, files, traceCalls, noStackCheck, profile, profileOnly, noInt, noPool, noVersion, allowTsErrors, strictGaps, gapsReport }));
}

function build(opts: ConstructorParameters<typeof Compiler>[0]): number {
  const t0 = Date.now();
  const c = new Compiler(opts);
  let ok = false;
  try { ok = c.build(); }
  catch (e) {
    console.error(`tsnet: internal error${c.currentNode ? ' at ' + c.where(c.currentNode) : ''}: ${(e as Error).stack}`);
    return 3;
  }
  if (!opts.quiet) console.log(`tsnet: ${ok ? 'ok' : 'FAILED'} in ${Date.now() - t0} ms → ${opts.out}`);
  return ok ? 0 : 1;
}

/** The module script index.html loads (`<script type="module" src="/src/main.ts">`), relative to the project. */
function entryFromHtml(dir: string, html: string): string | null {
  const file = path.join(dir, html);
  if (!fs.existsSync(file)) return null;
  const text = fs.readFileSync(file, 'utf8');
  for (const m of text.matchAll(/<script\b([^>]*)>/gi)) {
    const attrs = m[1];
    if (!/type\s*=\s*["']?module/i.test(attrs)) continue;
    const src = /src\s*=\s*["']([^"']+)["']/i.exec(attrs)?.[1];
    if (src && /\.(m?[jt]sx?)$/.test(src)) return src.replace(/^\//, '');
  }
  return null;
}

/** Newest modification time under `dir` (sources the page is built from; skips node_modules / dist / .git / shots). */
function newest(dir: string, exts: Set<string>, skip = new Set(['node_modules', 'dist', 'shots', 'public', 'bin', 'obj'])): number {
  let t = 0;
  const walk = (d: string) => {
    let ents: fs.Dirent[];
    try { ents = fs.readdirSync(d, { withFileTypes: true }); } catch { return; }
    for (const e of ents) {
      const p = path.join(d, e.name);
      if (e.isDirectory()) { if (!skip.has(e.name) && !e.name.startsWith('.')) walk(p); }
      else if (exts.has(path.extname(e.name).toLowerCase())) t = Math.max(t, fs.statSync(p).mtimeMs);
    }
  };
  walk(dir);
  return t;
}

/** `tsnet import <game>`: make an engine project for a web game (docs/PROJECTS.md "Web games"). */
function importCmd(args: string[]): number {
  let game = '', name: string | undefined, into: string | undefined, mode: 'link' | 'copy' | 'in-place' = 'link', appArgs: string | undefined, force = false, json = false;
  for (let i = 0; i < args.length; i++) {
    const a = args[i];
    if (a === '--name') name = args[++i];
    else if (a === '--into') into = args[++i];
    else if (a === '--copy') mode = 'copy';
    else if (a === '--in-place') mode = 'in-place';
    else if (a === '--args') appArgs = args[++i];
    else if (a === '--force') force = true;
    else if (a === '--json') json = true;
    else if (!game && !a.startsWith('--')) game = a;
    else usage();
  }
  if (!game) usage();
  try {
    const r = importGame({ gameDir: game, name, into, mode, args: appArgs, force });
    if (json) { console.log(JSON.stringify({ ok: true, ...r })); return 0; }
    console.log(`imported ${r.name} (${r.mode === 'link' ? 'points at ' + r.gameDir : r.mode === 'copy' ? 'a copy in ' + r.gameDir : 'in the game folder'}) → ${r.projectDir}`);
    const show = (f: string) => { const r = path.relative(process.cwd(), f); return r.startsWith('../..') || r === '' ? f : r; };
    for (const f of r.files) console.log('  ' + show(f));
    const bdv = show(path.join(ENGINE_ROOT, 'tools', 'bdv'));
    console.log(`  next: ${bdv} editor ${show(r.projectDir)}   ·   ${bdv} run ${show(r.projectDir)}`);
    return 0;
  } catch (e) {
    if (json) { console.log(JSON.stringify({ ok: false, error: (e as Error).message })); return 1; }
    console.error('tsnet import: ' + (e as Error).message);
    return 1;
  }
}

/** `tsnet webproject <project>`: one build of a web project (what dotnet build runs through tools/tsnet/BdvWebGame.targets):
 *  the game → <project>/obj/tsnet-web/*.cs + __webmain.cs; skipped when nothing changed since the last one. */
function webprojectCmd(args: string[]): number {
  let dir = '', out: string | undefined, msbuild = false, strict = false, quiet = false;
  for (let i = 0; i < args.length; i++) {
    const a = args[i];
    if (a === '--out') out = args[++i];
    else if (a === '--msbuild') msbuild = true;
    else if (a === '--strict') strict = true;
    else if (a === '--quiet') quiet = true;
    else if (!dir) dir = a;
    else usage();
  }
  if (!dir) usage();
  let r;
  try { r = buildWebProject(dir, { out, strict, stamp: true }); }
  catch (e) { console.error(msbuild ? `${path.resolve(dir, 'project.json')}(1,1): error TSNET: ${(e as Error).message}` : 'tsnet webproject: ' + (e as Error).message); return 1; }
  const fmt = (d: { file: string; line: number; col: number; code: string; msg: string }, sev: string) =>
    msbuild ? `${d.file}(${d.line},${d.col}): ${sev} ${d.code}: ${d.msg.replace(/\n/g, ' ')}` : `${path.relative(process.cwd(), d.file)}:${d.line}:${d.col}: ${d.code}: ${d.msg}`;
  for (const w of r.warnings) console.error(fmt(w, 'warning'));
  // (TypeScript errors are compiled through, as Vite runs a game without type-checking: MSBuild messages, not warnings)
  if (!quiet) for (const t of r.tsErrors.slice(0, 20)) console.log(fmt(t, 'message'));
  for (const e of r.errors) console.error(fmt(e, 'error'));
  if (!quiet) console.log(`tsnet webproject: ${r.upToDate ? 'up to date' : r.ok ? 'ok' : 'FAILED'} — ${r.modules} module(s), ${r.written.length} file(s) written, ${r.errors.length} error(s), ${r.warnings.length} gap(s), ${r.tsErrors.length} TypeScript error(s) compiled through, in ${r.ms} ms → ${path.relative(process.cwd(), r.out)}`);
  return r.ok ? 0 : 1;
}

function run(args: string[]): number {
  // Vite / esbuild never type-check: a game with TypeScript errors runs in the browser, so `run` compiles through them
  // by default (each is printed and reported; where the types are wrong the code keeps JS semantics). `--strict` refuses.
  let dir = '', outDir = '', entry: string | undefined, html = 'index.html', rebuild = false, strict = false, profileRun = false, gapsReport: string | undefined;
  const host: string[] = [], app: string[] = [];
  for (let i = 0; i < args.length; i++) {
    const a = args[i];
    if (a === '--') { app.push(...args.slice(i + 1)); break; }
    if (a === '--out') outDir = args[++i];
    else if (a === '--entry') entry = args[++i];
    else if (a === '--html') html = args[++i];
    else if (a === '--rebuild') rebuild = true;
    else if (a === '--strict') strict = true;   // TypeScript errors and engine gaps are fatal (default: compiled through, gaps graceful)
    else if (a === '--gaps-report') gapsReport = path.resolve(args[++i]);
    else if (a === '--profile') profileRun = true;   // instrument the build (JsProf: per-function times printed at exit)
    else if (a === '--allow-ts-errors') strict = false;
    else if (!dir && !a.startsWith('--')) dir = a;
    else host.push(a);
  }
  if (!dir) usage();
  dir = path.resolve(dir);
  if (!fs.existsSync(dir) || !fs.statSync(dir).isDirectory()) { console.error(`tsnet run: ${dir} is not a directory`); return 2; }
  if (isWebProject(dir)) {
    // an engine project made by `tsnet import` / `tools/bdv import`: run the game it points at, with its arguments
    const wp = readWebProject(dir);
    dir = wp.gameDir; html = wp.html; entry ??= wp.entry;
    if (app.length === 0 && wp.args) app.push(...(wp.args.match(/"[^"]*"|\S+/g) ?? []).map(a => a.replace(/^"|"$/g, '')));
  }
  entry ??= entryFromHtml(dir, html) ?? undefined;
  if (!entry) { console.error(`tsnet run: no <script type="module" src="…"> in ${path.join(dir, html)} (pass --entry src/main.ts)`); return 2; }
  if (!fs.existsSync(path.join(dir, entry))) { console.error(`tsnet run: entry ${entry} not found in ${dir}`); return 2; }
  const id = crypto.createHash('sha1').update(dir + '\0' + entry).digest('hex').slice(0, 8);
  outDir = path.resolve(outDir || path.join(TSNET_DIR, '.cache', 'run', `${path.basename(dir)}-${id}`));

  // compile when the page's sources (or the compiler / engine API) changed since the last run
  const stampFile = path.join(outDir, '.tsnet-run-stamp');
  const api = path.join(TSNET_DIR, '.cache', 'engine-api.json');
  const stamp = JSON.stringify({
    src: newest(dir, new Set(['.ts', '.tsx', '.mts', '.js', '.mjs', '.css', '.json', '.html', '.glsl', '.txt', '.svg'])),
    tsnet: newest(path.join(TSNET_DIR, 'src'), new Set(['.ts'])),
    engine: newest(path.join(ENGINE_ROOT, 'src', 'BdvEngine'), new Set(['.cs'])),
    entry,
    strict,
    profileRun,
  });
  if (rebuild || !fs.existsSync(stampFile) || fs.readFileSync(stampFile, 'utf8') !== stamp || !fs.existsSync(api)) {
    fs.rmSync(outDir, { recursive: true, force: true });
    fs.mkdirSync(outDir, { recursive: true });
    const code = build({ project: dir, out: outDir, entry: path.join(dir, entry), files: [path.join(dir, entry)], webRoot: dir, allowTsErrors: !strict, strictGaps: strict, profile: profileRun, gapsReport });
    if (code !== 0) return code;
    fs.writeFileSync(stampFile, stamp);
  } else {
    console.log(`tsnet: up to date → ${outDir}`);
    // (the cached build's gap sites: printed again, and copied for --gaps-report)
    const rp = path.join(outDir, 'tsnet-report.json');
    if (fs.existsSync(rp)) {
      const rep = JSON.parse(fs.readFileSync(rp, 'utf8'));
      const sites = rep.gapSites ?? [];
      for (const g of sites) console.error(`tsnet: gap: ${g.where}: ${g.msg}`);
      if (sites.length) console.log(`tsnet: ${sites.length} gap${sites.length === 1 ? '' : 's'} (graceful: dynamic at run time, --strict refuses)`);
      if (gapsReport) { fs.mkdirSync(path.dirname(gapsReport), { recursive: true }); fs.writeFileSync(gapsReport, JSON.stringify({ gaps: sites.length, strict, sites }, null, 1)); }
    }
  }

  // the runner (Roslyn + BdvEngine): rebuilt when the engine or runner sources are newer than its dll
  const runnerDir = path.join(TSNET_DIR, 'runner');
  const dll = path.join(runnerDir, 'bin', 'Release', 'net10.0', 'TsnetRunner.dll');
  const dllTime = fs.existsSync(dll) ? fs.statSync(dll).mtimeMs : 0;
  const srcTime = Math.max(newest(path.join(ENGINE_ROOT, 'src', 'BdvEngine'), new Set(['.cs', '.csproj'])), newest(runnerDir, new Set(['.cs', '.csproj'])));
  if (srcTime > dllTime) {
    // one engine build at a time: the same lock as tools/bdv-live (both build src/BdvEngine in Release)
    const unlock = engineBuildLock();
    try {
      const dllTime2 = fs.existsSync(dll) ? fs.statSync(dll).mtimeMs : 0;
      if (srcTime > dllTime2) {
        console.log('tsnet: building the runner (TsnetRunner + BdvEngine, Release)…');
        const b = spawnSync('dotnet', ['build', path.join(runnerDir, 'TsnetRunner.csproj'), '-c', 'Release', '-nologo', '-v', 'q'], { stdio: 'inherit' });
        if (b.status !== 0) return b.status ?? 1;
        // an up-to-date incremental build leaves the dll's time alone: stamp it so the next run skips the build
        if (fs.existsSync(dll)) { const now = new Date(); fs.utimesSync(dll, now, now); }
      }
    } finally { unlock(); }
  }
  // the compiled assembly is cached next to the generated C# (__tsnet_game.dll + .pdb): a rebuild wipes outDir, a newer runner /
  // engine invalidates it — later runs skip Roslyn (~4 s)
  const gameDll = path.join(outDir, '__tsnet_game.dll');
  const dllFresh = !profileRun && fs.existsSync(gameDll) && fs.statSync(gameDll).mtimeMs > fs.statSync(dll).mtimeMs;
  const src = dllFresh ? gameDll : outDir;
  const r = spawnSync('dotnet', [dll, src, ...(dllFresh || profileRun ? [] : ['--emit', gameDll]), '--web', dir, ...(html !== 'index.html' ? ['--html', html] : []), '--', ...host, ...app], { stdio: 'inherit' });
  return r.status ?? 1;
}


/** The engine build lock (`tools/Live/obj/.bdv-live-build.lock`, a directory, as tools/bdv-live takes it): several hosts and
 *  runners may want to rebuild src/BdvEngine at once; a lock older than 10 minutes is stale. Returns the release. */
export function engineBuildLock(): () => void {
  const lock = path.join(ENGINE_ROOT, 'tools', 'Live', 'obj', '.bdv-live-build.lock');
  fs.mkdirSync(path.dirname(lock), { recursive: true });
  const sleep = new Int32Array(new SharedArrayBuffer(4));
  for (let waited = 0; ; waited++) {
    try { fs.mkdirSync(lock); break; }
    catch {
      try { if (Date.now() - fs.statSync(lock).mtimeMs > 10 * 60_000) { fs.rmdirSync(lock); continue; } } catch { }
      if (waited === 0) console.log('tsnet: waiting for another engine build to finish…');
      Atomics.wait(sleep, 0, 0, 500);
    }
  }
  return () => { try { fs.rmdirSync(lock); } catch { } };
}

/** `tsnet dts`: regenerate tools/tsnet/lib/bdv.d.ts (also done by every script build when the engine changed). */
function dts(args: string[]): number {
  const api = loadApi(TSNET_DIR);
  if (args.includes('--force') && fs.existsSync(BDV_DTS)) fs.rmSync(BDV_DTS);
  const wrote = writeBdvDts(api);
  console.log(`tsnet: ${wrote ? 'wrote' : 'up to date'} ${path.relative(process.cwd(), BDV_DTS)}`);
  if (args.includes('--check')) {
    // the declarations type-check on their own (no skipLibCheck): a generator bug shows here
    const p = ts.createProgram([BDV_DTS, path.join(TSNET_DIR, 'lib', 'env.d.ts')], { strict: true, noEmit: true, skipLibCheck: false, types: [], lib: ['lib.es2023.d.ts'], target: ts.ScriptTarget.ES2022 });
    const ds = ts.getPreEmitDiagnostics(p);
    for (const d of ds.slice(0, 20)) console.error(ts.formatDiagnostic(d, { getCanonicalFileName: f => f, getCurrentDirectory: () => process.cwd(), getNewLine: () => '\n' }).trim());
    const lines = fs.readFileSync(BDV_DTS, 'utf8').split('\n').length;
    const types = (fs.readFileSync(BDV_DTS, 'utf8').match(/^\s*export (abstract class|class|interface|enum|type) /gm) ?? []).length;
    console.log(`BDV DTS CHECK: ${ds.length} diagnostic(s), ${types} declarations, ${lines} lines`);
    return ds.length ? 1 : 0;
  }
  return 0;
}

/** `tsnet scripts <project>`: one script build (what `dotnet build` runs through tools/tsnet/BdvTsScripts.targets). */
function scripts(args: string[]): number {
  let dir = '', out = '', ns: string | undefined, csharpApi: string | undefined, msbuild = false, quiet = false, strict = false;
  for (let i = 0; i < args.length; i++) {
    const a = args[i];
    if (a === '--out') out = args[++i];
    else if (a === '--namespace') ns = args[++i];
    else if (a === '--csharp-api') csharpApi = args[++i];
    else if (a === '--msbuild') msbuild = true;
    else if (a === '--strict') strict = true;   // engine gaps are errors (default: graceful warnings, docs/TSNET.md §12)
    else if (a === '--quiet') quiet = true;
    else if (!dir) dir = a;
    else usage();
  }
  if (!dir) usage();
  dir = path.resolve(dir);
  ns ??= projectNamespace(dir);
  if (csharpApi === 'auto') {
    // the project's C# classes (for module 'bdv:csharp'): Roslyn over its .cs files, in the runner (TsnetRunner --project-api)
    csharpApi = undefined;
    if (hasCs(dir)) {
      loadApi(TSNET_DIR);   // (builds the runner when the engine changed)
      const f = path.join(out ? path.resolve(out) : path.join(dir, 'obj', 'tsnet'), 'project-api.json');
      const r = spawnSync('dotnet', [path.join(TSNET_DIR, 'runner/bin/Release/net10.0/TsnetRunner.dll'), '--project-api', dir, f, ns], { encoding: 'utf8' });
      if (r.status !== 0) { console.error(`tsnet scripts: reading the project's C# classes failed:\n${r.stderr}`); return 1; }
      csharpApi = f;
    }
  }
  const b = new ScriptBuilder();
  const r = b.build({ projectDir: dir, out: out ? path.resolve(out) : undefined, namespace: ns, csharpApi, strict });
  for (const w of r.warnings) console.error(msbuild ? `${w.file}(${w.line},${w.col}): warning ${w.code}: ${w.msg}` : `tsnet: gap: ${path.relative(process.cwd(), w.file)}:${w.line}:${w.col}: ${w.msg}`);
  for (const e of r.errors) console.error(msbuild ? `${e.file}(${e.line},${e.col}): error ${e.code}: ${e.msg}` : `${path.relative(process.cwd(), e.file)}:${e.line}:${e.col}: ${e.code}: ${e.msg}`);
  if (!quiet) console.log(`tsnet scripts: ${r.ok ? 'ok' : 'FAILED'} — ${r.modules} module(s), ${r.written.length} file(s) written, ${r.errors.length} error(s) in ${r.ms} ms → ${path.relative(process.cwd(), r.out)}`);
  return r.ok ? 0 : 1;
}

/** `tsnet serve`: JSON-line script builds for a long-lived host (tools/Live): the TypeScript program and the engine API stay
 *  loaded between builds, so a save recompiles in a few hundred milliseconds. Request: `{"id":1,"projectDir":…,"out":…,
 *  "namespace":…,"csharpApi":…}`; reply: `{"id":1,"ok":true,"errors":[…],"written":[…],"files":[…],"ms":…}`. */
function serve() {
  const b = new ScriptBuilder();
  const webPrograms = new Map<string, ts.Program>();
  // tsnet itself changed since this process started (its compiler is loaded once): exit without answering — the host
  // (tools/Live TsScripts) restarts `tsnet serve` and resends the request, so builds always use the current compiler
  const srcDir = path.join(TSNET_DIR, 'src');
  const newest = () => { let m = 0; for (const f of fs.readdirSync(srcDir)) if (f.endsWith('.ts')) m = Math.max(m, fs.statSync(path.join(srcDir, f)).mtimeMs); return m; };
  const loaded = newest();
  let buf = '';
  process.stdin.setEncoding('utf8');
  process.stdin.on('data', (chunk: string) => {
    buf += chunk;
    let nl: number;
    while ((nl = buf.indexOf('\n')) >= 0) {
      const line = buf.slice(0, nl).trim();
      buf = buf.slice(nl + 1);
      if (!line) continue;
      let req: any;
      try { req = JSON.parse(line); } catch { continue; }
      try { if (newest() > loaded) { console.error('tsnet changed: restarting tsnet serve'); process.exit(0); } } catch { }
      let reply: any;
      try {
        if (req.kind === 'web') {
          // a web project (project.json "kind": "web"): the game it points at, reusing the previous TypeScript program
          const key = 'web:' + path.resolve(req.projectDir);
          const r = buildWebProject(req.projectDir, { out: req.out, strict: !!req.strict, old: webPrograms.get(key) }, p => webPrograms.set(key, p));
          reply = { id: req.id, ...r };
        }
        else reply = { id: req.id, ...b.build({ projectDir: req.projectDir, out: req.out, namespace: req.namespace, csharpApi: req.csharpApi, strict: !!req.strict }) };
      }
      catch (e) { reply = { id: req.id, ok: false, errors: [{ file: req.projectDir, line: 1, col: 1, code: 'TSNET', msg: 'internal error: ' + ((e as Error).stack ?? e) }], written: [], files: [], ms: 0 }; }
      process.stdout.write(JSON.stringify(reply) + '\n');
    }
  });
  process.stdin.on('end', () => process.exit(0));
}


/** Does the project have C# sources of its own (bin / obj / hidden folders skipped)? */
function hasCs(dir: string): boolean {
  const walk = (d: string, top: boolean): boolean => {
    let ents: fs.Dirent[];
    try { ents = fs.readdirSync(d, { withFileTypes: true }); } catch { return false; }
    for (const e of ents) {
      if (e.isFile() && e.name.endsWith('.cs')) return true;
      if (e.isDirectory() && !e.name.startsWith('.') && e.name !== 'node_modules' && !(top && (e.name === 'bin' || e.name === 'obj')) && walk(path.join(d, e.name), false)) return true;
    }
    return false;
  };
  return walk(dir, true);
}
