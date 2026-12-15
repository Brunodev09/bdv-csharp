// Web projects (docs/PROJECTS.md "Web games", docs/TSNET.md §13): a web game (a Vite project: index.html + TypeScript +
// three.js / DOM / CSS) imported as an engine project. The game's own folder stays the source of truth: the engine project
// (project.json `"kind": "web"` + a .csproj) points at it, and every build compiles the game with tsnet into the project's
// obj/tsnet-web/ next to a small entry point (`BdvWebGame.__WebMain`) that runs the page in the engine's web host.
//
//   tsnet import <game dir> [--name N] [--into <projects dir>] [--copy | --in-place] [--args "--quick dive"] [--force]
//   tsnet webproject <project dir> [--out dir] [--msbuild] [--strict] [--quiet]     (what dotnet build runs)
//   tsnet serve: {"kind":"web","projectDir":…}                                      (what the live host runs on every save)
import ts from 'typescript';
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { Compiler } from './compiler.ts';
import { engineFilesStamp } from './clr.ts';

const TSNET_DIR = path.dirname(path.dirname(new URL(import.meta.url).pathname));
const ENGINE_ROOT = path.resolve(TSNET_DIR, '../..');

/** project.json of a web project. */
export interface WebProject {
  projectDir: string;
  /** The game's folder (absolute): `"game"` in project.json, relative to the project. */
  gameDir: string;
  name: string;
  html: string;
  /** The page's module script, relative to the game (`src/main.ts`): `"entry"`, else from index.html. */
  entry: string;
  /** App args the project starts with (`--quick dive` → `?quick=dive`): `"args"`. */
  args: string;
  width?: number;
  height?: number;
}

const SKIP_DIRS = new Set(['node_modules', 'dist', 'shots', 'public', 'bin', 'obj', 'ref']);
/** The game files a build reads (a change recompiles): sources, styles, data, shaders, inline assets (`?raw`). */
export const WEB_SOURCE_EXTS = new Set(['.ts', '.tsx', '.mts', '.js', '.mjs', '.css', '.json', '.html', '.glsl', '.txt', '.svg', '.vert', '.frag', '.wgsl']);

export function readJson(file: string): any {
  // project.json may carry comments / trailing commas (like the engine's JSON reader accepts)
  const text = fs.readFileSync(file, 'utf8').replace(/^\s*\/\/.*$/gm, '').replace(/,(\s*[}\]])/g, '$1');
  return JSON.parse(text);
}

/** Is `dir` a web project (project.json with `"kind": "web"`)? */
export function isWebProject(dir: string): boolean {
  const f = path.join(dir, 'project.json');
  if (!fs.existsSync(f)) return false;
  try { return readJson(f).kind === 'web'; } catch { return false; }
}

export function readWebProject(dir: string): WebProject {
  dir = path.resolve(dir);
  const f = path.join(dir, 'project.json');
  if (!fs.existsSync(f)) throw new Error(`${dir}: no project.json`);
  const j = readJson(f);
  if (j.kind !== 'web') throw new Error(`${f}: not a web project ("kind": "web")`);
  const gameDir = path.resolve(dir, j.game ?? '.');
  if (!fs.existsSync(gameDir)) throw new Error(`${f}: the game folder ${gameDir} does not exist`);
  const html = j.html ?? 'index.html';
  const entry = j.entry ?? entryFromHtml(gameDir, html);
  if (!entry) throw new Error(`${path.join(gameDir, html)}: no <script type="module" src="…"> (set "entry" in project.json)`);
  return {
    projectDir: dir, gameDir, html, entry, name: j.name ?? path.basename(dir), args: j.args ?? '',
    width: j.window?.width, height: j.window?.height,
  };
}

