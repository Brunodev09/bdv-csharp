#!/bin/zsh
# C#-only ablation / prototype experiments, interleaved. usage: expdriver.sh <tag> <rounds>
tag=$1; rounds=$2
R=~/dev/bdv-perf/raw/$tag; mkdir -p $R
typeset -A CSARGS
CSARGS[Netherreign]="--quick --seed 7"
CSARGS[NovaRoma]="--quick --seed 1234"
CSARGS[DarkerBelow]="--quick crypts --seed 3"
typeset -A VAR
VAR[base]=""
VAR[ucache]="BDV_PROF_UCACHE=1"
VAR[nobloom]="BDV_PROF_NOBLOOM=1"
VAR[noshadow]="BDV_PROF_NOSHADOW=1"
VAR[nohud]="BDV_PROF_NOHUD=1"
VAR[nopgo]="DOTNET_TieredPGO=0"
VAR[nogldebug]="BDV_GLDEBUG=0"
VAR[finish]="BDV_PROF_FINISH=1"
VAR[dpr05]=""
VAR[debug]=""
typeset -A DPRV; DPRV[dpr05]=0.5
typeset -A CFGV; CFGV[debug]=Debug
variants=(${=${VARIANTS:-base ucache nobloom noshadow nohud nopgo nogldebug}})
for r in $(seq 1 $rounds); do
  for g in ${=${GAMES:-Netherreign NovaRoma DarkerBelow}}; do
    for v in $variants; do
      echo "$(date +%T) r$r $g $v load=$(sysctl -n vm.loadavg)"
      env BDV_PROF_HEADLESS=1 BDV_PROF_WARM_MS=5000 BDV_PROF_FRAMES=600 BDV_PROF_ROUNDFIX=1 BDV_PROF_GOD=1 BDV_PROF_LIGHTS=12 ${=VAR[$v]} \
        ~/dev/bdv-perf/runcs.sh $g ${CFGV[$v]:-${CFG:-Exp}} $R/r${r}_${v}_$g.json 240 -- ${=CSARGS[$g]} --size 1600x900 --offscreen --dpr ${DPRV[$v]:-1}
    done
  done
done
echo done
