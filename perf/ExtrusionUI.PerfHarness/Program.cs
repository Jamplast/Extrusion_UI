using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Threading;
using ExtrusionUI.Core;
using ExtrusionUI.Logic.Filament;
using ExtrusionUI.Logic.FileOperations;
using ExtrusionUI.Logic.SerialCommunications;
using ExtrusionUI.Logic.Ingest.Simulation;
using ExtrusionUI.Perf.Common;
using ExtrusionUI.WindowForms.ZedGraphUserControl;

namespace ExtrusionUI.PerfHarness
{
    internal static class Program
    {
        private const string Help =
@"ExtrusionUI.PerfHarness - end-to-end perf run of the legacy ingest/plot pipeline (app code unmodified)

Source:
  --source inproc            generator thread inside this process (default)
  --source tcp               connect to ExtrusionUI.Simulator --tcp <port>
     --host 127.0.0.1 --port 5555
In-proc generator (same flags as the simulator):
  --rate 4000 --axes 2 --batch-us 1000 --read-chunk 65536 --seed 12345 + profile flags
Run:
  --duration 8m              capture length (after warm-up). 0/inf = until break or Ctrl+C
  --warmup 3s                stream before pressing Start Capture
  --render on|off            emulate ZedGraph refreshes on the UI thread (default on)
  --graph-size 1600x400      offscreen render size per graph
  --continue-on-error        keep reading after an exception that would kill the app's read loop
  --keep-csv                 keep the spool CSV written at Stop Capture (deleted by default)
Break conditions (stop early and report):
  --max-lag 120              seconds of un-parsed data behind real time
  --max-ws-mb 16000          process working set
Output:
  --out perf\results         run folder <out>\<yyyyMMdd-HHmmss>_<label>
  --label baseline
" + Args.ProfileHelp;

        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetThreadTimes(IntPtr h, out long creation, out long exit, out long kernel, out long user);
        private const uint THREAD_QUERY_LIMITED_INFORMATION = 0x0800;

        private static volatile bool _stopReading;
        private static volatile Exception _readLoopException;
        private static volatile bool _readLoopDied;
        private static long _reads, _readBytes, _linesToApp;
        private static long _dispatcherUnhandled;
        private static string _firstDispatcherException;
        private static long _maxLeftover;

