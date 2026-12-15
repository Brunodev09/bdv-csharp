#!/usr/bin/env python3
"""Aggregate interleaved rounds: median across rounds of each run's per-frame medians/means."""
import json, glob, os, re, statistics as st, sys

tag = sys.argv[1] if len(sys.argv) > 1 else 'main'
R = os.path.expanduser(f'~/dev/bdv-perf/raw/{tag}')
games = ['Netherreign', 'NovaRoma', 'DarkerBelow']

def load(side, g):
    out = []
    for f in sorted(glob.glob(f'{R}/r*_{side}_{g}.json')):
        try:
            d = json.load(open(f))
        except Exception:
            continue
        if side == 'cs':
            log = f[:-5] + '.log'
            m = re.search(r'load: ([\d.]+)', open(log).read()) if os.path.exists(log) else None
            d['_load'] = float(m.group(1)) if m else None
        else:
            d['_load'] = d['load'][0]
        out.append(d)
    return out

def med(xs):
    xs = [x for x in xs if isinstance(x, (int, float))]
    return st.median(xs) if xs else None

def fmt(x, n=2):
    return '—' if x is None else (f'{x:.{n}f}' if isinstance(x, float) else str(x))

res = {}
for g in games:
    cs, ts = load('cs', g), load('ts', g)
    keys_cs = sorted({k for d in cs for k in d if isinstance(d[k], (int, float))})
    keys_ts = sorted({k for d in ts for k in d if isinstance(d[k], (int, float))})
    rc = {k: med([d.get(k) for d in cs]) for k in keys_cs}
    rt = {k: med([d.get(k) for d in ts]) for k in keys_ts}
    rt['cdp'] = {k: med([d['cdp'].get(k) for d in ts]) for k in (ts[0]['cdp'] if ts else {})}
    rc['_runs'] = len(cs); rt['_runs'] = len(ts)
    rc['_frames_each'] = [round(d.get('frame.med', 0), 2) for d in cs]
    rt['_frames_each'] = [round(d.get('interval.med', 0), 2) for d in ts]
    rc['_cpu_each'] = [round(d.get('upd.mean', 0) + d.get('ren.mean', 0), 2) for d in cs]
    rt['_cpu_each'] = [round(d.get('cpu.mean', 0), 2) for d in ts]
    rc['_loads'] = [d['_load'] for d in cs]; rt['_loads'] = [round(d['_load'], 1) for d in ts]
    res[g] = {'cs': rc, 'ts': rt}
json.dump(res, open(f'{R}/agg.json', 'w'), indent=1)
for g in games:
    c, t = res[g]['cs'], res[g]['ts']
    print(f'== {g}: C# runs {c["_runs"]} frame.med {c["_frames_each"]} cpu.mean {c["_cpu_each"]} loads {c["_loads"]}')
    print(f'   TS runs {t["_runs"]} interval.med {t["_frames_each"]} cpu.mean {t["_cpu_each"]} loads {t["_loads"]}')
    cf, tf = c.get('frame.med'), t.get('interval.med')
    ccpu = (c.get('upd.mean') or 0) + (c.get('ren.mean') or 0)
    print(f'   frame ms: C# {fmt(cf)}  TS {fmt(tf)}  ratio TS/C# {fmt(tf / cf if cf and tf else None)}')
    print(f'   CPU ms/frame (mean): C# {fmt(ccpu)}  TS {fmt(t.get("cpu.mean"))}  three.render {fmt(t.get("three.render.mean"))}')
    print(f'   C# split: upd {fmt(c.get("upd.mean"))} (game {fmt(c.get("upd.game.mean"))}, scene {fmt(c.get("upd.scene.mean"))}, audio {fmt(c.get("upd.audio.mean"), 3)}) | '
          f'ren {fmt(c.get("ren.mean"))} (rebake {fmt(c.get("ren.rebake.mean"))}, collect {fmt(c.get("ren.mesh.collect.mean"))}, shadow {fmt(c.get("ren.mesh.shadow.mean"))}, draw {fmt(c.get("ren.mesh.draw.mean"))}, post {fmt(c.get("ren.post.mean"))}, hud {fmt(c.get("ren.hud.mean"))}, imgui {fmt(c.get("ren.imgui.mean"))}) gap {fmt(c.get("gap.mean"))}')
    gk = sorted(k for k in c if k.startswith('game.'))
    print('   C# game:', ', '.join(f'{k[5:]} {fmt(c[k])}' for k in gk))
    tk = [k for k in t if k.endswith('.mean') and k not in ('interval.mean', 'cpu.mean', 'finish.mean', 'calls.mean', 'tris.mean')]
    print('   TS parts:', ', '.join(f'{k[:-5]} {fmt(t[k])}' for k in tk))
    print(f'   draws: C# {fmt(c.get("drawCalls.med"))} (verts {fmt(c.get("verts.med"))}, programs {fmt(c.get("useProgram.perFrame"),1)}, uniforms {fmt(c.get("uniforms.perFrame"),0)}, texBinds {fmt(c.get("texBinds.perFrame"),0)})  TS {fmt(t.get("calls.med"))} (tris {fmt(t.get("tris.med"))}, programs {fmt(t.get("programs"))})')
    print(f'   alloc: C# main {fmt(c.get("allocMainKB.mean"),1)} KB/f, total {fmt(c.get("allocTotalKB.perFrame"),1)} KB/f, gc0/min {fmt(c.get("gc0PerMin"),1)} gc1/min {fmt(c.get("gc1PerMin"),1)} gc2/min {fmt(c.get("gc2PerMin"),1)}, pause {fmt(c.get("gcPauseMsTotal"),1)} ms | TS ~{fmt(t.get("allocKBPerFrame"),0)} KB/f heap {fmt(t.get("heapMB"),0)} MB')
    print(f'   load: C# ready {fmt(c.get("readyMs"),0)} ms (first frame {fmt(c.get("firstFrameMs"),0)})  TS ready {fmt(t.get("loadMs"),0)} ms; p95 C# {fmt(c.get("frame.p95"))} TS {fmt(t.get("interval.p95"))}')
    if c.get('glfinish.mean') or t.get('finish.mean'):
        print(f'   finish-mode: C# glFinish {fmt(c.get("glfinish.mean"))} frame {fmt(c.get("frame.mean"))} | TS finish {fmt(t.get("finish.mean"))} interval {fmt(t.get("interval.mean"))}')
    print(f'   TS cdp: {t["cdp"]}')
