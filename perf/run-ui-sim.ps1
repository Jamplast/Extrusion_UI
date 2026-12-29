<#
.SYNOPSIS
  Runs the real app against the external simulator. The simulator is a separate process; the app
  receives its bytes through SerialService exactly as it would from the laser (only the transport
  is TCP loopback instead of a COM port until a virtual COM pair is installed).

.EXAMPLE
  .\perf\run-ui-sim.ps1                                  # 4 kHz/axis, excursion every 20 s
  .\perf\run-ui-sim.ps1 -Rate 1000 -ExcursionEvery 0
  .\perf\run-ui-sim.ps1 -Build                           # build app + simulator first (VS MSBuild)
  .\perf\run-ui-sim.ps1 -Serial COM11                    # simulator writes to a virtual COM pair end;
                                                         # app auto-detects the other end like real hardware
#>
param(
    [int]$Rate = 4000,
    [int]$Axes = 2,
    [int]$BatchUs = 1000,
    [double]$ExcursionEvery = 20,
    [int]$BadChecksumEvery = 0,
    [int]$Port = 5555,
    [string]$Serial = "",
    [int]$Baud = 230400,
    [string]$Configuration = "Release",
    [string[]]$AppArgs = @(),
    [switch]$Build
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$msbuild = "C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe"

if ($Build) {
    & $msbuild "$root\ExtrusionUI.Startup\ExtrusionUI.Startup.csproj" -restore -p:Configuration=$Configuration -v:q -nologo
    if ($LASTEXITCODE) { throw "app build failed" }
    & $msbuild "$root\perf\ExtrusionUI.Simulator\ExtrusionUI.Simulator.csproj" -restore -p:Configuration=$Configuration -v:q -nologo
    if ($LASTEXITCODE) { throw "simulator build failed" }
}

$sim = Get-ChildItem "$root\perf\ExtrusionUI.Simulator\bin\$Configuration" -Recurse -Filter ExtrusionUI.Simulator.exe | Select-Object -First 1
$app = Get-ChildItem "$root\ExtrusionUI.Startup\bin\$Configuration" -Recurse -Filter ExtrusionUI.Startup.exe | Select-Object -First 1
if (-not $sim -or -not $app) { throw "build first: .\perf\run-ui-sim.ps1 -Build" }

$simArgs = @("--rate", $Rate, "--axes", $Axes, "--batch-us", $BatchUs, "--duration", "0",
             "--excursion-every", $ExcursionEvery, "--bad-checksum-every", $BadChecksumEvery)
if ($Serial) { $simArgs += @("--serial", $Serial, "--baud", $Baud) } else { $simArgs += @("--tcp", $Port) }

$simProc = Start-Process -FilePath $sim.FullName -ArgumentList $simArgs -PassThru
Write-Host "simulator pid $($simProc.Id): $($simArgs -join ' ')"
Start-Sleep -Milliseconds 800

$launch = @($AppArgs)
if (-not $Serial) { $launch += @("--source", "tcp:127.0.0.1:$Port") }
$appProc = Start-Process -FilePath $app.FullName -ArgumentList $launch -WorkingDirectory $app.DirectoryName -PassThru
Write-Host "app pid $($appProc.Id): $($launch -join ' ')"
Write-Host "close the app window to stop the simulator"

try { $appProc.WaitForExit() }
finally { if (-not $simProc.HasExited) { Stop-Process -Id $simProc.Id -Force } }
