using System;
using System.Diagnostics;
using System.Threading;
using ExtrusionUI.Perf.Common;

namespace ExtrusionUI.PerfHarness
{
    /// <summary>
    /// Latency probes. Sample k of an axis was scheduled by the generator at T0 + k/rate (same-machine
    /// QPC), so latency = now - schedule(k) without stamping individual frames. Valid as long as no
    /// frame is dropped (checksum errors would shift k; the harness warns when they occur).
    ///
    /// Handler order on SerialService.X_DiameterChanged after capture start:
    ///   [Arrived] -> FilamentService (plots + highs/lows + DiameterChanged -> view) -> [Processed]
    /// </summary>
    internal sealed class Probes
    {
        private long _t0;
        private double _ticksPerSample;
        private volatile bool _scheduleKnown;

        private long _arrivedX, _arrivedY, _processedX, _processedY;
        private long _curX, _curY;               // index of sample currently in the handler chain
        private long _abortBaseX = -1, _abortBaseY = -1;

        // Per-interval histograms (swapped by the sampler) + whole-run histograms.
        public readonly LatencyHistogram ParseIntervalX = new(), ParseTotalX = new();
        public readonly LatencyHistogram ProcessedInterval = new(), ProcessedTotal = new();
        public readonly LatencyHistogram DisplayInterval = new(), DisplayTotal = new();
        public readonly LatencyHistogram DispatcherLagInterval = new(), DispatcherLagTotal = new();
        public readonly LatencyHistogram RealtimeRender = new(), HistoricalRender = new();
        public readonly LatencyHistogram UiFrameInterval = new(), UiFrameTotal = new();

        public long RenderExceptions;
        public long Rendered;

        public bool ScheduleKnown => _scheduleKnown;
        public long ArrivedX => Interlocked.Read(ref _arrivedX);
        public long ArrivedY => Interlocked.Read(ref _arrivedY);
        public long ProcessedX => Interlocked.Read(ref _processedX);
        public long ProcessedY => Interlocked.Read(ref _processedY);
        public long LastIndexX => Interlocked.Read(ref _curX);
        public int RateHz { get; private set; }
        public int Axes { get; private set; }

        public void SetSchedule(long t0Qpc, int rateHz, int axes, long qpcFrequency)
        {
            if (qpcFrequency != Stopwatch.Frequency)
                Console.WriteLine("WARNING: generator QPC frequency differs - latency numbers invalid");
            _t0 = t0Qpc;
            _ticksPerSample = Stopwatch.Frequency / (double)rateHz;
            RateHz = rateHz;
            Axes = axes;
            _scheduleKnown = true;
        }

        public long ScheduledQpc(long index) => _t0 + (long)(index * _ticksPerSample);

        public long ExpectedSamples(long nowQpc) =>
            _scheduleKnown && nowQpc >= _t0 ? (long)((nowQpc - _t0) / _ticksPerSample) + 1 : 0;

        public static long Micros(long qpcTicks) => qpcTicks * 1_000_000 / Stopwatch.Frequency;

        public void ArrivedXHandler(object sender, EventArgs e)
        {
            long idx = Interlocked.Increment(ref _arrivedX) - 1;
            Interlocked.Exchange(ref _curX, idx);
            if (!_scheduleKnown) return;
            long us = Micros(Stopwatch.GetTimestamp() - ScheduledQpc(idx));
            ParseIntervalX.Record(us);
            ParseTotalX.Record(us);
        }

        public void ArrivedYHandler(object sender, EventArgs e)
        {
            long idx = Interlocked.Increment(ref _arrivedY) - 1;
            Interlocked.Exchange(ref _curY, idx);
        }

        public void ProcessedXHandler(object sender, EventArgs e)
        {
            Interlocked.Increment(ref _processedX);
            if (!_scheduleKnown) return;
            long us = Micros(Stopwatch.GetTimestamp() - ScheduledQpc(Interlocked.Read(ref _curX)));
            ProcessedInterval.Record(us);
            ProcessedTotal.Record(us);
        }

        public void ProcessedYHandler(object sender, EventArgs e) => Interlocked.Increment(ref _processedY);

        /// <summary>Call right after attaching the Processed handlers.</summary>
        public void MarkCaptureStart()
        {
            Interlocked.Exchange(ref _abortBaseX, ArrivedX - ProcessedX);
            Interlocked.Exchange(ref _abortBaseY, ArrivedY - ProcessedY);
        }

        /// <summary>
        /// Samples whose handler chain threw (SerialService.d1/d2 swallow the exception, so later
        /// handlers - and the plot / highs-lows work - silently never ran for that sample).
        /// </summary>
        public long AbortedSinceCapture =>
            // Counters are read while the reader thread updates them: one sample in flight can read as -1.
            _abortBaseX < 0 ? 0 : Math.Max(0, (ArrivedX - ProcessedX - _abortBaseX) + (ArrivedY - ProcessedY - _abortBaseY));

        public void RecordDisplay(long postQpc, long sampleIndex)
        {
            long now = Stopwatch.GetTimestamp();
            long lag = Micros(now - postQpc);
            DispatcherLagInterval.Record(lag);
            DispatcherLagTotal.Record(lag);
            if (_scheduleKnown)
            {
                long us = Micros(now - ScheduledQpc(sampleIndex));
                DisplayInterval.Record(us);
                DisplayTotal.Record(us);
            }
        }
    }
}
