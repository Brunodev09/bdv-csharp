#!/usr/bin/env python3
"""Top inclusive / exclusive methods of the main (render) thread in a dotnet-trace speedscope file."""
import json, sys, re
from collections import defaultdict

path = sys.argv[1]
n = int(sys.argv[2]) if len(sys.argv) > 2 else 40
filt = sys.argv[3] if len(sys.argv) > 3 else None
d = json.load(open(path))
frames = [f['name'] for f in d['shared']['frames']]

def short(name):
    name = re.sub(r'\(.*\)$', '', name)
    name = name.replace('BdvEngine.', '').replace('System.', 'Sys.')
    return name[-140:]

best = None
for p in d['profiles']:
    tot = 0
    has_render = False
    for e in p['events']:
        if e['type'] == 'O' and 'OnRender' in frames[e['frame']]:
            has_render = True; break
    if has_render:
        best = p; break
if best is None:
    best = max(d['profiles'], key=lambda p: p['endValue'] - p['startValue'])
p = best
incl = defaultdict(float); excl = defaultdict(float)
stack = []  # (frame, open_time)
last = None
depth_count = defaultdict(int)
total = 0.0
PSEUDO = {i for i, f in enumerate(frames) if f in ('CPU_TIME', 'UNMANAGED_CODE_TIME')}
children = defaultdict(lambda: defaultdict(float))
for e in p['events']:
    t = e['at']
    if last is not None and stack:
        j = len(stack) - 1
        while j > 0 and stack[j][0] in PSEUDO: j -= 1
        excl[stack[j][0]] += t - last
        for k in range(1, len(stack)):
            children[stack[k - 1][0]][stack[k][0]] += t - last
    if e['type'] == 'O':
        if depth_count[e['frame']] == 0:
            stack.append((e['frame'], t, True))
        else:
            stack.append((e['frame'], t, False))
        depth_count[e['frame']] += 1
    else:
        fr, t0, outer = stack.pop()
        depth_count[fr] -= 1
        if outer:
            incl[fr] += t - t0
    last = t
span = p['endValue'] - p['startValue']
# time inside OnRender / OnUpdate as the 'busy' denominator
busy = sum(v for k, v in incl.items() if frames[k].endswith('Engine.OnRender(float64)') or frames[k].endswith('Engine.OnUpdate(float64)') or 'Engine.OnRender' in frames[k] or 'Engine.OnUpdate' in frames[k])
print(f'thread: {p["name"]}  span {span:.0f} ms  busy(OnUpdate+OnRender) {busy:.0f} ms')
def show(title, dct):
    print(f'--- {title}')
    items = sorted(dct.items(), key=lambda kv: -kv[1])
    k = 0
    for fr, v in items:
        if filt and not re.search(filt, frames[fr]):
            continue
        print(f'{v:9.1f} ms {100 * v / span:5.1f}%  {short(frames[fr])}')
        k += 1
        if k >= n:
            break
show('inclusive', incl)
show('exclusive', excl)
import os
for want in (os.environ.get('TREE') or '').split(','):
    if not want: continue
    for fr, v in sorted(incl.items(), key=lambda kv: -kv[1]):
        if want in frames[fr]:
            print(f'--- children of {short(frames[fr])} ({v:.0f} ms)')
            for c, cv in sorted(children[fr].items(), key=lambda kv: -kv[1])[:14]:
                print(f'   {cv:8.1f} ms {100 * cv / span:5.1f}%  {short(frames[c])}')
            break
