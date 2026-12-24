#!/bin/bash
# Is a size-optimised NativeAOT API slower? Usage: run.sh <output folder> <rid> [affinity mask, default 8]
# Prints, per build: path, fastest batch, 10th percentile (microseconds per request).
set -eu
here=$(cd "$(dirname "$0")" && pwd); out=$1; rid=$2; mask=${3:-8}
for kind in balanced size; do
  extra=(); [ $kind = size ] && extra=(-p:OptimizationPreference=Size)
  dotnet publish "$here" -c Release -r "$rid" -o "$out/$kind" "${extra[@]}" -v q
done
for _ in 1 2 3 4 5 6; do for kind in balanced size; do "$out/$kind/SizeVsBalanced" "$mask" | sed "s/^/$kind /"; done; done | sort
