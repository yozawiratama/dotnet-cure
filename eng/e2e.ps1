# Uji ujung-ke-ujung DotCure lewat CLI yang sebenarnya.
# Pemakaian: pwsh eng/e2e.ps1 [-WorkDir <folder kosong>] [-SkipLinux] [-Parallel]
# -Parallel menjalankan keenam bagian bersamaan, masing-masing di foldernya sendiri; pemeriksaannya sama.
# Setiap pemeriksaan adalah klaim yang bisa gagal; skrip keluar 1 bila ada yang gagal.
param(
    [string]$WorkDir = (Join-Path ([System.IO.Path]::GetTempPath()) ("cure-e2e-" + [guid]::NewGuid().ToString("N").Substring(0, 8))),
    [switch]$SkipLinux,
    [switch]$Parallel,
    [ValidateSet("all", "core", "shop", "imports", "web", "size", "unused")][string]$Part = "all",
    [switch]$NoBuild,
    [switch]$Keep
)
$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
# Hanya folder yang baru dibuat di sini yang boleh dihapus lagi; yang gagal disimpan untuk diperiksa.
$own = -not (Test-Path $WorkDir) -or -not (Get-ChildItem $WorkDir -Force | Select-Object -First 1)
function Clear-Work([int]$bad) {
    if ($Keep -or -not $own -or $bad) { return }
    Remove-Item $WorkDir -Recurse -Force -ErrorAction SilentlyContinue
    if (Test-Path $WorkDir) { Write-Host "Sebagian folder kerja masih dipakai program lain: $WorkDir" } else { Write-Host "Folder kerja dihapus (-Keep untuk menyimpannya)." }
}
$cure = Join-Path $repo "src\Cure.Cli\bin\Debug\net10.0\cure.exe"
$script:failed = 0
$script:results = @()

function Check([string]$name, [bool]$ok, [string]$detail = "") {
    $script:results += [pscustomobject]@{ Hasil = $(if ($ok) { "LULUS" } else { "GAGAL" }); Uji = $name; Catatan = $detail }
    if (-not $ok) { $script:failed++ }
}
function Cure {
    # Mengembalikan @{ Code; Out }. Keluaran ditangkap utuh supaya kode keluar tidak terpotong pipeline.
    $out = (& $cure @args 2>&1 | ForEach-Object { "$_" }) -join "`n"   # tanpa Out-String: tidak ada pemenggalan baris
    return @{ Code = $LASTEXITCODE; Out = $out }
}

function FreePort { $l = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0); $l.Start(); $p = $l.LocalEndpoint.Port; $l.Stop(); $p }
function Want([string]$name) { $Part -eq "all" -or $Part -eq $name }

