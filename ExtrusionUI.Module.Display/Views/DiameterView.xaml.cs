using ExtrusionUI.Core;
using ExtrusionUI.Infrastructure.LineSpeed;
using ExtrusionUI.Logic.Filament;
using ExtrusionUI.Logic.ModbusTCP;
using ExtrusionUI.Logic.Navigation;
using ExtrusionUI.Logic.SerialCommunications;
using ExtrusionUI.Module.Display.ViewModels;
using ExtrusionUI.WindowForms.ZedGraphUserControl;
using Prism.Events;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms.Integration;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ZedGraph;

namespace ExtrusionUI.Module.Display.Views
{
    /// <summary>UI-thread-only frame cost counters (Stopwatch ticks), shown in the Ingest status panel.</summary>
    internal static class UiFrameStats
    {
        public static long Ticks, RtFrames, RtPrepare, RtPaint, RtMax, HistFrames, Hist;
    }

    /// <summary>
    /// Interaction logic for ViewA.xaml
    /// </summary>
    public partial class DiameterView : UserControl
    {
        private readonly IFilamentService _filamentService;
        private readonly INavigationService _navigationService;
        private readonly ISerialService _serialService;
        Stopwatch timer;
        long previousHistoricalMillis;
        long previousRealTimeMillis;
        long previousScanMillis;
        private int timeDelayMultiplier = 100;
        private int minTimeDelayMultiplier = 100;

        Storyboard plotStoryboard;

        ZedGraphUserControl zgraphHistorical;
        ZedGraphUserControl zgraphRealTime;

        bool settingsWindowOpen;
        bool updateInProgress;

        private bool _isOutOfSpec;
        private bool _isCautionSpec;
        private bool _isGoodSpec;

        private readonly DispatcherTimer _uiTick;
        private readonly ScottDiameterChart _scottRealTime, _scottHistorical;
        private string _limLower, _limNominal, _limUpper, _limOosHigh, _limOosLow, _limOvality = "\u0001";
        private string _shownX, _shownY, _shownOv;
        private ExtrusionUI.Infrastructure.Capture.SpoolQcSnapshot _shownQc;
        private long _lastQcTick = -QcIntervalMs;
        private const long QcIntervalMs = 250;
        private long _lastHistoricalTick = -HistoricalIntervalMs; // (not long.MinValue: now - MinValue overflows)
        private const long HistoricalIntervalMs = 1000;


        public DiameterView(IFilamentService filamentService, INavigationService navigationService, ISerialService serialService, IEventAggregator eventAggregator,
                            ILineSpeedService lineSpeed, ExtrusionUI.Logic.FileOperations.IFileService fileService)
        {
            InitializeComponent();

            timer = new Stopwatch();

            _fileService = fileService;
            _filamentService = filamentService;
            _lineSpeed = lineSpeed;
            _lineSpeed?.Start();
            if (IngestSettings.UseLegacyPlot)
                _filamentService.DiameterChanged += _filamentService_DiameterChanged; // per-sample throttles (legacy)
            else
            {
                // One UI tick drives the text and both plots; no work per sample on any thread.
                // Below Input: clicks and touches are always handled before a frame is drawn.
                _uiTick = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromMilliseconds(1000.0 / IngestSettings.UiFps)
                };
                _uiTick.Tick += UiTick;
                _uiTick.Start();
            }
            _navigationService = navigationService;
            _navigationService.RegionCleared += _navigationService_RegionCleared;
            _serialService = serialService;

            zgraphHistorical = ZedGraphPlotModel.GetPlot("HistoricalModel");
            zgraphRealTime = ZedGraphPlotModel.GetPlot("RealTimeModel");

            timer.Start();
            previousHistoricalMillis = 0;

            //add to grid on xaml page
            if (IngestSettings.UseScottPlot)
            {
                // Ovality trace toggle (chart legend): shared by both charts, persisted with the filament settings.
                _filamentService.FilamentServiceVariables.TryGetValue(StaticStrings.SHOWOVALITYTRACE, out string showOv);
                ScottDiameterChart.SetOvalityVisible(string.Equals(showOv, "True", StringComparison.OrdinalIgnoreCase));
                ScottDiameterChart.OvalityVisibleChanged += () =>
                {
                    _filamentService.FilamentServiceVariables[StaticStrings.SHOWOVALITYTRACE] = ScottDiameterChart.OvalityVisible ? "True" : "False";
                    try { _filamentService.SaveXmlData(); } catch { }
                };
                _scottRealTime = new ScottDiameterChart("RealTime Diameter", historical: false, IngestSettings.ScottPlotFormsHost);
                _scottHistorical = new ScottDiameterChart("Historical Diameter", historical: true, IngestSettings.ScottPlotFormsHost);
                zedGraphRealTimeModel.Children.Add(_scottRealTime.Element);
                zedGraphHistoricalModel.Children.Add(_scottHistorical.Element);
            }
            else
            {
                zedGraphHistoricalModel.Children.Add(new WindowsFormsHost() { Child = zgraphHistorical });
                zedGraphRealTimeModel.Children.Add(new WindowsFormsHost() { Child = zgraphRealTime });
            }

            settingsButton.Click += SettingButton_Click;
            // Flyouts are mutually exclusive (side by side they would cover the centred spool panel): diagnostics opens from
            // Settings ("Diagnostics ›") and closes whenever anything (Settings, Config) is shown in the SettingsRegion.
            eventAggregator.GetEvent<OpenDiagnosticsEvent>().Subscribe(OpenDiagnostics, ThreadOption.UIThread);
            DependencyPropertyDescriptor.FromProperty(ContentControl.ContentProperty, typeof(ContentControl))
                .AddValueChanged(contentControl, (s, e) => { if (contentControl.Content != null) SetCollapsed(diagnosticsOverlay, true); });

            this.LayoutUpdated += DiameterView_LayoutUpdated;
            this.SizeChanged += DiameterView_SizeChanged;

        }

