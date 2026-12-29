using System;

namespace ExtrusionUI.Infrastructure.LineSpeed
{
    /// <summary>Result of <see cref="LineSpeedEstimator.Evaluate"/>. Plain struct, no allocation.</summary>
    public readonly struct LineSpeedEstimate
    {
        public LineSpeedEstimate(bool hasSpeed, double speed, double uncertainty, bool lowConfidence, bool stopped,
                                 int changesInWindow, double resolution, double secondsSinceChange)
        {
            HasSpeed = hasSpeed;
            MetresPerMinute = speed;
            Uncertainty = uncertainty;
            LowConfidence = lowConfidence;
            Stopped = stopped;
            ChangesInWindow = changesInWindow;
            Resolution = resolution;
            SecondsSinceChange = secondsSinceChange;
        }

        /// <summary>False until two length changes have been seen (and after a reset); <see cref="Stopped"/> may still be true.</summary>
        public bool HasSpeed { get; }

        /// <summary>m/min (length units per minute). 0 when <see cref="Stopped"/>; NaN when unknown.</summary>
        public double MetresPerMinute { get; }

        /// <summary>± m/min from the read timing (each change is only known to within one read interval).</summary>
        public double Uncertainty { get; }

        /// <summary>Fewer than 3 changes in the window, or decaying because no change came when one was due.</summary>
        public bool LowConfidence { get; }

        /// <summary>No length change for longer than the stop timeout (or 3 expected change intervals, if longer).</summary>
        public bool Stopped { get; }

        public int ChangesInWindow { get; }

        /// <summary>Length per change used for the decay/stop logic (hint, else the smallest step seen). NaN if unknown.</summary>
        public double Resolution { get; }

        public double SecondsSinceChange { get; }
    }

    /// <summary>
    /// Line speed from a coarse length counter that is polled (the PLC adds one wheel length per pulse; with 1 m per
    /// pulse at 100 m/min the value changes only every 0.6 s, slower than it is read).
    ///
    /// Counting changes in a fixed window would be off by up to one step per window (±6 m/min for 1 m in 10 s). Instead
    /// the time of every change is estimated (midpoint between the read that saw the old value and the read that saw the
    /// new one) and speed = Δlength / Δt between the first and last change inside the sliding window. The error then comes
    /// only from the read timing: about ± read interval / window (±2.5 % at 250 ms and 10 s, typically much less).
    ///
    /// A decrease (end-of-spool reset, operator reset), a jump faster than the plausible maximum or a long gap between
    /// reads restarts the window. When no change arrives although one was due, the speed is capped at
    /// resolution / time-since-last-change (it cannot be faster than that, or a change would have been seen), so it
    /// decays toward 0 and is reported as stopped after the stop timeout.
    ///
    /// Single-threaded (the reader thread owns it); no allocation after construction.
    /// </summary>
    public sealed class LineSpeedEstimator
    {
        private const int Capacity = 1024;
        private readonly double[] _t = new double[Capacity];
        private readonly double[] _len = new double[Capacity];
        private readonly double[] _bracket = new double[Capacity];
        private int _head, _count;      // ring: oldest at _head

        private readonly double _window, _stopTimeout, _maxSpeed, _maxBracket;

        private bool _hasLast;
        private double _lastLen, _lastReadT, _lastChangeT, _minStep = double.NaN;
        private double _held = double.NaN, _heldUntil = double.NegativeInfinity;

        public LineSpeedEstimator(double windowSeconds, double stopTimeoutSeconds, double maxMetresPerMinute, double maxReadGapSeconds)
        {
            _window = windowSeconds > 0 && !double.IsInfinity(windowSeconds) ? windowSeconds : 10;
            _stopTimeout = stopTimeoutSeconds > 0 && !double.IsInfinity(stopTimeoutSeconds) ? stopTimeoutSeconds : 5;
            _maxSpeed = maxMetresPerMinute > 0 && !double.IsInfinity(maxMetresPerMinute) ? maxMetresPerMinute : double.MaxValue;
            _maxBracket = maxReadGapSeconds > 0 ? maxReadGapSeconds : 2;
        }

        public double WindowSeconds => _window;

        /// <summary>Total length changes accepted since construction.</summary>
        public long Changes { get; private set; }

        /// <summary>Window restarts (decreases, implausible jumps, read gaps).</summary>
        public long Restarts { get; private set; }

        /// <summary>Readings ignored (NaN, infinite, absurd magnitude).</summary>
        public long Invalid { get; private set; }

        public double LastLength => _hasLast ? _lastLen : double.NaN;

        /// <summary>Forgets everything (e.g. new connection, options changed).</summary>
        public void Reset()
        {
            _head = _count = 0;
            _hasLast = false;
            _minStep = double.NaN;
            _held = double.NaN;
            _heldUntil = double.NegativeInfinity;
        }

