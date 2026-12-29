using System;

namespace ExtrusionUI.Infrastructure.LineSpeed
{
    /// <summary>
    /// Samples per second per axis from monotonic sample counters, measured from the data (the gauge rate differs per
    /// scanner). The ingest consumer only increments a counter per sample; this class is fed from a low-rate timer (the
    /// UI tick) with the counter values and a clock, so the hot path stays a plain increment.
    ///
    /// The frames carry no device timestamp (only the PC arrival time), so the rate is count delta / wall-clock delta over
    /// windows of about <c>windowSeconds</c>. With 1 ms transport batches that is accurate to ~0.1 % at 1 s. Successive
    /// windows are smoothed; a change of more than 10 % is taken at once (scanner reconfigured, axis restarted).
    ///
    /// An axis whose counter has not moved for <c>staleSeconds</c> (or never moved) is stale: its rate is NaN and
    /// the smoothing restarts when samples come back. One axis stopping does not affect the other. Single-threaded,
    /// no allocation after construction, never throws for any input.
    /// </summary>
    public sealed class SampleRateMeter
    {
        private readonly int _axes;
        private readonly double _window, _stale;
        private readonly long[] _lastCount, _startCount;
        private readonly double[] _startT, _lastChangeT, _rate;
        private readonly bool[] _seen, _moved;

        public SampleRateMeter(int axes = 2, double windowSeconds = 1.0, double staleSeconds = 1.0)
        {
            _axes = Math.Max(1, axes);
            _window = windowSeconds > 0 ? windowSeconds : 1.0;
            _stale = staleSeconds > 0 ? staleSeconds : 1.0;
            _lastCount = new long[_axes];
            _startCount = new long[_axes];
            _startT = new double[_axes];
            _lastChangeT = new double[_axes];
            _rate = new double[_axes];
            _seen = new bool[_axes];
            _moved = new bool[_axes];
            for (int i = 0; i < _axes; i++) _rate[i] = double.NaN;
        }

        public int Axes => _axes;

        /// <param name="axis">0 = X, 1 = Y.</param>
        /// <param name="count">Monotonic sample count of that axis.</param>
        /// <param name="now">Seconds, monotonic.</param>
        public void Update(int axis, long count, double now)
        {
            if ((uint)axis >= (uint)_axes || double.IsNaN(now) || double.IsInfinity(now)) return;
            if (!_seen[axis] || count < _lastCount[axis])
            {
                // First call, or the counter went backwards (source restarted): start over.
                _seen[axis] = true;
                _moved[axis] = false;
                _lastCount[axis] = _startCount[axis] = count;
                _startT[axis] = _lastChangeT[axis] = now;
                _rate[axis] = double.NaN;
                return;
            }
            if (count != _lastCount[axis])
            {
                _lastCount[axis] = count;
                _lastChangeT[axis] = now;
                if (!_moved[axis])
                {
                    // First samples after start or after a stale period: measure from here, not across the gap.
                    _moved[axis] = true;
                    _startCount[axis] = count;
                    _startT[axis] = now;
                    _rate[axis] = double.NaN;
                    return;
                }
            }
            else if (now - _lastChangeT[axis] > _stale)
            {
                _moved[axis] = false;      // stale: forget the rate, restart when samples return
                _rate[axis] = double.NaN;
                return;
            }

            double dt = now - _startT[axis];
            if (dt < _window) return;
            double inst = (count - _startCount[axis]) / dt;
            _startCount[axis] = count;
            _startT[axis] = now;
            if (!(inst > 0)) return;
            double r = _rate[axis];
            _rate[axis] = double.IsNaN(r) || Math.Abs(inst - r) > 0.1 * r ? inst : r + 0.3 * (inst - r);
        }

        /// <summary>Samples per second, NaN while unknown or stale.</summary>
        public double Rate(int axis) => (uint)axis < (uint)_axes && !IsStale(axis) ? _rate[axis] : double.NaN;

        /// <summary>No sample for longer than the stale time (or none yet), as of the last <see cref="Update"/>.</summary>
        public bool IsStale(int axis) => (uint)axis >= (uint)_axes || !_moved[axis];

        public void Reset()
        {
            for (int i = 0; i < _axes; i++) { _seen[i] = false; _moved[i] = false; _rate[i] = double.NaN; }
        }
    }

    /// <summary>Filament distance between consecutive samples of one axis.</summary>
    public static class SampleSpacing
    {
        /// <summary>mm per sample = (m/min ÷ 60) ÷ samples per second × 1000. NaN unless both inputs are finite and &gt; 0.</summary>
        public static double Millimetres(double metresPerMinute, double samplesPerSecond)
        {
            if (!(metresPerMinute > 0) || !(samplesPerSecond > 0) || double.IsInfinity(metresPerMinute) || double.IsInfinity(samplesPerSecond))
                return double.NaN;
            return metresPerMinute * (1000.0 / 60.0) / samplesPerSecond;
        }
    }
}