        private void DiameterView_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            //if (this.ActualWidth - 320 > 0)
            //{
            //    if (settingsWindowOpen && zedGraphHistoricalModel.Width != this.ActualWidth - 320)
            //    {
                    
            //        zedGraphHistoricalModel.Width = this.ActualWidth - 320;
            //        zedGraphRealTimeModel.Width = this.ActualWidth - 320;
            //    }
            //    else if (zedGraphHistoricalModel.Width != this.ActualWidth)
            //    {
            //        zedGraphHistoricalModel.Width = this.ActualWidth -320;
            //        zedGraphRealTimeModel.Width = this.ActualWidth -320;
            //    }
            //}
        }

        private void _navigationService_RegionCleared(object sender, EventArgs e)
        {
            //if (sender.ToString() == "SettingsRegion")
            //{
            //    Storyboard sb = new Storyboard();

            //    DoubleAnimation doubleAnimationHistorical = new DoubleAnimation(zedGraphHistoricalModel.Width, this.ActualWidth, new Duration(TimeSpan.FromMilliseconds(200)));
            //    DoubleAnimation doubleAnimationRealTime = new DoubleAnimation(zedGraphRealTimeModel.Width, this.ActualWidth, new Duration(TimeSpan.FromMilliseconds(200)));
            //    CircleEase ease = new CircleEase() { EasingMode = EasingMode.EaseInOut };
            //    doubleAnimationHistorical.EasingFunction = ease;
            //    doubleAnimationRealTime.EasingFunction = ease;
            //    sb.Children.Add(doubleAnimationHistorical);
            //    sb.Children.Add(doubleAnimationRealTime);
            //    Storyboard.SetTarget(doubleAnimationHistorical, zedGraphHistoricalModel);
            //    Storyboard.SetTarget(doubleAnimationRealTime, zedGraphRealTimeModel);
            //    Storyboard.SetTargetProperty(doubleAnimationHistorical, new PropertyPath("(Width)"));
            //    Storyboard.SetTargetProperty(doubleAnimationRealTime, new PropertyPath("(Width)"));

            //    sb.Completed += Storyboard_Completed;
            //    plotStoryboard = sb;

            //    sb.Begin();

            //    settingsWindowOpen = false;
            //}
        }

        private void DiameterView_LayoutUpdated(object sender, EventArgs e)
        {
            //zedGraphHistoricalModel.Width = this.ActualWidth -320;
            //zedGraphRealTimeModel.Width = this.ActualWidth -320;

            zgraphHistorical.ZedGraph.AxisChange();
            zgraphHistorical.ZedGraph.Refresh();

            zgraphRealTime.ZedGraph.AxisChange();
            zgraphRealTime.ZedGraph.Refresh();

            this.LayoutUpdated -= DiameterView_LayoutUpdated; //fire once
        }

        /// <summary>"Diagnostics ›" in Settings: replace the Settings flyout with the diagnostics flyout.</summary>
        private void OpenDiagnostics()
        {
            _navigationService.ClearRegion("SettingsRegion");
            SetCollapsed(diagnosticsOverlay, false);
        }

        /// <summary>Back arrow in the diagnostics flyout: back to Settings (as Machine configuration's back arrow does).
        /// Showing Settings collapses the diagnostics flyout (SettingsRegion content handler).</summary>
        private void DiagnosticsClose_Click(object sender, RoutedEventArgs e)
        {
            SetCollapsed(diagnosticsOverlay, true);
            if (settingsButton.Command?.CanExecute(null) == true) settingsButton.Command.Execute(null);
        }

        private void SettingButton_Click(object sender, RoutedEventArgs e)
        {
            //Storyboard sb = new Storyboard();

            //DoubleAnimation doubleAnimationHistorical = new DoubleAnimation(zedGraphHistoricalModel.Width, this.ActualWidth - 320, new Duration(TimeSpan.FromMilliseconds(200)));
            //DoubleAnimation doubleAnimationRealTime = new DoubleAnimation(zedGraphRealTimeModel.Width, this.ActualWidth - 320, new Duration(TimeSpan.FromMilliseconds(200)));
            //CircleEase ease = new CircleEase() { EasingMode = EasingMode.EaseInOut };
            //doubleAnimationHistorical.EasingFunction = ease;
            //doubleAnimationRealTime.EasingFunction = ease;
            //sb.Children.Add(doubleAnimationHistorical);
            //sb.Children.Add(doubleAnimationRealTime);
            //Storyboard.SetTarget(doubleAnimationHistorical, zedGraphHistoricalModel);
            //Storyboard.SetTarget(doubleAnimationRealTime, zedGraphRealTimeModel);
            //Storyboard.SetTargetProperty(doubleAnimationHistorical, new PropertyPath("(Width)"));
            //Storyboard.SetTargetProperty(doubleAnimationRealTime, new PropertyPath("(Width)"));

            //sb.Completed += Storyboard_Completed;
            //plotStoryboard = sb;
            //sb.Begin();

            settingsWindowOpen = true;
            SetCollapsed(diagnosticsOverlay, true);   // flyouts are mutually exclusive
        }

        private void Storyboard_Completed(object sender, EventArgs e)
        {
            //var width = this.zedGraphHistoricalModel.Width;
            //plotStoryboard.Completed -= Storyboard_Completed;
            plotStoryboard.Stop();
            //this.zedGraphHistoricalModel.Width = width;
            //this.zedGraphRealTimeModel.Width = width;
        }

        /// <summary>
        /// Capture-store mode display tick (UI thread, --ui-fps, default 20/s): latest diameters, colours,
        /// realtime plot every tick, historical plot once a second. Cost is independent of the sample rate.
        /// </summary>
        private void UiTick(object sender, EventArgs e)
        {
            // Nothing in a display tick may close the app: log (rate limited) and try again next tick.
            try { UiTickCore(); }
            catch (Exception ex) { LogTickError(ex); }
        }

        private readonly ExtrusionUI.Logic.FileOperations.IFileService _fileService;
        private long _lastTickErrMs = long.MinValue / 2;
        private int _tickErrSuppressed;

        /// <summary>One log line per 5 s at most, with the number of errors suppressed since the previous line.</summary>
        private void LogTickError(Exception ex)
        {
            try
            {
                long ms = timer.ElapsedMilliseconds;
                if (ms - _lastTickErrMs < 5000) { _tickErrSuppressed++; return; }
                _lastTickErrMs = ms;
                string line = "UI tick error" + (_tickErrSuppressed > 0 ? " (" + _tickErrSuppressed + " more suppressed)" : "") + ": " + ex;
                _tickErrSuppressed = 0;
                if (_fileService != null) _fileService.AppendLog(line); else Trace.WriteLine(line);
            }
            catch { }
        }

        /// <summary>Dictionary read that never throws (a key that is missing reads as null).</summary>
        private static string V(System.Collections.Concurrent.ConcurrentDictionary<string, string> vars, string key)
            => vars.TryGetValue(key, out string v) ? v : null;

        // ---- Laser signal state per axis (UiTick): 0 live, 1 stuck (frozen value), 2 no signal, 3 bad data (only
        // implausible values arriving). Thresholds re-read once a second (LaserSignal returns a copy).
        private const int AxisLive = 0, AxisStuck = 1, AxisNoSignal = 2, AxisBadData = 3;
        private long _staleQpc = Stopwatch.Frequency / 4;
        private long _lastSigRefreshMs = long.MinValue / 2;
        private readonly int[] _shownAxisState = { -1, -1 };
        private int _shownOvState = int.MinValue;
        private long _stallSinceQpc;
        private long _shownStallKey = long.MinValue;
        private static readonly Brush NoSignalBrush = ChipStyle.FrozenBrush(0xFF9E9E9E);
        private const double LiveFontSize = 30, StatusFontSize = 18;

        private void RefreshSignalThresholds()
        {
            long ms = timer.ElapsedMilliseconds;
            if (ms - _lastSigRefreshMs < 1000) return;
            _lastSigRefreshMs = ms;
            var o = _filamentService.LaserSignal;
            _staleQpc = Math.Max(1, (long)(o.StaleAfter.TotalSeconds * Stopwatch.Frequency));
            ScottDiameterChart.GapSeconds = o.GapThreshold.TotalSeconds;
        }

        private int AxisState(int axis, long nowQpc)
        {
            // Frozen samples keep arriving but are not valid: stuck is checked first (it implies recent arrivals).
            if (_filamentService.IsAxisStuck(axis)) return AxisStuck;
            long last = _filamentService.LastValidSampleQpc(axis);
            if (last == 0 || nowQpc - last > _staleQpc)
            {
                long bad = _filamentService.LastInvalidSampleQpc(axis);
                return bad != 0 && nowQpc - bad <= _staleQpc ? AxisBadData : AxisNoSignal;
            }
            return AxisLive;
        }

        /// <summary>Big live value of one axis: the number when live, otherwise a spelled-out state in grey / amber.</summary>
        private void ShowAxis(TextBlock tb, TextBlock unit, int axis, int state, string value, ref string shown,
                              double up, double lo, double outUp, double outLo)
        {
            string text = state == AxisNoSignal ? "NO SIGNAL" : state == AxisBadData ? "BAD DATA" : state == AxisStuck ? "STUCK" : value;
            if (!ReferenceEquals(text, shown)) { shown = text; tb.Text = text; }
            if (state != _shownAxisState[axis])
            {
                _shownAxisState[axis] = state;
                SetVisible(unit, state == AxisLive);                            // "NO SIGNAL mm" reads wrong; keep the space
                tb.FontSize = state == AxisLive ? LiveFontSize : StatusFontSize;   // status words fit the number's column
                tb.ToolTip = state == AxisNoSignal ? "No reading from this laser axis. The gauge stopped sending it (check the gauge / USB cable)."
                           : state == AxisBadData ? "This laser axis sends only zero or out-of-range values (not used for QC, not saved)."
                           : state == AxisStuck ? "This laser axis keeps repeating exactly the same value: the sensor looks frozen. Readings are not used for QC while it lasts."
                           : null;
            }
            // Colour: the displayed value only (user decision: no spike hold; spikes show in the chip and out-of-spec events).
            Brush b;
            if (state == AxisLive)
            {
                double.TryParse(value, out double v);
                b = SpecBrush(SpecLevel(v, up, lo, outUp, outLo));
            }
            else b = state == AxisStuck ? CautionBrush : NoSignalBrush;      // never red/orange from a frozen value
            if (tb.Foreground != b) tb.Foreground = b;
        }

        private void UiTickCore()
        {
            var vars = _filamentService.FilamentServiceVariables;
            // TryGetValue everywhere: a missing key (no sample of that axis yet) must not throw out of the UI tick.
            string xs = V(vars, StaticStrings.X_ACTUALDIAMETER);
            string ys = V(vars, StaticStrings.Y_ACTUALDIAMETER);

            FilamentService.SpecThresholds(V(vars, StaticStrings.FILAMENTUPPERLIMIT), V(vars, StaticStrings.FILAMENTLOWERLIMIT),
                V(vars, StaticStrings.OUTOFSPECHIGHLIMIT), V(vars, StaticStrings.OUTOFSPECLOWLIMIT),
                out double up, out double lo, out double outUp, out double outLo);

            RefreshSignalThresholds();
            long nowQpc = Stopwatch.GetTimestamp();
            int xState = AxisState(0, nowQpc), yState = AxisState(1, nowQpc);
            ShowAxis(textBlock_X_Diameter, unitX, 0, xState, xs, ref _shownX, up, lo, outUp, outLo);
            ShowAxis(textBlock_Y_Diameter, unitY, 1, yState, ys, ref _shownY, up, lo, outUp, outLo);

            // Ovality only while both axes are live (the service also blanks it unless the last X/Y form a fresh pair).
            string ovs = V(vars, StaticStrings.OVALITY);
            bool ovLive = xState == AxisLive && yState == AxisLive && !string.IsNullOrEmpty(ovs);
            string ovText = ovLive ? ovs : "—";
            if (!ReferenceEquals(ovText, _shownOv)) { _shownOv = ovText; textBlock_Ovality.Text = ovText; }
            int ovState = !ovLive ? -1 : _filamentService.OvalitySpecLevel >= 2 ? 2 : 0;
            if (ovState != _shownOvState)
            {
                _shownOvState = ovState;
                textBlock_Ovality.Foreground = ovState < 0 ? NoSignalBrush : ovState == 2 ? Brushes.Red : Brushes.Black;
                SetVisible(unitOv, ovState >= 0);
            }

            UpdateStallBanner(xState, yState, nowQpc);

            // Highest / lowest (X and Y, whole capture): same spec colours as the live values.
            double.TryParse(V(vars, StaticStrings.HIGHESTVALUE), out double hv);
            double.TryParse(V(vars, StaticStrings.LOWESTVALUE), out double lv);
            int hl = SpecLevel(hv, up, lo, outUp, outLo), ll = SpecLevel(lv, up, lo, outUp, outLo);
            if (hl != _shownHighLevel) { _shownHighLevel = hl; qcHighest.Foreground = SpecBrush(hl); }
            if (ll != _shownLowLevel) { _shownLowLevel = ll; qcLowest.Foreground = SpecBrush(ll); }

            UpdateSpoolQc();
            UpdateSpoolSpecBadge(vars, up, lo, outUp, outLo);
            UpdateLineMetrics();
            UpdateLaserDiagnostics(xState, yState, nowQpc);

            UiFrameStats.Ticks++;
            if (_scottRealTime != null) { ScottTick(vars); return; }
            if (!_filamentService.CaptureStarted) return;

            long t0 = Stopwatch.GetTimestamp();
            try
            {
                zgraphRealTime.PrepareFrame();
                zgraphRealTime.ZedGraph.AxisChange();
                long t1 = Stopwatch.GetTimestamp();
                UiFrameStats.RtPrepare += t1 - t0;
                zgraphRealTime.ZedGraph.Refresh();
                long t2 = Stopwatch.GetTimestamp();
                UiFrameStats.RtPaint += t2 - t1;
                if (t2 - t0 > UiFrameStats.RtMax) UiFrameStats.RtMax = t2 - t0;
                UiFrameStats.RtFrames++;
            }
            catch { }

            long now = timer.ElapsedMilliseconds;
            if (now - _lastHistoricalTick >= HistoricalIntervalMs && !zgraphHistorical.IsZoomed)
            {
                _lastHistoricalTick = now;
                long h0 = Stopwatch.GetTimestamp();
                try
                {
                    zgraphHistorical.ZedGraph.GraphPane.XAxis.Scale.Max = new XDate(DateTime.Now.AddMilliseconds(100));
                    zgraphHistorical.PrepareFrame();
                    zgraphHistorical.ZedGraph.AxisChange();
                    zgraphHistorical.ZedGraph.Refresh();
                }
                catch { }
                UiFrameStats.Hist += Stopwatch.GetTimestamp() - h0;
                UiFrameStats.HistFrames++;
            }
        }

        private long _lastConnCheckMs = long.MinValue / 2;
        private bool _engineConnected = true;

        /// <summary>
        /// QC tile banner while neither axis has a valid reading (StaleAfter): "No data from laser – 12 s" (or bad readings /
        /// not connected). The text changes at most once a second; hidden as soon as one axis is live again.
        /// </summary>
        private void UpdateStallBanner(int xState, int yState, long nowQpc)
        {
            bool stalled = xState >= AxisNoSignal && yState >= AxisNoSignal;
            if (!stalled)
            {
                _stallSinceQpc = 0;
                if (_shownStallKey != -1) { _shownStallKey = -1; SetCollapsed(laserStallBanner, true); }
                return;
            }
            long last = Math.Max(_filamentService.LastValidSampleQpc(0), _filamentService.LastValidSampleQpc(1));
            if (last == 0)
            {
                if (_stallSinceQpc == 0) _stallSinceQpc = nowQpc;          // nothing valid since the app started
                last = _stallSinceQpc;
            }
            long ms = timer.ElapsedMilliseconds;
            if (ms - _lastConnCheckMs >= 500)
            {
                _lastConnCheckMs = ms;
                var stats = _serialService.GetIngestStats();
                _engineConnected = stats == null || stats.Value.Connected;
            }
            bool bad = xState == AxisBadData || yState == AxisBadData;
            long secs = Math.Max(0, (nowQpc - last) / Stopwatch.Frequency);
            int kind = !_engineConnected ? 2 : bad ? 1 : 0;
            long key = (secs << 2) | (long)kind;
            if (key == _shownStallKey) return;
            _shownStallKey = key;
            string what = kind == 2 ? "Laser not connected" : kind == 1 ? "Laser sending bad readings" : "No data from laser";
            laserStallText.Text = what + " – " + FormatSeconds(secs);
            SetCollapsed(laserStallBanner, false);
        }

        private static string FormatSeconds(long s)
            => s < 60 ? s + " s" : s < 3600 ? (s / 60) + " min " + (s % 60).ToString("00") + " s" : (s / 3600) + " h " + (s / 60 % 60).ToString("00") + " min";

        private long _lastLaserDiagMs = long.MinValue / 2;

        /// <summary>Diagnostics flyout "Laser signal" rows (2 Hz, only while the flyout is open): spelled out per axis.</summary>
        private void UpdateLaserDiagnostics(int xState, int yState, long nowQpc)
        {
            if (diagnosticsOverlay.Visibility != Visibility.Visible) return;
            long ms = timer.ElapsedMilliseconds;
            if (ms - _lastLaserDiagMs < 500) return;
            _lastLaserDiagMs = ms;
            diagLaserX.Text = LaserAxisText(0, xState, nowQpc);
            diagLaserY.Text = LaserAxisText(1, yState, nowQpc);
            diagLaserX.Foreground = xState == AxisLive ? QcText : CautionBrush;
            diagLaserY.Foreground = yState == AxisLive ? QcText : CautionBrush;
        }

        private string LaserAxisText(int axis, int state, long nowQpc)
        {
            long last = _filamentService.LastValidSampleQpc(axis);
            double since = last == 0 ? double.NaN : (nowQpc - last) / (double)Stopwatch.Frequency;
            double rate = _filamentService.IsAxisStale(axis) ? double.NaN : _rateMeter.Rate(axis);
            long bad = _filamentService.InvalidSampleCount(axis);
            string head = state switch
            {
                AxisLive => "Receiving " + (rate > 0 ? rate.ToString("N0") : "?") + " readings per second.",
                AxisStuck => "STUCK: the same value has repeated for " + since.ToString("0.0") + " s (frozen sensor).",
                AxisBadData => "BAD DATA: only zero or out-of-range values" + (double.IsNaN(since) ? "." : " for " + since.ToString("0") + " s."),
                _ => "NO SIGNAL: " + (double.IsNaN(since) ? "no reading since the program started." : "no reading for " + since.ToString("0") + " s."),
            };
            return head + "\nRejected readings (zero or out of range) since start: " + bad.ToString("N0") + ".";
        }

        private static readonly Brush CautionBrush = Brushes.DarkOrange;

        /// <summary>0 in spec, 1 caution (at/over upper or lower), 2 out of spec (at/over OOS limit). Unset limits never trigger.</summary>
        private static int SpecLevel(double v, double up, double lo, double outUp, double outLo)
        {
            if (v == 0) return 0;                                   // no reading yet
            if (v >= outUp || v <= outLo) return 2;                 // NaN compares false
            if (v >= up || v <= lo) return 1;
            return 0;
        }

        private static Brush SpecBrush(int level) => level >= 2 ? Brushes.Red : level == 1 ? CautionBrush : Brushes.Black;

        /// <summary>
        /// Spool status chip: IN SPEC / CAUTION / REJECT. With a QC snapshot (current or last spool of this session) it is
        /// SpoolQcSnapshot.Status, the same verdict as the .qc.csv sidecar (X and Y min/max, ovality max). Before the
        /// first capture only the persisted Highest/Lowest of the previous spool exist: chip from those with the
        /// current limits plus a "Last spool" caption.
        /// </summary>
        private void UpdateSpoolSpecBadge(System.Collections.Concurrent.ConcurrentDictionary<string, string> vars,
                                          double up, double lo, double outUp, double outLo)
        {
            var qc = _filamentService.QcSnapshot;
            int level = -1;
            bool lastSpool = false;
            if (qc.HasData) level = qc.Status;
            else if (!_filamentService.CaptureStarted && _filamentService.Capture == null)
            {
                string hs = V(vars, StaticStrings.HIGHESTVALUE), ls = V(vars, StaticStrings.LOWESTVALUE);
                bool hasH = double.TryParse(hs, out double highest) && highest != 0;
                bool hasL = double.TryParse(ls, out double lowest) && lowest != 0;
                if (hasH && hasL) level = Math.Max(SpecLevel(highest, up, lo, outUp, outLo), SpecLevel(lowest, up, lo, outUp, outLo));
                lastSpool = level >= 0;
            }
            SetCollapsed(qcLastSpoolCaption, !lastSpool);
            _isOutOfSpec = level == 2; _isCautionSpec = level == 1; _isGoodSpec = level == 0;
            if (level == _shownSpoolLevel) return;
            _shownSpoolLevel = level;
            ChipStyle c = level == 2 ? ChipReject : level == 1 ? ChipCaution : level == 0 ? ChipInSpec : ChipNoData;
            spoolStatusChip.Background = c.Back;
            spoolStatusChip.BorderBrush = c.Accent;
            spoolStatusDot.Fill = c.Fore;
            spoolStatusText.Foreground = c.Fore;
            spoolStatusText.Text = c.Text;
        }

        /// <summary>Spool status chip look per level (brushes frozen).</summary>
        private sealed class ChipStyle
        {
            public readonly Brush Back, Accent, Fore;
            public readonly string Text;
            public ChipStyle(string text, uint back, uint accent, uint fore)
            {
                Text = text; Back = Frozen(back); Accent = Frozen(accent); Fore = Frozen(fore);
            }
            public static Brush FrozenBrush(uint argb) => Frozen(argb);
            private static Brush Frozen(uint argb)
            {
                var b = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
                b.Freeze();
                return b;
            }
        }
        private static readonly ChipStyle ChipInSpec = new ChipStyle("IN SPEC", 0xFFE8F5E9, 0xFF2E7D32, 0xFF2E7D32);
        private static readonly ChipStyle ChipCaution = new ChipStyle("CAUTION – AT LIMIT", 0xFFFFF3E0, 0xFFE65100, 0xFFE65100);
        private static readonly ChipStyle ChipReject = new ChipStyle("REJECT SPOOL", 0xFFC62828, 0xFFC62828, 0xFFFFFFFF);
        private static readonly ChipStyle ChipNoData = new ChipStyle("NO DATA", 0xFFF5F5F5, 0xFFBDBDBD, 0xFF757575);
        private static readonly Brush QcText = ChipStyle.FrozenBrush(0xFF212121);
        private int _shownSpoolLevel = int.MinValue;
        private int _shownHighLevel = -1, _shownLowLevel = -1, _shownMeanLevel = -1;
        private double _shownHistLo = -1, _shownHistHi = -1;

        /// <summary>Spool QC block, at most every <see cref="QcIntervalMs"/>; "—" until the first capture has data.</summary>
        private void UpdateSpoolQc()
        {
            long now = timer.ElapsedMilliseconds;
            if (now - _lastQcTick < QcIntervalMs) return;
            _lastQcTick = now;
            var s = _filamentService.QcSnapshot;
            if (ReferenceEquals(s, _shownQc)) return;
            _shownQc = s;
            const string none = "—";
            bool has = s.Pairs > 0;
            qcMeanD.Text = has ? s.D.Mean.ToString("0.0000") + " mm" : none;
            qcSigmaD.Text = has ? s.D.StdDev.ToString("0.0000") + " mm" : none;
            qcCpk.Text = has && !double.IsNaN(s.Cpk) ? s.Cpk.ToString("0.00") : none;
            qcInTol.Text = has && !double.IsNaN(s.InTolerancePct) ? s.InTolerancePct.ToString("0.00") + " %" : none;
            qcOvality.Text = has ? s.O.Mean.ToString("0.000") + " / " + s.O.Max.ToString("0.000") + " mm" : none;
            qcExcursions.Text = s.HasData ? s.Excursions.ToString() : none;
            qcXStats.Text = s.X.Count > 0 ? s.X.Mean.ToString("0.0000") + " / " + s.X.StdDev.ToString("0.0000") : none;
            qcYStats.Text = s.Y.Count > 0 ? s.Y.Mean.ToString("0.0000") + " / " + s.Y.StdDev.ToString("0.0000") : none;
            qcHistogram.SetSnapshot(s);
            if (s.HistogramLow != _shownHistLo || s.HistogramHigh != _shownHistHi)
            {
                _shownHistLo = s.HistogramLow; _shownHistHi = s.HistogramHigh;
                qcHistLow.Text = double.IsNaN(s.HistogramLow) ? "" : s.HistogramLow.ToString("0.000");
                qcHistHigh.Text = double.IsNaN(s.HistogramHigh) ? "" : s.HistogramHigh.ToString("0.000");
            }
            int ml = has ? SpecLevel(s.D.Mean, s.Upper, s.Lower, s.OutUpper, s.OutLower) : 0;
            if (ml != _shownMeanLevel) { _shownMeanLevel = ml; qcMeanD.Foreground = SpecBrush(ml); }
            Brush cb = has && s.Cpk < 1.0 ? ChipReject.Back : has && s.Cpk < 1.33 ? ChipCaution.Fore : QcText;   // NaN -> default
            if (qcCpk.Foreground != cb) qcCpk.Foreground = cb;
            Brush ob = has && s.OvalityMax >= s.OvalityLimit ? ChipReject.Back : QcText;
            if (qcOvality.Foreground != ob) qcOvality.Foreground = ob;
            Brush eb = s.Excursions > 0 ? ChipReject.Back : QcText;
            if (qcExcursions.Foreground != eb) qcExcursions.Foreground = eb;
        }

        // ------------------------------------------------------------------ line speed / sampling row
        private readonly ILineSpeedService _lineSpeed;
        private readonly SampleRateMeter _rateMeter = new SampleRateMeter(axes: 2, windowSeconds: 1.0, staleSeconds: 1.0);
        private long _lastLineTick = -LineIntervalMs;
        private const long LineIntervalMs = 250;
        private long _shownSpeedKey = long.MinValue, _shownSpacingKey = long.MinValue, _shownRateKey = long.MinValue, _shownLenKey = long.MinValue;
        private Brush _shownSpeedBrush, _shownSpacingBrush;
        private bool _lineMetricsLogged;
        private static readonly Brush LowConfidenceText = ChipStyle.FrozenBrush(0xFF9E9E9E);
        private const string None = "—", NoData = "no data";

        /// <summary>
        /// Line speed, sample spacing, sample rate and spool length (UI thread). The sample counters are fed to the rate meter
        /// every tick (two volatile reads); the row is recomputed at most every <see cref="LineIntervalMs"/> and a TextBlock
        /// is only touched (and a string only built) when its rounded value changed. One axis silent, both silent, PLC
        /// gone, NaN or zero anywhere: the affected field shows "—" / "no data"; this method never throws into UiTick.
        /// </summary>
        private void UpdateLineMetrics()
        {
            try
            {
                long nowMs = timer.ElapsedMilliseconds;
                double now = nowMs * 0.001;
                _rateMeter.Update(0, _filamentService.XSampleCount, now);
                _rateMeter.Update(1, _filamentService.YSampleCount, now);
                if (nowMs - _lastLineTick < LineIntervalMs) return;
                _lastLineTick = nowMs;

                // Sample rate per axis (NaN = stale / unknown). The service's own stale flag covers a stopped consumer.
                double rx = _filamentService.IsAxisStale(0) ? double.NaN : _rateMeter.Rate(0);
                double ry = _filamentService.IsAxisStale(1) ? double.NaN : _rateMeter.Rate(1);
                bool anyData = _filamentService.XSampleCount > 0 || _filamentService.YSampleCount > 0;
                long rxk = RateKey(rx), ryk = RateKey(ry);
                long rateKey = (rxk << 32) ^ (ryk & 0xFFFFFFFF) ^ (anyData ? 1L << 62 : 0);
                if (rateKey != _shownRateKey)
                {
                    _shownRateKey = rateKey;
                    sampleRateText.Text = RateText(rxk, ryk, anyData);
                }

                // Line speed from the PLC length counter.
                LineSpeedSnapshot ls = _lineSpeed?.Snapshot ?? LineSpeedSnapshot.Initial;
                LineSpeedEstimate e = ls.Estimate;
                bool stopped = ls.HasSpeed && e.Stopped;
                double v = ls.HasSpeed && !stopped && e.MetresPerMinute > 0 && !double.IsInfinity(e.MetresPerMinute) ? e.MetresPerMinute : double.NaN;
                long speedKey = !ls.HasSpeed ? -1 : stopped ? -2 : double.IsNaN(v) ? -3 : (long)Math.Round(v * 10);
                if (speedKey != _shownSpeedKey)
                {
                    _shownSpeedKey = speedKey;
                    lineSpeedText.Text = speedKey == -1 || speedKey == -3 ? None : stopped ? "Stopped" : (speedKey / 10.0).ToString("0.0") + " m/min";
                }
                Brush sb = ls.HasSpeed && !stopped && e.LowConfidence ? LowConfidenceText : QcText;
                if (!ReferenceEquals(sb, _shownSpeedBrush)) { _shownSpeedBrush = sb; lineSpeedText.Foreground = sb; }

                // Spacing per axis = speed / rate (NaN when either is unknown, zero or stale).
                double sx = SampleSpacing.Millimetres(v, rx), sy = SampleSpacing.Millimetres(v, ry);
                long sxk = SpacingKey(sx), syk = SpacingKey(sy);
                long spacingKey = (sxk << 32) ^ (syk & 0xFFFFFFFF);
                if (spacingKey != _shownSpacingKey)
                {
                    _shownSpacingKey = spacingKey;
                    sampleSpacingText.Text = SpacingText(sx, sy, sxk, syk, !double.IsNaN(v));
                }
                double warn = _lineSpeed?.SpacingWarningMm ?? double.NaN;
                bool coarse = warn > 0 && ((sx > warn) || (sy > warn));
                Brush spb = coarse ? CautionBrush : QcText;
                if (!ReferenceEquals(spb, _shownSpacingBrush)) { _shownSpacingBrush = spb; sampleSpacingText.Foreground = spb; }

                // Spool length / target.
                double len = ls.State == LineSpeedState.Ok ? ls.CurrentLength : double.NaN;
                double set = ls.State == LineSpeedState.Ok ? ls.SetLength : double.NaN;
                bool hasLen = !double.IsNaN(len) && !double.IsInfinity(len);
                bool hasSet = set > 0 && !double.IsInfinity(set);
                long lenKey = !hasLen ? long.MinValue + 1 : ((long)Math.Round(len) << 24) ^ (hasSet ? (long)Math.Round(set) : -1);
                if (lenKey != _shownLenKey)
                {
                    _shownLenKey = lenKey;
                    spoolLengthText.Text = !hasLen ? None : hasSet ? len.ToString("N0") + " / " + set.ToString("N0") + " m" : len.ToString("N0") + " m";
                }
            }
            catch (Exception ex)
            {
                // Display only: never disturb the diameter display. Logged once; the next tick tries again.
                if (!_lineMetricsLogged) { _lineMetricsLogged = true; Trace.WriteLine("Line metrics row: " + ex); }
            }
        }

        /// <summary>Displayed rate rounded (10 Hz steps from 1 kHz up, so a scanner crystal a few Hz off does not flicker); -1 = none.</summary>
        private static long RateKey(double r)
        {
            if (!(r > 0) || double.IsInfinity(r) || r > 1e7) return -1;
            return r >= 1000 ? (long)Math.Round(r / 10) * 10 : (long)Math.Round(r);
        }

        private static string RateText(long x, long y, bool anyData)
        {
            if (x < 0 && y < 0) return anyData ? NoData : None;
            if (x >= 0 && y >= 0 && x == y) return x.ToString("0") + " Hz";
            return "X " + (x >= 0 ? x.ToString("0") : NoData) + " / Y " + (y >= 0 ? y.ToString("0") + " Hz" : NoData);
        }

        /// <summary>Spacing in 0.01 mm (0.1 mm from 10 mm up); -1 = none.</summary>
        private static long SpacingKey(double s)
        {
            if (!(s > 0) || double.IsInfinity(s) || s > 1e6) return -1;
            return s >= 10 ? (long)Math.Round(s * 10) * 10 : (long)Math.Round(s * 100);
        }

        private static string SpacingText(double sx, double sy, long xk, long yk, bool hasSpeed)
        {
            if (xk < 0 && yk < 0) return None;
            if (xk >= 0 && yk >= 0 && xk == yk) return Mm(sx) + " mm";
            return "X " + (xk >= 0 ? Mm(sx) : NoData) + " / Y " + (yk >= 0 ? Mm(sy) + " mm" : NoData);
        }

        private static string Mm(double s) => s >= 10 ? s.ToString("0.0") : s.ToString("0.00");

        private static void SetCollapsed(UIElement e, bool collapsed)
        {
            Visibility v = collapsed ? Visibility.Collapsed : Visibility.Visible;
            if (e.Visibility != v) e.Visibility = v;
        }

        private static void SetVisible(UIElement e, bool visible)
        {
            Visibility v = visible ? Visibility.Visible : Visibility.Hidden;
            if (e.Visibility != v) e.Visibility = v;
        }

        /// <summary>ScottPlot charts: realtime every tick while capturing; historical follows/zooms (renders only on change).</summary>
        private void ScottTick(System.Collections.Concurrent.ConcurrentDictionary<string, string> vars)
        {
            string lower = V(vars, StaticStrings.FILAMENTLOWERLIMIT), nominal = V(vars, StaticStrings.FILAMENTNOMINALDIAMETER), upper = V(vars, StaticStrings.FILAMENTUPPERLIMIT);
            string oosHigh = V(vars, StaticStrings.OUTOFSPECHIGHLIMIT), oosLow = V(vars, StaticStrings.OUTOFSPECLOWLIMIT);
            if (!ReferenceEquals(lower, _limLower) || !ReferenceEquals(nominal, _limNominal) || !ReferenceEquals(upper, _limUpper)
                || !ReferenceEquals(oosHigh, _limOosHigh) || !ReferenceEquals(oosLow, _limOosLow))
            {
                _limLower = lower; _limNominal = nominal; _limUpper = upper; _limOosHigh = oosHigh; _limOosLow = oosLow;
                FilamentService.SpecThresholds(upper, lower, oosHigh, oosLow, out double up, out double lo, out double outUp, out double outLo);
                double no = double.TryParse(nominal, out double n) ? n : double.NaN;
                _scottRealTime.SetLimits(lo, no, up, outLo, outUp);
                _scottHistorical.SetLimits(lo, no, up, outLo, outUp);
            }
            vars.TryGetValue(StaticStrings.OVALITYLIMIT, out string ovLim);
            if (!ReferenceEquals(ovLim, _limOvality))
            {
                _limOvality = ovLim;
                double ol = FilamentService.OvalityLimit(ovLim);
                _scottRealTime.SetOvalityLimit(ol);
                _scottHistorical.SetOvalityLimit(ol);
            }

            var store = _filamentService.Capture;
            bool capturing = _filamentService.CaptureStarted;
            double now = DateTime.Now.ToOADate();

            long t0 = Stopwatch.GetTimestamp();
            if (capturing)
            {
                try { _scottRealTime.UpdateRealtime(store, now); } catch { }
                long t1 = Stopwatch.GetTimestamp();
                UiFrameStats.RtPaint += t1 - t0;
                if (t1 - t0 > UiFrameStats.RtMax) UiFrameStats.RtMax = t1 - t0;
                UiFrameStats.RtFrames++;
            }
            long h0 = Stopwatch.GetTimestamp();
            try { _scottHistorical.UpdateHistorical(store, now, capturing); } catch { }
            long h1 = Stopwatch.GetTimestamp();
            if (h1 - h0 > Stopwatch.Frequency / 2000) { UiFrameStats.Hist += h1 - h0; UiFrameStats.HistFrames++; } // count real renders only
        }

        private void _filamentService_DiameterChanged(object sender, EventArgs e)
        {

            if (timer.ElapsedMilliseconds >= previousScanMillis + 1 && !updateInProgress)
            {
                updateInProgress = true;

                Action action = new Action(() =>
                {
                    double X_actDiameter = 0;
                    double.TryParse(_filamentService.FilamentServiceVariables[StaticStrings.X_ACTUALDIAMETER], out X_actDiameter);

                    double Y_actDiameter = 0;
                    double.TryParse(_filamentService.FilamentServiceVariables[StaticStrings.Y_ACTUALDIAMETER], out Y_actDiameter);

                    double UpperLimit = 0;
                    double.TryParse(_filamentService.FilamentServiceVariables[StaticStrings.FILAMENTUPPERLIMIT], out UpperLimit);

                    double LowerLimit = 0;
                    double.TryParse(_filamentService.FilamentServiceVariables[StaticStrings.FILAMENTLOWERLIMIT], out LowerLimit);

                    double HighestValue = 0;
                    double.TryParse(_filamentService.FilamentServiceVariables[StaticStrings.HIGHESTVALUE], out HighestValue);

                    double LowestValue = 0;
                    double.TryParse(_filamentService.FilamentServiceVariables[StaticStrings.LOWESTVALUE], out LowestValue);

                    if (X_actDiameter >= UpperLimit || X_actDiameter <= LowerLimit)
                        textBlock_X_Diameter.Foreground = Brushes.Red;
                    else
                        textBlock_X_Diameter.Foreground = Brushes.Black;

                    if (Y_actDiameter >= UpperLimit || Y_actDiameter <= LowerLimit)
                        textBlock_Y_Diameter.Foreground = Brushes.Red;
                    else
                        textBlock_Y_Diameter.Foreground = Brushes.Black;


                    textBlock_X_Diameter.Text = _filamentService.FilamentServiceVariables[StaticStrings.X_ACTUALDIAMETER];
                    textBlock_Y_Diameter.Text = _filamentService.FilamentServiceVariables[StaticStrings.Y_ACTUALDIAMETER];

                    double OutOfSpecHighValue = 0;
                    double.TryParse(_filamentService.FilamentServiceVariables[StaticStrings.OUTOFSPECHIGHLIMIT], out OutOfSpecHighValue);

                    double OutOfSpecLowValue = 0;
                    double.TryParse(_filamentService.FilamentServiceVariables[StaticStrings.OUTOFSPECLOWLIMIT], out OutOfSpecLowValue);

                    if (HighestValue != 0 && LowestValue != 0)
                    {
                        if ((OutOfSpecHighValue > HighestValue || OutOfSpecLowValue < LowestValue) && !_isOutOfSpec)
                        {
                            _isOutOfSpec = true;

                        }
                    }

                    if (_isOutOfSpec)
                    {
                        //outOfSpec.Visibility = Visibility.Visible;
                    }
                    this.InvalidateVisual();
                });


                if (!Dispatcher.CheckAccess())
                    Dispatcher.BeginInvoke(action);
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
            //Debug.WriteLine("timeDelayMultiplier: " + timeDelayMultiplier);
            if (timer.ElapsedMilliseconds >= previousRealTimeMillis + timeDelayMultiplier  && _filamentService.CaptureStarted && !updateInProgress)
            {
                lock (this)
                {
                    updateInProgress = true;

                    Action action = new Action(() =>
                    {
                        try
                        {
                            zgraphRealTime.PrepareFrame(); // capture mode: decimate the last 5 s (no-op on --legacy-plot)
                            zgraphRealTime.ZedGraph.AxisChange();
                        }
                        catch { }
                        zgraphRealTime.ZedGraph.Refresh();
                    });

                    Dispatcher.BeginInvoke(action);


                    previousRealTimeMillis = timer.ElapsedMilliseconds;
                    updateInProgress = false;
                }
            }

            if (timer.ElapsedMilliseconds >= previousHistoricalMillis + 5000 && _filamentService.CaptureStarted && !updateInProgress)
            {
                //updateInProgress = true;

                Action action = new Action(() =>
                {
                    if (!zgraphHistorical.IsZoomed)
                    {
                        zgraphHistorical.ZedGraph.GraphPane.XAxis.Scale.Max = new XDate(DateTime.Now.AddMilliseconds(100));
                        try
                        {
                            zgraphHistorical.PrepareFrame(); // capture mode: envelope over the whole capture, O(pixels)
                            zgraphHistorical.ZedGraph.AxisChange();
                        }
                        catch { }
                        zgraphHistorical.ZedGraph.Refresh();
                    }
                });

                Dispatcher.BeginInvoke(action);

                previousHistoricalMillis = timer.ElapsedMilliseconds;
                //updateInProgress = false;
            }
        }
    }
}


