#!/usr/bin/env python3
import json, glob, os, re, statistics as st, sys
tag = sys.argv[1]
R = os.path.expanduser(f'~/dev/bdv-perf/raw/{tag}')
rows = {}
for f in glob.glob(f'{R}/r*_*.json'):
    m = re.match(r'r(\d+)_(\w+?)_(\w+)\.json', os.path.basename(f))
    if not m: continue
    r, v, g = m.groups()
    try: d = json.load(open(f))
    except Exception: continue
    rows.setdefault((g, v), []).append(d)
def med(xs):
    xs = [x for x in xs if isinstance(x, (int, float))]
    return st.median(xs) if xs else float('nan')
order = ['base', 'ucache', 'nobloom', 'noshadow', 'nohud', 'nopgo', 'nogldebug', 'finish', 'dpr05', 'debug']
out = {}
for g in ['Netherreign', 'NovaRoma', 'DarkerBelow']:
    print(f'== {g}')
    print(f'   {"variant":10} n  frame.med  cpu.mean  upd    scene  mesh   shadow draw   post   hud    gap    uniforms skipped  draws')
    base = None
    for v in order:
        ds = rows.get((g, v))
        if not ds: continue
        fm = med([d['frame.med'] for d in ds]); cpu = med([d['upd.mean'] + d['ren.mean'] for d in ds])
        if v == 'base': base = (fm, cpu)
        k = lambda n: med([d.get(n) for d in ds])
        rel = f' ({100 * (fm / base[0] - 1):+.0f}% frame, {100 * (cpu / base[1] - 1):+.0f}% cpu)' if base and v != 'base' else ''
        print(f'   {v:10} {len(ds)}  {fm:8.2f}  {cpu:8.2f}  {k("upd.mean"):5.2f}  {k("upd.scene.mean"):5.2f}  {k("ren.mesh.mean"):5.2f}  {k("ren.mesh.shadow.mean"):5.2f}  {k("ren.mesh.draw.mean"):5.2f}  {k("ren.post.mean"):5.2f}  {k("ren.hud.mean"):5.2f}  {k("gap.mean"):5.2f}  {k("uniforms.perFrame"):7.0f}  {k("uniformsSkipped.perFrame"):6.0f}  {k("drawCalls.med"):5.0f} glfinish {k("glfinish.mean"):5.2f}{rel}')
        out[f'{g}.{v}'] = {'frame': fm, 'cpu': cpu, 'n': len(ds)}
json.dump(out, open(f'{R}/aggexp.json', 'w'), indent=1)
