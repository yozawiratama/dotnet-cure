#!/bin/bash
# Uji fitur DotCure di Linux x64 lewat tool yang dipasang dari paket, seperti pengguna memasangnya:
# cure new, dev, generate, front end, publikasi, dan upgrade proyek tiga generasi lama.
# Pemakaian: eng/e2e-linux-features.sh <folder-keluaran>
# Prasyarat: SDK (global.json), clang, zlib1g-dev, Node.js, curl, script (util-linux), riwayat git lengkap.
set -u
OUT=${1:?folder keluaran wajib diisi}
REPO=$(cd "$(dirname "$0")/.." && pwd)
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
rm -rf "$OUT/work"; mkdir -p "$OUT/work" "$OUT/feed" "$OUT/log"; OUT=$(cd "$OUT" && pwd)

check() { if [ "$2" = "0" ]; then echo "LULUS  $1"; else echo "GAGAL  $1"; [ -n "${3:-}" ] && tail -c 900 "$3" | sed 's/^/       /'; fi; }
free_port() { node -e 'const s=require("net").createServer().listen(0,"127.0.0.1",()=>{console.log(s.address().port);s.close()})'; }
wait_for() { for _ in $(seq 1 60); do curl -fsS -m 2 "$1" 2>/dev/null && return 0; sleep 0.5; done; return 1; }
has() { grep -qE "$1" "$2"; }

dotnet pack "$REPO/src/Cure.Cli/Cure.Cli.csproj" -c Release -o "$OUT/feed" -v q >"$OUT/log/pack.log" 2>&1
rm -rf "$OUT/tool"
(cd "$OUT" && dotnet tool install dotcure --tool-path "$OUT/tool" --add-source "$OUT/feed" --no-cache) >"$OUT/log/install.log" 2>&1
check "tool terpasang dari paket" $? "$OUT/log/install.log"
export PATH="$OUT/tool:$PATH"

case_generate() { # $1 = worker | console
  local kind=$1 root="$OUT/work/gen-$1" log="$OUT/log/gen-$1.log"
  mkdir -p "$root"; cd "$root" || return
  cure new "$kind" Demo >"$log" 2>&1; cd Demo || { check "$kind: cure new" 1 "$log"; return; }
  local before; before=$(sha256sum Program.cs)
  cure g feature Todo >"$log" 2>&1; local c=$?
  [ $c = 0 ] && [ "$before" = "$(sha256sum Program.cs)" ]; check "$kind: feature dibuat tanpa menyentuh Program.cs" $? "$log"
  if [ "$kind" = console ]; then
    cat >Program.cs <<'CS'
if (args.Contains("--smoke")) { Console.WriteLine("smoke: ok"); return 0; }
return TodoCommand.Run();
CS
  fi
  cure build -p:CureQualityProfile=strict >"$log" 2>&1 && has "0 Warning" "$log"; check "$kind: lolos profil strict tanpa peringatan" $? "$log"
  printf 'namespace Demo;\npublic static class Unused { private static void Nobody() { } }\n' >Unused.cs
  cure publish --target linux-x64 >"$log" 2>&1; [ $? = 6 ] && has "1 unused part" "$log"; check "$kind: publish menolak kode mati" $? "$log"
  rm Unused.cs
  cure publish --target linux-x64 >"$log" 2>&1; check "$kind: publish NativeAOT lolos gerbang" $? "$log"
  ! has "NU1903" "$log"; check "$kind: publish tanpa peringatan keamanan NU1903" $? "$log"
  timeout 9 "artifacts/publish/linux-x64/native-aot/Demo" >"$root/run.txt" 2>&1
  has "Todo: 0" "$root/run.txt"; check "$kind: biner native menjalankan fitur baru" $? "$root/run.txt"
}

