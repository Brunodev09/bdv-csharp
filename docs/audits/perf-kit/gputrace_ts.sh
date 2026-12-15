#!/bin/zsh
# Metal System Trace (system-wide) while the TS bench holds a steady-state game; prints the Chrome GPU-process PID.
g=$1; ts=$2; secs=${3:-3}
O=~/dev/bdv-perf/raw/gpu; mkdir -p $O
cd ~/dev/bdv-perf/ts
node bench.mjs $ts $O/ts_$g.json --warmms=4000 --frames=300 --god --nogpusandbox --hold=$(( (secs + 14) * 1000 )) > $O/ts_$g.bench.log 2>&1 &
NPID=$!
for i in $(seq 1 150); do sleep 1; grep -q "^PIDS" $O/ts_$g.bench.log && break; done
CH=$(pgrep -P $NPID | head -1)
GPID=$(ps -axo pid,ppid,command | awk -v p=$CH '$2==p && /Helper \(GPU\)/ {print $1}' | head -1)
echo "node $NPID chrome $CH gpu $GPID" | tee $O/ts_$g.pids
rm -rf $O/ts_$g.trace
xctrace record --template 'Metal System Trace' --attach $GPID --time-limit ${secs}s --output $O/ts_$g.trace > $O/ts_$g.xctrace.log 2>&1
wait $NPID
T=$(getconf DARWIN_USER_TEMP_DIR); ls -la $T | grep -i instruments
