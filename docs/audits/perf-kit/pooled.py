#!/usr/bin/env python3
"""Pooled paired comparison: each round's C# run is paired with the TS run right after it."""
import json, os, re, statistics as st
R = os.path.expanduser('~/dev/bdv-perf/raw')
SETS = {
    'Netherreign': [('main', 'Netherreign'), ('main2', 'Netherreign')],
    'NovaRoma (parity: art-pixel rounding fixed)': [('parity', 'NovaRoma'), ('main2', 'NovaRoma')],
    'NovaRoma (as shipped: 2.25x art pixels in C#)': [('main', 'NovaRoma')],
    'DarkerBelow (parity: god mode, 12 lights)': [('parity', 'DarkerBelow'), ('main2', 'DarkerBelow')],
    'DarkerBelow (as shipped: god mode, 24 lights in C#)': [('db24', 'DarkerBelow')],
}
def cs_load(f):
    log = f[:-5] + '.log'
    m = re.search(r'load: ([\d.]+)', open(log).read()) if os.path.exists(log) else None
    return float(m.group(1)) if m else None
def med(xs):
    xs = [x for x in xs if isinstance(x, (int, float))]
    return st.median(xs) if xs else None
out = {}
for name, parts in SETS.items():
    pairs = []
    for tag, g in parts:
        for r in range(1, 6):
            fc, ft = f'{R}/{tag}/r{r}_cs_{g}.json', f'{R}/{tag}/r{r}_ts_{g}.json'
            if not (os.path.exists(fc) and os.path.exists(ft)): continue
            c, t = json.load(open(fc)), json.load(open(ft))
            pairs.append((tag, r, c, t, cs_load(fc), t['load'][0]))
    rows = []
    for tag, r, c, t, lc, lt in pairs:
        ccpu = c['upd.mean'] + c['ren.mean']
        rows.append(dict(tag=tag, r=r, cf=c['frame.med'], tf=t['interval.med'], ccpu=ccpu, tcpu=t['cpu.mean'],
                         ratio=t['interval.med'] / c['frame.med'], cpuratio=t['cpu.mean'] / ccpu, lc=lc, lt=lt,
                         cload=c['readyMs'], tload=t['loadMs'], cp95=c['frame.p95'], tp95=t['interval.p95']))
    if not rows: continue
    o = {k: med([x[k] for x in rows]) for k in rows[0] if k not in ('tag', 'r')}
    o['n'] = len(rows)
    o['ratios'] = [round(x['ratio'], 2) for x in rows]
    o['loads'] = [(round(x['lc'] or 0), round(x['lt'])) for x in rows]
    out[name] = o
    print(f'== {name}  (n={len(rows)} pairs)')
    print(f'   frame ms   C# {o["cf"]:.2f}  TS {o["tf"]:.2f}   median TS/C# ratio {o["ratio"]:.2f}  per-pair {o["ratios"]}')
    print(f'   CPU ms     C# {o["ccpu"]:.2f}  TS {o["tcpu"]:.2f}   ratio {o["cpuratio"]:.2f}')
    print(f'   p95 ms     C# {o["cp95"]:.2f}  TS {o["tp95"]:.2f}')
    print(f'   ready ms   C# {o["cload"]:.0f}  TS {o["tload"]:.0f}')
    print(f'   loads (C#, TS) {o["loads"]}')
json.dump(out, open(f'{R}/pooled.json', 'w'), indent=1)
