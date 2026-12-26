# Uji ujung-ke-ujung `cure upgrade` pada proyek dari tiga generasi cure lama, disusun dari riwayat git.
# Pemakaian: pwsh eng/e2e-upgrade.ps1   (CLI Debug sudah dibangun; butuh riwayat git lengkap)
param([string]$WorkDir = (Join-Path ([System.IO.Path]::GetTempPath()) ("cure-e2e-up-" + [guid]::NewGuid().ToString("N").Substring(0, 8))), [switch]$Keep)
$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
# Hanya folder yang baru dibuat di sini yang boleh dihapus lagi; yang gagal disimpan untuk diperiksa.
$own = -not (Test-Path $WorkDir) -or -not (Get-ChildItem $WorkDir -Force | Select-Object -First 1)
function Clear-Work([int]$bad) {
    if ($Keep -or -not $own -or $bad) { return }
    Remove-Item $WorkDir -Recurse -Force -ErrorAction SilentlyContinue
    if (Test-Path $WorkDir) { Write-Host "Sebagian folder kerja masih dipakai program lain: $WorkDir" } else { Write-Host "Folder kerja dihapus (-Keep untuk menyimpannya)." }
}
$bin = Join-Path $repo "src\Cure.Cli\bin\Debug\net10.0"
$cure = Join-Path $bin "cure.exe"
$env:CureCliCommand = $cure   # target build memanggil CLI yang diuji, bukan yang terpasang global
New-Item -ItemType Directory -Force $WorkDir | Out-Null

# Generasi: sebelum CureApp, sesudah CureApp, dan sebelum cure generate (sudah ada front end).
$generations = [ordered]@{ g1 = "107f302"; g2 = "df531da"; g3 = "6c3289f" }
foreach ($g in $generations.Keys) {
    $src = Join-Path $WorkDir "src-$g"
    New-Item -ItemType Directory -Force $src | Out-Null
    git -C $repo archive -o "$src.zip" $generations[$g] templates eng/build
    if ($LASTEXITCODE -ne 0) { throw "Commit $($generations[$g]) tidak ada di riwayat git." }
    Expand-Archive "$src.zip" $src
}

