param([string]$Exe, [string[]]$Workloads, [int]$Runs = 3)
foreach ($w in $Workloads) {
    $best = [long]::MaxValue; $peak = 0
    foreach ($i in 1..$Runs) {
        $p = Start-Process $Exe -ArgumentList $w -PassThru -NoNewWindow -RedirectStandardOutput "$PSScriptRoot\out.txt"
        if (-not $p) { throw "tidak bisa menjalankan $Exe" }
        while (-not $p.HasExited) { $p.Refresh(); try { if ($p.PeakWorkingSet64 -gt $peak) { $peak = $p.PeakWorkingSet64 } } catch { }; Start-Sleep -Milliseconds 15 }
        $ms = [long]((Get-Content "$PSScriptRoot\out.txt") -replace '.* (\d+) ms', '$1')
        if ($ms -lt $best) { $best = $ms }
    }
    "{0,-14} {1,7} ms   peak {2,7:N0} MB" -f $w, $best, ($peak / 1MB)
}

