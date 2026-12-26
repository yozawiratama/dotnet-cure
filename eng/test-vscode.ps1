# Uji integrasi extension VS Code di profil terisolasi (tidak menyentuh profil VS Code pengguna).
# Pemakaian: pwsh eng/test-vscode.ps1 -Workspace <proyek Cure berisi Bad.cs dengan CURE1001 dan CURE1002>
# Workspace perlu .vscode/settings.json yang mengisi "cure.path" bila cure tidak ada di PATH.
# -Suite live: panel, kesegaran IntelliSense, dan perbaikan sekali klik. Workspace = proyek api yang sudah di-build
# setelah 'cure g feature Todo'; -Extensions = folder berisi salinan extension C# (ms-dotnettools.csharp).
param([Parameter(Mandatory)][string]$Workspace, [string]$Scratch = (Join-Path ([IO.Path]::GetTempPath()) 'cure-vscode-test'),
    [ValidateSet('index', 'live')][string]$Suite = 'index', [string]$Extensions = (Join-Path $Scratch 'ext'))
$ext = Resolve-Path (Join-Path $PSScriptRoot '..\editors\vscode')
$codeExe = Join-Path (Split-Path (Split-Path (Get-Command code).Source)) 'Code.exe'
$env:CURE_EXT_RESULT = Join-Path $Scratch 'result.json'
$own = -not (Test-Path $Scratch)   # profil yang sudah ada sebelumnya tidak dihapus
New-Item -ItemType Directory -Force $Scratch | Out-Null
Remove-Item $env:CURE_EXT_RESULT -ErrorAction SilentlyContinue
$p = Start-Process $codeExe -PassThru -ArgumentList @("`"$Workspace`"", "--user-data-dir=`"$Scratch\user`"", "--extensions-dir=`"$Extensions`"",
    "--extensionDevelopmentPath=`"$ext`"", "--extensionTestsPath=`"$ext\test\integration\$Suite.js`"", '--disable-workspace-trust', '--skip-welcome', '--skip-release-notes')
if (-not $p.WaitForExit(600000)) { taskkill /PID $p.Id /T /F | Out-Null; Write-Error 'VS Code tidak selesai dalam 10 menit.'; exit 1 }
if (-not (Test-Path $env:CURE_EXT_RESULT)) { Write-Error 'Tidak ada berkas hasil.'; exit 1 }
$results = Get-Content $env:CURE_EXT_RESULT -Raw | ConvertFrom-Json
$results | ForEach-Object { '{0}  {1}  {2}' -f $(if ($_.ok) { 'LULUS' } else { 'GAGAL' }), $_.name, $_.detail }
$bad = @($results | Where-Object { -not $_.ok }).Count
if ($own -and -not $bad) { Remove-Item $Scratch -Recurse -Force -ErrorAction SilentlyContinue }
exit $bad