case_site() {
  local root="$OUT/work/site" log="$OUT/log/site.log" port pid
  mkdir -p "$root"; cd "$root" || return
  cure new api Demo --web svelte >"$log" 2>&1; cd Demo || { check "site: cure new" 1 "$log"; return; }
  cure g feature Todo >"$log" 2>&1; check "site: cure g feature" $? "$log"
  cure build >"$log" 2>&1 && has "getTodo\(\): Promise<Todo\[\]>" web/src/cure.gen.ts; check "site: endpoint masuk klien TypeScript" $? "$log"
  cure publish --target linux-x64 >"$log" 2>&1; check "site: publish NativeAOT dengan front end" $? "$log"
  port=$(free_port); "artifacts/publish/linux-x64/native-aot/Demo" --urls "http://127.0.0.1:$port" >"$root/run.txt" 2>&1 & pid=$!
  [ "$(wait_for "http://127.0.0.1:$port/api/todo")" = "[]" ]; check "site: biner native menjawab endpoint baru" $? "$root/run.txt"
  node "$REPO/eng/e2e-web-probe.mjs" "http://127.0.0.1:$port" >"$root/probe.txt" 2>&1 && has "probe: ok" "$root/probe.txt"
  check "site: halaman, aset, API, publikasi, origin asing, traversal" $? "$root/probe.txt"
  kill $pid 2>/dev/null; wait $pid 2>/dev/null
}

case_react() {
  local root="$OUT/work/react" log="$OUT/log/react.log"
  mkdir -p "$root"; cd "$root" || return
  cure new api Demo --web react >"$log" 2>&1; cd Demo || { check "react: cure new" 1 "$log"; return; }
  cure build -p:Configuration=Release >"$log" 2>&1 && [ -f web/dist/index.html ]; check "react: terbangun dan lolos pemeriksaan tipe" $? "$log"
}

case_dev() { # cure dev di terminal semu: menyala, lalu tombol q menghentikannya
  local root="$OUT/work/dev" log="$OUT/log/dev.log" port c
  mkdir -p "$root"; cd "$root" || return
  cure new api Demo >"$log" 2>&1; cd Demo || { check "dev: cure new" 1 "$log"; return; }
  cure build >"$log" 2>&1
  port=$(free_port)
  ( wait_for "http://127.0.0.1:$port/health/live" >"$root/health.txt"; echo $? >"$root/up"; printf q; sleep 15 ) |
    ASPNETCORE_URLS="http://127.0.0.1:$port" timeout 60 script -qec "cure dev" /dev/null >"$log" 2>&1; c=${PIPESTATUS[1]}
  [ "$(cat "$root/up" 2>/dev/null)" = 0 ]; check "dev: aplikasi menyala" $? "$log"
  [ "$c" != 124 ] && ! curl -fsS -m 2 "http://127.0.0.1:$port/health/live" >/dev/null 2>&1; check "dev: tombol q menghentikan aplikasi" $? "$log"
}

case_dev_web() { # front end lewat server Vite: halaman memakai API dan publikasi dari alamatnya sendiri
  local root="$OUT/work/devweb" log="$OUT/log/devweb.log" port
  mkdir -p "$root"; cd "$root" || return
  cure new api Demo --web svelte >"$log" 2>&1; cd Demo || { check "dev web: cure new" 1 "$log"; return; }
  (cd web && npm install --no-fund --no-audit) >"$log" 2>&1; cure build >"$log" 2>&1
  port=$(free_port)
  ( for _ in $(seq 1 80); do sleep 0.5; url=$(tr -d "\r" <"$log" | sed "s/\x1b\[[0-9;]*m//g" | sed -nE "s#.*Local: +(http://[^/ ]+)/?.*#\1#p" | head -1); [ -n "$url" ] && break; done
    node -e "const u=process.argv[1],s=new WebSocket(u.replace(\"http\",\"ws\")+\"/live/messages\",{headers:{origin:u}});s.onopen=()=>{console.log(\"open\");process.exit()};s.onerror=()=>{console.log(\"refused\");process.exit()};setTimeout(()=>process.exit(),8000)" "$url" >"$root/ws.txt" 2>&1
    printf q; sleep 8 ) | ASPNETCORE_URLS="http://127.0.0.1:$port" timeout 90 script -qec "cure dev" /dev/null >"$log" 2>&1
  has "^open" "$root/ws.txt"; check "dev web: publikasi diterima lewat server Vite" $? "$log"
}

case_upgrade() { # $1 = nama generasi, $2 = commit, $3 = jenis
  local gen=$1 commit=$2 kind=$3 dir="$OUT/work/up-$1-$3" log="$OUT/log/up-$1-$3.log" name="$1 $3" f port pid own
  mkdir -p "$dir.src" "$dir"
  git -c safe.directory='*' -C "$REPO" archive "$commit" templates eng/build | tar -x -C "$dir.src"
  cp -r "$dir.src/templates/$kind/." "$dir"; cp -r "$dir.src/eng/build" "$dir/cure"
  grep -rlE "__(NAME|NS|AUTOIMPORT)__" "$dir" | xargs -r sed -i 's/__NAME__/Demo/g; s/__NS__/Demo/g; s/__AUTOIMPORT__/true/g'
  find "$dir" -depth -name '*__NAME__*' | while read -r f; do mv "$f" "$(dirname "$f")/$(basename "$f" | sed 's/__NAME__/Demo/g')"; done
  cp -r "$(find "$OUT/tool/.store" -type d -path '*assets/build/analyzers' | head -1)" "$dir/cure/"
  cd "$dir" || return
  dotnet build Demo.csproj -v q >"$log" 2>&1; check "$name: proyek lama terbangun sebelum upgrade" $? "$log"
  own=$(cat Program.cs cure.json | sha256sum)
  # Pertanyaan y/n dijawab lewat terminal semu, bukan --yes.
  ( sleep 4; printf 'y\n'; sleep 4 ) | timeout 60 script -qec "cure upgrade" /dev/null >"$log" 2>&1
  has "Done\." "$log" && [ "$own" = "$(cat Program.cs cure.json | sha256sum)" ] && [ "$(ls -d artifacts/cure-backup-* | wc -l)" = 1 ]
  check "$name: upgrade di terminal berhasil, kode pengguna utuh, cadangan ada" $? "$log"
  if [ "$gen" = g1 ]; then has "\(y/n\)" "$log"; check "$name: ditanya y/n sebelum .csproj diubah" $? "$log"; fi
  has "Cure.App.targets" Demo.csproj; check "$name: import tertulis di .csproj" $? "$log"
  cure upgrade --yes >"$log" 2>&1 && has "up to date" "$log"; check "$name: upgrade kedua tidak mengubah apa pun" $? "$log"
  cure g feature Todo >"$log" 2>&1; check "$name: cure g feature" $? "$log"
  dotnet build Demo.csproj -v q >"$log" 2>&1; local c=$?
  if [ "$gen" = g1 ]; then
    [ $c != 0 ] && has "CWI0007" "$log"; check "$name: tanda yang sia-sia menghentikan build (CWI0007)" $? "$log"
    if [ "$kind" = api ]; then printf 'using Demo;\nvar app = CureApp.Build(args); app.MapGet("/", () => Greeter.For("Demo")); await app.RunAsync();\n' >Program.cs
    else printf 'using Demo;\nvar app = CureApp.Build(args); await app.RunAsync();\n' >Program.cs; fi
    dotnet build Demo.csproj -v q >"$log" 2>&1; c=$?
  fi
  check "$name: fitur baru terbangun" $c "$log"
  if [ "$kind" = api ]; then
    port=$(free_port); dotnet bin/Debug/net10.0/Demo.dll --urls "http://127.0.0.1:$port" >"$dir.out" 2>&1 & pid=$!
    [ "$(wait_for "http://127.0.0.1:$port/todo")" = "[]" ]; check "$name: endpoint baru menjawab" $? "$dir.out"
    kill $pid 2>/dev/null; wait $pid 2>/dev/null
  else
    timeout 9 dotnet bin/Debug/net10.0/Demo.dll >"$dir.out" 2>&1; has "Todo: 0" "$dir.out"; check "$name: worker baru berjalan" $? "$dir.out"
  fi
}

# Dua sekaligus: NativeAOT memakan memori, dan mesin uji bisa kecil.
run() { local n=$1; shift; "$@" >"$OUT/log/$n.result" 2>&1; }
rm -f "$OUT"/log/*.result
( run site case_site; run worker case_generate worker; run g1a case_upgrade g1 107f302 api; run g2a case_upgrade g2 df531da api ) &
( run console case_generate console; run react case_react; run devweb case_dev_web; run dev case_dev; run g1w case_upgrade g1 107f302 worker; run g3w case_upgrade g3 6c3289f worker ) &
wait
cat "$OUT"/log/*.result
total=$(cat "$OUT"/log/*.result | grep -cE '^(LULUS|GAGAL)'); bad=$(cat "$OUT"/log/*.result | grep -c '^GAGAL')
echo "$total pemeriksaan + pemasangan, $bad gagal. Keluaran: $OUT"
[ -x "$OUT/tool/cure" ] && [ "$bad" = 0 ] && [ "$(ls "$OUT"/log/*.result | wc -l)" = 10 ] || exit 1
rm -rf "$OUT/work" "$OUT/feed" "$OUT/tool"   # semua lulus: yang tersisa hanya log
