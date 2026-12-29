# Performance test rig

Tools for measuring the diameter ingest → plot → UI pipeline at real rates (4 kHz per axis, 2 axes)
and for comparing every optimization against a recorded baseline. Nothing here is shipped with the app.

| Project | What it is |
|---|---|
| `ExtrusionUI.Perf.Common` | Frame encoder (byte-identical to firmware / `SerialService` checksum), seeded diameter generator, paced sender, high-resolution timer, latency histogram |
| `ExtrusionUI.Simulator` | External dual-axis laser. Speaks the real protocol over **TCP loopback**, a **COM port**, or a null sink. Answers `GetHardwareID`, `Get*`, `Set*` |
| `ExtrusionUI.PerfHarness` | Runs the **unmodified** app pipeline headless: `SerialService` + its private `LineSplitter`, `FilamentService`, both `ZedGraphUserControl`s, and a line-for-line port of `DiameterView`'s throttle/render logic on a real WPF dispatcher thread |
| `ExtrusionUI.Benchmarks` | BenchmarkDotNet micro-benchmarks of the hot spots (splitter, parse, historical add/render, CSV export) |

## Build

The app graph contains the old-style `ExtrusionUI.VirtualKeyboard` project, so use Visual Studio's MSBuild
(the `dotnet` CLI cannot compile its XAML):

```powershell
$msbuild = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -find 'MSBuild\**\Bin\MSBuild.exe'
& $msbuild perf\ExtrusionUI.PerfHarness\ExtrusionUI.PerfHarness.csproj -restore -p:Configuration=Release
& $msbuild perf\ExtrusionUI.Simulator\ExtrusionUI.Simulator.csproj   -restore -p:Configuration=Release
& $msbuild perf\ExtrusionUI.Benchmarks\ExtrusionUI.Benchmarks.csproj -restore -p:Configuration=Release
```

## End-to-end run (recommended: simulator in its own process over TCP)

```powershell
.\perf\run-perf.ps1 -Label baseline-4k -Rate 4000 -Duration 8m          # 1 ms firmware batches
.\perf\run-perf.ps1 -Label perframe    -Rate 4000 -BatchUs 0 -Duration 3m  # one write per frame
.\perf\run-perf.ps1 -Label soak        -Rate 4000 -Duration 24h -MaxLag 600
```

Each run writes `perf\results\<timestamp>_<label>\`:
- `metrics.csv`: one row per second (lag, splitter backlog, parse/processed/display latency p50/p99/max,
  dispatcher lag, UI tick lag, render times, CPU process/reader/UI thread, alloc MB/s, GC pause and counts,
  working set, swallowed handler exceptions, render exceptions, dispatcher crashes)
- `summary.md`: whole-run totals and the break reason, if any
- `spooldata\`: sandboxed persistence.xml and log.txt. The harness never touches `%AppData%\ExtrusionUI`.

In-process generator (no simulator needed; generator CPU is counted in the process CPU):
```powershell
perf\ExtrusionUI.PerfHarness\bin\Release\net8.0-windows\ExtrusionUI.PerfHarness.exe --rate 4000 --duration 2m --label quick
```

### What the latency numbers mean
The generator sends a `100;SimInfo;<T0>_<rate>_<axes>_<qpcFreq>;cs;` frame first; sample *k* of each axis is due at
`T0 + k/rate` on the shared machine QPC clock. So no per-frame timestamps are needed:

- **parse**: schedule → `X_DiameterChanged` fired (transport + splitter backlog + parse)
- **processed**: → after `FilamentService` handled it (plots fed, highs/lows)
- **display**: → `DiameterView` text-update action executed on the UI thread
- **dispatcher lag**: post → execute of that action
- **UI tick lag**: how late each emulated 60 Hz frame's work starts on the UI thread

Latency is only valid when no frames are dropped (`--bad-checksum-every` shifts sample indices).

### Break conditions
`--max-lag <s>` (default 120) and `--max-ws-mb` stop a run early and record the reason. The harness also
reports, without stopping:
- exceptions that would kill the app's read loop
- exceptions swallowed inside `d1`/`d2` handlers ("aborted")
- dispatcher exceptions that would crash the app

## Simulator only (real app, real driver)

```powershell
ExtrusionUI.Simulator.exe --tcp 5555 --rate 4000                  # for the harness
ExtrusionUI.Simulator.exe --serial COM7 --rate 4000 --batch-us 1000  # com0com pair or USB-UART loopback
ExtrusionUI.Simulator.exe --help
```

COM-port testing of the real app needs a virtual pair (com0com) or two USB-UART adapters wired TX↔RX.
**Windows 11 safety:** only install a *signed* com0com build. Never enable test-signing mode. If Memory Integrity
(HVCI) blocks the driver, skip it: TCP and in-process cover the pipeline, and USB-UART loopback needs no
special driver.

## Benchmarks

```powershell
perf\ExtrusionUI.Benchmarks\bin\Release\net8.0-windows\ExtrusionUI.Benchmarks.exe --filter *
```
They run in-process, and results land in `BenchmarkDotNet.Artifacts\`.
