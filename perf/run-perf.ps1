<#
.SYNOPSIS
  One end-to-end perf run: starts ExtrusionUI.Simulator on TCP loopback, runs the harness against it,
  stops the simulator. Results land in perf\results\<timestamp>_<label>\ (metrics.csv + summary.md).

.EXAMPLE
  .\perf\run-perf.ps1 -Label baseline-4k -Rate 4000 -Duration 8m
  .\perf\run-perf.ps1 -Label perframe -Rate 4000 -BatchUs 0 -Duration 2m
  .\perf\run-perf.ps1 -Label soak -Rate 4000 -Duration 24h -MaxLag 600
#>
param(
    [string]$Label = "run",
    [int]$Rate = 4000,
    [int]$Axes = 2,
    [int]$BatchUs = 1000,
    [string]$Duration = "8m",
    [string]$Warmup = "3s",
    [double]$MaxLag = 120,
    [int]$Port = 5555,
    [switch]$NoRender,
    [switch]$Build,
    [string[]]$HarnessArgs = @()
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$msbuild = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1

$sim = Join-Path $root "perf\ExtrusionUI.Simulator\bin\Release\net8.0-windows\ExtrusionUI.Simulator.exe"
$harness = Join-Path $root "perf\ExtrusionUI.PerfHarness\bin\Release\net8.0-windows\ExtrusionUI.PerfHarness.exe"

if ($Build -or -not (Test-Path $sim) -or -not (Test-Path $harness)) {
    & $msbuild (Join-Path $root "perf\ExtrusionUI.Simulator\ExtrusionUI.Simulator.csproj") -restore -p:Configuration=Release -v:q -nologo
    & $msbuild (Join-Path $root "perf\ExtrusionUI.PerfHarness\ExtrusionUI.PerfHarness.csproj") -restore -p:Configuration=Release -v:q -nologo
}

$simLog = Join-Path $env:TEMP "extrusionui-sim-$Port.log"
$simProc = Start-Process -FilePath $sim -PassThru -NoNewWindow -RedirectStandardOutput $simLog `
    -ArgumentList @("--tcp", $Port, "--rate", $Rate, "--axes", $Axes, "--batch-us", $BatchUs)
try {
    Start-Sleep -Milliseconds 500
    $render = if ($NoRender) { "off" } else { "on" }
    & $harness --source tcp --port $Port --label $Label --duration $Duration --warmup $Warmup `
        --max-lag $MaxLag --render $render --out (Join-Path $root "perf\results") @HarnessArgs
    $code = $LASTEXITCODE
}
finally {
    if (-not $simProc.HasExited) { Stop-Process -Id $simProc.Id -Force }
}
Write-Host "simulator log: $simLog"
exit $code
