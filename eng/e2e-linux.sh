#!/bin/bash
# Uji .NET Cure di host Linux: build, tes, publish NativeAOT, gerbang tanpa-downgrade.
# Pemakaian: eng/e2e-linux.sh <folder-keluaran>
# Prasyarat: .NET SDK (lihat global.json), clang, zlib1g-dev. Untuk linux-arm64 dari x64:
#   gcc-aarch64-linux-gnu binutils-aarch64-linux-gnu. Tanpa itu bagian arm64 dilewati dan dilaporkan.
# Menjalankan artefak di lingkungan BERSIH bukan tugas skrip ini (host build punya SDK):
#   dari Windows: cure smoke --publish-dir <folder>; di CI: container runtime-deps.
set -u
OUT=${1:?folder keluaran wajib diisi}
cd "$(dirname "$0")/.."
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
fail=0
check() { if [ "$2" = "0" ]; then echo "LULUS  $1"; else echo "GAGAL  $1"; fail=$((fail + 1)); fi; }
skip() { echo "LEWAT  $1"; }

dotnet build Cure.slnx -v q -warnaserror >/dev/null 2>&1;                       check "build solusi tanpa peringatan" $?
dotnet test tests/Cure.Tests/Cure.Tests.csproj --no-build --blame-hang-timeout 60s 2>&1 | grep -q "Passed!"; check "tes unit" $?
CURE="dotnet src/Cure.Cli/bin/Debug/net10.0/cure.dll"

host_arch=$(uname -m)
[ "$host_arch" = "x86_64" ] && native=linux-x64 || native=linux-arm64

publish() { # $1 = nama, $2 = proyek, $3 = rid, sisanya = opsi
  local name=$1 project=$2 rid=$3; shift 3
  $CURE publish --project "$project" --target "$rid" --output "$OUT/$name" "$@" >"$OUT/$name.log" 2>&1
  local code=$?
  check "publish NativeAOT $name" $code
  [ $code -eq 0 ] && grep -q '"deploymentMode": "native-aot"' "$OUT/$name/cure-publish.json"; check "manifest $name: native-aot" $?
  [ $code -eq 0 ] && grep -q 'libicu\|invariantGlobalization": true' "$OUT/$name/cure-publish.json"; check "manifest $name: kebutuhan ICU dinyatakan" $?
}
mkdir -p "$OUT"
publish "api-${native#linux-}" samples/reference-api/ReferenceApi.csproj "$native"
publish "worker-${native#linux-}" samples/reference-worker/ReferenceWorker.csproj "$native"

# Host build punya SDK, jadi ini hanya bukti "bisa jalan", bukan bukti bersih.
"$OUT/api-${native#linux-}/ReferenceApi" --smoke >/dev/null 2>&1;      check "api $native jalan di host build" $?
"$OUT/worker-${native#linux-}/ReferenceWorker" --smoke >/dev/null 2>&1; check "worker $native jalan di host build" $?

# Batas ukuran API acuan tanpa simbol debug, dalam MiB. Lebih tinggi daripada Windows (eng/e2e.ps1):
# tabel unwind ikut di biner, dan data sudah dipadatkan .NET juga pada mode balanced (12,64 MB).
shipped() { find "$1" -type f ! -name '*.dbg' ! -name '*.pdb' ! -name cure-publish.json -printf '%s\n' 2>/dev/null | awk -v max="$2" '{s+=$1} END {printf "       %.2f MB\n", s/1048576; exit !(s>0 && s/1048576<max)}'; }
shipped "$OUT/api-${native#linux-}" 12.5; check "ukuran: NativeAOT bawaan di bawah 12,5 MB" $?
$CURE publish --project samples/reference-api/ReferenceApi.csproj --target "$native" --mode self-contained --output "$OUT/self" >"$OUT/self.log" 2>&1
check "publish self-contained kecil" $?
shipped "$OUT/self" 15; check "ukuran: self-contained bawaan di bawah 15 MB" $?
"$OUT/self/ReferenceApi" --smoke >/dev/null 2>&1; check "self-contained kecil jalan" $?
$CURE publish --project samples/aot-incompatible/AotIncompatible.csproj --target "$native" --mode self-contained --output "$OUT/badtrim" >"$OUT/badtrim.log" 2>&1
[ $? -eq 3 ] && grep -q -- "--no-trim" "$OUT/badtrim.log"; check "trim: kode yang akan rusak ditolak = exit 3" $?

$CURE publish --project samples/aot-incompatible/AotIncompatible.csproj --target "$native" --output "$OUT/bad" >/dev/null 2>&1
[ $? -eq 3 ]; check "sampel tak kompatibel = exit 3" $?
# Publish kedua memakai folder obj yang sudah terisi: gerbang tidak boleh lolos karena build inkremental.
$CURE publish --project samples/aot-incompatible/AotIncompatible.csproj --target "$native" --output "$OUT/bad" >/dev/null 2>&1
[ $? -eq 3 ]; check "sampel tak kompatibel = exit 3 pada publish kedua" $?
$CURE publish --project samples/aot-incompatible/AotIncompatible.csproj --target "$native" --allow-fallback self-contained --output "$OUT/fallback" >"$OUT/fallback.log" 2>&1
check "fallback eksplisit ke self-contained berhasil" $?
grep -q '"deploymentMode": "self-contained"' "$OUT/fallback/cure-publish.json" 2>/dev/null; check "manifest fallback: self-contained, bukan native-aot" $?
[ ! -e "$OUT/bad" ] && [ ! -e "$OUT/bad.staging" ]; check "artefak yang ditolak tidak tertinggal" $?
$CURE publish --project samples/reference-api/ReferenceApi.csproj --target win-x64 --output "$OUT/win" >/dev/null 2>&1
[ $? -eq 4 ]; check "NativeAOT lintas OS ditolak = exit 4" $?

if [ "$host_arch" = "x86_64" ]; then
  if command -v aarch64-linux-gnu-objcopy >/dev/null 2>&1; then
    publish api-arm64 samples/reference-api/ReferenceApi.csproj linux-arm64
    publish worker-arm64 samples/reference-worker/ReferenceWorker.csproj linux-arm64
    publish worker-arm64-inv samples/reference-worker/ReferenceWorker.csproj linux-arm64 --invariant-globalization
    file "$OUT/api-arm64/ReferenceApi" 2>/dev/null | grep -q "ARM aarch64"; check "artefak arm64 berarsitektur aarch64" $?
  else
    skip "linux-arm64: toolchain lintas-arsitektur tidak terpasang"
  fi
fi

echo "$fail gagal. Keluaran: $OUT"
[ $fail -eq 0 ]
