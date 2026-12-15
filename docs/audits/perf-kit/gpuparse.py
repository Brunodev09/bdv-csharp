#!/usr/bin/env python3
"""GPU busy time per process from an xctrace 'metal-gpu-intervals' export (Metal System Trace)."""
import sys, xml.etree.ElementTree as ET
from collections import defaultdict
path = sys.argv[1]
ids = {}
per = defaultdict(list)
chan = defaultdict(float)
def get(el):
    if el is None: return None
    r = el.get('ref')
    return ids.get(r) if r is not None else (el.text, el.get('fmt'))
for ev, el in ET.iterparse(path, events=('end',)):
    if el.tag != 'row': continue
    for sub in el.iter():
        if sub.get('id') is not None: ids[sub.get('id')] = (sub.text, sub.get('fmt'))
    kids = {}
    for c in el:
        kids.setdefault(c.tag, c)
    try:
        start = int(get(kids['start-time'])[0]); dur = int(get(kids['duration'])[0])
        ch = get(kids.get('gpu-channel-name'))[1]
        depth = get(kids.get('metal-nesting-level'))[0] if kids.get('metal-nesting-level') is not None else '0'
        pr = get(kids.get('process')) if kids.get('process') is not None else None
        proc = pr[1] if pr else 'unknown'
    except Exception as e:
        el.clear(); continue
    el.clear()
    if depth != '0': continue
    per[proc].append((start, start + dur, ch))
    chan[(proc, ch)] += dur
for proc, iv in per.items():
    iv.sort()
    t0, t1 = iv[0][0], max(e for _, e, _ in iv)
    busy = 0; cs, ce = None, None
    for s, e, _ in iv:
        if cs is None: cs, ce = s, e
        elif s <= ce: ce = max(ce, e)
        else: busy += ce - cs; cs, ce = s, e
    busy += ce - cs
    span = (t1 - t0) / 1e9
    print(f'{proc}: span {span:.2f} s, GPU busy (union of channels) {busy / 1e6:.1f} ms = {100 * busy / (t1 - t0):.1f}% of the span; intervals {len(iv)}')
    for (p, ch), d in sorted(chan.items()):
        if p == proc: print(f'    {ch:12} sum {d / 1e6:8.1f} ms  ({d / 1e6 / span:.1f} ms per second)')
