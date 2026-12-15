#!/usr/bin/env node
// tsnet proof on real code: Netherreign's simulation, headless, Node vs compiled C#.
//   node tools/tsnet/proof/netherreign/run.mjs [--days N] [--skip-stage]
// 1. stage the simulation sources (stage.mjs), 2. run driver.ts in Node → node_trace.txt,
// 3. tsnet → C#, 4. compile (Roslyn → bin/Netherreign.dll), then run it in .NET → cs_trace.txt, 5. compare byte for
// byte; report timings.
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const tsnet = path.resolve(here, '../..');
const work = path.join(tsnet, '.cache/netherreign');
const args = process.argv.slice(2);
const days = args.includes('--days') ? +args[args.indexOf('--days') + 1] : 2;
const sh = (cmd, a, opts = {}) => { const r = spawnSync(cmd, a, { encoding: 'utf8', maxBuffer: 256 << 20, ...opts }); return r; };
// the compiled program runs with a 64 MB gen-0 budget (docs/TSNET.md §9)
const runEnv = { DOTNET_GCgen0size: '0x4000000', ...process.env };

if (!args.includes('--skip-stage')) {
  const st = sh(process.execPath, [path.join(here, 'stage.mjs')]);
  if (st.status !== 0) { console.log(st.stdout + st.stderr); process.exit(1); }
  console.log(st.stdout.trim());
}
// days → driver constant (the same source runs on both sides)
const drv = path.join(work, 'src/driver.ts');
const detailFrom = args.includes('--detail-from') ? +args[args.indexOf('--detail-from') + 1] : -1;
fs.writeFileSync(drv, fs.readFileSync(drv, 'utf8').replace(/const DAYS = \d+;/, `const DAYS = ${days};`).replace(/const DETAIL_FROM = -?\d+;/, `const DETAIL_FROM = ${detailFrom};`));

const t0 = Date.now();
const nr = sh(process.execPath, ['--import', path.join(tsnet, 'node/register.mjs'), drv], { cwd: work });
if (nr.status !== 0) { console.log('node run failed\n' + nr.stderr); process.exit(1); }
fs.writeFileSync(path.join(work, 'node_trace.txt'), nr.stdout);
const nodeTiming = (nr.stderr.match(/\[timing\][^\n]*/) ?? [''])[0];
console.log(`node:   ${nr.stdout.split('\n').length - 1} trace lines, ${Date.now() - t0} ms wall; ${nodeTiming}`);

const t1 = Date.now();
const tc = sh(process.execPath, [path.join(tsnet, 'src/cli.ts'), 'build', path.join(work, 'tsconfig.json'), '--out', path.join(work, 'gen'), '--namespace', 'Netherreign', '--entry', drv, '--quiet'], { cwd: work });
if (tc.status !== 0) { console.log(tc.stdout + tc.stderr); console.log('tsnet failed'); process.exit(1); }
const report = JSON.parse(fs.readFileSync(path.join(work, 'gen/tsnet-report.json'), 'utf8'));
console.log(`tsnet:  ${report.modules} modules → C# in ${Date.now() - t1} ms; ${report.fallbacks.count} dynamic fallbacks, ${report.deviations.count} deviations, ${report.errors.length} errors`);

const runner = path.join(tsnet, 'runner/bin/Release/net10.0/TsnetRunner.dll');
{
  // rebuild the runner (engine + runtime) when the runtime sources are newer than the built engine
  const dll = path.join(path.dirname(runner), 'BdvEngine.dll');
  const stamp = fs.existsSync(dll) ? fs.statSync(dll).mtimeMs : 0;
  const rt = path.resolve(tsnet, '../../src/BdvEngine.WebCompat/Js');
  const srcs = [...fs.readdirSync(rt).map(f => path.join(rt, f)), path.resolve(tsnet, '../../src/BdvEngine.WebCompat/Three/Core/JsRuntime.cs'), path.resolve(tsnet, '../../src/BdvEngine.WebCompat/Three/Core/JsMath.cs'), path.resolve(tsnet, '../../src/BdvEngine.WebCompat/Three/Core/JsMath.Exact.cs'), path.join(tsnet, 'runner/Program.cs'), path.join(tsnet, 'runner/TsnetRunner.csproj')];
  if (srcs.some(f => fs.existsSync(f) && fs.statSync(f).mtimeMs > stamp)) {
    const b = sh('dotnet', ['build', path.join(tsnet, 'runner/TsnetRunner.csproj'), '-c', 'Release', '-nologo', '-v', 'q']);
    if (b.status !== 0) { console.log(b.stdout.split('\n').filter(l => / error /.test(l)).slice(0, 20).join('\n')); console.log('runner build failed'); process.exit(1); }
  }
}
const t2 = Date.now();
const csTrace = path.join(work, 'cs_trace.txt');
// compile (Roslyn) and run in two processes, as a built game runs: the run's JIT is then not queued behind Roslyn's
// own tier-up, and its heap starts clean
const dllOut = path.join(work, 'bin/Netherreign.dll');
fs.mkdirSync(path.dirname(dllOut), { recursive: true });
const cc = sh('dotnet', [runner, path.join(work, 'gen'), '--emit-only', dllOut, '--time'], { cwd: work, timeout: 10 * 60 * 1000 });
if (cc.status !== 0) { console.log(cc.stderr.split('\n').slice(0, 40).join('\n')); console.log('C# compile failed'); process.exit(1); }
const compile = (cc.stderr.match(/compile (\d+) ms/) ?? ['', '?'])[1];
const cr = sh('dotnet', [runner, dllOut, '--entry', 'src/driver.ts', '--time', '--out', csTrace], { cwd: work, timeout: 40 * 60 * 1000, env: runEnv });
cr.stdout = fs.existsSync(csTrace) ? fs.readFileSync(csTrace, 'utf8') : '';
const csTiming = (cr.stderr.match(/\[timing\][^\n]*/) ?? [''])[0];
if (cr.status !== 0) { console.log(cr.stderr.split('\n').slice(0, 40).join('\n')); }
console.log(`C#:     ${cr.stdout.split('\n').length - 1} trace lines, Roslyn compile ${compile} ms, ${Date.now() - t2} ms wall; ${csTiming}`);

// errors the program reports (console.error, e.g. a caught exception inside a behaviour) must match too
const errLines = (t) => (t ?? '').split('\n').filter(l => l.trim() && !l.startsWith('[timing]') && !l.startsWith('[tsnet runner]'));
const en = errLines(nr.stderr), ec = errLines(cr.stderr);
if (en.join('\n') !== ec.join('\n')) {
  console.log(`STDERR DIFFERS (node ${en.length} lines, C# ${ec.length} lines):\n  node: ${en[0] ?? '<none>'}\n  C#:   ${ec[0] ?? '<none>'}`);
  process.exitCode = 1;
}
const a = nr.stdout.split('\n'), b = cr.stdout.split('\n');
let i = 0; while (i < a.length && i < b.length && a[i] === b[i]) i++;
if (nr.stdout === cr.stdout && en.join('\n') === ec.join('\n')) console.log(`NETHERREIGN TRACES IDENTICAL (${a.length - 1} lines, ${days} game days)`);
else {
  console.log(`NETHERREIGN TRACES DIFFER at line ${i + 1}:\n  node: ${a[i] ?? '<eof>'}\n  C#:   ${b[i] ?? '<eof>'}`);
  process.exitCode = 1;
}
