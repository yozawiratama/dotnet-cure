# Benchmark pembanding: endpoint GET /json yang sama pada empat kandidat.
# Pemakaian: pwsh eng/bench.ps1 [-Duration 10] [-Connections 64] [-Runs 3] [-Skip go,rust]
# Keluaran: docs/benchmark/hasil-<tanggal>.json dan .md. Hanya angka terukur; kandidat yang
# gagal dibangun dicatat "tidak terukur", bukan diisi perkiraan.
param(
    [int]$Duration = 10,
    [int]$Connections = 64,
    [int]$Runs = 3,
    [string[]]$Skip = @()
)
$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$cure = Join-Path $repo "src\Cure.Cli\bin\Debug\net10.0\cure.exe"
$work = Join-Path $repo "artifacts\bench"
New-Item -ItemType Directory -Force $work | Out-Null

dotnet build (Join-Path $repo "src\Cure.Cli\Cure.Cli.csproj") -nologo -v q | Out-Null
dotnet publish (Join-Path $repo "benchmarks\Cure.LoadGen\Cure.LoadGen.csproj") -c Release -o "$work\loadgen" --nologo -v q | Out-Null
$loadgen = "$work\loadgen\Cure.LoadGen.exe"

$candidates = @()
function Add-Candidate($name, $what, $exe, $argList, $envMap, $port, $note) {
    $script:candidates += [pscustomobject]@{ Name = $name; What = $what; Exe = $exe; Args = $argList; Env = $envMap; Port = $port; Note = $note }
}

# 1) Aplikasi acuan Cure (NativeAOT) dan 2) ASP.NET Core biasa (NativeAOT), lewat cure publish.
& $cure publish --project (Join-Path $repo "samples\reference-api\ReferenceApi.csproj") --target win-x64 --output "$work\cure" | Out-Null
if ($LASTEXITCODE -eq 0) { Add-Candidate "cure-aot" ".NET Cure (Cure.AspNetCore, NativeAOT)" "$work\cure\ReferenceApi.exe" @("--urls", "http://127.0.0.1:5080") @{} 5080 "" }
& $cure publish --project (Join-Path $repo "benchmarks\baseline-dotnet\BaselineApi.csproj") --target win-x64 --output "$work\dotnet-aot" | Out-Null
if ($LASTEXITCODE -eq 0) { Add-Candidate "dotnet-aot" "ASP.NET Core Minimal API (NativeAOT, tanpa Cure)" "$work\dotnet-aot\BaselineApi.exe" @("--urls", "http://127.0.0.1:5081") @{} 5081 "" }
& $cure publish --project (Join-Path $repo "benchmarks\baseline-dotnet\BaselineApi.csproj") --target win-x64 --mode self-contained --output "$work\dotnet-jit" | Out-Null
if ($LASTEXITCODE -eq 0) { Add-Candidate "dotnet-jit" "ASP.NET Core Minimal API (self-contained CoreCLR/JIT)" "$work\dotnet-jit\BaselineApi.exe" @("--urls", "http://127.0.0.1:5084") @{} 5084 "" }

$notMeasured = @()
if ($Skip -notcontains "go") {
    Push-Location (Join-Path $repo "benchmarks\go")
    go build -ldflags "-s -w" -o "$work\go\curebench.exe" . 2>&1 | Out-Null
    if ($LASTEXITCODE -eq 0) { Add-Candidate "go" "Go net/http (pustaka standar)" "$work\go\curebench.exe" @() @{ BENCH_ADDR = "127.0.0.1:5082" } 5082 "" }
    else { $notMeasured += "go: gagal dibangun" }
    Pop-Location
}
if ($Skip -notcontains "rust") {
    Push-Location (Join-Path $repo "benchmarks\rust")
    cargo build --release --target-dir "$work\rust" 2>&1 | Out-Null
    if ($LASTEXITCODE -eq 0) { Add-Candidate "rust" "Rust axum + tokio" "$work\rust\release\curebench.exe" @() @{ BENCH_ADDR = "127.0.0.1:5083" } 5083 "" }
    else { $notMeasured += "rust: gagal dibangun" }
    Pop-Location
}

