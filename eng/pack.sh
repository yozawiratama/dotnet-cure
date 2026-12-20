#!/usr/bin/env bash
# Packs .NET Cure into a local NuGet feed: the `cure` tool and the Cure.* libraries.
# Usage: eng/pack.sh [feed-folder]
# Then:  dotnet tool install --global dotnet-cure --add-source <feed-folder>
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
feed="${1:-$root/artifacts/feed}"
mkdir -p "$feed"
rm -f "$feed"/*.nupkg

for p in Cure.Cli Cure.Async Cure.Memory Cure.Diagnostics Cure.Hosting Cure.AspNetCore; do
  dotnet pack "$root/src/$p/$p.csproj" -c Release -o "$feed" -nologo -v q
done
ls -l "$feed"/*.nupkg | awk '{ printf "%-40s %8.2f MB\n", $NF, $5 / 1048576 }' | sed "s|$feed/||"
echo "Feed: $feed"
