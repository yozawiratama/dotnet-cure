# Uji ujung-ke-ujung `cure generate` di semua jenis proyek, termasuk front end dan biner native.
# Pemakaian: pwsh eng/e2e-generate.ps1   (CLI Debug sudah dibangun; aman berdampingan dengan eng/e2e.ps1)
param([string]$WorkDir = (Join-Path ([System.IO.Path]::GetTempPath()) ("cure-e2e-gen-" + [guid]::NewGuid().ToString("N").Substring(0, 8))), [switch]$Keep)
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
$env:CureCliCommand = $cure   # target build memanggil CLI yang diuji, bukan yang terpasang global
New-Item -ItemType Directory -Force $WorkDir | Out-Null
$jobs = foreach ($case in "site", "worker", "console") {
    Start-ThreadJob -Name $case -ArgumentList $case, $cure, $WorkDir -ScriptBlock {
        param($case, $cure, $work)
        function Check([string]$name, [bool]$ok, [string]$detail = "") { [pscustomobject]@{ Hasil = $(if ($ok) { "LULUS" } else { "GAGAL" }); Uji = "$case`: $name"; Catatan = $(if ($ok) { "" } else { $detail.Substring([Math]::Max(0, $detail.Length - 600)) }) } }
        $root = Join-Path $work $case
        function Cure([string]$dir) { $p = [System.Diagnostics.ProcessStartInfo]::new($cure); $p.WorkingDirectory = $dir; $p.RedirectStandardOutput = $true; $p.RedirectStandardError = $true
            foreach ($a in $args) { $p.ArgumentList.Add($a) }
            $x = [System.Diagnostics.Process]::Start($p); $e = $x.StandardError.ReadToEndAsync(); $o = $x.StandardOutput.ReadToEnd(); $x.WaitForExit()
            @{ Code = $x.ExitCode; Out = $o + $e.Result } }
        New-Item -ItemType Directory -Force $root | Out-Null
        $new = if ($case -eq "site") { @("new", "api", "Demo", "--web", "svelte") } elseif ($case -eq "worker") { @("new", "worker", "Demo") } else { @("new", "console", "Demo") }
        $null = Cure $root @new
        $dir = Join-Path $root "Demo"
        $program = Get-FileHash (Join-Path $dir "Program.cs")
        $r = Cure $dir g feature Todo
        Check "feature dibuat tanpa menyentuh Program.cs" ($r.Code -eq 0 -and (Get-FileHash (Join-Path $dir "Program.cs")).Hash -eq $program.Hash) $r.Out
        $r = Cure (Join-Path $dir "Todo") g model Billing/Invoice
        Check "jalan dari subfolder" ($r.Code -eq 0 -and (Test-Path (Join-Path $dir "Billing/Invoice.cs"))) $r.Out
        if ($case -eq "console") {
            Set-Content (Join-Path $dir "Program.cs") 'if (args.Contains("--smoke")) { Console.WriteLine("smoke: ok"); return 0; }
Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new Invoice(7), CureJsonContext.Default.Invoice));
return TodoCommand.Run();'
        }
        $r = Cure $dir build "-p:CureQualityProfile=strict"
        Check "lolos profil strict tanpa peringatan" ($r.Code -eq 0 -and $r.Out -match "0 Warning") $r.Out
        $r = Cure $dir publish --target win-x64
        $exe = Join-Path $dir "artifacts\publish\win-x64\native-aot\Demo.exe"
        Check "publish NativeAOT lolos gerbang" ($r.Code -eq 0 -and (Test-Path $exe)) $r.Out
        if (-not (Test-Path $exe)) { return }
        if ($case -eq "site") {
            Check "endpoint masuk klien TypeScript" ((Get-Content (Join-Path $dir "web\src\cure.gen.ts") -Raw) -match "getTodo\(\): Promise<Todo\[\]>")
            $l = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0); $l.Start(); $port = $l.LocalEndpoint.Port; $l.Stop()
            $s = Start-Process $exe -ArgumentList "--urls", "http://127.0.0.1:$port" -PassThru -WindowStyle Hidden
            try {
                Start-Sleep 2
                $body = try { (Invoke-WebRequest "http://127.0.0.1:$port/api/todo" -TimeoutSec 10).Content } catch { "$_" }
                $page = try { (Invoke-WebRequest "http://127.0.0.1:$port/" -TimeoutSec 10).Content } catch { "$_" }
                Check "biner native menjawab endpoint baru dan tetap menyajikan halaman" ($body -eq "[]" -and $page -match "<div id=") "$body | $page"
            } finally { Stop-Process -Id $s.Id -Force -ErrorAction SilentlyContinue }
        }
        elseif ($case -eq "worker") {
            $o = Join-Path $root "out.txt"
            $s = Start-Process $exe -PassThru -WindowStyle Hidden -RedirectStandardOutput $o
            try { Start-Sleep 8 } finally { Stop-Process -Id $s.Id -Force -ErrorAction SilentlyContinue }
            Check "biner native menjalankan worker yang tidak ditulis di Program.cs" ((Get-Content $o -Raw) -match "Todo: 0") (Get-Content $o -Raw)
        }
        else {
            $o = (& $exe) -join "`n"
            Check "biner native menulis JSON tanpa context tulisan tangan" ($LASTEXITCODE -eq 0 -and $o -match '\{"id":7\}' -and $o -match "Todo: 0") $o
        }
        [pscustomobject]@{ Hasil = "INFO"; Uji = "$case`: ukuran biner"; Catatan = "$((Get-Item $exe).Length) B" }
        if ($case -ne "console") {
            Add-Content (Join-Path $dir "Todo\TodoService.cs") "`npublic interface IMissing;`n[Service(ServiceLifetime.Scoped)]`npublic sealed class Broken(IMissing missing) { public IMissing Missing => missing; }"
            $r = Cure $dir build "-p:CureWire=false"
            Check "CureWire=false: tanda yang tidak dibaca siapa pun tidak lolos kompilasi" ($r.Code -ne 0 -and $r.Out -match "CS0246.*Service") $r.Out
            $r = Cure $dir build
            Check "service tanpa penyedia menghentikan build (CWI0001)" ($r.Code -ne 0 -and $r.Out -match "CWI0001: 'Broken' needs 'IMissing'") $r.Out
        }
    }
}
$results = $jobs | Receive-Job -Wait -AutoRemoveJob
$results | Format-Table Hasil, Uji, Catatan -Wrap | Out-String -Width 220 | Write-Host
$failed = @($results | Where-Object Hasil -eq "GAGAL").Count
Write-Host ("{0} pemeriksaan, {1} gagal. Folder kerja: {2}" -f @($results | Where-Object Hasil -ne "INFO").Count, $failed, $WorkDir)
Clear-Work $failed
exit $(if ($failed) { 1 } else { 0 })