/** The module script index.html loads (`<script type="module" src="/src/main.ts">`), relative to the game. */
export function entryFromHtml(dir: string, html: string): string | null {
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

/** Newest modification time (ms) of the game files a build reads; `files` collects them. */
export function newestSource(dir: string, files?: string[]): number {
  let t = 0;
  const walk = (d: string, depth: number) => {
    let ents: fs.Dirent[];
    try { ents = fs.readdirSync(d, { withFileTypes: true }); } catch { return; }
    for (const e of ents) {
      const p = path.join(d, e.name);
      if (e.isDirectory()) { if (!SKIP_DIRS.has(e.name) && !e.name.startsWith('.') && depth < 12) walk(p, depth + 1); }
      else if (WEB_SOURCE_EXTS.has(path.extname(e.name).toLowerCase())) { t = Math.max(t, fs.statSync(p).mtimeMs); files?.push(p); }
    }
  };
  walk(dir, 0);
  return t;
}

// ═══════════════════════════════════════════════════════════════════════════════════════════════════
//  import
// ═══════════════════════════════════════════════════════════════════════════════════════════════════

export interface ImportOptions {
  gameDir: string;
  name?: string;
  /** The folder the project folder is made in (default ~/BdvProjects). */
  into?: string;
  /** copy: the game is copied into <project>/game (node_modules linked); inPlace: project.json + .csproj go into the game folder. */
  mode?: 'link' | 'copy' | 'in-place';
  args?: string;
  force?: boolean;
}

export interface ImportResult { projectDir: string; name: string; gameDir: string; files: string[]; mode: string; args: string }

/** A C# identifier from a name: "dive or die" → "DiveOrDie". */
function ident(s: string): string {
  let r = s.replace(/[^A-Za-z0-9]+(.)?/g, (_, c: string | undefined) => (c ?? '').toUpperCase());
  r = r.charAt(0).toUpperCase() + r.slice(1);
  return /^[A-Za-z_]/.test(r) ? r : 'G' + r;
}

/** What a game folder calls itself: its index.html <title>, else package.json's name, else the folder name. */
function gameTitle(dir: string, html: string): string {
  try {
    const t = /<title>([^<]+)<\/title>/i.exec(fs.readFileSync(path.join(dir, html), 'utf8'))?.[1]?.trim();
    if (t) return t.replace(/\s+[—–-]\s+.*$/, '').trim() || t;
  } catch { }
  try { const p = JSON.parse(fs.readFileSync(path.join(dir, 'package.json'), 'utf8')); if (p.name) return String(p.name); } catch { }
  return path.basename(dir);
}

/** A one-line description: package.json's, else the README's first paragraph line. */
function gameDescription(dir: string): string | null {
  try { const p = JSON.parse(fs.readFileSync(path.join(dir, 'package.json'), 'utf8')); if (p.description) return String(p.description); } catch { }
  for (const f of ['README.md', 'readme.md']) {
    try {
      // the first prose paragraph, up to its first sentence
      const lines = fs.readFileSync(path.join(dir, f), 'utf8').split('\n').map(l => l.trim());
      const prose = (l: string) => l.length > 0 && !/^(#|```|\||-|\*|>|<|!\[|\d+\.)/.test(l);
      const i = lines.findIndex(l => prose(l) && l.length > 20);
      if (i < 0) continue;
      let para = '';
      for (let k = i; k < lines.length && prose(lines[k]); k++) para += (para ? ' ' : '') + lines[k];
      para = para.replace(/\*\*|__|`/g, '').replace(/\[([^\]]*)\]\([^)]*\)/g, '$1');
      const end = para.search(/[.!?](\s|$)/);
      let d = end > 20 ? para.slice(0, end + 1) : para;
      if (d.length > 180) d = d.slice(0, 177).replace(/\s+\S*$/, '') + '…';
      return d;
    } catch { }
  }
  return null;
}

const xml = (s: string) => s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');

/** Make an engine project for the web game in `o.gameDir`. Throws with a message for the user. */
export function importGame(o: ImportOptions): ImportResult {
  const game = path.resolve(o.gameDir.replace(/^~(?=\/)/, process.env.HOME ?? '~'));
  if (!fs.existsSync(game) || !fs.statSync(game).isDirectory()) throw new Error(`${game} is not a folder`);
  const html = 'index.html';
  if (!fs.existsSync(path.join(game, html))) throw new Error(`${game} has no index.html (a web game is a Vite project: index.html + TypeScript sources)`);
  const entry = entryFromHtml(game, html);
  if (!entry) throw new Error(`${path.join(game, html)} has no <script type="module" src="…ts"> (a web game's module script)`);
  if (!fs.existsSync(path.join(game, entry))) throw new Error(`the page's module script ${entry} is missing in ${game}`);
  if (!/\.(m?ts|tsx)$/.test(entry)) throw new Error(`the page's module script ${entry} is not TypeScript`);
  const mode = o.mode ?? 'link';
  const title = o.name ?? gameTitle(game, html);
  const folderName = o.name ?? path.basename(game);
  const asmName = ident(folderName);
  let projectDir: string;
  if (mode === 'in-place') projectDir = game;
  else {
    const into = path.resolve((o.into ?? path.join(process.env.HOME ?? '.', 'BdvProjects')).replace(/^~(?=\/)/, process.env.HOME ?? '~'));
    projectDir = path.join(into, folderName);
    if (path.resolve(projectDir) === game) throw new Error(`the project folder would be the game folder itself (use --in-place for that, or another --into)`);
    if (fs.existsSync(projectDir) && !o.force) throw new Error(`${projectDir} already exists (another --name or --into, or --force)`);
    fs.mkdirSync(projectDir, { recursive: true });
  }
  if (mode === 'in-place' && fs.readdirSync(game).some(f => f.endsWith('.csproj')) && !o.force) throw new Error(`${game} already has a .csproj (--force replaces the import's files)`);
  if (mode === 'in-place' && fs.existsSync(path.join(game, 'project.json')) && !isWebProject(game) && !o.force) throw new Error(`${game} already has a project.json`);
  const files: string[] = [];
  let gameRef: string;
  if (mode === 'copy') {
    const dest = path.join(projectDir, 'game');
    copyGame(game, dest);
    gameRef = 'game';
  } else if (mode === 'in-place') gameRef = '.';
  else gameRef = game;   // absolute: the project folder can move, the game stays where it is
  const args = (o.args ?? '').trim();
  const pj: any = { kind: 'web', name: title, game: gameRef, html, entry };
  if (args) pj.args = args;
  const desc = gameDescription(game);
  if (desc) pj.description = desc;
  const pjFile = path.join(projectDir, 'project.json');
  fs.writeFileSync(pjFile, JSON.stringify(pj, null, 2) + '\n');
  files.push(pjFile);
  // the .csproj: dotnet build / run, tools/bdv run / editor and the Project Manager understand it
  const engineProj = path.join(ENGINE_ROOT, 'src', 'BdvEngine', 'BdvEngine.csproj');
  // (2026-12-14) the editor plugin, which brings the web plugin (DOM, three.js, Web Audio): what a web game runs on
  const editorProj = path.join(ENGINE_ROOT, 'src', 'BdvEngine.Editor', 'BdvEngine.Editor.csproj');
  const targets = path.join(TSNET_DIR, 'BdvWebGame.targets');
  const inRepo = (p: string) => !path.relative(ENGINE_ROOT, p).startsWith('..');
  const rel = (p: string) => inRepo(projectDir) ? path.relative(projectDir, p) : p;
  const csproj = `<Project Sdk="Microsoft.NET.Sdk">

  <!-- A web game imported as an engine project (docs/PROJECTS.md "Web games"). The game's folder (project.json "game")
       stays the source of truth: every build compiles its TypeScript with tsnet into obj/tsnet-web/ (BdvWebGame.targets).
       Open it with tools/bdv editor <this folder>, run it with tools/bdv run <this folder> or dotnet run. -->
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <AssemblyName>${asmName}</AssemblyName>
    <RootNamespace>${asmName}</RootNamespace>
${desc ? `    <Description>${xml(desc)}</Description>\n` : ''}${args ? `    <BdvEditorArgs>${xml(args)}</BdvEditorArgs>\n` : ''}  </PropertyGroup>

  <ItemGroup>
    <ProjectReference Include="${xml(rel(engineProj))}" />
    <ProjectReference Include="${xml(rel(editorProj))}" />
  </ItemGroup>

  <Import Project="${xml(rel(targets))}" />

</Project>
`;
  for (const old of fs.readdirSync(projectDir)) if (old.endsWith('.csproj') && old !== asmName + '.csproj' && o.force) fs.rmSync(path.join(projectDir, old));
  const csprojFile = path.join(projectDir, asmName + '.csproj');
  fs.writeFileSync(csprojFile, csproj);
  files.push(csprojFile);
  if (mode !== 'in-place') {
    const gi = path.join(projectDir, '.gitignore');
    if (!fs.existsSync(gi)) { fs.writeFileSync(gi, 'bin/\nobj/\n'); files.push(gi); }
  }
  return { projectDir, name: title, gameDir: path.resolve(projectDir, gameRef), files, mode, args };
}

/** Copy a game folder (no node_modules / dist / shots / .git; node_modules is linked to the original's). */
function copyGame(src: string, dest: string) {
  fs.mkdirSync(dest, { recursive: true });
  for (const e of fs.readdirSync(src, { withFileTypes: true })) {
    const s = path.join(src, e.name), d = path.join(dest, e.name);
    if (e.name === 'node_modules') { fs.symlinkSync(fs.realpathSync(s), d); continue; }
    if (e.name === 'dist' || e.name === 'shots' || e.name === '.git' || e.name === 'bin' || e.name === 'obj') continue;
    fs.cpSync(s, d, { recursive: true, dereference: false });
  }
}

// ═══════════════════════════════════════════════════════════════════════════════════════════════════
//  build
// ═══════════════════════════════════════════════════════════════════════════════════════════════════

export interface WebDiag { file: string; line: number; col: number; code: string; msg: string }
export interface WebBuildResult {
  ok: boolean; upToDate?: boolean; errors: WebDiag[]; warnings: WebDiag[]; tsErrors: WebDiag[]; written: string[]; files: string[];
  out: string; rootNs: string; modules: number; ms: number; phases?: Record<string, number>;
}

/** The C# entry point of a web project: runs the page (the compiled module script) in the engine's web host. */
function webMain(p: WebProject, rootNs: string): string {
  const q = (s: string) => '@"' + s.replace(/"/g, '""') + '"';
  return `// <auto-generated> tsnet: the entry point of the web project ${p.name} (docs/PROJECTS.md "Web games") </auto-generated>
#nullable disable
namespace BdvWebGame;

public static class __WebMain
{
    /// <summary>The game's folder (project.json "game").</summary>
    public const string GameDir = ${q(p.gameDir)};

    public static int Main(string[] args)
    {
        var page = new global::BdvEngine.Web.WebAppOptions
        {
            ProjectDir = GameDir,
            IndexHtml = ${q(p.html)},
            Entry = global::${rootNs}.__Program.Init,
            Args = args,${p.width ? `\n            Width = ${p.width | 0},` : ''}${p.height ? `\n            Height = ${p.height | 0},` : ''}
        };
        global::BdvEngine.Web.WebApp.Run(page);
        return global::BdvEngine.Web.WebApp.UncaughtErrors > 0 ? 1 : 0;
    }
}
`;
}

/** Compile the game a web project points at into `out` (default <project>/obj/tsnet-web): only changed files are rewritten.
 *  `old`: the previous build's program (tsnet serve). With `stamp`, an unchanged game is not compiled again (MSBuild). */
export function buildWebProject(dir: string, o: { out?: string; strict?: boolean; old?: ts.Program; stamp?: boolean } = {}, keep?: (p: ts.Program) => void): WebBuildResult {
  const t0 = Date.now();
  const p = readWebProject(dir);
  const out = path.resolve(o.out ?? path.join(p.projectDir, 'obj', 'tsnet-web'));
  fs.mkdirSync(out, { recursive: true });
  const stampFile = path.join(out, '.tsnet-web-stamp');
  const engineDll = process.env.TSNET_ENGINE_DLL;
  const stamp = JSON.stringify({
    game: p.gameDir, entry: p.entry, html: p.html, w: p.width, h: p.height, strict: !!o.strict,
    src: newestSource(p.gameDir),
    tsnet: Math.max(...fs.readdirSync(path.join(TSNET_DIR, 'src')).filter(f => f.endsWith('.ts')).map(f => fs.statSync(path.join(TSNET_DIR, 'src', f)).mtimeMs)),
    // the engine dll, BdvEngine.Core and the plugins beside it
    engine: engineDll && fs.existsSync(engineDll) ? engineFilesStamp(engineDll) : 0,
  });
  if (o.stamp && fs.existsSync(stampFile) && fs.readFileSync(stampFile, 'utf8') === stamp && fs.existsSync(path.join(out, '__webmain.cs'))) {
    const files = fs.readdirSync(out).filter(f => f.endsWith('.cs')).map(f => path.join(out, f));
    return { ok: true, upToDate: true, errors: [], warnings: [], tsErrors: [], written: [], files, out, rootNs: '', modules: 0, ms: Date.now() - t0 };
  }
  const entryAbs = path.join(p.gameDir, p.entry);
  const c = new Compiler({
    project: p.gameDir, out, entry: entryAbs, files: [entryAbs], webRoot: p.gameDir, allowTsErrors: !o.strict, strictGaps: !!o.strict,
    quiet: true, keepUnchanged: true, oldProgram: o.old,
  });
  const errors: WebDiag[] = [];
  let ok = false;
  try { ok = c.build(); }
  catch (e) {
    errors.push({ file: p.gameDir, line: 1, col: 1, code: 'TSNET', msg: `internal compiler error${c.currentNode ? ' at ' + c.where(c.currentNode) : ''}: ${(e as Error).stack ?? e}` });
  }
  if (c.program) keep?.(c.program);
  for (const d of c.diags) {
    if (d.kind !== 'error') continue;
    const m = /^(.*):(\d+):(\d+)$/.exec(d.where);
    errors.push(m ? { file: path.resolve(m[1]), line: +m[2], col: +m[3], code: 'TSNET', msg: d.msg } : { file: p.gameDir, line: 1, col: 1, code: 'TSNET', msg: d.msg });
  }
  if (o.strict) errors.push(...c.tsDiags.map(d => ({ ...d })));
  const warnings: WebDiag[] = o.strict ? [] : c.gapSites.map(g => ({ file: g.file, line: g.line, col: g.col, code: 'TSNETGAP', msg: 'engine gap: ' + g.msg }));
  const tsErrors: WebDiag[] = o.strict ? [] : c.tsDiags;
  const files = [...c.outFiles];
  const written = [...c.written];
  ok = ok && errors.length === 0;
  if (ok) {
    // the entry point (namespace of the compiled program: its root namespace)
    const mainFile = path.join(out, '__webmain.cs');
    const text = webMain(p, c.rootNs);
    if (!fs.existsSync(mainFile) || fs.readFileSync(mainFile, 'utf8') !== text) { fs.writeFileSync(mainFile, text); written.push(mainFile); }
    files.push(mainFile);
    fs.writeFileSync(stampFile, stamp);
  } else { try { fs.rmSync(stampFile); } catch { } }
  return { ok, errors, warnings, tsErrors, written, files, out, rootNs: c.rootNs, modules: c.modules.length, ms: Date.now() - t0, phases: c.phaseMs };
}

/** A stable short id of a path (thumbnails, caches). */
export function pathHash(p: string): string { return crypto.createHash('sha1').update(path.resolve(p)).digest('hex').slice(0, 8); }