if (-not $NoBuild) {
    dotnet build (Join-Path $repo "src\Cure.Cli\Cure.Cli.csproj") -nologo -v q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "CLI gagal dibangun." }
}
if ($Parallel) {
    New-Item -ItemType Directory -Force $WorkDir | Out-Null
    $runs = foreach ($p in "core", "shop", "imports", "web", "size", "unused") {
        $a = @("-NoProfile", "-File", $PSCommandPath, "-NoBuild", "-Keep", "-Part", $p, "-WorkDir", (Join-Path $WorkDir $p))
        if ($SkipLinux) { $a += "-SkipLinux" }
        $log = Join-Path $WorkDir "$p.log"
        $proc = Start-Process pwsh -ArgumentList $a -PassThru -WindowStyle Hidden -RedirectStandardOutput $log -RedirectStandardError "$log.err"
        [pscustomobject]@{ Part = $p; Process = $proc; Log = $log }
    }
    $total = 0; $bad = 0
    foreach ($run in $runs) {
        $run.Process.WaitForExit()
        Get-Content $run.Log, "$($run.Log).err" | Write-Host
        # Bagian yang mati sebelum mencetak jumlahnya dihitung gagal, bukan dianggap tidak ada.
        $sum = Select-String -Path $run.Log -Pattern '^(\d+) pemeriksaan, (\d+) gagal'
        if ($sum) { $total += [int]$sum.Matches[0].Groups[1].Value; $bad += [int]$sum.Matches[0].Groups[2].Value }
        else { $bad++; Write-Host "GAGAL: bagian '$($run.Part)' berhenti di tengah jalan" }
    }
    Write-Host "TOTAL $total pemeriksaan, $bad gagal. Folder kerja: $WorkDir"
    Clear-Work $bad
    exit $(if ($bad) { 1 } else { 0 })
}
New-Item -ItemType Directory -Force $WorkDir | Out-Null
Push-Location $WorkDir
try {
    if (Want "core") {
    # --- CLI dasar -------------------------------------------------------------------------
    $r = Cure --version;        Check "CLI: --version" ($r.Code -eq 0 -and $r.Out -match "0\.1\.0")
$r = Cure --version;        Check "bahasa: Inggris adalah default" ($r.Out -match "experimental" -and $r.Out -notmatch "eksperimental")
$env:CURE_LANG = "id"
$r = Cure --version;        $h = Cure frobnicate
Remove-Item Env:CURE_LANG
Check "bahasa: CURE_LANG=id memberi pesan Indonesia" ($r.Out -match "eksperimental" -and $h.Out -match "langkah berikutnya")
    $r = Cure frobnicate;       Check "CLI: perintah tak dikenal = exit 2" ($r.Code -eq 2)
    $r = Cure doctor;           Check "doctor: jalan dan melapor SDK" ($r.Code -eq 0 -and $r.Out -match "\.NET SDK")

    # --- new / build / test ----------------------------------------------------------------
    foreach ($kind in "api", "worker", "console") {
        $name = "Demo" + $kind.Substring(0, 1).ToUpper() + $kind.Substring(1)
        $r = Cure new $kind $name
        Check "new $kind" ($r.Code -eq 0 -and (Test-Path "$name\$name.csproj") -and (Test-Path "$name\cure\analyzers\Cure.Analyzers.dll"))
        Push-Location $name
        $r = Cure build;        Check "build $kind (0 peringatan)" ($r.Code -eq 0 -and $r.Out -match "0 Warning") ($r.Out -split "`n" | Select-String "warning|error" | Select-Object -First 1)
        if ($kind -eq "api") {
            $r = Cure test; Check "test api" ($r.Code -eq 0 -and $r.Out -match "Passed!")
            $prog = Get-Content Program.cs -Raw
            Check "templat api: Program.cs ringkas, tanpa builder/smoke/context tulisan tangan" ((Get-Content Program.cs).Count -le 6 -and $prog -match "CureApp\.Build\(args\)" -and $prog -notmatch "JsonSerializerContext|--smoke|using ")
            $r = Cure build "-p:CureQualityProfile=strict" --no-incremental
            Check "templat api: lolos profil strict apa adanya" ($r.Code -eq 0 -and $r.Out -notmatch "warning CA|warning CURE") ($r.Out -split "`n" | Select-String "warning CA|error" | Select-Object -First 1)
            $ctx = Get-ChildItem obj -Recurse -Filter CureJsonContext.g.cs | Select-Object -First 1
            Check "CureJson: context ditulis ke obj dan memuat record proyek" ($ctx -and ((Get-Content $ctx.FullName -Raw) -match "typeof\(global::DemoApi\.Greeting\)") -and -not (Test-Path CureJsonContext.g.cs))
        }
        if ($kind -eq "worker") {
            $prog = Get-Content Program.cs -Raw
            Check "templat worker: Program.cs ringkas, tanpa builder/smoke tulisan tangan" ((Get-Content Program.cs).Count -le 4 -and $prog -match "CureApp\.Build\(args" -and $prog -notmatch "--smoke|HostOptions|using ")
            $ok = (dotnet bin\Debug\net10.0\DemoWorker.dll --smoke 2>&1 | ForEach-Object { "$_" }) -join "`n"
            Check "worker smoke: sehat = exit 0" ($LASTEXITCODE -eq 0 -and $ok -match "smoke: ok")
            $r = Cure build "-p:CureQualityProfile=strict" --no-incremental
            Check "templat worker: lolos profil strict, tanpa CA2000 di Program.cs" ($r.Code -eq 0 -and $r.Out -notmatch "CA2000|warning CURE") ($r.Out -split "`n" | Select-String "warning CA|error" | Select-Object -First 1)
            Copy-Item Program.cs Program.cs.bak
            Set-Content Broken.cs "namespace DemoWorker;`npublic sealed class Broken : IHostedService { public Task StartAsync(CancellationToken cancellationToken) => throw new InvalidOperationException(`"boom`"); public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask; }"
            Set-Content Program.cs "var app = CureApp.Build(args, builder => builder.Services.AddHostedService<Broken>());`nawait app.RunAsync();"
            $r = Cure build
            $bad = (dotnet bin\Debug\net10.0\DemoWorker.dll --smoke 2>&1 | ForEach-Object { "$_" }) -join "`n"
            Check "worker smoke: layanan gagal start = exit bukan nol, tanpa 'smoke: ok' (kontrol negatif)" ($r.Code -eq 0 -and $LASTEXITCODE -ne 0 -and $bad -notmatch "smoke: ok") "exit $LASTEXITCODE"
            Remove-Item Broken.cs; Move-Item Program.cs.bak Program.cs -Force
            $r = Cure build
        }
        Pop-Location
    }
    $r = Cure new api DemoApi;  Check "new: menolak menimpa folder yang ada" ($r.Code -ne 0)
    $plain = (dotnet build DemoWorker\DemoWorker.csproj -nologo -v q "-p:CureCliCommand=$cure" 2>&1 | ForEach-Object { "$_" }) -join "`n"
    Check "proyek hasil templat tetap bisa dibangun 'dotnet build' biasa" ($LASTEXITCODE -eq 0)

    # Nama CLI yang pasti tidak ada: uji ini tidak boleh bergantung pada apakah cure terpasang global.
    $plain = (dotnet build DemoApi\DemoApi.csproj -nologo -v q -p:CureCliCommand=cure-tidak-terpasang 2>&1 | ForEach-Object { "$_" }) -join "`n"
    Check "tanpa CLI: 'dotnet build' gagal jelas (LAI9001 atau LJS9001)" ($LASTEXITCODE -ne 0 -and $plain -match "LAI9001|LJS9001")
    $plain = (dotnet build DemoApi\DemoApi.csproj -nologo -v q -p:CureCliCommand=cure-tidak-terpasang -p:CureJson=false -p:CureWire=false -p:CureAutoImport=false 2>&1 | ForEach-Object { "$_" }) -join "`n"
    Check "CureJson=false + AutoImport mati: build tidak lagi membutuhkan CLI" ($LASTEXITCODE -eq 0) ($plain -split "`n" | Select-String "error" | Select-Object -First 1)

    # --- publish: target wajib, NativeAOT, manifest, smoke -----------------------------------
    Push-Location DemoApi
    $r = Cure publish;          Check "publish tanpa --target = exit 2" ($r.Code -eq 2)
    # cure dev: aplikasi hasil templat benar-benar menyala dan menjawab.
    $devPort = FreePort
    $env:ASPNETCORE_URLS = "http://127.0.0.1:$devPort"
    $dev = Start-Process $cure -ArgumentList "dev" -PassThru -WindowStyle Hidden -RedirectStandardOutput "$WorkDir\dev.out" -RedirectStandardError "$WorkDir\dev.err"
    $env:ASPNETCORE_URLS = $null
    $up = $false; $body = ""; $http = [System.Net.Http.HttpClient]::new(); $clock = [System.Diagnostics.Stopwatch]::StartNew()
    while ($clock.Elapsed.TotalSeconds -lt 90 -and -not $dev.HasExited) {
        try { if ($http.GetAsync("http://127.0.0.1:$devPort/health/live").GetAwaiter().GetResult().IsSuccessStatusCode) { $up = $true; break } } catch { }
        Start-Sleep -Milliseconds 500
    }
    if ($up) { try { $body = $http.GetStringAsync("http://127.0.0.1:$devPort/").GetAwaiter().GetResult() } catch { $body = "$_" } }
    $http.Dispose()
    if (-not $dev.HasExited) { taskkill /PID $dev.Id /T /F | Out-Null }   # hanya pohon proses milik uji ini
    Check "dev: aplikasi templat menyala dan menjawab /health/live" $up
    Check "dev: GET / memberi JSON dari record" ($body -match '"service":"DemoApi"' -and $body -match '"status":"ok"') $body
    Start-Sleep -Seconds 1

    $r = Cure publish --target win-x64 --profile lean-production
    $dir = "artifacts\publish\win-x64\native-aot"
    Check "publish api NativeAOT win-x64" ($r.Code -eq 0 -and (Test-Path "$dir\DemoApi.exe")) ($r.Out -split "`n" | Select-String "Main executable")
    $m = Get-Content "$dir\cure-publish.json" -Raw | ConvertFrom-Json
    Check "manifest: native-aot, tanpa runtime terpasang" ($m.deploymentMode -eq "native-aot" -and $m.requiresInstalledDotnetRuntime -eq $false -and $m.requiresJit -eq $false)
    Check "manifest: uji bersih belum diklaim" ($m.cleanEnvironmentTest.status -eq "not-run")
    Check "artefak: tidak ada DLL terkelola di keluaran NativeAOT" (-not (Get-ChildItem $dir -Filter *.dll))
    $r = Cure smoke --publish-dir $dir
    $m = Get-Content "$dir\cure-publish.json" -Raw | ConvertFrom-Json
    Check "smoke win-x64: jalan, tetapi TIDAK diklaim bersih" ($r.Code -eq 0 -and $m.cleanEnvironmentTest.status -eq "passed-unclean")
    # Biner native: JSON dari context yang dihasilkan harus jalan tanpa refleksi.
    # Port bebas dari OS: port tetap pernah bentrok dengan proses lain di mesin.
    $l = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0); $l.Start(); $aotPort = $l.LocalEndpoint.Port; $l.Stop()
    $env:ASPNETCORE_URLS = "http://127.0.0.1:$aotPort"
    $aot = Start-Process "$dir\DemoApi.exe" -PassThru -WindowStyle Hidden -RedirectStandardOutput "$WorkDir\aot.out" -RedirectStandardError "$WorkDir\aot.err"
    $env:ASPNETCORE_URLS = $null
    $body = ""; $http = [System.Net.Http.HttpClient]::new(); $clock = [System.Diagnostics.Stopwatch]::StartNew()
    while ($clock.Elapsed.TotalSeconds -lt 30 -and -not $aot.HasExited) {
        try { $body = $http.GetStringAsync("http://127.0.0.1:$aotPort/").GetAwaiter().GetResult(); break } catch { Start-Sleep -Milliseconds 300 }
    }
    $http.Dispose()
    if (-not $aot.HasExited) { taskkill /PID $aot.Id /T /F | Out-Null }   # hanya proses milik uji ini
    Check "NativeAOT: GET / memberi JSON dari context yang dihasilkan" ($body -match '"service":"DemoApi"') $body
    $r = Cure publish --target linux-x64
    Check "NativeAOT lintas OS ditolak = exit 4" ($r.Code -eq 4 -and -not (Test-Path "artifacts\publish\linux-x64"))
    Pop-Location

    }
    if (Want "shop") {
    # --- CureApp: record baru, koleksi, smoke gagal, bersama AutoImport ---------------------
    $r = Cure new api DemoShop --autoimport
    Push-Location DemoShop
    Set-Content Program.cs @"
var app = CureApp.Build(args);
app.MapGet("/items", () => new[] { new Item(1, "a"), new Item(2, "b") });
app.MapGet("/list", () => new List<Item> { new(3, "c") });
await app.RunAsync();
"@
    Set-Content Item.cs "namespace DemoShop;`npublic record Item(int Id, string Name);"
    $r = Cure build
    Check "CureApp + AutoImport: record baru terbangun tanpa menyentuh context" ($r.Code -eq 0) ($r.Out -split "`n" | Select-String "error" | Select-Object -First 1)
    $shopPort = FreePort
    $env:ASPNETCORE_URLS = "http://127.0.0.1:$shopPort"
    $shop = Start-Process dotnet -ArgumentList "bin\Debug\net10.0\DemoShop.dll" -PassThru -WindowStyle Hidden -RedirectStandardOutput "$WorkDir\shop.out" -RedirectStandardError "$WorkDir\shop.err"
    $env:ASPNETCORE_URLS = $null
    $items = ""; $list = ""; $http = [System.Net.Http.HttpClient]::new(); $clock = [System.Diagnostics.Stopwatch]::StartNew()
    while ($clock.Elapsed.TotalSeconds -lt 30 -and -not $shop.HasExited) {
        try { $items = $http.GetStringAsync("http://127.0.0.1:$shopPort/items").GetAwaiter().GetResult(); $list = $http.GetStringAsync("http://127.0.0.1:$shopPort/list").GetAwaiter().GetResult(); break } catch { Start-Sleep -Milliseconds 300 }
    }
    $http.Dispose()
    if (-not $shop.HasExited) { taskkill /PID $shop.Id /T /F | Out-Null }   # hanya proses milik uji ini
    Check "CureJson: larik dan List dari record terserialisasi" ($items -eq '[{"id":1,"name":"a"},{"id":2,"name":"b"}]' -and $list -eq '[{"id":3,"name":"c"}]') "$items $list"
    $ok = (dotnet bin\Debug\net10.0\DemoShop.dll --smoke 2>&1 | ForEach-Object { "$_" }) -join "`n"
    Check "smoke: aplikasi sehat = exit 0" ($LASTEXITCODE -eq 0 -and $ok -match "smoke: ok")
    Set-Content Program.cs @"
using Microsoft.Extensions.Diagnostics.HealthChecks;
var app = CureApp.Build(args, b => b.Services.AddHealthChecks().AddCheck("down", () => HealthCheckResult.Unhealthy()));
await app.RunAsync();
"@
    $r = Cure build
    $down = (dotnet bin\Debug\net10.0\DemoShop.dll --smoke 2>&1 | ForEach-Object { "$_" }) -join "`n"
    Check "smoke: health gagal = exit 1 dengan pesan (kontrol negatif)" ($r.Code -eq 0 -and $LASTEXITCODE -eq 1 -and $down -match "smoke: failed - /health/live returned 503" -and $down -notmatch "smoke: ok") ($down -split "`n" | Select-String "smoke" | Select-Object -First 1)
    Pop-Location

    # --- gerbang tanpa-downgrade -----------------------------------------------------------
    $bad = Join-Path $WorkDir "Bad"
    Copy-Item (Join-Path $repo "samples\aot-incompatible") $bad -Recurse
    Remove-Item "$bad\bin", "$bad\obj", "$bad\artifacts" -Recurse -Force -ErrorAction SilentlyContinue
    Push-Location $bad
    $r1 = Cure publish --target win-x64
    $r2 = Cure publish --target win-x64   # kedua kali: build inkremental tidak boleh meloloskan
    Check "AOT tak kompatibel = exit 3" ($r1.Code -eq 3 -and $r1.Out -match "IL2026" -and $r1.Out -match "IL3050" -and $r1.Out -match "--mode self-contained --no-trim")
    Check "AOT tak kompatibel, publish ulang tetap exit 3" ($r2.Code -eq 3)
    Check "artefak yang ditolak tidak tertinggal" (-not (Test-Path "artifacts\publish\win-x64\native-aot") -and -not (Test-Path "artifacts\publish\win-x64\native-aot.staging"))
    $r = Cure publish --target win-x64 --allow-fallback self-contained
    $m = Get-Content "artifacts\publish\win-x64\native-aot\cure-publish.json" -Raw | ConvertFrom-Json
    Check "fallback hanya eksplisit, tercatat di manifest" ($r.Code -eq 0 -and $r.Out -match "EXPLICIT FALLBACK" -and $m.deploymentMode -eq "self-contained" -and $m.requestedDeploymentMode -eq "native-aot" -and $m.requiresCoreClr -eq $true)
    $r = Cure publish --target win-x64 --allow-fallback framework-dependent
    Check "framework-dependent bukan fallback yang sah = exit 2" ($r.Code -eq 2)
    Pop-Location

    }
    if (Want "size") {
    # --- kecil sebagai bawaan ----------------------------------------------------------------
    # Batas ukuran API acuan, tanpa simbol debug (MiB). Naik hanya dengan alasan yang dicatat.
    $nativeLimit = 11.5; $selfLimit = 14
    function ShippedMB([string]$d) { [math]::Round((Get-ChildItem $d -Recurse -File | Where-Object { $_.Extension -ne ".pdb" -and $_.Name -ne "cure-publish.json" } | Measure-Object Length -Sum).Sum / 1MB, 2) }
    $api = Join-Path $repo "samples\reference-api\ReferenceApi.csproj"
    $r = Cure publish --project $api --target win-x64 --output "$WorkDir\native"
    $mb = if ($r.Code -eq 0) { ShippedMB "$WorkDir\native" } else { 9999 }
    Check "ukuran: NativeAOT bawaan di bawah $nativeLimit MB" ($mb -lt $nativeLimit) "$mb MB"
    & "$WorkDir\native\ReferenceApi.exe" --smoke | Out-Null
    Check "ukuran: hasil NativeAOT kecil jalan" ($LASTEXITCODE -eq 0)
    $r = Cure publish --project $api --target win-x64 --mode self-contained --output "$WorkDir\self"
    $mb = if ($r.Code -eq 0) { ShippedMB "$WorkDir\self" } else { 9999 }
    Check "ukuran: self-contained bawaan di bawah $selfLimit MB" ($mb -lt $selfLimit) "$mb MB"
    & "$WorkDir\self\ReferenceApi.exe" --smoke | Out-Null
    $m = Get-Content "$WorkDir\self\cure-publish.json" -Raw | ConvertFrom-Json
    Check "ukuran: self-contained kecil jalan, manifest mencatat trim dan kompresi" ($LASTEXITCODE -eq 0 -and $m.trimming -match "^full" -and $m.compressed -and $m.singleFile)
    $r = Cure publish --project $api --target win-x64 --opt balanced --output "$WorkDir\balanced"
    $mb = if ($r.Code -eq 0) { ShippedMB "$WorkDir\balanced" } else { 0 }
    Check "ukuran: --opt balanced melewati batas (kontrol negatif)" ($mb -gt $nativeLimit) "$mb MB"

    Copy-Item (Join-Path $repo "samples\aot-incompatible") "$WorkDir\BadTrim" -Recurse
    Remove-Item "$WorkDir\BadTrim\bin", "$WorkDir\BadTrim\obj", "$WorkDir\BadTrim\artifacts" -Recurse -Force -ErrorAction SilentlyContinue
    Push-Location "$WorkDir\BadTrim"
    $r = Cure publish --target win-x64 --mode self-contained
    Check "trim: kode yang akan rusak ditolak = exit 3, dengan jalan keluar" ($r.Code -eq 3 -and $r.Out -match "IL2026" -and $r.Out -match "--mode self-contained --no-trim" -and -not (Test-Path "artifacts\publish\win-x64\self-contained")) "exit $($r.Code)"
    $r = Cure publish --target win-x64 --mode self-contained --no-trim
    Check "trim: --no-trim menerima program yang lebih besar" ($r.Code -eq 0) "exit $($r.Code)"
    $r = Cure publish --target win-x64 --allow-fallback self-contained
    $m = Get-Content "artifacts\publish\win-x64\native-aot\cure-publish.json" -Raw | ConvertFrom-Json
    Check "trim: fallback tanpa trim diumumkan dan dicatat" ($r.Code -eq 0 -and $r.Out -match "trimming: off" -and $m.trimming -eq "disabled" -and $m.compressed)
    Pop-Location

    }
    if (Want "unused") {
    # --- kode mati: dibuang dari program, dan ditolak saat publish ---------------------------
    $r = Cure new worker DemoDead
    Push-Location DemoDead
    $program = Get-Content Program.cs -Raw
    Set-Content Dead.cs @"
namespace DemoDead;
public static class Alive { public static string Say() => "QLIVQLIVQLIVQLIV"; }
public static class Dead { public static string Say() => "QDEDQDEDQDEDQDED"; }
"@
    Set-Content Program.cs ($program -replace '(?m)^var ', "Console.WriteLine(DemoDead.Alive.Say());`nvar ")
    $r = Cure publish --target win-x64
    $exe = Join-Path $PWD "artifacts\publish\win-x64\native-aot\DemoDead.exe"
    $bytes = if (Test-Path $exe) { [System.IO.File]::ReadAllBytes($exe) } else { [byte[]]@() }
    # Penanda diulang karena kompilator memecah data panjang. Teks bisa mulai di alamat genap atau ganjil, jadi berkas dibaca dua kali.
    $text = if ($bytes.Length) { [System.Text.Encoding]::Unicode.GetString($bytes) + [System.Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1) } else { "" }
    Check "kode mati: yang tak terjangkau hilang dari program, yang dipakai ada" ($r.Code -eq 0 -and $text.Contains("QLIV") -and -not $text.Contains("QDED")) "exit $($r.Code)"
    Set-Content Unused.cs @"
using System.Text;
namespace DemoDead;
public static class Unused
{
    public static int Run(int a)
    {
        int never = Math.Max(a, 2);
        "x".Trim();
        return a;
    }
    private static void Nobody() { }
}
"@
    $r = Cure build
    $all = -not ("IDE0005", "IDE0051", "IDE0059", "CA1806" | Where-Object { $r.Out -notmatch "warning $_" })
    Check "kode mati: build biasa memperingatkan keempatnya dan tetap jadi" ($r.Code -eq 0 -and $all) "exit $($r.Code)"
    $r = Cure publish --target win-x64
    Check "kode mati: publish menolak = exit 6 dan menyebut sebabnya" ($r.Code -eq 6 -and $r.Out -match "4 unused part\(s\)") "exit $($r.Code)"
    $r = Cure publish --target win-x64 --mode self-contained
    Check "kode mati: self-contained juga menolak" ($r.Code -eq 6 -and $r.Out -match "4 unused part\(s\)") "exit $($r.Code)"
    Set-Content Unused.cs "namespace DemoDead;`npublic static class Unused { public static int Run(int a) => a; }"
    $r = Cure publish --target win-x64
    Check "kode mati: setelah dibersihkan publish berhasil" ($r.Code -eq 0) "exit $($r.Code)"
    Check "kode mati: berkas dokumentasi XML tidak ikut dikirim" (-not (Get-ChildItem "artifacts\publish\win-x64\native-aot" -Filter *.xml))
    Pop-Location

    }
    if (Want "core") {
    # --- Linux: self-contained di WSL bersih -------------------------------------------------
    if (-not $SkipLinux) {
        Push-Location DemoApi
        $r = Cure publish --target linux-x64 --mode self-contained
        $dir = "artifacts\publish\linux-x64\self-contained"
        Check "publish self-contained linux-x64 (lintas OS)" ($r.Code -eq 0 -and (Test-Path "$dir\DemoApi"))
        $r = Cure smoke --publish-dir $dir
        $m = Get-Content "$dir\cure-publish.json" -Raw | ConvertFrom-Json
        Check "smoke linux-x64 di lingkungan bersih" ($r.Code -eq 0 -and $m.cleanEnvironmentTest.status -eq "passed-clean") $m.cleanEnvironmentTest.environment
        Pop-Location
    }

    }
    if (Want "imports") {
    # --- AutoImport ------------------------------------------------------------------------
    foreach ($n in 1, 2) {
        New-Item -ItemType Directory -Force "Lib$n" | Out-Null
        Set-Content "Lib$n\Lib$n.csproj" '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>'
        Set-Content "Lib$n\Ops.cs" "namespace Company.Dep$n; public static class ListOperations { public static int[] GetList() => new[] { $n }; }"
    }
    Cure new console DemoAuto --autoimport | Out-Null
    Push-Location DemoAuto
    $proj = Get-Content DemoAuto.csproj -Raw
    Set-Content Program.cs 'System.Console.WriteLine("hasil: " + GetList()[0]); return 0;'
    Set-Content DemoAuto.csproj $proj.Replace('</Project>', '  <ItemGroup><ProjectReference Include="..\Lib1\Lib1.csproj" /></ItemGroup>' + "`n</Project>")
    $r = Cure build
    $gen = Get-ChildItem obj -Recurse -Filter CureAutoImports.g.cs | Select-Object -First 1
    Check "AutoImport: berkas hasil hanya di obj, bukan di folder sumber" (-not (Test-Path CureAutoImports.g.cs) -and -not (Test-Path cure-autoimport.rsp))
    Check "AutoImport A: satu kandidat terimpor" ($r.Code -eq 0 -and $gen -and ((Get-Content $gen.FullName -Raw) -match "global using static global::Company\.Dep1\.ListOperations;"))
    Check "AutoImport A: program jalan" ((dotnet bin\Debug\net10.0\DemoAuto.dll | Out-String) -match "hasil: 1")
    # Nama CLI yang pasti tidak ada: uji ini tidak boleh bergantung pada apakah cure terpasang global.
    $plain = dotnet build -nologo -v q -p:CureCliCommand=cure-tidak-terpasang 2>&1 | Out-String
    Check "AutoImport: 'dotnet build' tanpa CLI gagal jelas (LAI9001)" ($LASTEXITCODE -ne 0 -and $plain -match "LAI9001")
    Set-Content DemoAuto.csproj $proj.Replace('</Project>', '  <ItemGroup><ProjectReference Include="..\Lib1\Lib1.csproj" /><ProjectReference Include="..\Lib2\Lib2.csproj" /></ItemGroup>' + "`n</Project>")
    $r = Cure build
    Check "AutoImport C: ambigu = build gagal dengan LAI0002" ($r.Code -ne 0 -and $r.Out -match "LAI0002" -and $r.Out -match "Company\.Dep2")
    Check "AutoImport C: impor basi tidak tertinggal" (-not (Get-ChildItem obj -Recurse -Filter CureAutoImports.g.cs))
    Set-Content Program.cs 'System.Console.WriteLine("hasil: " + Dep1.GetList()[0] + "," + Dep2.GetList()[0]); return 0;'
    Set-Content cure.json '{ "autoImport": { "enabled": true, "mode": "strict", "sources": [], "qualifiers": { "Dep1": "Company.Dep1.ListOperations", "Dep2": "Company.Dep2.ListOperations" } } }'
    $r = Cure build
    Check "AutoImport B: qualifier eksplisit" ($r.Code -eq 0 -and ((dotnet bin\Debug\net10.0\DemoAuto.dll | Out-String) -match "hasil: 1,2"))
    $r = Cure publish --target win-x64
    Check "AutoImport: hasilnya lolos NativeAOT (ikatan statis)" ($r.Code -eq 0 -and ((& "artifacts\publish\win-x64\native-aot\DemoAuto.exe" | Out-String) -match "hasil: 1,2"))
    Pop-Location

    # --- analyzer dan profil mutu ------------------------------------------------------------
    if (-not (Test-Path DemoConsole)) { Cure new console DemoConsole | Out-Null }
    Push-Location DemoConsole
    Set-Content Bad.cs 'using System.Threading.Tasks; public static class Bad { public static int Block(Task<int> t) => t.Result; public static async void Fire() { await Task.Yield(); } }'
    $r = Cure build
    Check "profil dev: CURE1001/CURE1002 muncul sebagai peringatan, build lolos" ($r.Code -eq 0 -and $r.Out -match "CURE1001" -and $r.Out -match "CURE1002")
    # Dikutip: PowerShell memecah '-nama:nilai' saat diteruskan lewat fungsi.
    $r = Cure build '-p:CureQualityProfile=strict' '--no-incremental'
    Check "profil strict: temuan yang sama menggagalkan build" ($r.Code -ne 0 -and $r.Out -match "error CURE1001")
    Check "profil strict: preferensi gaya TIDAK ikut jadi error" ($r.Out -match "warning CA1050" -and $r.Out -notmatch "error CA1050")
    Pop-Location
    }
    if (Want "web") {
    # --- full-stack: front end tertanam, klien bertipe, publikasi (butuh Node.js) --------------
    $r = Cure new api DemoSite --web svelte
    Check "full-stack: new --web svelte" ($r.Code -eq 0 -and (Test-Path DemoSite\web\package.json))
    Push-Location DemoSite
    $r = Cure build
    $client = if (Test-Path web\src\cure.gen.ts) { Get-Content web\src\cure.gen.ts -Raw } else { "" }
    Check "full-stack: build Debug menulis klien bertipe dari C#, tanpa menyentuh npm" ($r.Code -eq 0 -and $client -match "postMessages\(message: Message\): Promise<Message>" -and $client -match "subscribe<Message>\('/live/messages'" -and -not (Test-Path web\node_modules))
    $r = Cure build '-p:Configuration=Release' '-p:CureNpmCommand=npm-tidak-terpasang'
    Check "full-stack: tanpa npm, build Release gagal jelas (CWB9001), tidak diam-diam" ($r.Code -ne 0 -and $r.Out -match "CWB9001")
    $r = Cure publish --target win-x64
    $siteDir = "artifacts\publish\win-x64\native-aot"
    Check "full-stack: publish NativeAOT lolos gerbang tanpa peringatan" ($r.Code -eq 0 -and (Test-Path "$siteDir\DemoSite.exe")) $(if ($r.Code -ne 0) { $r.Out.Substring([Math]::Max(0, $r.Out.Length - 400)) } else { "" })
    Check "full-stack: keluaran publish tidak membawa folder aset" ((Test-Path $siteDir) -and -not (Get-ChildItem $siteDir -Directory))
    $probe = ""; $probeCode = 1
    if (Test-Path "$siteDir\DemoSite.exe") {
        # A free port is asked from the system: a fixed one once belonged to another program and the probe hung.
        $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0); $listener.Start()
        $sitePort = $listener.LocalEndpoint.Port; $listener.Stop()
        $site = Start-Process -FilePath (Resolve-Path "$siteDir\DemoSite.exe") -ArgumentList "--urls", "http://127.0.0.1:$sitePort" -PassThru -WindowStyle Hidden
        try {
            Start-Sleep -Seconds 2
            $probe = (node (Join-Path $repo "eng\e2e-web-probe.mjs") "http://127.0.0.1:$sitePort" 2>&1 | ForEach-Object { "$_" }) -join "`n"
            $probeCode = $LASTEXITCODE
        }
        finally { Stop-Process -Id $site.Id -Force -ErrorAction SilentlyContinue }
    }
    Check "full-stack: biner native menyajikan halaman, aset, API, publikasi; menolak origin asing dan traversal" ($probeCode -eq 0 -and $probe -match "probe: ok") (($probe -split "`n" | Where-Object { $_ -match "^FAIL" }) -join "; ")
    Set-Content Message.cs ((Get-Content Message.cs -Raw).Replace("record Message(string Text)", "record Message(string Body)"))
    Set-Content Program.cs ((Get-Content Program.cs -Raw).Replace("Text = Message.Limit(message.Text)", "Body = Message.Limit(message.Body)"))
    $r = Cure build '-p:Configuration=Release'
    Check "full-stack: record berubah di C# = build front end gagal (CWB9003), halaman basi tidak ikut" ($r.Code -ne 0 -and $r.Out -match "CWB9003")
    Pop-Location
    $r = Cure new api DemoReact --web react
    Push-Location DemoReact
    $r = Cure build '-p:Configuration=Release'
    Check "full-stack: templat React terbangun dan lolos pemeriksaan tipe" ($r.Code -eq 0 -and (Test-Path web\dist\index.html))
    Pop-Location
    $r = Cure new api DemoPlain
    Push-Location DemoPlain
    $r = Cure build '-p:Configuration=Release' '-p:CureNpmCommand=npm-tidak-terpasang'
    Check "full-stack: proyek tanpa web/ tidak tersentuh (tanpa npm, tanpa cure.gen.ts)" ($r.Code -eq 0 -and -not (Test-Path web))
    Pop-Location
    }
}
finally {
    Pop-Location
}

$script:results | Format-Table -AutoSize -Wrap | Out-String -Width 220 | Write-Host
Write-Host ("{0} pemeriksaan, {1} gagal. Folder kerja: {2}" -f $script:results.Count, $script:failed, $WorkDir)
Clear-Work $script:failed
exit $(if ($script:failed -gt 0) { 1 } else { 0 })
