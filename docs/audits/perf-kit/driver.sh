#!/bin/zsh
# Interleaved A/B rounds. usage: driver.sh <tag> <rounds> <mode>
#   mode: main (uncapped, no probes) | finish (glFinish per frame, both sides) | debug (C# Debug only) | trace (TS GC trace only)
tag=$1; rounds=$2; mode=$3
R=~/dev/bdv-perf/raw/$tag; mkdir -p $R
typeset -A CSARGS
CSARGS[Netherreign]="--quick --seed 7"
CSARGS[NovaRoma]="--quick --seed 1234"
CSARGS[DarkerBelow]="--quick crypts --seed 3"
typeset -A TSNAME
TSNAME[Netherreign]=netherreign; TSNAME[NovaRoma]=novaroma; TSNAME[DarkerBelow]=darkerbelow
for r in $(seq 1 $rounds); do
  for g in ${=${GAMES:-Netherreign NovaRoma DarkerBelow}}; do
    ts=$TSNAME[$g]
    shot=""; [[ $r == 1 ]] && shot=1
    if [[ $mode != trace ]]; then
      cfg=Release; extra=(); [[ $mode == debug ]] && cfg=Debug
      envs=(BDV_PROF_HEADLESS=1 BDV_PROF_WARM_MS=5000 BDV_PROF_FRAMES=600)
      [[ $mode == finish ]] && envs+=(BDV_PROF_FINISH=1)
      [[ -n $shot ]] && envs+=(BDV_PROF_SHOT=$R/shot_cs_$g.png)
      echo "$(date +%T) r$r cs $g $cfg load=$(sysctl -n vm.loadavg)"
      env $envs ~/dev/bdv-perf/runcs.sh $g $cfg $R/r${r}_cs_$g.json 240 -- ${=CSARGS[$g]} --size 1600x900 --offscreen --dpr ${DPR:-1}
    fi
    if [[ $mode != debug ]]; then
      targs=(--warmms=5000 --frames=600 --dpr=${DPR:-1} ${=TS_EXTRA})
      [[ $mode == finish ]] && targs+=(--finish)
      [[ $mode == trace ]] && targs+=(--trace)
      [[ -n $shot && $mode == main ]] && targs+=(--shot=$R/shot_ts_$ts.png)
      echo "$(date +%T) r$r ts $ts load=$(sysctl -n vm.loadavg)"
      (cd ~/dev/bdv-perf/ts && node bench.mjs $ts $R/r${r}_ts_$g.json $targs 2>&1 | tail -1 | cut -c1-200)
    fi
  done
done
echo done
