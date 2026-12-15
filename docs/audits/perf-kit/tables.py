#!/usr/bin/env python3
"""Numbers for the report tables: pooled medians over all comparable C#/TS pairs."""
import json, os, re, statistics as st
R = os.path.expanduser('~/dev/bdv-perf/raw')
SETS = {
    'Netherreign': [('main', 'Netherreign'), ('main2', 'Netherreign'), ('main3', 'Netherreign'), ('main4', 'Netherreign')],
    'NovaRoma': [('parity', 'NovaRoma'), ('main2', 'NovaRoma'), ('main3', 'NovaRoma'), ('main4', 'NovaRoma')],
    'NovaRoma-shipped': [('main', 'NovaRoma')],
    'DarkerBelow': [('parity', 'DarkerBelow'), ('main2', 'DarkerBelow'), ('main3', 'DarkerBelow'), ('main4', 'DarkerBelow')],
    'DarkerBelow-24lights': [('db24', 'DarkerBelow')],
}
def med(xs):
    xs = [x for x in xs if isinstance(x, (int, float)) and x == x]
    return st.median(xs) if xs else None
def cs_load(f):
    log = f[:-5] + '.log'
    m = re.search(r'load: ([\d.]+)', open(log).read()) if os.path.exists(log) else None
    return float(m.group(1)) if m else None
res = {}
for name, parts in SETS.items():
    C, T, P = [], [], []
    for tag, g in parts:
        for r in range(1, 6):
            fc, ft = f'{R}/{tag}/r{r}_cs_{g}.json', f'{R}/{tag}/r{r}_ts_{g}.json'
            if not (os.path.exists(fc) and os.path.exists(ft)): continue
            c, t = json.load(open(fc)), json.load(open(ft))
            c['_load'] = cs_load(fc); t['_load'] = t['load'][0]
            C.append(c); T.append(t); P.append((c, t))
    if not P: continue
    o = {'n': len(P)}
    cm = lambda k: med([c.get(k) for c in C])
    tm = lambda k: med([t.get(k) for t in T])
    o['cs.frame'] = cm('frame.med'); o['ts.frame'] = tm('interval.med')
    o['cs.p95'] = cm('frame.p95'); o['ts.p95'] = tm('interval.p95')
    o['ratio.frame'] = med([t['interval.med'] / c['frame.med'] for c, t in P])
    o['ratio.frame.each'] = [round(t['interval.med'] / c['frame.med'], 2) for c, t in P]
    o['cs.cpuwall'] = med([c['upd.mean'] + c['ren.mean'] for c in C]); o['ts.cpu'] = tm('cpu.mean')
    o['ratio.cpu'] = med([t['cpu.mean'] / (c['upd.mean'] + c['ren.mean']) for c, t in P])
    o['cs.threadcpu'] = cm('mainThreadCpuMs.perFrame'); o['cs.proccpu'] = cm('processCpuMs.perFrame')
    pc = [t['cdp'].get('procCpuMsPerFrame') for t in T if t['cdp'].get('procCpuMsPerFrame')]
    if pc:
        o['ts.renderercpu'] = med([p.get('renderer') for p in pc]); o['ts.gpuproccpu'] = med([p.get('GPU') for p in pc])
        o['ts.totalcpu'] = med([sum(v for v in p.values()) for p in pc])
        pairs = [(c, t) for c, t in P if t['cdp'].get('procCpuMsPerFrame') and c.get('processCpuMs.perFrame')]
        o['ratio.totalcpu'] = med([sum(t['cdp']['procCpuMsPerFrame'].values()) / c['processCpuMs.perFrame'] for c, t in pairs])
    for k in ['upd.game.mean', 'upd.scene.mean', 'upd.audio.mean', 'ren.rebake.mean', 'ren.mesh.collect.mean', 'ren.mesh.shadow.mean', 'ren.mesh.draw.mean',
              'ren.post.mean', 'ren.hud.mean', 'ren.imgui.mean', 'gap.mean', 'pacewait.mean', 'drawCalls.med', 'verts.med', 'useProgram.perFrame', 'uniforms.perFrame',
              'texBinds.perFrame', 'allocMainKB.mean', 'allocTotalKB.perFrame', 'gc0PerMin', 'gc1PerMin', 'gc2PerMin', 'gcPauseMsTotal', 'readyMs', 'firstFrameMs', 'heapMB']:
        o['cs.' + k] = cm(k)
    for k in [k for k in C[-1] if k.startswith('game.')]:
        o['cs.' + k] = cm(k)
    for k in [k for k in T[0] if k.endswith('.mean') and k not in ('interval.mean',)]:
        o['ts.' + k] = tm(k)
    for k in ['calls.med', 'tris.med', 'programs', 'allocKBPerFrame', 'heapMB', 'loadMs']:
        o['ts.' + k] = tm(k)
    o['ts.layout+style'] = med([(t['cdp'].get('LayoutDuration.msPerFrame') or 0) + (t['cdp'].get('RecalcStyleDuration.msPerFrame') or 0) for t in T])
    o['ts.taskdur'] = med([t['cdp'].get('TaskDuration.msPerFrame') for t in T])
    o['loads.cs'] = [round(c['_load'] or 0) for c in C]; o['loads.ts'] = [round(t['_load']) for t in T]
    res[name] = o
json.dump(res, open(f'{R}/tables.json', 'w'), indent=1)
for name, o in res.items():
    print(f'== {name} (n={o["n"]})')
    for k, v in o.items():
        if k == 'n': continue
        print(f'   {k:28} {v if not isinstance(v, float) else round(v, 3)}')
