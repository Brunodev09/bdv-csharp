#!/bin/zsh
# CPU sampling profile of a steady-state C# run. usage: profile.sh <game> <cfg> <outprefix> <secs> -- args
game=$1; cfg=$2; out=$3; secs=$4; shift 4; [[ "$1" == "--" ]] && shift
cd ~/dev/bdv-perf/src/Examples/$game
BDV_PROF=1 BDV_PROF_HEADLESS=1 BDV_PROF_WARM_MS=3000 BDV_PROF_FRAMES=1000000 ./bin/$cfg/net10.0/$game "$@" > $out.log 2>&1 &
PID=$!
for i in $(seq 1 60); do sleep 1; grep -q "ready '" $out.log && break; done
sleep 6
~/.dotnet/tools/dotnet-trace collect -p $PID --profile dotnet-sampled-thread-time --duration 00:00:00:$secs -o $out.nettrace > $out.trace.log 2>&1
kill $PID; wait $PID 2>/dev/null
~/.dotnet/tools/dotnet-trace convert $out.nettrace --format Speedscope -o $out.speedscope.json > /dev/null 2>&1
ls -la $out.*
