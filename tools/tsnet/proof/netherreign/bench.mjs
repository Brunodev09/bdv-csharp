#!/usr/bin/env node
// tsnet performance benchmark on real code: Netherreign's simulation (the proof driver), Node vs compiled C#.
//   node tools/tsnet/proof/netherreign/bench.mjs [--days N] [--runs R] [--no-node] [--no-build] [--env K=V]… [--rc Knob=V]… [--label X]
// Builds once (stage → tsnet → Roslyn, the assembly saved to .cache/netherreign/bench/Netherreign.dll), then runs the
// driver R times in fresh processes on each side and prints the median / min of boot and simulate times (the
// driver's own [timing] line: boot = world generation + village planning + module setup, simulate = N game days).
// The C# side loads the pre-built assembly (no Roslyn in the process — like a shipped game); --env sets runtime knobs
// for the C# processes (e.g. --env DOTNET_TieredPGO=1 --env DOTNET_TieredCompilation=1). Traces of every run are
// compared with Node's; a mismatch fails the benchmark.
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const tsnet = path.resolve(here, '../..');
const work = path.join(tsnet, '.cache/netherreign');
const benchDir = path.join(tsnet, '.cache/netherreign-bench');   // outside the staged tree (stage.mjs wipes it)
const args = process.argv.slice(2);
const opt = (k, d) => args.includes(k) ? args[args.indexOf(k) + 1] : d;
const days = +opt('--days', 10), runs = +opt('--runs', 5);
// a 64 MB gen-0 budget (env only: the GC reads it before managed code runs): JS-style code allocates many short-lived
// temporaries; fewer gen-0 collections, each as cheap (the cost follows what survives) — see docs/TSNET.md §9
const env = { DOTNET_GCgen0size: '0x4000000', ...process.env };
args.forEach((a, i) => { if (a === '--env') { const [k, v] = args[i + 1].split('='); env[k] = v; } });
// --rc Name=value: a runtimeconfig.json knob for the C# runs (e.g. --rc System.Runtime.TieredCompilation=true)
const rcKnobs = args.flatMap((a, i) => a === '--rc' ? [args[i + 1].split('=')] : []);
const sh = (cmd, a, o = {}) => spawnSync(cmd, a, { encoding: 'utf8', maxBuffer: 256 << 20, ...o });
const drv = path.join(work, 'src/driver.ts');
const dll = path.join(benchDir, 'Netherreign.dll');
const runner = path.join(tsnet, 'runner/bin/Release/net10.0/TsnetRunner.dll');

if (!args.includes('--no-build')) {
  const st = sh(process.execPath, [path.join(here, 'stage.mjs')]);
  if (st.status !== 0) { console.log(st.stdout + st.stderr); process.exit(1); }
  fs.writeFileSync(drv, fs.readFileSync(drv, 'utf8').replace(/const DAYS = \d+;/, `const DAYS = ${days};`));
  const t1 = Date.now();
  const extra = args.flatMap((a, i) => a === '--tsnet' ? [args[i + 1]] : []);   // e.g. --tsnet --no-version
  const tc = sh(process.execPath, [path.join(tsnet, 'src/cli.ts'), 'build', path.join(work, 'tsconfig.json'), '--out', path.join(work, 'gen'), '--namespace', 'Netherreign', '--entry', drv, '--quiet', ...extra], { cwd: work });
  if (tc.status !== 0) { console.log(tc.stdout + tc.stderr); process.exit(1); }
  const tsnetMs = Date.now() - t1;
  const report = JSON.parse(fs.readFileSync(path.join(work, 'gen/tsnet-report.json'), 'utf8'));
  // rebuild the runner when the runtime is newer than the built engine
  const eng = path.join(path.dirname(runner), 'BdvEngine.dll');
  const stamp = fs.existsSync(eng) ? fs.statSync(eng).mtimeMs : 0;
  const rt = path.resolve(tsnet, '../../src/BdvEngine.WebCompat/Js');
  const srcs = [...fs.readdirSync(rt).map(f => path.join(rt, f)), path.resolve(tsnet, '../../src/BdvEngine.WebCompat/Three/Core/JsRuntime.cs'), path.resolve(tsnet, '../../src/BdvEngine.WebCompat/Three/Core/JsMath.cs'), path.resolve(tsnet, '../../src/BdvEngine.WebCompat/Three/Core/JsMath.Exact.cs'), path.join(tsnet, 'runner/Program.cs')];
  if (srcs.some(f => fs.existsSync(f) && fs.statSync(f).mtimeMs > stamp)) {
    const b = sh('dotnet', ['build', path.join(tsnet, 'runner/TsnetRunner.csproj'), '-c', 'Release', '-nologo', '-v', 'q']);
    if (b.status !== 0) { console.log(b.stdout.split('\n').filter(l => / error /.test(l)).slice(0, 20).join('\n')); process.exit(1); }
  }
  fs.mkdirSync(benchDir, { recursive: true });
  // compile + emit the assembly (one run; its trace is checked like the others)
  const cr = sh('dotnet', [runner, path.join(work, 'gen'), '--entry', 'src/driver.ts', '--time', '--emit', dll, '--out', path.join(benchDir, 'cs_build_trace.txt')], { cwd: work, env });
  if (cr.status !== 0) { console.log(cr.stderr.slice(0, 4000)); process.exit(1); }
  const compile = (cr.stderr.match(/compile (\d+) ms/) ?? ['', '?'])[1];
  console.log(`build: tsnet ${tsnetMs} ms (${report.fallbacks.count} dynamic fallbacks), Roslyn ${compile} ms`);
}
const curDays = +(fs.readFileSync(drv, 'utf8').match(/const DAYS = (\d+);/)[1]);
if (curDays !== days) { console.log(`the built driver runs ${curDays} days (rebuild without --no-build)`); process.exit(1); }

