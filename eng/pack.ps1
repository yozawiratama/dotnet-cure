# Mengemas .NET Cure menjadi feed NuGet lokal: tool `cure` dan pustaka Cure.*.
# Pemakaian: pwsh eng/pack.ps1 [-Feed <folder>]
# Lalu:      dotnet tool install --global dotnet-cure --add-source <folder>
param([string]$Feed = (Join-Path $PSScriptRoot '..\artifacts\feed'))
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$Feed = [IO.Path]::GetFullPath($Feed)
if (Test-Path $Feed) { Get-ChildItem $Feed -Filter *.nupkg | Remove-Item -Force }
New-Item -ItemType Directory -Force $Feed | Out-Null

$projects = 'Cure.Cli', 'Cure.Async', 'Cure.Memory', 'Cure.Diagnostics', 'Cure.Hosting', 'Cure.AspNetCore'
foreach ($p in $projects) {
    dotnet pack (Join-Path $root "src\$p\$p.csproj") -c Release -o $Feed -nologo -v q
    if ($LASTEXITCODE -ne 0) { Write-Error "pack gagal: $p"; exit 1 }
}
Get-ChildItem $Feed -Filter *.nupkg | ForEach-Object { '{0,-40} {1,8:N2} MB' -f $_.Name, ($_.Length / 1MB) }
Write-Host "Feed: $Feed"
