#!/bin/zsh
# usage: runcs.sh <game> <config> <outjson> <maxsecs> -- args...
# env passes through (BDV_PROF etc.)
game=$1; cfg=$2; out=$3; max=$4; shift 4; [[ "$1" == "--" ]] && shift
dir=~/dev/bdv-perf/src/Examples/$game
cd $dir
rm -f $out
BDV_PROF=1 BDV_PROF_OUT=$out ./bin/$cfg/net10.0/$game "$@" > ${out%.json}.log 2>&1 &
PID=$!
for i in $(seq 1 $max); do sleep 1; kill -0 $PID 2>/dev/null || break; done
kill $PID 2>/dev/null && echo "killed after $i s"
wait $PID 2>/dev/null
echo "load: $(uptime | sed 's/.*load averages: //')" >> ${out%.json}.log
[[ -f $out ]] && echo ok || { echo FAIL; tail -5 ${out%.json}.log; }