        [STAThread]
        private static int Main(string[] argv)
        {
            Args a;
            try { a = new Args(argv); }
            catch (Exception e) { Console.Error.WriteLine(e.Message); Console.Error.WriteLine(Help); return 2; }
            if (a.Has("help")) { Console.WriteLine(Help); return 0; }

            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture;

            string source = a.Str("source", "inproc");
            TimeSpan duration = a.Duration("duration", TimeSpan.FromMinutes(8));
            TimeSpan warmup = a.Duration("warmup", TimeSpan.FromSeconds(3));
            bool render = a.Bool("render", true);
            bool continueOnError = a.Bool("continue-on-error", false);
            double maxLagS = a.Dbl("max-lag", 120);
            double maxWsMb = a.Dbl("max-ws-mb", 16000);
            string[] gs = a.Str("graph-size", "1600x400").Split('x');
            var graphSize = new System.Drawing.Size(int.Parse(gs[0]), int.Parse(gs[1]));
            string label = a.Str("label", "baseline");

            string root = Path.GetFullPath(a.Str("out", Path.Combine("perf", "results")));
            string runDir = Path.Combine(root, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "_" + label);
            Directory.CreateDirectory(runDir);
            string sandbox = Path.Combine(runDir, "spooldata");

            var probes = new Probes();
            var cfg = new StringBuilder();
            cfg.AppendLine($"argv: {string.Join(' ', argv)}");
            cfg.AppendLine($"machine: {Environment.MachineName} cpus={Environment.ProcessorCount} os={RuntimeInformation.OSDescription}");
            cfg.AppendLine($"runtime: {RuntimeInformation.FrameworkDescription} serverGC={GCSettings.IsServerGC} latencyMode={GCSettings.LatencyMode}");

            // ---------- UI thread (WPF dispatcher), like the app's main thread ----------
            Dispatcher ui = null;
            uint uiNativeId = 0;
            var uiReady = new ManualResetEventSlim();
            var uiThread = new Thread(() =>
            {
                ui = Dispatcher.CurrentDispatcher;
                uiNativeId = GetCurrentThreadId();
                ui.UnhandledException += (_, e) =>
                {
                    // The app has no handler: this exception would crash it.
                    if (Interlocked.Increment(ref _dispatcherUnhandled) == 1)
                        _firstDispatcherException = e.Exception.GetType().Name + ": " + e.Exception.Message;
                    e.Handled = true;
                };
                uiReady.Set();
                Dispatcher.Run();
            }) { Name = "ui", IsBackground = true };
            uiThread.SetApartmentState(ApartmentState.STA);
            uiThread.Start();
            uiReady.Wait();

            // ---------- construct the legacy services on the UI thread (bootstrapper does this) ----------
            SandboxFileService fileService = null;
            SerialService serialService = null;
            IFilamentService filament = null;
            LegacyViewEmulator view = null;
            ui.Invoke(() =>
            {
                fileService = new SandboxFileService(sandbox);
                serialService = new SerialService(fileService);
                // Arrived probes go first in the invocation list (before FilamentService subscribes).
                serialService.X_DiameterChanged += probes.ArrivedXHandler;
                serialService.Y_DiameterChanged += probes.ArrivedYHandler;
                var xml = new XmlService(fileService);
                var csv = new CsvService(fileService);
                filament = new FilamentService(serialService, xml, csv);
                view = new LegacyViewEmulator(filament, serialService, ui, probes, render, graphSize);
            });

            // ---------- byte source ----------
            IByteSource src;
            PacedFrameSource inprocGen = null;
            if (source == "tcp")
            {
                src = new TcpSource(a.Str("host", "127.0.0.1"), a.Int("port", 5555));
            }
            else
            {
                inprocGen = new PacedFrameSource(a.Int("rate", 4000), a.Int("axes", 2),
                    new DiameterGenerator(a.Profile(), a.Int("seed", 12345)), a.Int("bad-checksum-every", 0));
                src = new InProcSource(inprocGen, a.Int("batch-us", 1000), a.Int("read-chunk", 65536));
            }
            cfg.AppendLine($"source: {src.Describe()}");
            cfg.AppendLine($"profile: {a.Profile()}");
            cfg.AppendLine($"render={render} graph={graphSize.Width}x{graphSize.Height} warmup={warmup} duration={duration} maxLag={maxLagS}s maxWs={maxWsMb}MB");
            Console.Write(cfg);

            // ---------- legacy read loop: one BeginRead -> LineSplitter -> OnDataReceived per read ----------
            var splitter = new LegacyLineSplitter();
            uint readerNativeId = 0;
            var readerThread = new Thread(() =>
            {
                readerNativeId = GetCurrentThreadId();
                byte[] buffer = new byte[65536]; // SerialService.StartSerialReceive
                while (!_stopReading)
                {
                    int count = src.Read(buffer, 0, buffer.Length);
                    if (count <= 0) break;
                    Interlocked.Increment(ref _reads);
                    Interlocked.Add(ref _readBytes, count);
                    try
                    {
                        byte[] dst = splitter.OnIncomingBinaryBlock(serialService, buffer, count);
                        int left = serialService.SerialBufferSize;
                        if (left > _maxLeftover) _maxLeftover = left;

                        if (dst != null && IsSimInfo(dst, probes)) continue; // harness control frame
                        if (dst != null) Interlocked.Increment(ref _linesToApp);
                        serialService.OnDataReceived(dst, null, null, null);
                    }
                    catch (Exception ex)
                    {
                        // In the app this exception is logged and kickoffRead() is never called again:
                        // the port stays open but no more data is processed.
                        _readLoopException ??= ex;
                        if (!continueOnError) { _readLoopDied = true; break; }
                    }
                }
            }) { Name = "legacy-read", IsBackground = true };
            readerThread.Start();

            // ---------- warm-up, then Start Capture (button press on the UI thread) ----------
            var startWait = Stopwatch.StartNew();
            while ((!probes.ScheduleKnown || probes.ArrivedX == 0) && startWait.Elapsed < TimeSpan.FromSeconds(15) && !_readLoopDied)
                Thread.Sleep(10);
            if (!probes.ScheduleKnown || probes.ArrivedX == 0)
            {
                Console.Error.WriteLine("No data received (is the simulator running?). " + _readLoopException?.Message);
                return 1;
            }
            Thread.Sleep(warmup);

            ui.Invoke(() =>
            {
                filament.CaptureStarted = true; // StartCapture_Click
                serialService.X_DiameterChanged += probes.ProcessedXHandler;
                serialService.Y_DiameterChanged += probes.ProcessedYHandler;
                probes.MarkCaptureStart();
                view.StartFrameLoop();
            });
            Console.WriteLine($"capture started; output {runDir}");

            // ---------- sample metrics every second ----------
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            var proc = Process.GetCurrentProcess();
            IntPtr hReader = OpenThread(THREAD_QUERY_LIMITED_INFORMATION, false, readerNativeId);
            IntPtr hUi = OpenThread(THREAD_QUERY_LIMITED_INFORMATION, false, uiNativeId);

            string metricsPath = Path.Combine(runDir, "metrics.csv");
            using var metrics = new StreamWriter(metricsPath, false, Encoding.UTF8);
            metrics.WriteLine(string.Join(",",
                "t_s", "expected_per_axis", "arrived_x", "arrived_y", "lag_samples", "lag_s",
                "splitter_backlog_bytes", "transport_backlog_bytes", "reads_per_s", "lines_per_s",
                "parse_p50_ms", "parse_p99_ms", "parse_max_ms",
                "processed_p50_ms", "processed_p99_ms", "processed_max_ms",
                "display_p50_ms", "display_p99_ms", "display_max_ms",
                "dispatcher_lag_p99_ms", "dispatcher_lag_max_ms",
                "ui_tick_lag_p99_ms", "ui_tick_lag_max_ms",
                "rt_render_count", "rt_render_avg_ms", "rt_render_max_ms", "hist_render_count", "hist_render_avg_ms", "hist_render_max_ms",
                "time_delay_multiplier",
                "cpu_process_pct_of_1core", "cpu_reader_pct", "cpu_ui_pct",
                "alloc_mb_per_s", "gc_pause_ms", "gen0", "gen1", "gen2",
                "working_set_mb", "managed_heap_mb", "aborted_samples", "render_exceptions", "dispatcher_unhandled"));

            var wall = Stopwatch.StartNew();
            var captureClock = Stopwatch.StartNew();
            TimeSpan lastCpu = proc.TotalProcessorTime;
            long lastReaderCpu = ThreadCpu(hReader), lastUiCpu = ThreadCpu(hUi);
            long lastAlloc = GC.GetTotalAllocatedBytes(false);
            TimeSpan lastPause = GC.GetTotalPauseDuration();
            int lastG0 = GC.CollectionCount(0), lastG1 = GC.CollectionCount(1), lastG2 = GC.CollectionCount(2);
            long lastReads = 0, lastLines = 0;
            double lastT = 0;

            string breakReason = null;
            double peakWs = 0, peakLagS = 0, sumCpu = 0, peakCpu = 0, sumAlloc = 0, sumReaderCpu = 0, peakReaderCpu = 0, sumUiCpu = 0;
            int rows = 0;

            while (!cts.IsCancellationRequested)
            {
                if (cts.Token.WaitHandle.WaitOne(1000)) break;
                double t = wall.Elapsed.TotalSeconds, dt = t - lastT; lastT = t;

                proc.Refresh();
                TimeSpan cpu = proc.TotalProcessorTime;
                double cpuPct = (cpu - lastCpu).TotalSeconds / dt * 100.0; lastCpu = cpu;
                long rc = ThreadCpu(hReader), uc = ThreadCpu(hUi);
                double readerPct = (rc - lastReaderCpu) / 1e7 / dt * 100.0; lastReaderCpu = rc;
                double uiPct = (uc - lastUiCpu) / 1e7 / dt * 100.0; lastUiCpu = uc;
                long alloc = GC.GetTotalAllocatedBytes(false);
                double allocMbS = (alloc - lastAlloc) / 1048576.0 / dt; lastAlloc = alloc;
                TimeSpan pause = GC.GetTotalPauseDuration();
                double pauseMs = (pause - lastPause).TotalMilliseconds; lastPause = pause;
                int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
                double wsMb = Environment.WorkingSet / 1048576.0;
                double heapMb = GC.GetTotalMemory(false) / 1048576.0;
                long reads = Interlocked.Read(ref _reads), lines = Interlocked.Read(ref _linesToApp);

                long expected = probes.ExpectedSamples(Stopwatch.GetTimestamp());
                long lag = Math.Max(0, expected - probes.ArrivedX);
                double lagS = probes.RateHz > 0 ? lag / (double)probes.RateHz : 0;

                metrics.WriteLine(string.Join(",", new object[]
                {
                    F(t), expected, probes.ArrivedX, probes.ArrivedY, lag, F(lagS),
                    serialService.SerialBufferSize, src.TransportBacklogBytes, F((reads - lastReads) / dt), F((lines - lastLines) / dt),
                    Ms(probes.ParseIntervalX.PercentileMicros(50)), Ms(probes.ParseIntervalX.PercentileMicros(99)), Ms(probes.ParseIntervalX.MaxMicros),
                    Ms(probes.ProcessedInterval.PercentileMicros(50)), Ms(probes.ProcessedInterval.PercentileMicros(99)), Ms(probes.ProcessedInterval.MaxMicros),
                    Ms(probes.DisplayInterval.PercentileMicros(50)), Ms(probes.DisplayInterval.PercentileMicros(99)), Ms(probes.DisplayInterval.MaxMicros),
                    Ms(probes.DispatcherLagInterval.PercentileMicros(99)), Ms(probes.DispatcherLagInterval.MaxMicros),
                    Ms(probes.UiFrameInterval.PercentileMicros(99)), Ms(probes.UiFrameInterval.MaxMicros),
                    probes.RealtimeRender.Count, Ms((long)probes.RealtimeRender.MeanMicros), Ms(probes.RealtimeRender.MaxMicros),
                    probes.HistoricalRender.Count, Ms((long)probes.HistoricalRender.MeanMicros), Ms(probes.HistoricalRender.MaxMicros),
                    view.TimeDelayMultiplier,
                    F(cpuPct), F(readerPct), F(uiPct),
                    F(allocMbS), F(pauseMs), g0 - lastG0, g1 - lastG1, g2 - lastG2,
                    F(wsMb), F(heapMb), probes.AbortedSinceCapture, Interlocked.Read(ref probes.RenderExceptions), Interlocked.Read(ref _dispatcherUnhandled),
                }));
                metrics.Flush();

                Console.WriteLine(
                    $"[{captureClock.Elapsed:hh\\:mm\\:ss}] lag={lagS,6:0.00}s backlog={serialService.SerialBufferSize / 1024.0,9:N0}KB " +
                    $"parse p99={Ms(probes.ParseIntervalX.PercentileMicros(99)),8}ms display p99={Ms(probes.DisplayInterval.PercentileMicros(99)),8}ms " +
                    $"cpu={cpuPct,5:0}% rd={readerPct,4:0}% ui={uiPct,4:0}% alloc={allocMbS,7:0}MB/s gc={pauseMs,5:0}ms ws={wsMb,6:0}MB " +
                    $"rt={Ms((long)probes.RealtimeRender.MeanMicros)}ms hist={Ms((long)probes.HistoricalRender.MeanMicros)}ms");

                rows++;
                sumCpu += cpuPct; peakCpu = Math.Max(peakCpu, cpuPct); sumAlloc += allocMbS;
                sumReaderCpu += readerPct; peakReaderCpu = Math.Max(peakReaderCpu, readerPct); sumUiCpu += uiPct;
                peakWs = Math.Max(peakWs, wsMb); peakLagS = Math.Max(peakLagS, lagS);

                probes.ParseIntervalX.Reset(); probes.ProcessedInterval.Reset(); probes.DisplayInterval.Reset();
                probes.DispatcherLagInterval.Reset(); probes.UiFrameInterval.Reset();
                probes.RealtimeRender.Reset(); probes.HistoricalRender.Reset();
                lastG0 = g0; lastG1 = g1; lastG2 = g2; lastReads = reads; lastLines = lines;

                if (_readLoopDied) { breakReason = $"read loop died: {_readLoopException?.GetType().Name}: {_readLoopException?.Message}"; break; }
                if (lagS > maxLagS) { breakReason = $"lag {lagS:0.0}s > {maxLagS}s"; break; }
                if (wsMb > maxWsMb) { breakReason = $"working set {wsMb:0}MB > {maxWsMb}MB"; break; }
                if (duration != Timeout.InfiniteTimeSpan && captureClock.Elapsed >= duration) break;
            }
            TimeSpan captured = captureClock.Elapsed;

            // ---------- Stop Capture: writes spool CSV synchronously on the UI thread ----------
            Console.WriteLine("stopping capture (CSV export on UI thread)...");
            long histPoints = ZedGraphPlotModel.GetPlot("HistoricalModel").GetDataPoints().Count;
            long rtPoints = ZedGraphPlotModel.GetPlot("RealTimeModel").GetDataPoints().Count;
            double stopMs = 0;
            Exception stopException = null;
            var stopTask = ui.InvokeAsync(() =>
            {
                var sw = Stopwatch.StartNew();
                try { view.StopFrameLoop(); filament.CaptureStarted = false; }
                catch (Exception e) { stopException = e; }
                stopMs = sw.Elapsed.TotalMilliseconds;
            });
            if (!stopTask.Task.Wait(TimeSpan.FromMinutes(10))) stopException = new TimeoutException("Stop capture > 10 min");

            _stopReading = true;
            src.Dispose();
            readerThread.Join(3000);

            var csvFiles = Directory.GetFiles(sandbox, "*.csv");
            long csvBytes = csvFiles.Sum(f => new FileInfo(f).Length);
            if (!a.Bool("keep-csv", false)) foreach (var f in csvFiles) File.Delete(f);

            // ---------- summary ----------
            long checksumErrors = File.Exists(Path.Combine(sandbox, "log.txt"))
                ? File.ReadLines(Path.Combine(sandbox, "log.txt")).LongCount(l => l.Contains("Checksum Error"))
                : 0;

            var s = new StringBuilder();
            s.AppendLine($"# Perf run: {label}");
            s.AppendLine();
            s.AppendLine("```");
            s.Append(cfg);
            s.AppendLine("```");
            s.AppendLine();
            s.AppendLine($"- Result: **{(breakReason == null ? "completed" : "BROKE - " + breakReason)}** after {captured:hh\\:mm\\:ss} of capture");
            s.AppendLine($"- Samples: expected/axis={probes.ExpectedSamples(Stopwatch.GetTimestamp()):N0} arrived X={probes.ArrivedX:N0} Y={probes.ArrivedY:N0}; peak lag {peakLagS:0.00} s");
            s.AppendLine($"- Reads: {_reads:N0} ({_readBytes / 1048576.0:N1} MB), lines handed to app {_linesToApp:N0}, peak splitter backlog {_maxLeftover / 1024.0:N0} KB");
            s.AppendLine($"- Parse latency (schedule -> X_DiameterChanged): {probes.ParseTotalX.Summary()}");
            s.AppendLine($"- Processed latency (-> after FilamentService/plots): {probes.ProcessedTotal.Summary()}");
            s.AppendLine($"- Display latency (-> text updated on UI thread): {probes.DisplayTotal.Summary()}");
            s.AppendLine($"- Dispatcher queue lag: {probes.DispatcherLagTotal.Summary()}");
            s.AppendLine($"- UI render-tick lag (60 Hz vsync emulation, late start of frame work): {probes.UiFrameTotal.Summary()}");
            s.AppendLine($"- Renders: {probes.Rendered:N0} ok, {probes.RenderExceptions:N0} exceptions");
            s.AppendLine($"- CPU (% of one core): process avg {sumCpu / Math.Max(1, rows):0} peak {peakCpu:0}; reader thread avg {sumReaderCpu / Math.Max(1, rows):0} peak {peakReaderCpu:0}; UI thread avg {sumUiCpu / Math.Max(1, rows):0}  (machine has {Environment.ProcessorCount} logical cores{(inprocGen != null ? "; in-proc generator thread included" : "")})");
            s.AppendLine($"- Allocation avg {sumAlloc / Math.Max(1, rows):N0} MB/s; GC gen0/1/2 = {GC.CollectionCount(0):N0}/{GC.CollectionCount(1):N0}/{GC.CollectionCount(2):N0}; total GC pause {GC.GetTotalPauseDuration().TotalSeconds:0.0} s");
            s.AppendLine($"- Peak working set {peakWs:N0} MB; points held: historical {histPoints:N0}, realtime {rtPoints:N0}");
            s.AppendLine($"- Stop Capture (UI thread blocked): {stopMs:N0} ms, spool CSV {csvBytes / 1048576.0:N1} MB{(stopException != null ? ", ERROR " + stopException.Message : "")}");
            s.AppendLine($"- Handler-chain aborts (exceptions swallowed in d1/d2): {probes.AbortedSinceCapture:N0}");
            s.AppendLine($"- Dispatcher unhandled exceptions (app would crash): {_dispatcherUnhandled:N0}{(_firstDispatcherException != null ? " first: " + _firstDispatcherException : "")}");
            s.AppendLine($"- Read-loop exception: {(_readLoopException == null ? "none" : _readLoopException.GetType().Name + ": " + _readLoopException.Message)}");
            s.AppendLine($"- Checksum errors logged: {checksumErrors:N0}; app log lines: {fileService.LogLines:N0}");
            File.WriteAllText(Path.Combine(runDir, "summary.md"), s.ToString());
            Console.WriteLine();
            Console.WriteLine(s);
            return breakReason == null ? 0 : 3;
        }

        private static bool IsSimInfo(byte[] line, Probes probes)
        {
            // "100;SimInfo;..." - never reaches SerialService (it would throw: no such handler).
            if (line.Length < 12 || line[0] != (byte)'1' || line[1] != (byte)'0' || line[2] != (byte)'0' || line[4] != (byte)'S') return false;
            string text = Encoding.ASCII.GetString(line);
            string[] f = Frame.SplitText(text);
            if (f == null || f[1] != Frame.SimInfoCommand) return false;
            if (Frame.TryParseSimInfo(f[2], out long t0, out int rate, out int axes, out long freq))
                probes.SetSchedule(t0, rate, axes, freq);
            return true;
        }

        private static long ThreadCpu(IntPtr h) =>
            h != IntPtr.Zero && GetThreadTimes(h, out _, out _, out long k, out long u) ? k + u : 0;

        private static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
        private static string Ms(long micros) => (micros / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
    }
}
