#!/bin/bash
# A published game's first start compiles its GPU programs when they are first drawn, up to a second at a time. This plays the
# game once with empty caches and puts what it needed beside it (gpu/pipelines, gpu/shaders): from then on even the first start
# compiles them in the background while it loads. Run it after every dotnet publish.
#   tools/ship_gpu_set.sh <published folder> <program> [args that show as much as possible and quit]
set -euo pipefail
folder=$(cd "$1" && pwd); program=$2; shift 2
cache=$(mktemp -d); rm -rf "$folder/gpu"
(cd "$folder" && BDV_PIPELINE_PRECACHE=1 BDV_SHADER_CACHE="$cache/shaders" "./$program" "$@")
[ -f "$cache/pipelines/$program/manifest.jsonl" ] || { echo "the game created no pipelines"; rm -rf "$cache"; exit 1; }
mkdir -p "$folder/gpu"
rm -rf "$cache/pipelines/$program/installs"
mv "$cache/pipelines/$program" "$folder/gpu/pipelines"
mv "$cache/shaders" "$folder/gpu/shaders"
rm -rf "$cache"
echo "$(wc -l < "$folder/gpu/pipelines/manifest.jsonl" | tr -d ' ') pipelines, $(du -sh "$folder/gpu" | cut -f1) in $folder/gpu"
