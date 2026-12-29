using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Windows.Threading;
using ExtrusionUI.Core;
using ExtrusionUI.Logic.Filament;
using ExtrusionUI.Logic.SerialCommunications;
using ExtrusionUI.Logic.Ingest.Simulation;
using ExtrusionUI.Perf.Common;
using ExtrusionUI.WindowForms.ZedGraphUserControl;
using ZedGraph;

namespace ExtrusionUI.PerfHarness
{
    /// <summary>
    /// Replays ExtrusionUI.Module.Display.Views.DiameterView's runtime behavior without a window:
    ///  - _filamentService_DiameterChanged: same throttles, same per-sample Dispatcher.BeginInvoke
    ///    text update, same adaptive realtime refresh (timeDelayMultiplier) and 5 s historical refresh.
    ///  - 12 HighSpeedTextBlockBehavior instances: per-frame dictionary reads + string concat.
    /// ZedGraph "Refresh" is emulated by AxisChange + MasterPane.Draw into an offscreen bitmap on the
    /// UI thread (same GDI+ drawing work as OnPaint, minus the final blit to screen).
    /// Keep in sync with DiameterView.xaml.cs when diffing old vs new.
    /// </summary>
    internal sealed class LegacyViewEmulator
    {
        private readonly IFilamentService _filamentService;
        private readonly ISerialService _serialService;
        private readonly Dispatcher _dispatcher;
        private readonly Probes _probes;
        private readonly bool _render;

        private readonly Stopwatch timer = Stopwatch.StartNew();
        private long previousHistoricalMillis;
        private long previousRealTimeMillis;
        private long previousScanMillis;
        private int timeDelayMultiplier = 100;
        private readonly int minTimeDelayMultiplier = 100;
        private bool updateInProgress;
        private bool _isOutOfSpec;

        private readonly ZedGraphUserControl zgraphHistorical;
        private readonly ZedGraphUserControl zgraphRealTime;
        private readonly Bitmap _rtBitmap, _histBitmap;

        // Stand-ins for the TextBlocks so the string work is not optimized away.
        public string XText = "", YText = "";
        public bool XRed, YRed;
        public int BehaviorChars;
        public int TimeDelayMultiplier => timeDelayMultiplier;

        private static readonly string[] BehaviorVariables =
        {
            "ActualDiameter", "ActualDiameter", // as in DiameterView.xaml (key does not exist)
            StaticStrings.HIGHESTVALUE, StaticStrings.LOWESTVALUE, StaticStrings.TRAVERSEMOTIONSTATUS,
            StaticStrings.SPOOLMOTIONSTATUS, StaticStrings.TRAVERSEHOMEOFFSET, StaticStrings.SPOOLWIDTH,
            StaticStrings.TRAVERSEPOSITIONSTATUS, StaticStrings.BUFFERPOSITION, StaticStrings.BUFFERSTATUS,
            StaticStrings.TESTCODE,
        };
        private static readonly string[] BehaviorUnits = { "", "", "mm", "mm", "", "", "", "", "", "", "", "" };

        private volatile bool _frameLoopRunning;
        private Thread _frameThread;

        public LegacyViewEmulator(IFilamentService filamentService, ISerialService serialService, Dispatcher dispatcher,
            Probes probes, bool render, Size graphSize)
        {
            _filamentService = filamentService;
            _serialService = serialService;
            _dispatcher = dispatcher;
            _probes = probes;
            _render = render;
            zgraphHistorical = ZedGraphPlotModel.GetPlot("HistoricalModel");
            zgraphRealTime = ZedGraphPlotModel.GetPlot("RealTimeModel");
            _rtBitmap = new Bitmap(graphSize.Width, graphSize.Height);
            _histBitmap = new Bitmap(graphSize.Width, graphSize.Height);

            // Give the panes real pixel rects (the app gets these from WindowsFormsHost layout).
            using (Graphics g = Graphics.FromImage(_rtBitmap))
            {
                zgraphRealTime.ZedGraph.MasterPane.ReSize(g, new RectangleF(0, 0, graphSize.Width, graphSize.Height));
                zgraphHistorical.ZedGraph.MasterPane.ReSize(g, new RectangleF(0, 0, graphSize.Width, graphSize.Height));
            }

            _filamentService.DiameterChanged += _filamentService_DiameterChanged;
        }

