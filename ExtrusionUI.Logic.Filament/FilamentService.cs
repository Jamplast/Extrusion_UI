using ExtrusionUI.Core;
using ExtrusionUI.Infrastructure;
using ExtrusionUI.Infrastructure.Capture;
using ExtrusionUI.Logic.FileOperations;
using ExtrusionUI.Logic.Helpers;
using ExtrusionUI.Logic.Ingest;
using ExtrusionUI.Logic.SerialCommunications;
using ExtrusionUI.WindowForms.ZedGraphUserControl;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ExtrusionUI.Logic.Filament
{
    public class FilamentService : IFilamentService
    {
        public event EventHandler DiameterChanged;

        public event EventHandler PropertyChanged;

        public event EventHandler StopWatchedTimeChanged;

        public ConcurrentDictionary<string, string> FilamentServiceVariables { get; private set; }

        public Stopwatch DurationClock { get; private set; }

        public String RemainingTime { get; private set; }

        private IXmlService _xmlService;
        private ICsvService _csvService;
        private ISerialService _serialService;

        private double previousWeight;

        // Capture storage (default path; --legacy-plot keeps the per-plot HashSet/ResizableArray storage).
        private CaptureStore _capture;
        public CaptureStore Capture => _capture;
        private static bool _legacyPlot => IngestSettings.UseLegacyPlot;
        private double _highest, _lowest;
        private bool _hasHighLow;

        // Typed batch path state (ingest consumer thread only, except the reset in CaptureStarted).
        private int _lastXRaw, _lastYRaw, _pubXRaw = int.MinValue, _pubYRaw = int.MinValue;
        private bool _hasX, _hasY;
        private int _hiRaw, _loRaw;
        private volatile bool _hlReset;          // set by CaptureStarted, consumed by the batch handler
        private bool _hasHlRaw, _hlDirty;
        private long _anchorQpc, _lastPublishQpc;
        private double _anchorOa;
        private static readonly double OaPerQpcTick = 1.0 / (86400.0 * Stopwatch.Frequency);
        private static readonly long PublishIntervalQpc = Stopwatch.Frequency / 50;     // display strings at 50 Hz
        private static readonly long ReanchorIntervalQpc = Stopwatch.Frequency * 10;    // follow wall clock changes

        // Spec level per sample (every sample, not just displayed ones). Raw = mm * 10000.
        //   in spec: lower < v < upper | caution: v >= upper or v <= lower | out of spec: v >= oosHigh or v <= oosLow
        // Without valid OOS limits, out of spec starts at upper/lower (old behaviour). A level holds for SpecHold
        // so a one-sample excursion is still visible on screen.
        private static readonly long SpecHoldQpc = Stopwatch.Frequency;               // 1 s
        private readonly long[] _cautionUntil = new long[2], _outUntil = new long[2];
        private int _thrUp = int.MaxValue, _thrLo = int.MinValue, _thrOutUp = int.MaxValue, _thrOutLo = int.MinValue;
        private string _thrSUp, _thrSLo, _thrSOosHi, _thrSOosLo;
        private int _xSpecLevel, _ySpecLevel;
        public int XSpecLevel => Volatile.Read(ref _xSpecLevel);
        public int YSpecLevel => Volatile.Read(ref _ySpecLevel);

        // Ovality |X-Y| (each Y against the latest X), live level with the same 1 s hold; per-spool QC while capturing.
        private long _ovOutUntil;
        private int _thrOvRaw = int.MaxValue, _pubOvRaw = int.MinValue, _ovSpecLevel;
        private string _thrSOv;
        public int OvalitySpecLevel => Volatile.Read(ref _ovSpecLevel);
        private readonly SpoolQc _qc = new SpoolQc();
        private bool _qcFeeding;
        private SpoolQcSnapshot _qcSnapshot = SpoolQcSnapshot.Empty;
        public SpoolQcSnapshot QcSnapshot => Volatile.Read(ref _qcSnapshot);
        private SpoolQcSnapshot _qcFinal = SpoolQcSnapshot.Empty;   // final snapshot of the last stopped spool
        private int _qcFinalSeq;                                     // incremented after _qcFinal is written
        private DateTime _captureStartTime;
        private readonly IFileService _fileService;

        // ---- Laser signal checks (see LaserSignalOptions). Parameters are swapped as one immutable object (any thread);
        // everything else below is written by the ingest consumer (under _batchGate) and read with Volatile.Read.
        private sealed class SignalParams
        {
            public readonly LaserSignalOptions Options;
            public readonly long MaxPairQpc, StaleQpc, GapQpc;
            public readonly int StuckN;          // identical consecutive raw values that make an axis "stuck"; int.MaxValue = off
            public SignalParams(LaserSignalOptions o)
            {
                Options = o;
                MaxPairQpc = Math.Max(1, (long)(o.MaxPairAge.TotalSeconds * Stopwatch.Frequency));
                StaleQpc = Math.Max(1, (long)(o.StaleAfter.TotalSeconds * Stopwatch.Frequency));
                GapQpc = Math.Max(1, (long)(o.GapThreshold.TotalSeconds * Stopwatch.Frequency));
                StuckN = o.EffectiveStuckSamples > 0 ? o.EffectiveStuckSamples : int.MaxValue;
            }
        }
        private volatile SignalParams _sig = new SignalParams(new LaserSignalOptions());
        private SignalParams _thrSig;
        private string _thrSNom;
        private int _plLo = 1;                      // plausible raw band [_plLo, _plLo + _plSpan]
        private uint _plSpan = int.MaxValue - 1;
        private long _xValidQpc, _yValidQpc;        // last valid (plausible, not frozen) arrival per axis; 0 = none yet
        private long _xInvalidQpc, _yInvalidQpc;    // last implausible arrival per axis
        private long _xInvalid, _yInvalid;          // implausible samples per axis since start
        private int _xSame, _ySame;                 // identical consecutive raw values (stuck detection)
        private int _xStuck, _yStuck;               // 1 = axis currently frozen
        private long _captureStartQpc, _captureStopQpc;
        private readonly object _batchGate = new object();   // per batch (never per sample): consumer vs. idle timer
        private long _lastBatchQpc;
        private readonly Timer _idleTimer;
        private static readonly long IdleAfterQpc = Stopwatch.Frequency / 10;

        public LaserSignalOptions LaserSignal => _sig.Options.Clone();

        /// <summary>New laser signal thresholds (any thread). Invalid options are ignored (the caller validated them).</summary>
        public void ApplyLaserSignal(LaserSignalOptions options)
        {
            if (options == null) return;
            LaserSignalOptions copy = options.Clone();
            try { copy.Validate(); } catch (ArgumentException) { return; }
            _sig = new SignalParams(copy);
        }

        public long LastValidSampleQpc(int axis) => axis == 0 ? Volatile.Read(ref _xValidQpc) : Volatile.Read(ref _yValidQpc);
        public long LastInvalidSampleQpc(int axis) => axis == 0 ? Volatile.Read(ref _xInvalidQpc) : Volatile.Read(ref _yInvalidQpc);
        public long InvalidSampleCount(int axis) => axis == 0 ? Volatile.Read(ref _xInvalid) : Volatile.Read(ref _yInvalid);
        /// <summary>Frozen value still arriving (an axis that went silent while frozen is "no signal", not "stuck").</summary>
        public bool IsAxisStuck(int axis)
        {
            bool stuck = (axis == 0 ? Volatile.Read(ref _xStuck) : Volatile.Read(ref _yStuck)) != 0;
            if (!stuck) return false;
            long last = axis == 0 ? Volatile.Read(ref _xLastQpc) : Volatile.Read(ref _yLastQpc);
            return last != 0 && Stopwatch.GetTimestamp() - last <= _sig.StaleQpc;
        }

        private bool captureStarted;
        public bool CaptureStarted
        {
            get { return captureStarted; }
            set
            {
                // QC reset at the moment of Start (not at the first data batch): a silent laser at Start must not keep
                // showing the previous spool. The consumer (or the idle timer, if no data comes) clears the statistics.
                if (value) { _captureStartQpc = Stopwatch.GetTimestamp(); _hlReset = true; Volatile.Write(ref _qcSnapshot, SpoolQcSnapshot.Empty); }
                else _captureStopQpc = Stopwatch.GetTimestamp();
                captureStarted = value;

                if (captureStarted)
                {
                    //disconnect events while clearing plots to prevent race condition
                    _serialService.X_DiameterChanged -= SerialService_X_DiameterChanged;
                    _serialService.Y_DiameterChanged -= SerialService_Y_DiameterChanged;

                    if (_legacyPlot)
                    {
                        FilamentServiceVariables[StaticStrings.HIGHESTVALUE] = FilamentServiceVariables[StaticStrings.X_ACTUALDIAMETER];
                        FilamentServiceVariables[StaticStrings.LOWESTVALUE] = FilamentServiceVariables[StaticStrings.X_ACTUALDIAMETER];
                    }
                    else
                    {
                        // Highest/lowest come from this spool's valid samples only (no seed from a possibly stale live value).
                        FilamentServiceVariables[StaticStrings.HIGHESTVALUE] = "";
                        FilamentServiceVariables[StaticStrings.LOWESTVALUE] = "";
                    }
                    if (FilamentServiceVariables[StaticStrings.SPOOLNUMBER] == string.Empty) { FilamentServiceVariables[StaticStrings.SPOOLNUMBER] = "0"; }

                    FilamentServiceVariables[StaticStrings.SPOOLNUMBER] = (FilamentServiceVariables[StaticStrings.SPOOLNUMBER].GetInteger() + 1).ToString();

                    _hasHighLow = _legacyPlot && double.TryParse(FilamentServiceVariables[StaticStrings.X_ACTUALDIAMETER], out _highest);
                    _lowest = _highest;

                    SetupPlots();
                    if (!_legacyPlot)
                    {
                        // New store per capture; the previous one is released (its CSV export holds only the file path).
                        _capture?.Complete();
                        string spoolNumber = FilamentServiceVariables[StaticStrings.SPOOLNUMBER];
                        CaptureStore store;
                        try { store = new CaptureStore(_csvService.NewCaptureSpoolPath(spoolNumber)); }
                        catch { store = new CaptureStore(null); } // no disk: still display; CSV not possible
                        _capture = store;
                        ZedGraphPlotModel.AttachCapture(store);
                    }
                    _captureStartTime = DateTime.Now;
                    SetupStopwatch();
                    SaveXmlData();

                    //reconnect events
                    _serialService.X_DiameterChanged += SerialService_X_DiameterChanged;
                    _serialService.Y_DiameterChanged += SerialService_Y_DiameterChanged;
                }
                else
                {
                    TimeSpan finalDuration = DurationClock.Elapsed;
                    int finalSeq = Volatile.Read(ref _qcFinalSeq);
                    if (_legacyPlot)
                        SaveHistoricalData(ZedGraphPlotModel.GetPlot("HistoricalModel").GetDataPoints());
                    else if (_capture != null)
                    {
                        // Plots keep showing the finished capture; the CSV is streamed from disk off the UI thread.
                        CaptureStore finished = _capture;
                        finished.Complete();
                        string spoolNumber = FilamentServiceVariables[StaticStrings.SPOOLNUMBER];
                        if (finished.SpoolPath != null && finished.SpoolError == null)
                        {
                            // QC sidecar: the consumer publishes the final snapshot on its next batch (counted in
                            // _qcFinalSeq); wait up to 0.5 s for it, else use the last 50 Hz snapshot.
                            SpoolQcSnapshot atStop = QcSnapshot;
                            int seq = Volatile.Read(ref _qcFinalSeq);
                            DateTime started = _captureStartTime;
                            TimeSpan duration = DurationClock.Elapsed;
                            Task.Run(async () =>
                            {
                                for (int i = 0; i < 10 && Volatile.Read(ref _qcFinalSeq) == seq; i++)
                                    await Task.Delay(50).ConfigureAwait(false);
                                SpoolQcSnapshot qc = Volatile.Read(ref _qcFinalSeq) != seq ? Volatile.Read(ref _qcFinal) : atStop;
                                _csvService.SaveSpool(finished.SpoolPath, spoolNumber, "", qc: qc, qcStart: started, qcDuration: duration);
                            });
                        }
                    }
                    DurationClock.Stop();
                    LogQcSummary(FilamentServiceVariables[StaticStrings.SPOOLNUMBER]);
                    PersistFinishedSpool(finalSeq, finalDuration);
                }
                //SerialCommand command = new SerialCommand() { Command = "FilamentCapture", DeviceID = "100", Value = captureStarted ? "1" : "0" };
                //_serialService.SendSerialData(command);
            }
        }

        public bool IsSimulationModeActive
        {
            get { return _serialService.IsSimulationModeActive; }
            set { _serialService.IsSimulationModeActive = value; }
        }

        public FilamentService(ISerialService serialService, IXmlService xmlService, ICsvService csvService)
            : this(serialService, xmlService, csvService, null) { }

        /// <summary>The container (Unity: longest constructor) uses this one; fileService gets the per-spool QC log line.</summary>
        public FilamentService(ISerialService serialService, IXmlService xmlService, ICsvService csvService, IFileService fileService)
        {
            _fileService = fileService;
            DurationClock = new Stopwatch();

            _serialService = serialService;
            _serialService.X_DiameterChanged += SerialService_X_DiameterChanged;
            _serialService.Y_DiameterChanged += SerialService_Y_DiameterChanged;
            // Ingest engine: one typed call per batch replaces the per-sample string events above.
            _serialService.DiameterSamples += SerialService_DiameterSamples;
            //_serialService.TraverseDataChanged += _serialService_TraverseDataChanged;
            _serialService.GeneralDataChanged += _serialService_GeneralDataChanged;

            _xmlService = xmlService;
            _csvService = csvService;

            FilamentServiceVariables = new ConcurrentDictionary<string, string>();
            //FilamentServiceVariables.Add("Description", "");
            FilamentServiceVariables.TryAdd(StaticStrings.TRAVERSEMOTIONSTATUS, "None");
            FilamentServiceVariables.TryAdd(StaticStrings.SPOOLMOTIONSTATUS, "None");
            FilamentServiceVariables.TryAdd(StaticStrings.X_ACTUALDIAMETER, "");
            // Y and ovality exist from the start too: readers must not depend on a Y sample having arrived (one axis can be silent).
            FilamentServiceVariables.TryAdd(StaticStrings.Y_ACTUALDIAMETER, "");
            FilamentServiceVariables.TryAdd(StaticStrings.OVALITY, "");
            FilamentServiceVariables.TryAdd(StaticStrings.HIGHESTVALUE, "");
            FilamentServiceVariables.TryAdd(StaticStrings.LOWESTVALUE, "");
            FilamentServiceVariables.TryAdd(StaticStrings.FILAMENTNOMINALDIAMETER, "");
            FilamentServiceVariables.TryAdd(StaticStrings.FILAMENTUPPERLIMIT, "");
            FilamentServiceVariables.TryAdd(StaticStrings.FILAMENTLOWERLIMIT, "");
            FilamentServiceVariables.TryAdd(StaticStrings.OUTOFSPECHIGHLIMIT, "");
            FilamentServiceVariables.TryAdd(StaticStrings.OUTOFSPECLOWLIMIT, "");
            FilamentServiceVariables.TryAdd(StaticStrings.OVALITYLIMIT, "");      // empty = disabled
            FilamentServiceVariables.TryAdd(StaticStrings.SHOWOVALITYTRACE, "False"); // chart ovality trace (legend toggle)
            FilamentServiceVariables.TryAdd(StaticStrings.TRAVERSEHOMEOFFSET, "Nan");
            FilamentServiceVariables.TryAdd(StaticStrings.SPOOLWIDTH, "Nan");
            //FilamentServiceVariables.Add("Tolerance", "");
            FilamentServiceVariables.TryAdd(StaticStrings.DURATION, "");
            FilamentServiceVariables.TryAdd(StaticStrings.SPOOLNUMBER, "");
            //FilamentServiceVariables.Add("SpoolRPM", "");
            //FilamentServiceVariables.Add("SpecificGravity", "");
            FilamentServiceVariables.TryAdd(StaticStrings.SPOOLWEIGHTLIMIT, "");
            //FilamentServiceVariables.Add("PullerRPM", "");
            //FilamentServiceVariables.Add("FilamentLength", "");
            //FilamentServiceVariables.Add("Feedrate", "");
            FilamentServiceVariables.TryAdd(StaticStrings.SPOOLWEIGHT, "");
            //FilamentServiceVariables.Add("OutputRate", "");
            //FilamentServiceVariables.Add("RemainingTime", "");
            //FilamentServiceVariables.Add("KeepAlive", "Disconnected");
            //FilamentServiceVariables.Add("DiameterError", "");
            //FilamentServiceVariables.Add("velocity", "0");

            BuildXmlData();
            SetupPlots();

            // No data at all (laser silent): Start/Stop transitions and the QC snapshot still happen (idle timer, 10 Hz).
            _idleTimer = new Timer(_ => IdleTick(), null, 100, 100);

            // Closing the app mid-capture: flush the spool so nothing is lost; its CSV is made at next start.
            AppDomain.CurrentDomain.ProcessExit += (s, e) => { try { _capture?.Complete(); } catch { } };
            // CSVs for spools left behind by a close/crash mid-capture (runs before any new capture exists).
            Task.Run(() => _csvService.RecoverOrphanSpools());
        }

        /// <summary>
        /// Ingest consumer thread, once per batch. Numbers only: capture store writes, X/Y high/low, latest values.
        /// Display strings and DiameterChanged go out at most 50x/s (was once per sample, 8000x/s).
        /// </summary>
        private void SerialService_DiameterSamples(ReadOnlySpan<DiameterSample> samples)
        {
            if (_legacyPlot)
            {
                // Legacy plot storage needs the per-sample string handlers.
                long lx = 0, ly = 0, qx = 0, qy = 0;
                for (int i = 0; i < samples.Length; i++)
                {
                    string text = (samples[i].Raw / 10000.0).ToString("N3");
                    if (samples[i].Axis == 0) { lx++; qx = samples[i].ArrivalQpc; SerialService_X_DiameterChanged(text, null); }
                    else { ly++; qy = samples[i].ArrivalQpc; SerialService_Y_DiameterChanged(text, null); }
                }
                CountSamples(lx, ly, qx, qy);
                return;
            }

            lock (_batchGate) ProcessBatch(samples);
        }

        /// <summary>
        /// Per batch, under _batchGate (uncontended except against the 10 Hz idle timer). Per sample: one plausibility
        /// compare, one stuck compare, then the capture/QC work as before; no allocation, no lock, no string.
        /// </summary>
        private void ProcessBatch(ReadOnlySpan<DiameterSample> samples)
        {
            long now = Stopwatch.GetTimestamp();
            Volatile.Write(ref _lastBatchQpc, now);
            if (_anchorQpc == 0 || now - _anchorQpc >= ReanchorIntervalQpc)
            {
                _anchorOa = DateTime.Now.ToOADate();
                _anchorQpc = now;
            }

            CaptureStore cap = CaptureTransitions(out SpoolQc qc);

            // Per-axis sample counters (sample-rate meter) and last arrival (stale flag): locals in the loop, one store each.
            long nX = 0, nY = 0, lastXQpc = 0, lastYQpc = 0;
            long invX = 0, invY = 0, invXQpc = 0, invYQpc = 0;
            double anchorOa = _anchorOa;
            long anchorQpc = _anchorQpc;
            SignalParams sig = _sig;
            int stuckN = sig.StuckN;
            long maxPair = sig.MaxPairQpc;
            int plLo = _plLo;
            uint plSpan = _plSpan;
            long xT = _xValidQpc, yT = _yValidQpc;
            int lastX = _lastXRaw, lastY = _lastYRaw, xSame = _xSame, ySame = _ySame;
            bool hasX = _hasX, hasY = _hasY;

            int thrUp = _thrUp, thrLo = _thrLo, thrOutUp = _thrOutUp, thrOutLo = _thrOutLo, thrOv = _thrOvRaw;
            for (int i = 0; i < samples.Length; i++)
            {
                DiameterSample s = samples[i];
                int raw = s.Raw;
                long t = s.ArrivalQpc;
                // Plausibility gate (zero, negative, outside the band around nominal): not displayed, not stored, not in QC.
                if (!LaserSignalOptions.IsPlausible(raw, plLo, plSpan))
                {
                    if (s.Axis == 0) { invX++; invXQpc = t; } else { invY++; invYQpc = t; }
                    qc?.AddInvalid(s.Axis);
                    continue;
                }
                if (s.Axis == 0)
                {
                    nX++; lastXQpc = t;
                    // Frozen axis: the same raw value over and over (stuck threshold samples in a row).
                    bool stuck = LaserSignalOptions.StuckStep(raw, ref lastX, ref hasX, ref xSame, stuckN);
                    // Spool file / charts: what the gauge sent, frozen values included (a flat line is visible as such).
                    if (cap != null) cap.Add(0, anchorOa + (t - anchorQpc) * OaPerQpcTick, raw * 0.0001);
                    if (stuck) { qc?.AddStuck(0, t); continue; }
                    xT = t;
                    if (raw >= thrUp || raw <= thrLo)
                    {
                        if (raw >= thrOutUp || raw <= thrOutLo) _outUntil[0] = t + SpecHoldQpc;
                        else _cautionUntil[0] = t + SpecHoldQpc;
                    }
                    if (cap != null)
                    {
                        if (!_hasHlRaw) { _hiRaw = _loRaw = raw; _hasHlRaw = true; _hlDirty = true; }
                        else if (raw > _hiRaw) { _hiRaw = raw; _hlDirty = true; }
                        else if (raw < _loRaw) { _loRaw = raw; _hlDirty = true; }
                        qc.AddX(raw, t);
                    }
                }
                else
                {
                    nY++; lastYQpc = t;
                    bool stuck = LaserSignalOptions.StuckStep(raw, ref lastY, ref hasY, ref ySame, stuckN);
                    if (cap != null) cap.Add(1, anchorOa + (t - anchorQpc) * OaPerQpcTick, raw * 0.0001);
                    if (stuck) { qc?.AddStuck(1, t); continue; }
                    yT = t;
                    if (raw >= thrUp || raw <= thrLo)
                    {
                        if (raw >= thrOutUp || raw <= thrOutLo) _outUntil[1] = t + SpecHoldQpc;
                        else _cautionUntil[1] = t + SpecHoldQpc;
                    }
                    // Live ovality: only against a recent, non-frozen X (xT stops advancing while X is frozen or silent).
                    if (xT != 0 && t - xT <= maxPair)
                    {
                        int ov = lastX - raw;
                        if (ov < 0) ov = -ov;
                        if (ov >= thrOv) _ovOutUntil = t + SpecHoldQpc;
                    }
                    if (cap != null)
                    {
                        // Spool highest/lowest cover both axes (same as the QC status and the sidecar).
                        if (!_hasHlRaw) { _hiRaw = _loRaw = raw; _hasHlRaw = true; _hlDirty = true; }
                        else if (raw > _hiRaw) { _hiRaw = raw; _hlDirty = true; }
                        else if (raw < _loRaw) { _loRaw = raw; _hlDirty = true; }
                        qc.AddY(raw, t);
                    }
                }
            }

            _lastXRaw = lastX; _lastYRaw = lastY; _hasX = hasX; _hasY = hasY; _xSame = xSame; _ySame = ySame;
            Volatile.Write(ref _xValidQpc, xT); Volatile.Write(ref _yValidQpc, yT);
            Volatile.Write(ref _xStuck, xSame >= stuckN ? 1 : 0); Volatile.Write(ref _yStuck, ySame >= stuckN ? 1 : 0);
            if (invX != 0) { Volatile.Write(ref _xInvalid, _xInvalid + invX); Volatile.Write(ref _xInvalidQpc, invXQpc); }
            if (invY != 0) { Volatile.Write(ref _yInvalid, _yInvalid + invY); Volatile.Write(ref _yInvalidQpc, invYQpc); }
            CountSamples(nX, nY, lastXQpc, lastYQpc);

            if (now - _lastPublishQpc >= PublishIntervalQpc)
            {
                _lastPublishQpc = now;
                Volatile.Write(ref _xSpecLevel, now < _outUntil[0] ? 2 : now < _cautionUntil[0] ? 1 : 0);
                Volatile.Write(ref _ySpecLevel, now < _outUntil[1] ? 2 : now < _cautionUntil[1] ? 1 : 0);
                Volatile.Write(ref _ovSpecLevel, now < _ovOutUntil ? 2 : 0);
                RefreshSpecThresholds();
                if (qc != null) Volatile.Write(ref _qcSnapshot, qc.Snapshot(now));
                PublishLatest(cap != null, now);
            }
        }

        /// <summary>
        /// Capture Start/Stop bookkeeping shared by the batch handler and the idle timer (under _batchGate): QC reset at
        /// Start, final QC snapshot (at the Stop time) after Stop. Returns the store to write to (null when not capturing).
        /// </summary>
        private CaptureStore CaptureTransitions(out SpoolQc qc)
        {
            if (_hlReset)
            {
                _hlReset = false;
                _hasHlRaw = false;           // highest/lowest from this spool's valid samples only
                RefreshSpecThresholds();
                _qc.Reset(_captureStartQpc);
                Volatile.Write(ref _qcSnapshot, SpoolQcSnapshot.Empty);
            }

            CaptureStore cap = captureStarted ? _capture : null;
            qc = cap != null ? _qc : null;
            if (qc == null && _qcFeeding)
            {
                // Capture just stopped: final snapshot of the finished spool, evaluated at the Stop time.
                _qcFeeding = false;
                SpoolQcSnapshot fin = _qc.Snapshot(_captureStopQpc != 0 ? _captureStopQpc : Stopwatch.GetTimestamp());
                Volatile.Write(ref _qcSnapshot, fin);
                Volatile.Write(ref _qcFinal, fin);
                Interlocked.Increment(ref _qcFinalSeq);          // the Stop task's spool CSV sidecar takes _qcFinal
            }
            _qcFeeding = qc != null;
            return cap;
        }

        /// <summary>
        /// Idle timer (thread pool, 10 Hz): when no batch has arrived for 100 ms, runs the Start/Stop transitions and keeps
        /// the live QC snapshot (open gap, coverage) current, so a silent laser neither shows the previous spool nor loses
        /// the final QC of a spool. Never throws.
        /// </summary>
        private void IdleTick()
        {
            try
            {
                if (_legacyPlot) return;
                long now = Stopwatch.GetTimestamp();
                if (now - Volatile.Read(ref _lastBatchQpc) < IdleAfterQpc) return;
                if (!Monitor.TryEnter(_batchGate)) return;
                try
                {
                    if (now - Volatile.Read(ref _lastBatchQpc) < IdleAfterQpc) return;
                    RefreshSpecThresholds();
                    CaptureTransitions(out SpoolQc qc);
                    if (qc != null) Volatile.Write(ref _qcSnapshot, qc.Snapshot(now));
                }
                finally { Monitor.Exit(_batchGate); }
            }
            catch (Exception ex)
            {
                LogRateLimited("filament idle tick: " + ex.Message);
            }
        }

        private long _lastErrLogMs = long.MinValue / 2;
        private int _suppressedErrs;

        /// <summary>At most one log line per 5 s (plus how many were suppressed); never throws.</summary>
        private void LogRateLimited(string message)
        {
            try
            {
                long ms = Environment.TickCount64;
                if (ms - Volatile.Read(ref _lastErrLogMs) < 5000) { Interlocked.Increment(ref _suppressedErrs); return; }
                Volatile.Write(ref _lastErrLogMs, ms);
                int sup = Interlocked.Exchange(ref _suppressedErrs, 0);
                _fileService?.AppendLog(message + (sup > 0 ? " (" + sup + " similar suppressed)" : ""));
            }
            catch { }
        }

        // Single writer (ingest consumer thread); readers use Volatile.Read (64-bit loads are atomic on x64).
        private long _xSamples, _ySamples, _xLastQpc, _yLastQpc;
        // ~1 s without a sample = stale axis for the sample-rate meter (rate needs a window of data). The live display uses
        // the shorter LaserSignal StaleAfter (default 250 ms) on the last *valid* sample: LastValidSampleQpc.
        private static readonly long StaleAfterQpc = Stopwatch.Frequency;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void CountSamples(long nX, long nY, long lastXQpc, long lastYQpc)
        {
            if (nX != 0) { Volatile.Write(ref _xSamples, _xSamples + nX); Volatile.Write(ref _xLastQpc, lastXQpc); }
            if (nY != 0) { Volatile.Write(ref _ySamples, _ySamples + nY); Volatile.Write(ref _yLastQpc, lastYQpc); }
        }

        public long XSampleCount => Volatile.Read(ref _xSamples);
        public long YSampleCount => Volatile.Read(ref _ySamples);

        public bool IsAxisStale(int axis)
        {
            long last = axis == 0 ? Volatile.Read(ref _xLastQpc) : axis == 1 ? Volatile.Read(ref _yLastQpc) : 0;
            return last == 0 || Stopwatch.GetTimestamp() - last > StaleAfterQpc;
        }

        /// <summary>Re-parses the limit strings only when one of them was replaced (settings change).</summary>
        private void RefreshSpecThresholds()
        {
            var vars = FilamentServiceVariables;
            vars.TryGetValue(StaticStrings.FILAMENTUPPERLIMIT, out string up); vars.TryGetValue(StaticStrings.FILAMENTLOWERLIMIT, out string lo);
            vars.TryGetValue(StaticStrings.OUTOFSPECHIGHLIMIT, out string oh); vars.TryGetValue(StaticStrings.OUTOFSPECLOWLIMIT, out string ol);
            vars.TryGetValue(StaticStrings.OVALITYLIMIT, out string ov);
            vars.TryGetValue(StaticStrings.FILAMENTNOMINALDIAMETER, out string nom);
            SignalParams sig = _sig;
            if (!ReferenceEquals(nom, _thrSNom) || !ReferenceEquals(sig, _thrSig))
            {
                // Plausible band (precomputed: the per-sample gate is one unsigned compare) and the QC pairing/gap thresholds.
                _thrSNom = nom; _thrSig = sig;
                double n = double.TryParse(nom, out double nv) ? nv : double.NaN;
                sig.Options.PlausibleRawBand(n, out int plLo, out int plHi);
                _plLo = plLo; _plSpan = (uint)(plHi - plLo);
                _qc.SetSignalThresholds(sig.MaxPairQpc, sig.GapQpc);
            }
            if (ReferenceEquals(up, _thrSUp) && ReferenceEquals(lo, _thrSLo) && ReferenceEquals(oh, _thrSOosHi) && ReferenceEquals(ol, _thrSOosLo)
                && ReferenceEquals(ov, _thrSOv)) return;
            _thrSUp = up; _thrSLo = lo; _thrSOosHi = oh; _thrSOosLo = ol; _thrSOv = ov;

            SpecThresholds(up, lo, oh, ol, out double u, out double l, out double outU, out double outL);
            _thrUp = double.IsNaN(u) ? int.MaxValue : (int)Math.Round(u * 10000.0);
            _thrLo = double.IsNaN(l) ? int.MinValue : (int)Math.Round(l * 10000.0);
            _thrOutUp = double.IsNaN(outU) ? int.MaxValue : (int)Math.Round(outU * 10000.0);
            _thrOutLo = double.IsNaN(outL) ? int.MinValue : (int)Math.Round(outL * 10000.0);
            double ovLim = OvalityLimit(ov);
            _thrOvRaw = double.IsNaN(ovLim) ? int.MaxValue : (int)Math.Round(ovLim * 10000.0);
            _qc.SetThresholds(u, l, outU, outL, ovLim);
        }

        /// <summary>Ovality limit in mm from the setting string; NaN (disabled) when empty, unparsable or &lt;= 0.</summary>
        public static double OvalityLimit(string setting)
            => double.TryParse(setting, out double v) && v > 0 ? v : double.NaN;

        /// <summary>Capture stopped: one QC summary line in the app log (after the consumer has published the final snapshot).</summary>
        private void LogQcSummary(string spoolNumber)
        {
            if (_fileService == null || _legacyPlot) return;
            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(250).ConfigureAwait(false);
                    SpoolQcSnapshot snap = QcSnapshot;
                    if (snap.HasData || snap.ElapsedSeconds > 0) _fileService.AppendLog("spool " + spoolNumber + " QC: " + snap.ToLogString());
                }
                catch { }
            });
        }

        /// <summary>
        /// Upper/lower (caution, red graph lines) and the out-of-spec (reject) thresholds. An OOS limit only counts when it
        /// lies outside its upper/lower limit; otherwise out of spec starts at the upper/lower limit. NaN = not set.
        /// </summary>
        public static void SpecThresholds(string upper, string lower, string oosHigh, string oosLow,
                                          out double up, out double lo, out double outUp, out double outLo)
        {
            up = double.TryParse(upper, out double u) ? u : double.NaN;
            lo = double.TryParse(lower, out double l) ? l : double.NaN;
            outUp = double.TryParse(oosHigh, out double oh) && !double.IsNaN(up) && oh > up ? oh : up;
            outLo = double.TryParse(oosLow, out double ol) && !double.IsNaN(lo) && ol < lo ? ol : lo;
        }

        private void PublishLatest(bool capturing, long now)
        {
            // Values below come from valid samples only (the gate drops implausible ones before they reach _lastX/YRaw).
            string x = null;
            if (_hasX && _lastXRaw != _pubXRaw)
            {
                _pubXRaw = _lastXRaw;
                x = (_lastXRaw / 10000.0).ToString("N3");
                FilamentServiceVariables[StaticStrings.X_ACTUALDIAMETER] = x;
            }
            if (_hasY && _lastYRaw != _pubYRaw)
            {
                _pubYRaw = _lastYRaw;
                FilamentServiceVariables[StaticStrings.Y_ACTUALDIAMETER] = (_lastYRaw / 10000.0).ToString("N3");
            }
            // Ovality only from a live pair: both axes valid (not frozen), arrived within MaxPairAge of each other and
            // within StaleAfter of now. Otherwise "" (the display shows "—"), never |live - frozen|.
            SignalParams sig = _sig;
            long xT = _xValidQpc, yT = _yValidQpc;
            bool pair = _hasX && _hasY && xT != 0 && yT != 0 && _xStuck == 0 && _yStuck == 0
                        && Math.Abs(xT - yT) <= sig.MaxPairQpc && now - Math.Min(xT, yT) <= sig.StaleQpc;
            if (pair)
            {
                int ov = _lastXRaw - _lastYRaw;
                if (ov < 0) ov = -ov;
                if (ov != _pubOvRaw)
                {
                    _pubOvRaw = ov;
                    FilamentServiceVariables[StaticStrings.OVALITY] = (ov / 10000.0).ToString("N3");
                }
            }
            else if (_pubOvRaw != -1)
            {
                _pubOvRaw = -1;
                FilamentServiceVariables[StaticStrings.OVALITY] = "";
            }
            if (capturing && _hlDirty)
            {
                _hlDirty = false;
                _highest = _hiRaw / 10000.0;
                _lowest = _loRaw / 10000.0;
                FilamentServiceVariables[StaticStrings.HIGHESTVALUE] = _highest.ToString("N3");
                FilamentServiceVariables[StaticStrings.LOWESTVALUE] = _lowest.ToString("N3");
                FilamentServiceVariables["Tolerance"] = ((_highest - _lowest) / 2).ToString("0.000");
            }
            DiameterChanged?.Invoke(x ?? FilamentServiceVariables[StaticStrings.X_ACTUALDIAMETER], EventArgs.Empty);
        }

        private void _serialService_GeneralDataChanged(object sender, EventArgs e)
        {
            SerialCommand command = (SerialCommand)sender;

            FilamentServiceVariables[command.Command] = command.Value;

            PropertyChanged?.Invoke(command, new PropertyChangedEventArgs(command.Command));

            if (command.Command == "LoggerMotionState" && command.Value == "Start" && !captureStarted)
            {
                //captureStarted = true;
            }

            ////Expression set (faster than reflection)
            //Type type = this.GetType();
            //PropertyInfo propertyInfo = type.GetProperty(command.Command);
            //ParameterExpression instanceParam = Expression.Parameter(type);
            //ParameterExpression argumentParam = Expression.Parameter(typeof(Object));

            //if (propertyInfo != null)
            //{
            //    Action<FilamentService, Object> expression = Expression.Lambda<Action<FilamentService, Object>>(
            //       Expression.Call(instanceParam, propertyInfo.GetSetMethod(), Expression.Convert(argumentParam, propertyInfo.PropertyType)),
            //       instanceParam, argumentParam
            //     ).Compile();
            //    expression(this, command.Value);
            //}
        }

        private void SetupPlots()
        {
            if(FilamentServiceVariables[StaticStrings.FILAMENTUPPERLIMIT] == string.Empty)
                FilamentServiceVariables[StaticStrings.FILAMENTUPPERLIMIT] = "1.80";
            if (FilamentServiceVariables[StaticStrings.FILAMENTLOWERLIMIT] == string.Empty)
                FilamentServiceVariables[StaticStrings.FILAMENTLOWERLIMIT] = "1.70";
            if (FilamentServiceVariables[StaticStrings.FILAMENTNOMINALDIAMETER] == string.Empty)
                FilamentServiceVariables[StaticStrings.FILAMENTNOMINALDIAMETER] = "1.75";

            ZedGraphPlotModel.CreatePlots(FilamentServiceVariables[StaticStrings.FILAMENTUPPERLIMIT], FilamentServiceVariables[StaticStrings.FILAMENTNOMINALDIAMETER], FilamentServiceVariables[StaticStrings.FILAMENTLOWERLIMIT]);
            ZedGraphPlotModel.GetPlot("HistoricalModel").ZedGraph.GraphPane.XAxis.Scale.Min = new ZedGraph.XDate(DateTime.Now.AddMilliseconds(-100));

            //ZedGraphPlotModel.CreatePlots(UpperLimit, NominalDiameter, LowerLimit);
            //ZedGraphPlotModel.GetPlot("HistoricalModel").ZedGraph.GraphPane.XAxis.Scale.Min = new ZedGraph.XDate(DateTime.Now.AddMilliseconds(-100));

        }

        private void SerialService_X_DiameterChanged(object sender, EventArgs e)
        {
            //ActualDiameter = sender.ToString();

            double newDiameter = (double)Convert.ChangeType(sender, typeof(double));

            FilamentServiceVariables[StaticStrings.X_ACTUALDIAMETER] = sender.ToString();

            if (captureStarted && !_legacyPlot)
            {
                _capture?.Add(0, DateTime.Now.ToOADate(), newDiameter);
                DiameterChanged?.Invoke(sender, e);
                UpdateHighsAndLows(newDiameter, sender);
                return;
            }

            if (captureStarted)
            {
                ZedGraphPlotModel.GetPlots().ForEach(x => x.AddDataPointX(FilamentServiceVariables[StaticStrings.X_ACTUALDIAMETER]));
                //Parallel.ForEach(ZedGraphPlotModel.GetPlots(), zedGraphUserControl =>
                //{
                //    zedGraphUserControl.AddDataPointX(FilamentServiceVariables[StaticStrings.X_ACTUALDIAMETER]);
                //});
            }
                //ZedGraphPlotModel.GetPlots().Select(x => { x.AddDataPoint(FilamentServiceVariables[StaticStrings.ACTUALDIAMETER]); return x; }).ToList();

            DiameterChanged?.Invoke(sender, e);

            if (captureStarted)
                UpdateHighsAndLows();
        }

        private void SerialService_Y_DiameterChanged(object sender, EventArgs e)
        {
            //ActualDiameter = sender.ToString();

            double newDiameter = (double)Convert.ChangeType(sender, typeof(double));

            FilamentServiceVariables[StaticStrings.Y_ACTUALDIAMETER] = sender.ToString();

            if (captureStarted && !_legacyPlot)
            {
                // Highs/lows cover X and Y (matches the batch path and the QC status).
                _capture?.Add(1, DateTime.Now.ToOADate(), newDiameter);
                DiameterChanged?.Invoke(sender, e);
                UpdateHighsAndLows(newDiameter, sender);
                return;
            }

            if (captureStarted)
            {
                ZedGraphPlotModel.GetPlots().ForEach(x => x.AddDataPointY(FilamentServiceVariables[StaticStrings.Y_ACTUALDIAMETER]));
                //Parallel.ForEach(ZedGraphPlotModel.GetPlots(), zedGraphUserControl =>
                //{
                //    zedGraphUserControl.AddDataPointY(FilamentServiceVariables[StaticStrings.Y_ACTUALDIAMETER]);
                //});
            }
            //ZedGraphPlotModel.GetPlots().Select(x => { x.AddDataPoint(FilamentServiceVariables[StaticStrings.ACTUALDIAMETER]); return x; }).ToList();

            DiameterChanged?.Invoke(sender, e);

            if (captureStarted)
                UpdateHighsAndLows();
        }

        /// <summary>
        /// Capture-mode highs/lows: double compares per sample; the dictionary strings are only rewritten when
        /// a new high or low appears (legacy parsed three strings and formatted Tolerance on every sample).
        /// </summary>
        private void UpdateHighsAndLows(double x, object text)
        {
            bool changed = false;
            if (!_hasHighLow) { _highest = _lowest = x; _hasHighLow = true; changed = true; }
            if (x > _highest) { _highest = x; changed = true; }
            if (x < _lowest) { _lowest = x; changed = true; }
            if (!changed) return;

            string s = text.ToString();
            if (_highest == x) FilamentServiceVariables[StaticStrings.HIGHESTVALUE] = s;
            if (_lowest == x) FilamentServiceVariables[StaticStrings.LOWESTVALUE] = s;
            FilamentServiceVariables["Tolerance"] = ((_highest - _lowest) / 2).ToString("0.000");
        }

        private void UpdateHighsAndLows()
        {
            string X_actualDiameter = FilamentServiceVariables[StaticStrings.X_ACTUALDIAMETER];
            string highestValue = FilamentServiceVariables[StaticStrings.HIGHESTVALUE];
            string lowestValue = FilamentServiceVariables[StaticStrings.LOWESTVALUE];
            FilamentServiceVariables[StaticStrings.HIGHESTVALUE] = highestValue == null ? X_actualDiameter : highestValue.GetDouble() < X_actualDiameter.GetDouble() ? X_actualDiameter : highestValue;
            FilamentServiceVariables[StaticStrings.LOWESTVALUE] = lowestValue == null ? X_actualDiameter : lowestValue.GetDouble() > X_actualDiameter.GetDouble() ? X_actualDiameter : lowestValue;
            FilamentServiceVariables["Tolerance"] = ((highestValue.GetDouble() - lowestValue.GetDouble()) / 2).ToString("0.000");
        }

        private void UpdatePlots()
        {
            var zedGraphPlotModel = ZedGraphPlotModel.GetPlots();

            if (zedGraphPlotModel != null)
                zedGraphPlotModel.Select(x =>
                {
                    x.UpperLimitDiameter = FilamentServiceVariables[StaticStrings.FILAMENTUPPERLIMIT];
                    x.NominalDiameter = FilamentServiceVariables[StaticStrings.FILAMENTNOMINALDIAMETER];
                    x.LowerLimitDiameter = FilamentServiceVariables[StaticStrings.FILAMENTLOWERLIMIT];
                    return x;
                }).ToList();
        }

        private void BuildXmlData()
        {
            foreach (KeyValuePair<string, string> kvp in FilamentServiceVariables.ToList())
            {
                if (!_xmlService.XmlSettings.ContainsKey("filamentData." + kvp.Key))
                {
                    _xmlService.XmlSettings.Add("filamentData." + kvp.Key.ToString(), kvp.Value.ToString());
                }

                FilamentServiceVariables[kvp.Key] = _xmlService.XmlSettings["filamentData." + kvp.Key];
                if (kvp.Key == "DiameterError")
                    FilamentServiceVariables[kvp.Key] = "";
            }
            SaveXmlData();
        }

        public void SaveXmlData()
        {
            // Also called off the UI thread (spool stop); XmlSettings is a plain Dictionary.
            lock (_xmlSaveLock)
            {
                foreach (KeyValuePair<string, string> kvp in FilamentServiceVariables.ToList())
                {
                    _xmlService.XmlSettings["filamentData." + kvp.Key] = kvp.Value;
                }
                UpdatePlots();

                _xmlService.SaveSettings();
            }
        }
        private readonly object _xmlSaveLock = new object();

        /// <summary>
        /// Capture stopped: persist the finished spool's Highest/Lowest/Tolerance/Duration ("Last spool" after a
        /// restart). Off the UI thread; waits up to 0.5 s for the consumer's final batch (same as the QC sidecar).
        /// After stop the consumer no longer changes _hiRaw/_loRaw, so they hold the spool's final X/Y extremes.
        /// </summary>
        private void PersistFinishedSpool(int seq, TimeSpan duration)
        {
            bool legacy = _legacyPlot;
            Task.Run(async () =>
            {
                try
                {
                    if (!legacy)
                    {
                        for (int i = 0; i < 10 && Volatile.Read(ref _qcFinalSeq) == seq; i++)
                            await Task.Delay(50).ConfigureAwait(false);
                        Thread.MemoryBarrier();
                        if (_hasHlRaw)
                        {
                            double hi = _hiRaw / 10000.0, lo = _loRaw / 10000.0;
                            FilamentServiceVariables[StaticStrings.HIGHESTVALUE] = hi.ToString("N3");
                            FilamentServiceVariables[StaticStrings.LOWESTVALUE] = lo.ToString("N3");
                            FilamentServiceVariables["Tolerance"] = ((hi - lo) / 2).ToString("0.000");
                        }
                    }
                    FilamentServiceVariables[StaticStrings.DURATION] = duration.Hours.ToString("0") + ":" +
                                                                       duration.Minutes.ToString("0#") + ":" +
                                                                       duration.Seconds.ToString("0#");
                    SaveXmlData();
                }
                catch { }
            });
        }

        private void SetupStopwatch()
        {
            DurationClock.Reset();
            DurationClock.Start();


            Task.Factory.StartNew(() =>
            {
                while (DurationClock.IsRunning)
                {



                    FilamentServiceVariables[StaticStrings.DURATION] = DurationClock.Elapsed.Hours.ToString("0") + ":" +
                                                          DurationClock.Elapsed.Minutes.ToString("0#") + ":" +
                                                          DurationClock.Elapsed.Seconds.ToString("0#");

                    double actSpoolWeight = 0.0;
                    double.TryParse(FilamentServiceVariables[StaticStrings.SPOOLWEIGHT], out actSpoolWeight);
                    double spoolWeightLimit = 0;
                    double.TryParse(FilamentServiceVariables[StaticStrings.SPOOLWEIGHTLIMIT], out spoolWeightLimit);


                    double timePerWeight = (DurationClock.ElapsedMilliseconds / actSpoolWeight) * spoolWeightLimit;


                    if (previousWeight != actSpoolWeight)
                    {
                        if (actSpoolWeight > 0 && timePerWeight != double.NaN && timePerWeight > 0 && DurationClock.ElapsedMilliseconds >= 15000)
                        {
                            TimeSpan remainingTime = TimeSpan.Zero;
                            remainingTime = TimeSpan.FromMilliseconds(timePerWeight);
                            remainingTime = TimeSpan.FromMilliseconds(remainingTime.TotalMilliseconds - DurationClock.ElapsedMilliseconds);

                            if (remainingTime.TotalMilliseconds > 0)
                            {
                                FilamentServiceVariables["RemainingTime"] = remainingTime.Hours.ToString("0") + ":" +
                                                                      remainingTime.Minutes.ToString("0#") + ":" +
                                                                     remainingTime.Seconds.ToString("0#");
                            }
                            else
                            {
                                FilamentServiceVariables["RemainingTime"] = "0:00:00";
                            }
                            previousWeight = actSpoolWeight;
                        }
                    }

                    if (DurationClock.ElapsedMilliseconds < 15000)
                    {
                        FilamentServiceVariables["RemainingTime"] = "Stabilizing";
                    }

                    StopWatchedTimeChanged?.Invoke(DurationClock, new EventArgs());

                    System.Threading.Thread.Sleep(500);
                }

            });
        }


        public void SaveHistoricalData(HashSet<DataListXY> dataPoints)
        {

            //_csvService.SaveSettings(dataPoints, FilamentServiceVariables[StaticStrings.SPOOLNUMBER], FilamentServiceVariables["Description"]);
            _csvService.SaveSettings(dataPoints, FilamentServiceVariables[StaticStrings.SPOOLNUMBER], "");
        }
    }

}
