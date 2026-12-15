#!/usr/bin/env node
// tsnet differential test suite: every tools/tsnet/tests/*.ts runs in Node and compiled through tsnet → C#; the
// console output must be byte-identical.
//   node tools/tsnet/test.mjs [filter] [--runtime-src] [--keep]
// --runtime-src compiles src/BdvEngine.WebCompat/Js/*.cs from source into the test assembly (no engine rebuild needed).
import { spawn, spawnSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import os from 'node:os';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(here, '../..');
const testsDir = path.join(here, 'tests');
const cache = path.join(here, '.cache');
const args = process.argv.slice(2);
const filter = args.find(a => !a.startsWith('--')) ?? null;
const runtimeSrc = args.includes('--runtime-src');
fs.mkdirSync(path.join(cache, 'expected'), { recursive: true });

const tests = fs.readdirSync(testsDir).filter(f => f.endsWith('.ts') && !f.endsWith('.d.ts')).map(f => f.slice(0, -3)).sort();
const selected = filter ? tests.filter(t => t.includes(filter)) : tests;

// ── 1. expected output from Node (cached by content hash of the test + its helper dir) ─────────────
function hashOf(t) {
  const h = crypto.createHash('sha1');
  h.update(fs.readFileSync(path.join(testsDir, t + '.ts')));
  const sub = path.join(testsDir, t);
  if (fs.existsSync(sub)) for (const f of fs.readdirSync(sub).sort()) h.update(f + fs.readFileSync(path.join(sub, f)));
  return h.digest('hex');
}
function runNode(t) {
  return new Promise(resolve => {
    const p = spawn(process.execPath, ['--import', path.join(here, 'node/register.mjs'), path.join(testsDir, t + '.ts')], { stdio: ['ignore', 'pipe', 'pipe'] });
    let out = '', err = '';
    p.stdout.on('data', d => out += d);
    p.stderr.on('data', d => err += d);
    p.on('close', code => resolve({ out, err, code }));
  });
}
const t0 = Date.now();
const queue = selected.slice();
let nodeFails = 0;
async function worker() {
  while (queue.length) {
    const t = queue.shift();
    const h = hashOf(t);
    const ef = path.join(cache, 'expected', t + '.txt');
    const hf = path.join(cache, 'expected', t + '.hash');
    if (fs.existsSync(ef) && fs.existsSync(hf) && fs.readFileSync(hf, 'utf8') === h) continue;
    const r = await runNode(t);
    if (r.code !== 0) { nodeFails++; console.log(`NODE FAIL ${t} (exit ${r.code}): ${r.err.split('\n').slice(0, 4).join(' | ')}`); continue; }
    fs.writeFileSync(ef, r.out);
    fs.writeFileSync(hf, h);
  }
}
await Promise.all(Array.from({ length: Math.min(8, os.cpus().length) }, worker));
const tNode = Date.now() - t0;

// ── 2. compile every test with tsnet (one TS program, one namespace per test) ─────────────────────
const keep = args.includes('--keep');
const runDir = path.join(cache, keep ? 'last' : 'run-' + process.pid);
fs.rmSync(runDir, { recursive: true, force: true });
const gen = path.join(runDir, 'gen');
const t1 = Date.now();
const files = selected.map(t => ['--file', path.join(testsDir, t + '.ts')]).flat();
const tc = spawnSync(process.execPath, [path.join(here, 'src/cli.ts'), 'build', testsDir, '--out', gen, '--namespace', 'TsnetTests', '--quiet', ...(args.includes('--no-lines') ? ['--no-lines'] : []), ...files], { encoding: 'utf8' });
const tTsnet = Date.now() - t1;
if (tc.status === 3 || (tc.status !== 0 && !fs.existsSync(path.join(gen, '__program.cs')))) { console.log(tc.stdout + tc.stderr); process.exit(1); }
const report = JSON.parse(fs.readFileSync(path.join(gen, 'tsnet-report.json'), 'utf8'));
const tsnetErrors = report.errors;
// tests with tsnet errors are failures (their files are dropped from the C# build)
const badByTest = new Map();
for (const e of tsnetErrors) {
  const m = /tests\/([^/:.]+)/.exec(e.where);
  const t = m ? m[1] : '?';
  if (!badByTest.has(t)) badByTest.set(t, []);
  badByTest.get(t).push(`${e.where}: ${e.msg}`);
}
for (const t of badByTest.keys()) {
  for (const f of fs.readdirSync(gen)) if (f === t + '.cs' || f.startsWith(t + '.')) fs.rmSync(path.join(gen, f));
  const prog = path.join(gen, '__program.cs');
  fs.writeFileSync(prog, fs.readFileSync(prog, 'utf8').split('\n').filter(l => !l.includes(`["${t}.ts"]`) && !l.includes(`global::TsnetTests.${t}.`)).join('\n'));
}

// ── 3. compile the C# in memory and run every entry ───────────────────────────────────────────────
const runner = path.join(here, 'runner/bin/Release/net10.0/TsnetRunner.dll');
// rebuild the runner (and with it the engine + runtime) when runtime or runner sources changed (the JS runtime is in the
// web plugin since the 2026-12-14 engine split: its dll is the stamp)
{
  const stamp = fs.existsSync(runner) ? fs.statSync(path.join(path.dirname(runner), 'BdvEngine.WebCompat.dll')).mtimeMs : 0;
  const srcs = [...fs.readdirSync(path.join(root, 'src/BdvEngine.WebCompat/Js')).map(f => path.join(root, 'src/BdvEngine.WebCompat/Js', f)), path.join(here, 'runner/Program.cs'),
    path.join(root, 'src/BdvEngine.WebCompat/Three/Core/JsRuntime.cs'), path.join(root, 'src/BdvEngine.WebCompat/Three/Core/JsMath.cs'), path.join(root, 'src/BdvEngine.WebCompat/Three/Core/JsMath.Exact.cs'), path.join(here, 'runner/TsnetRunner.csproj')];
  const lock = path.join(cache, 'build.lock');
  const alive = (pid) => { try { process.kill(pid, 0); return true; } catch { return false; } };
  const waitLock = () => {
    const t = Date.now();
    while (fs.existsSync(lock) && Date.now() - t < 300000) {
      const owner = +fs.readFileSync(lock, 'utf8');
      if (!owner || !alive(owner)) { fs.rmSync(lock, { force: true }); break; }
      spawnSync('sleep', ['1']);
    }
  };
  waitLock();
  const stamp2 = fs.existsSync(runner) ? fs.statSync(path.join(path.dirname(runner), 'BdvEngine.WebCompat.dll')).mtimeMs : 0;
  if (!runtimeSrc && srcs.some(f => fs.statSync(f).mtimeMs > Math.max(stamp, stamp2))) {
    fs.writeFileSync(lock, String(process.pid));
    const b = spawnSync('dotnet', ['build', path.join(here, 'runner/TsnetRunner.csproj'), '-c', 'Release', '-nologo', '-v', 'q'], { encoding: 'utf8' });
    fs.rmSync(lock, { force: true });
    if (b.status !== 0) { console.log(b.stdout.split('\n').filter(l => / error /.test(l)).slice(0, 30).join('\n')); console.log('runtime/runner build failed'); process.exit(1); }
  }
}
const rargs = [runner, gen, '--tests', path.join(cache, 'expected'), path.join(runDir, 'actual')];
if (runtimeSrc) rargs.push('--runtime-src', path.join(root, 'src/BdvEngine.WebCompat/Js'));
if (filter) rargs.push('--filter', filter);
const t2 = Date.now();
const rr = spawnSync('dotnet', rargs, { encoding: 'utf8', maxBuffer: 64 << 20 });
const tRun = Date.now() - t2;
let out = rr.stdout + rr.stderr;
const m = /tsnet differential: (\d+) passed, (\d+) failed/.exec(out);
let pass = m ? +m[1] : 0, fail = m ? +m[2] : 0;
for (const [t, errs] of badByTest) { if (filter && !t.includes(filter)) continue; fail++; console.log(`FAIL ${t}: tsnet errors\n    ${errs.slice(0, 4).join('\n    ')}`); }
console.log(out.trim().split('\n').filter(l => !l.startsWith('tsnet differential:')).join('\n'));
const total = pass + fail;
console.log(`node ${tNode} ms, tsnet ${tTsnet} ms, C# compile+run ${tRun} ms`);
console.log(`tsnet report: ${report.fallbacks.count} dynamic fallbacks, ${report.deviations.count} deviations, ${tsnetErrors.length} errors`);
console.log(`TSNET TESTS: ${pass}/${total} passed${nodeFails ? `, ${nodeFails} node failures` : ''}`);

// ── 4. constructs outside the subset: tsnet must refuse them with a clear error at the right file:line ──
// tests/unsupported/*.ts start with `// expect-error: <text>`; every file must get an error containing <text>,
// located in that file (one tsnet build over the directory, one entry per file).
let unsupOk = 0, unsupTotal = 0;
const unsupDir = path.join(testsDir, 'unsupported');
if (fs.existsSync(unsupDir) && !filter) {
  const ufiles = fs.readdirSync(unsupDir).filter(f => f.endsWith('.ts')).sort();
  const uout = path.join(runDir, 'unsupported');
  const ur = spawnSync(process.execPath, [path.join(here, 'src/cli.ts'), 'build', unsupDir, '--out', uout, '--namespace', 'TsnetUnsupported', '--quiet', ...ufiles.map(f => ['--file', path.join(unsupDir, f)]).flat()], { encoding: 'utf8' });
  const ureport = fs.existsSync(path.join(uout, 'tsnet-report.json')) ? JSON.parse(fs.readFileSync(path.join(uout, 'tsnet-report.json'), 'utf8')) : { errors: [] };
  if (!ureport.errors.length && ur.status !== 0) console.log((ur.stdout + ur.stderr).slice(0, 2000));
  for (const f of ufiles) {
    unsupTotal++;
    const first = fs.readFileSync(path.join(unsupDir, f), 'utf8').split('\n')[0];
    const want = /expect-error:\s*(.*)$/.exec(first)?.[1]?.trim();
    const errs = ureport.errors.filter(e => e.where.includes('/unsupported/' + f + ':'));
    const hit = want ? errs.find(e => e.msg.includes(want)) : null;
    if (hit && /:\d+:\d+$/.test(hit.where)) unsupOk++;
    else console.log(`UNSUPPORTED-CONSTRUCT FAIL ${f}: expected an error containing '${want}', got: ${errs.map(e => e.where.replace(/.*\//, '') + ' ' + e.msg).join(' | ') || 'none'}`);
  }
  console.log(`TSNET UNSUPPORTED-CONSTRUCT TESTS: ${unsupOk}/${unsupTotal} refused with a clear file:line error`);
}
if (!keep) fs.rmSync(runDir, { recursive: true, force: true });
process.exit(fail === 0 && nodeFails === 0 && total > 0 && unsupOk === unsupTotal ? 0 : 1);