function Start-Candidate($c) {
    $psi = [System.Diagnostics.ProcessStartInfo]::new($c.Exe)
    foreach ($a in $c.Args) { $psi.ArgumentList.Add($a) }
    foreach ($k in $c.Env.Keys) { $psi.Environment[$k] = $c.Env[$k] }
    $psi.UseShellExecute = $false; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
    $psi.WorkingDirectory = Split-Path -Parent $c.Exe
    $clock = [System.Diagnostics.Stopwatch]::StartNew()
    $p = [System.Diagnostics.Process]::Start($psi)
    $p.BeginOutputReadLine(); $p.BeginErrorReadLine()
    $client = [System.Net.Http.HttpClient]::new()
    $client.Timeout = [TimeSpan]::FromMilliseconds(500)
    $ready = $false
    while ($clock.ElapsedMilliseconds -lt 15000 -and -not $p.HasExited) {
        try { if ($client.GetAsync("http://127.0.0.1:$($c.Port)/health/live").GetAwaiter().GetResult().IsSuccessStatusCode) { $ready = $true; break } } catch { }
        Start-Sleep -Milliseconds 2
    }
    $client.Dispose()
    return @{ Process = $p; StartupMs = $clock.ElapsedMilliseconds; Ready = $ready }
}

$rows = @()
foreach ($c in $candidates) {
    $dirBytes = (Get-ChildItem (Split-Path -Parent $c.Exe) -Recurse -File | Where-Object { $_.Extension -notin ".pdb", ".json", ".d" -or $_.Name -like "*.deps.json" -or $_.Name -like "*.runtimeconfig.json" } | Measure-Object Length -Sum).Sum
    if ($c.Name -in "go", "rust") { $dirBytes = (Get-Item $c.Exe).Length }
    $startups = @(); $rps = @(); $p50 = @(); $p99 = @(); $rss = @(); $errors = 0
    for ($i = 0; $i -lt $Runs; $i++) {
        $s = Start-Candidate $c
        if (-not $s.Ready) { $notMeasured += "$($c.Name): tidak siap dalam 15 detik"; if (-not $s.Process.HasExited) { $s.Process.Kill() }; break }
        $startups += $s.StartupMs
        $s.Process.Refresh(); $idle = $s.Process.WorkingSet64
        $json = & $loadgen "http://127.0.0.1:$($c.Port)/json" --connections $Connections --duration $Duration --warmup 3 | ConvertFrom-Json
        $s.Process.Refresh(); $rss += $s.Process.WorkingSet64
        $rps += $json.rps; $p50 += $json.p50Ms; $p99 += $json.p99Ms; $errors += $json.errors
        $s.Process.Kill(); $s.Process.WaitForExit()
        Start-Sleep -Milliseconds 500
    }
    if ($rps.Count -eq 0) { continue }
    function Median($v) { $sorted = $v | Sort-Object; $sorted[[int][math]::Floor(($sorted.Count - 1) / 2)] }
    $rows += [pscustomobject]@{
        kandidat = $c.Name; keterangan = $c.What
        exeMB = [math]::Round((Get-Item $c.Exe).Length / 1MB, 2)
        deployMB = [math]::Round($dirBytes / 1MB, 2)
        startupMs = Median $startups
        rps = [math]::Round((Median $rps), 0)
        p50Ms = Median $p50; p99Ms = Median $p99
        rssMB = [math]::Round((Median $rss) / 1MB, 1)
        galat = $errors; run = $rps.Count
    }
}

$stamp = Get-Date -Format "yyyy-MM-dd"
$outDir = Join-Path (Split-Path -Parent $repo) "docs\benchmark"
New-Item -ItemType Directory -Force $outDir | Out-Null
$cpu = (Get-CimInstance Win32_Processor | Select-Object -First 1).Name.Trim()
$meta = [pscustomobject]@{
    tanggal = $stamp; mesin = $cpu; inti = [Environment]::ProcessorCount; os = [System.Runtime.InteropServices.RuntimeInformation]::OSDescription
    sdk = (dotnet --version); durasiDetik = $Duration; koneksi = $Connections; run = $Runs
    metode = "closed-loop, pembangkit beban di mesin yang sama (loopback), median dari $Runs run; startup = dari proses dibuat sampai /health/live menjawab 200"
    tidakTerukur = $notMeasured
}
[pscustomobject]@{ meta = $meta; hasil = $rows } | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $outDir "hasil-$stamp.json")
$rows | Format-Table -AutoSize | Out-String -Width 200 | Write-Host
if ($notMeasured) { Write-Host ("Tidak terukur: " + ($notMeasured -join "; ")) }
Write-Host "Tersimpan: $(Join-Path $outDir "hasil-$stamp.json")"