const parse = (stderr) => {
  const m = stderr.match(/\[timing\] boot ([\d.]+) ms, simulate \d+ days \(\d+ steps\) ([\d.]+) ms/);
  return m ? { boot: +m[1], sim: +m[2] } : null;
};
const med = (xs) => { const s = [...xs].sort((a, b) => a - b); return s.length % 2 ? s[(s.length - 1) >> 1] : (s[s.length / 2 - 1] + s[s.length / 2]) / 2; };
const summary = (name, rs) => `${name.padEnd(6)} boot ${med(rs.map(r => r.boot)).toFixed(0).padStart(5)} ms (min ${Math.min(...rs.map(r => r.boot)).toFixed(0)})   simulate ${days} days ${med(rs.map(r => r.sim)).toFixed(0).padStart(6)} ms (min ${Math.min(...rs.map(r => r.sim)).toFixed(0)}, max ${Math.max(...rs.map(r => r.sim)).toFixed(0)})`;

let nodeTrace = null;
const node = [];
if (!args.includes('--no-node')) {
  for (let i = 0; i < runs; i++) {
    const r = sh(process.execPath, ['--import', path.join(tsnet, 'node/register.mjs'), drv], { cwd: work });
    if (r.status !== 0) { console.log('node failed\n' + r.stderr); process.exit(1); }
    nodeTrace ??= r.stdout;
    node.push(parse(r.stderr));
  }
  fs.writeFileSync(path.join(benchDir, 'node_trace.txt'), nodeTrace);
  fs.writeFileSync(path.join(benchDir, `node_trace_${days}.txt`), nodeTrace);
} else if (fs.existsSync(path.join(benchDir, `node_trace_${days}.txt`))) nodeTrace = fs.readFileSync(path.join(benchDir, `node_trace_${days}.txt`), 'utf8');
if (nodeTrace == null) {
  // no reference trace for this many days yet: one Node run (not timed) to verify the C# traces against
  const r = sh(process.execPath, ['--import', path.join(tsnet, 'node/register.mjs'), drv], { cwd: work });
  if (r.status !== 0) { console.log('node failed\n' + r.stderr); process.exit(1); }
  nodeTrace = r.stdout;
  fs.writeFileSync(path.join(benchDir, `node_trace_${days}.txt`), nodeTrace);
}

const cs = [];
let ok = true;
const execArgs = [];
if (rcKnobs.length) {
  const rc = JSON.parse(fs.readFileSync(runner.replace(/\.dll$/, '.runtimeconfig.json'), 'utf8'));
  for (const [k, v] of rcKnobs) rc.runtimeOptions.configProperties[k] = v === 'true' ? true : v === 'false' ? false : isNaN(+v) ? v : +v;
  const rcFile = path.join(benchDir, 'bench.runtimeconfig.json');
  fs.writeFileSync(rcFile, JSON.stringify(rc, null, 2));
  execArgs.push('exec', '--runtimeconfig', rcFile);
}
for (let i = 0; i < runs; i++) {
  const out = path.join(benchDir, 'cs_trace.txt');
  const r = sh('dotnet', [...execArgs, runner, dll, '--entry', 'src/driver.ts', '--time', '--out', out], { cwd: work, env });
  if (r.status !== 0) { console.log('C# failed\n' + r.stderr.slice(0, 3000)); process.exit(1); }
  const t = parse(r.stderr); cs.push(t);
  const gc = (r.stderr.match(/GC gen0[^\n]*/) ?? [''])[0];
  if (i === 0 && gc) console.log(`C# run 1: ${gc}`);
  if (nodeTrace != null && fs.readFileSync(out, 'utf8') !== nodeTrace) { ok = false; console.log(`C# run ${i + 1}: TRACE DIFFERS from Node`); }
}
console.log(`--- ${opt('--label', 'bench')}: ${days} days, ${runs} runs each (median)`);
if (node.length) console.log(summary('Node', node));
console.log(summary('C#', cs));
if (node.length) console.log(`C# vs Node: boot ${(med(node.map(r => r.boot)) / med(cs.map(r => r.boot))).toFixed(2)}×, simulate ${(med(node.map(r => r.sim)) / med(cs.map(r => r.sim))).toFixed(2)}× (> 1 = C# faster)`);
if (!ok) process.exit(1);
