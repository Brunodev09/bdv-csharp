#!/bin/zsh
# Metal System Trace of a steady-state C# run and of Chrome's GPU process for the same game.
# usage: gputrace.sh <Game> <tsname> <secs>
g=$1; ts=$2; secs=${3:-4}
O=~/dev/bdv-perf/raw/gpu; mkdir -p $O
typeset -A CSARGS
CSARGS[Netherreign]="--quick --seed 7"; CSARGS[NovaRoma]="--quick --seed 1234"; CSARGS[DarkerBelow]="--quick crypts --seed 3"
# C#
cd ~/dev/bdv-perf/src/Examples/$g
BDV_PROF=1 BDV_PROF_TICK=1 BDV_PROF_HEADLESS=1 BDV_PROF_WARM_MS=3000 BDV_PROF_FRAMES=1000000 BDV_PROF_ROUNDFIX=1 BDV_PROF_GOD=1 BDV_PROF_LIGHTS=12 \
  ./bin/Release/net10.0/$g ${=CSARGS[$g]} --size 1600x900 --offscreen --dpr 1 > $O/cs_$g.log 2>&1 &
PID=$!
for i in $(seq 1 60); do sleep 1; grep -q "ready '" $O/cs_$g.log && break; done; sleep 5
rm -rf $O/cs_$g.trace
xctrace record --template 'Metal System Trace' --attach $PID --time-limit ${secs}s --output $O/cs_$g.trace > $O/cs_$g.xctrace.log 2>&1
kill $PID; wait $PID 2>/dev/null
# TS
cd ~/dev/bdv-perf/ts
node bench.mjs $ts $O/ts_$g.json --warmms=4000 --frames=300 --god --hold=$(( (secs + 12) * 1000 )) > $O/ts_$g.bench.log 2>&1 &
NPID=$!
for i in $(seq 1 120); do sleep 1; grep -q "^PIDS" $O/ts_$g.bench.log && break; done
GPID=$(grep "^PIDS" $O/ts_$g.bench.log | sed 's/^PIDS //' | python3 -c "import json,sys; print([p['id'] for p in json.load(sys.stdin) if p['type']=='GPU'][0])")
rm -rf $O/ts_$g.trace
xctrace record --template 'Metal System Trace' --attach $GPID --time-limit ${secs}s --output $O/ts_$g.trace > $O/ts_$g.xctrace.log 2>&1
wait $NPID
ls -d $O/*_$g.trace
