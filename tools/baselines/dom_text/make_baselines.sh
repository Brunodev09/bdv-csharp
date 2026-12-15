#!/bin/zsh
# Chrome baselines of the dom-text gate (tools/check_dom_text.cs). Run from the repo root:  zsh tools/baselines/dom_text/make_baselines.sh
# Needs Chrome + playwright-core (from the MOTHLIGHT folder). The MOTHLIGHT snapshot (sketches/assets/dom/text/ml_rules.html) is
# remade with snap_mothlight.mjs (needs the TS dev server on :5270) only when asked: ML_SNAP=1.
set -eu
B=tools/baselines/dom_text
P=sketches/assets/dom/text
node $B/probe_text.mjs $P/fonts.html $B/fonts.png 960x470 | grep '^RECT' > $B/fonts.rects
node $B/probe_text.mjs $P/fontw.html "" 960x470 | grep '^RECT' > $B/fontw.rects
SEL_SHOT=$B/sel_%s.png node $B/probe_text.mjs $P/sel.html "" 760x420 $B/sel_actions.mjs | grep '^SCEN' > $B/sel.out
# keep the shots the gate compares, drop the rest
for f in $B/sel_*.png; do case $f in *drag-2para.png|*tripleclick.png|*drag-hidden.png|*user-select-all.png) ;; *) rm -f $f ;; esac; done
node $B/probe_text.mjs $P/sel.html "" 760x420 $B/api_actions.mjs | grep '^API' > $B/api.out
node $B/probe_text.mjs $P/selstyle.html $B/selstyle.png 760x180 $B/selall_actions.mjs > /dev/null
node $B/probe_text.mjs $P/blend.html $B/blend.png 880x330 > /dev/null
[[ ${ML_SNAP:-0} == 1 ]] && node $B/snap_mothlight.mjs "underpass:/rules" $P/ml_rules.html
node $B/probe_text.mjs $P/ml_rules.html $B/ml_rules.png 1600x900 > /dev/null
SEL_FILE=ml_scenarios.json node $B/probe_text.mjs $P/ml_rules.html "" 1600x900 $B/sel_actions.mjs | grep '^SCEN' > $B/ml_scen.out
echo "baselines written to $B"
