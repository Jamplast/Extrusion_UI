<#
.SYNOPSIS
  Logs app memory/CPU, spool growth and ingest drops once a minute until the app exits.
.EXAMPLE
  .\perf\soak-monitor.ps1 -AppPid 7368 -Out perf\results\soak.csv
#>
param([Parameter(Mandatory)][int]$AppPid, [string]$Out = "perf\results\soak.csv", [int]$IntervalSeconds = 60)
$log = Join-Path $env:APPDATA "ExtrusionUI\spooldata\log.txt"
$spoolDir = Join-Path $env:APPDATA "ExtrusionUI\spooldata"
"time,elapsed_min,ws_mb,private_mb,cpu_pct,handles,threads,spool_bin_mb,ring_full_lines_total" | Out-File -Encoding ascii $Out
$p = Get-Process -Id $AppPid; $t0 = Get-Date; $lastCpu = $p.TotalProcessorTime.TotalMilliseconds; $lastT = $t0
$logStart = (Get-Item $log).Length
while ($true) {
    Start-Sleep -Seconds $IntervalSeconds
    try { $p.Refresh() } catch { break }
    if ($p.HasExited) { break }
    $now = Get-Date; $cpu = $p.TotalProcessorTime.TotalMilliseconds
    $bin = (Get-ChildItem $spoolDir -Filter "capture_*.bin" -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum
    $fs = [IO.File]::Open($log, 'Open', 'Read', 'ReadWrite'); $fs.Seek($logStart, 'Begin') | Out-Null
    $txt = (New-Object IO.StreamReader($fs)).ReadToEnd(); $fs.Close()
    $drops = ([regex]::Matches($txt, "ring full")).Count
    "{0:s},{1:N1},{2:N0},{3:N0},{4:N0},{5},{6},{7:N0},{8}" -f $now, ($now - $t0).TotalMinutes, ($p.WorkingSet64 / 1MB), ($p.PrivateMemorySize64 / 1MB),
        (($cpu - $lastCpu) / ($now - $lastT).TotalMilliseconds * 100), $p.HandleCount, $p.Threads.Count, ($bin / 1MB), $drops |
        Out-File -Append -Encoding ascii $Out
    $lastCpu = $cpu; $lastT = $now
}