$cases = "g1 api", "g1 worker", "g1 console", "g2 api", "g2 worker", "g2 console", "g3 site", "g3 worker"
$jobs = foreach ($case in $cases) {
    Start-ThreadJob -Name $case -ThrottleLimit 4 -ArgumentList $case, $cure, $bin, $WorkDir -ScriptBlock {
        param($case, $cure, $bin, $work)
        function Check([string]$name, [bool]$ok, [string]$detail = "") { [pscustomobject]@{ Hasil = $(if ($ok) { "LULUS" } else { "GAGAL" }); Uji = "$case`: $name"; Catatan = $(if ($ok) { "" } else { $detail.Substring([Math]::Max(0, $detail.Length - 600)) }) } }
        function Run([string]$file, [string]$dir) { $p = [System.Diagnostics.ProcessStartInfo]::new($file); $p.WorkingDirectory = $dir; $p.RedirectStandardOutput = $true; $p.RedirectStandardError = $true
            foreach ($a in $args) { $p.ArgumentList.Add($a) }
            $x = [System.Diagnostics.Process]::Start($p); $e = $x.StandardError.ReadToEndAsync(); $o = $x.StandardOutput.ReadToEnd(); $x.WaitForExit()
            @{ Code = $x.ExitCode; Out = $o + $e.Result } }
        function Build { Run "dotnet" $dir build Demo.csproj -nologo -v q }
        $gen, $kind = $case.Split(' ')
        $src = Join-Path $work "src-$gen"
        $dir = Join-Path $work ($case.Replace(' ', '-'))

        # Proyek lama: templat dan cure/ dari commit itu, seperti yang ditulis `cure new` waktu itu.
        $layers = if ($kind -eq "site") { "api", "web", "web-svelte" } else { , $kind }
        New-Item -ItemType Directory -Force $dir | Out-Null
        foreach ($l in $layers) { Copy-Item (Join-Path $src "templates\$l\*") $dir -Recurse -Force }
        Get-ChildItem $dir -Recurse -File | ForEach-Object {
            [System.IO.File]::WriteAllText($_.FullName, [System.IO.File]::ReadAllText($_.FullName).Replace("__NAME__", "Demo").Replace("__NS__", "Demo").Replace("__AUTOIMPORT__", "true")) }
        Get-ChildItem $dir -Recurse | Where-Object Name -match "__NAME__" | Sort-Object { $_.FullName.Length } -Descending | Rename-Item -NewName { $_.Name.Replace("__NAME__", "Demo") }
        Copy-Item (Join-Path $src "eng\build") (Join-Path $dir "cure") -Recurse
        Copy-Item (Join-Path $bin "assets\build\analyzers") (Join-Path $dir "cure") -Recurse
        $r = Build
        Check "proyek lama terbangun sebelum upgrade" ($r.Code -eq 0) $r.Out

        $own = "Program.cs", "cure.json" | ForEach-Object { (Get-FileHash (Join-Path $dir $_)).Hash }
        $r = Run $cure $dir upgrade --yes
        $same = "Program.cs", "cure.json" | ForEach-Object { (Get-FileHash (Join-Path $dir $_)).Hash }
        $backup = @(Get-ChildItem (Join-Path $dir "artifacts") -Directory -Filter "cure-backup-*" -ErrorAction SilentlyContinue)
        Check "upgrade berhasil, kode pengguna utuh, cadangan ada" ($r.Code -eq 0 -and "$own" -eq "$same" -and $backup.Count -eq 1) $r.Out
        $r = Build
        Check "terbangun sesudah upgrade" ($r.Code -eq 0) $r.Out
        $r = Run $cure $dir upgrade --yes
        Check "upgrade kedua tidak mengubah apa pun" ($r.Code -eq 0 -and $r.Out -match "up to date") $r.Out

        $r = Run $cure $dir g feature Todo
        Check "cure g feature diterima" ($r.Code -eq 0) $r.Out
        $r = Build
        if ($gen -eq "g1" -and $kind -ne "console") {
            Check "host tulisan sendiri: tanda yang sia-sia menghentikan build (CWI0007)" ($r.Code -ne 0 -and $r.Out -match "CWI0007") $r.Out
            $host1 = if ($kind -eq "api") { 'var app = CureApp.Build(args); app.MapGet("/", () => Greeter.For("Demo")); await app.RunAsync();' } else { 'var app = CureApp.Build(args); await app.RunAsync();' }
            Set-Content (Join-Path $dir "Program.cs") "using Demo;`n$host1"
            $r = Build
        }
        Check "fitur baru terbangun" ($r.Code -eq 0) $r.Out

        $dll = Join-Path $dir "bin\Debug\net10.0\Demo.dll"
        if ($r.Code -eq 0 -and $kind -in "api", "site") {
            $l = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0); $l.Start(); $port = $l.LocalEndpoint.Port; $l.Stop()
            $s = Start-Process dotnet -ArgumentList "`"$dll`"", "--urls", "http://127.0.0.1:$port" -PassThru -WindowStyle Hidden
            try {
                $path = if ($kind -eq "site") { "api/todo" } else { "todo" }
                $body = ""
                foreach ($try in 1..20) { Start-Sleep -Milliseconds 500; try { $body = (Invoke-WebRequest "http://127.0.0.1:$port/$path" -TimeoutSec 5).Content; break } catch { $body = "$_" } }
                Check "endpoint baru menjawab" ($body -eq "[]") $body
            } finally { Stop-Process -Id $s.Id -Force -ErrorAction SilentlyContinue }
        }
        elseif ($r.Code -eq 0 -and $kind -eq "worker") {
            $o = "$dir.out.txt"
            $s = Start-Process dotnet -ArgumentList "`"$dll`"" -PassThru -WindowStyle Hidden -RedirectStandardOutput $o
            try { Start-Sleep 9 } finally { Stop-Process -Id $s.Id -Force -ErrorAction SilentlyContinue }
            Check "worker baru berjalan" ((Get-Content $o -Raw) -match "Todo: 0") (Get-Content $o -Raw)
        }

        # Jalan balik yang dijanjikan pesannya: cadangan kembali ke tempat cure/.
        if ($case -eq "g2 console" -and $backup) {
            Remove-Item (Join-Path $dir "cure") -Recurse -Force
            Move-Item $backup[0].FullName (Join-Path $dir "cure")
            $r = Build
            Check "cadangan yang dikembalikan tetap terbangun" ($r.Code -eq 0) $r.Out
        }
    }
}
$results = $jobs | Receive-Job -Wait -AutoRemoveJob
$results | Format-Table Hasil, Uji, Catatan -Wrap | Out-String -Width 220 | Write-Host
$failed = @($results | Where-Object Hasil -eq "GAGAL").Count
Write-Host ("{0} pemeriksaan, {1} gagal. Folder kerja: {2}" -f @($results).Count, $failed, $WorkDir)
Clear-Work $failed
exit $(if ($failed) { 1 } else { 0 })