        /// <summary>Starts the per-frame HighSpeedTextBlockBehavior emulation. Call on the UI thread.</summary>
        public void StartFrameLoop()
        {
            // Emulated vsync: a 60 Hz high-resolution tick posts the CompositionTarget.Rendering work at
            // Render priority. Recorded value = how late that frame's work started (UI responsiveness).
            // (A DispatcherTimer cannot be used: it snaps to the 15.6 ms system tick -> ~31 ms frames.)
            _frameLoopRunning = true;
            _frameThread = new Thread(() =>
            {
                using var hrt = new HighResTimer();
                while (_frameLoopRunning)
                {
                    hrt.Wait(16_667);
                    long post = Stopwatch.GetTimestamp();
                    _dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() => OnRendering(post)));
                }
            }) { IsBackground = true, Name = "vsync-emulator" };
            _frameThread.Start();
        }

        private void OnRendering(long postQpc)
        {
            long us = Probes.Micros(Stopwatch.GetTimestamp() - postQpc);
            _probes.UiFrameInterval.Record(us);
            _probes.UiFrameTotal.Record(us);

            // HighSpeedTextBlockBehavior.OnRendering x12
            int chars = 0;
            var vars = _filamentService.FilamentServiceVariables;
            for (int i = 0; i < BehaviorVariables.Length; i++)
            {
                if (vars.ContainsKey(BehaviorVariables[i]))
                {
                    var textValue = vars[BehaviorVariables[i]];
                    textValue = textValue == string.Empty ? "" : textValue + $" {BehaviorUnits[i]}";
                    chars += textValue.Length;
                }
            }
            BehaviorChars = chars;
        }

        public void StopFrameLoop() => _frameLoopRunning = false;

        // ---- verbatim port of DiameterView._filamentService_DiameterChanged (UI objects replaced) ----
        private void _filamentService_DiameterChanged(object sender, EventArgs e)
        {
            if (timer.ElapsedMilliseconds >= previousScanMillis + 1 && !updateInProgress)
            {
                updateInProgress = true;

                long postQpc = Stopwatch.GetTimestamp();
                long sampleIndex = _probes.LastIndexX;

                Action action = new Action(() =>
                {
                    double X_actDiameter = 0;
                    double.TryParse(Get(StaticStrings.X_ACTUALDIAMETER), out X_actDiameter);

                    double Y_actDiameter = 0;
                    double.TryParse(Get(StaticStrings.Y_ACTUALDIAMETER), out Y_actDiameter);

                    double UpperLimit = 0;
                    double.TryParse(Get(StaticStrings.FILAMENTUPPERLIMIT), out UpperLimit);

                    double LowerLimit = 0;
                    double.TryParse(Get(StaticStrings.FILAMENTLOWERLIMIT), out LowerLimit);

                    double HighestValue = 0;
                    double.TryParse(Get(StaticStrings.HIGHESTVALUE), out HighestValue);

                    double LowestValue = 0;
                    double.TryParse(Get(StaticStrings.LOWESTVALUE), out LowestValue);

                    XRed = X_actDiameter >= UpperLimit || X_actDiameter <= LowerLimit;
                    YRed = Y_actDiameter >= UpperLimit || Y_actDiameter <= LowerLimit;

                    XText = Get(StaticStrings.X_ACTUALDIAMETER) + " mm";
                    YText = Get(StaticStrings.Y_ACTUALDIAMETER) + " mm";

                    double OutOfSpecHighValue = 0;
                    double.TryParse(Get(StaticStrings.OUTOFSPECHIGHLIMIT), out OutOfSpecHighValue);

                    double OutOfSpecLowValue = 0;
                    double.TryParse(Get(StaticStrings.OUTOFSPECLOWLIMIT), out OutOfSpecLowValue);

                    if (HighestValue != 0 && LowestValue != 0)
                    {
                        if ((OutOfSpecHighValue > HighestValue || OutOfSpecLowValue < LowestValue) && !_isOutOfSpec)
                            _isOutOfSpec = true;
                    }

                    _probes.RecordDisplay(postQpc, sampleIndex);
                });

                if (!_dispatcher.CheckAccess())
                    _dispatcher.BeginInvoke(action);
                else
                    action.Invoke();

                previousScanMillis = timer.ElapsedMilliseconds;
                updateInProgress = false;
            }

            if (_serialService.SerialBufferSize >= 1000)
            {
                timeDelayMultiplier++;
                timeDelayMultiplier = timeDelayMultiplier > 1000 ? 1000 : timeDelayMultiplier;
            }
            else
            {
                if (!_filamentService.CaptureStarted)
                    timeDelayMultiplier = minTimeDelayMultiplier;

                timeDelayMultiplier--;
                timeDelayMultiplier = timeDelayMultiplier < minTimeDelayMultiplier ? minTimeDelayMultiplier : timeDelayMultiplier;
            }

            if (timer.ElapsedMilliseconds >= previousRealTimeMillis + timeDelayMultiplier && _filamentService.CaptureStarted && !updateInProgress)
            {
                lock (this)
                {
                    updateInProgress = true;
                    if (_render)
                        _dispatcher.BeginInvoke(new Action(() => Render(zgraphRealTime, _rtBitmap, _probes.RealtimeRender, historical: false)));
                    previousRealTimeMillis = timer.ElapsedMilliseconds;
                    updateInProgress = false;
                }
            }

            if (timer.ElapsedMilliseconds >= previousHistoricalMillis + 5000 && _filamentService.CaptureStarted && !updateInProgress)
            {
                if (_render)
                    _dispatcher.BeginInvoke(new Action(() => Render(zgraphHistorical, _histBitmap, _probes.HistoricalRender, historical: true)));
                previousHistoricalMillis = timer.ElapsedMilliseconds;
            }
        }

        // FilamentServiceVariables[key] throws KeyNotFoundException for missing keys, exactly like the app.
        private string Get(string key) => _filamentService.FilamentServiceVariables[key];

        private void Render(ZedGraphUserControl zg, Bitmap bmp, LatencyHistogram hist, bool historical)
        {
            long t = Stopwatch.GetTimestamp();
            try
            {
                if (historical)
                {
                    if (zg.IsZoomed) return;
                    zg.ZedGraph.GraphPane.XAxis.Scale.Max = new XDate(DateTime.Now.AddMilliseconds(100));
                }
                using Graphics g = Graphics.FromImage(bmp);
                try { zg.ZedGraph.MasterPane.AxisChange(g); } catch { } // app swallows AxisChange errors too
                zg.ZedGraph.MasterPane.Draw(g);                           // == Refresh() -> OnPaint
                Interlocked.Increment(ref _probes.Rendered);
            }
            catch (Exception)
            {
                // In the app this surfaces as a WinForms paint exception (red X) or a dispatcher crash.
                Interlocked.Increment(ref _probes.RenderExceptions);
            }
            finally
            {
                hist.Record(Probes.Micros(Stopwatch.GetTimestamp() - t));
            }
        }
    }
}
