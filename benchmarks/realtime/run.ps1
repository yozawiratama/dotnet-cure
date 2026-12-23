# Realtime benchmark: the same load against three servers on this machine.
#   pwsh benchmarks/realtime/run.ps1 [-Subscribers 1000] [-Messages 200] [-Runs 3]
# Servers: Cure (cure/CureLive.cs, plain WebSocket), ASP.NET Core SignalR, Node.js with `ws`.
# Every run starts a fresh server, so the memory numbers do not carry over.
param([int]$Subscribers = 1000, [int]$Messages = 200, [int]$Runs = 3)
$ErrorActionPreference = "Stop"
$here = $PSScriptRoot
Push-Location $here
try {
    if (-not (Test-Path node_modules)) { npm install --no-fund --no-audit | Out-Null }
    dotnet build server/RealtimeBench.csproj -c Release -nologo -v q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "the benchmark server did not build" }
    $dll = Join-Path $here "server\bin\Release\net10.0\RealtimeBench.dll"

    $servers = @(
        @{ Name = "Cure (WebSocket)"; Protocol = "raw";     Port = 5301; File = "dotnet"; Args = @($dll, "cure", "5301") },
        @{ Name = "SignalR";          Protocol = "signalr"; Port = 5302; File = "dotnet"; Args = @($dll, "signalr", "5302") },
        @{ Name = "Node.js ws";       Protocol = "raw";     Port = 5303; File = "node";   Args = @((Join-Path $here "node-server.mjs"), "5303") }
    )
    $rows = @()
    foreach ($s in $servers) {
        $results = @()
        for ($i = 0; $i -lt $Runs; $i++) {
            $p = Start-Process -FilePath $s.File -ArgumentList $s.Args -PassThru -WindowStyle Hidden
            try {
                Start-Sleep -Seconds 2
                $out = node client.mjs $s.Protocol $s.Port $Subscribers $Messages
                if ($LASTEXITCODE -ne 0) { throw "$($s.Name): the client failed" }
                $results += ($out | ConvertFrom-Json)
            }
            finally { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue; Start-Sleep -Milliseconds 500 }
        }
        $median = { param($values) ($values | Sort-Object)[[int][Math]::Floor($values.Count / 2)] }
        $rows += [pscustomobject]@{
            Server            = $s.Name
            "Deliveries/s"    = & $median ($results | ForEach-Object perSecond)
            "Deliver ms"      = & $median ($results | ForEach-Object deliverMs)
            "Connect ms"      = & $median ($results | ForEach-Object connectMs)
            "Idle MB"         = & $median ($results | ForEach-Object memoryIdleMb)
            "After MB"        = & $median ($results | ForEach-Object memoryAfterMb)
            "KB/subscriber"   = & $median ($results | ForEach-Object perSubscriberKb)
            "All runs (/s)"   = (($results | ForEach-Object perSecond) -join ", ")
        }
    }
    Write-Host ("{0} subscribers x {1} messages, median of {2} runs" -f $Subscribers, $Messages, $Runs)
    $rows | Format-Table -AutoSize | Out-String -Width 200 | Write-Host
}
finally { Pop-Location }