        /// <summary>
        /// One successful read: <paramref name="t"/> = monotonic time in seconds of the read, <paramref name="length"/> =
        /// counter value in metres.
        /// </summary>
        public void Feed(double t, double length)
        {
            if (double.IsNaN(length) || double.IsInfinity(length) || Math.Abs(length) > 1e12 || double.IsNaN(t))
            {
                Invalid++;
                return;
            }
            if (!_hasLast)
            {
                _hasLast = true;
                _lastLen = length;
                _lastReadT = t;
                _lastChangeT = t;
                return;
            }
            if (length == _lastLen)
            {
                _lastReadT = t;
                return;
            }

            double bracket = t - _lastReadT;
            double delta = length - _lastLen;
            // Decrease = reset; a step faster than plausible or after a long read gap cannot be timed: new baseline.
            if (delta < 0 || bracket <= 0 || bracket > _maxBracket
                || (_count > 0 && delta / Math.Max(t - _t[Last], bracket) * 60.0 > _maxSpeed * 1.5)
                || (_count == 0 && delta / bracket * 60.0 > _maxSpeed * 1.5))
            {
                Restart(t, length);
                return;
            }

            double tc = _lastReadT + bracket * 0.5;
            if (_count >= 2)
            {
                // Big speed change (more than 2.5x either way): the window would blend old and new speed for a whole
                // window length, and the stop cap would make it jump down and back up. Start the window again from the
                // previous change so the new speed shows within a couple of changes (low confidence until 3).
                int first = _head, last = Last;
                double span = _t[last] - _t[first];
                double vw = span > 0 ? (_len[last] - _len[first]) / span : 0;     // m/s
                double actual = tc - _t[last];
                if (vw > 0 && actual > 0)
                {
                    double expected = delta / vw;
                    if (actual > 2.5 * expected || actual * 2.5 < expected)
                    {
                        _head = last;
                        _count = 1;
                    }
                }
            }
            if (_count == Capacity) { _head = (_head + 1) % Capacity; _count--; }
            int idx = (_head + _count) % Capacity;
            _t[idx] = tc; _len[idx] = length; _bracket[idx] = bracket;
            _count++;
            Changes++;
            if (double.IsNaN(_minStep) || delta < _minStep) _minStep = delta;

            // Slide: drop changes older than the window, but always keep two to measure between.
            double cutoff = tc - _window;
            while (_count > 2 && _t[_head] < cutoff) { _head = (_head + 1) % Capacity; _count--; }

            _lastLen = length;
            _lastReadT = t;
            _lastChangeT = tc;
        }

        private int Last => (_head + _count - 1) % Capacity;

        private void Restart(double t, double length)
        {
            // Keep showing the speed measured before a reset until the window has two new changes (a spool change
            // resets the counter while the line keeps running).
            if (_count >= 2)
            {
                int first = _head, last = Last;
                double span = _t[last] - _t[first];
                if (span > 0)
                {
                    _held = (_len[last] - _len[first]) / span * 60.0;
                    _heldUntil = t + _stopTimeout;
                }
            }
            _head = _count = 0;
            _lastLen = length;
            _lastReadT = t;
            _lastChangeT = t;
            Restarts++;
        }

        /// <param name="now">Same clock as <see cref="Feed"/>.</param>
        /// <param name="resolutionHint">Length per change if known (e.g. the PLC's wheel length); NaN or &lt;= 0 = learn it.</param>
        public LineSpeedEstimate Evaluate(double now, double resolutionHint)
        {
            if (!_hasLast) return new LineSpeedEstimate(false, double.NaN, double.NaN, true, false, 0, double.NaN, double.NaN);

            double res = resolutionHint > 0 && !double.IsInfinity(resolutionHint) ? resolutionHint : _minStep;
            double since = now - _lastChangeT;
            int n = _count;

            if (n < 2)
            {
                if (now < _heldUntil && since <= _stopTimeout && !double.IsNaN(_held))
                    return new LineSpeedEstimate(true, _held, double.NaN, true, false, n, res, since);
                // No speed yet: stopped once nothing changed for the stop timeout.
                bool stoppedNoData = since > _stopTimeout;
                return new LineSpeedEstimate(false, stoppedNoData ? 0 : double.NaN, double.NaN, true, stoppedNoData, n, res, since);
            }

            int first = _head, last = Last;
            double span = _t[last] - _t[first];
            double dl = _len[last] - _len[first];
            if (span <= 0) return new LineSpeedEstimate(false, double.NaN, double.NaN, true, false, n, res, since);

            double v = dl / span * 60.0;
            if (double.IsNaN(res) || res <= 0) res = dl / (n - 1);
            double expected = v > 0 ? res / (v / 60.0) : double.PositiveInfinity;   // s between changes
            double stopAfter = Math.Max(_stopTimeout, Math.Min(3 * expected, 60));
            if (since > stopAfter)
                return new LineSpeedEstimate(true, 0, 0, false, true, n, res, since);

            bool decaying = false;
            if (since > 1.5 * expected)
            {
                double cap = res / since * 60.0;
                if (cap < v) { v = cap; decaying = true; }
            }
            double u = v * ((_bracket[first] + _bracket[last]) * 0.5) / span;
            return new LineSpeedEstimate(true, v, u, n < 3 || decaying, false, n, res, since);
        }
    }
}
