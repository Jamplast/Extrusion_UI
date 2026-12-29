using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace ExtrusionUI.Infrastructure.Capture
{
    /// <summary>
    /// Per-spool quality metrics from every sample: X, Y, mean diameter D = (X+Y)/2 and ovality O = |X-Y|
    /// (count, mean, sample standard deviation via Welford, min, max), D tolerance/out-of-spec percentages,
    /// Cp/Cpk of D, X/Y out-of-spec excursions and ovality over limit, and a 64-bin histogram of D.
    ///
    /// Pairing: each Y sample pairs with the most recent X sample, but only while that X is at most MaxPairAge older
    /// than the Y (arrival time); otherwise the Y is not paired (Y samples before the first X are skipped too). A dead or
    /// frozen X therefore never pairs with live Ys into fabricated D/ovality. Raw = mm * 10000. Per sample O(1), no allocation.
    ///
    /// Signal metrics per axis (only valid samples are passed to AddX/AddY; the caller filters implausible values and
    /// reports them with <see cref="AddInvalid"/>, frozen values with <see cref="AddStuck"/>): a gap is an interval between
    /// consecutive valid samples above the gap threshold (also from the spool start to the first sample, and the still
    /// open interval up to the snapshot time); coverage = time covered by valid samples / elapsed spool time.
    ///
    /// Threading: not synchronized. One thread (the ingest consumer) calls AddX/AddY/Reset/SetThresholds/Snapshot.
    /// Snapshot() returns an immutable object that any thread may read (publish it with Volatile.Write).
    /// </summary>
    public sealed class SpoolQc
    {
        /// <summary>Welford accumulator (mm).</summary>
        private struct Acc
        {
            public long N;
            public double Mean, M2, Min, Max;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(double v)
            {
                long n = ++N;
                double d = v - Mean;
                Mean += d / n;
                M2 += d * (v - Mean);
                if (n == 1) { Min = Max = v; }
                else if (v < Min) Min = v;
                else if (v > Max) Max = v;
            }

            public QcStat ToStat() => N == 0
                ? new QcStat(0, double.NaN, double.NaN, double.NaN, double.NaN)
                : new QcStat(N, Mean, N > 1 ? Math.Sqrt(Math.Max(0, M2 / (N - 1))) : 0.0, Min, Max);
        }

        private Acc _x, _y, _d, _o;
        private int _lastX;
        private bool _hasX;

        // Thresholds: X/Y in raw, D as doubled raw (X+Y, so no halving per pair), ovality raw. Unset = never hit.
        private int _outUpRaw = int.MaxValue, _outLoRaw = int.MinValue;
        private long _up2 = long.MaxValue, _lo2 = long.MinValue, _outUp2 = long.MaxValue, _outLo2 = long.MinValue;
        private int _ovLimRaw = int.MaxValue;
        private double _upper = double.NaN, _lower = double.NaN, _outUpper = double.NaN, _outLower = double.NaN, _ovLimit = double.NaN;

        private long _inTol, _dOut, _ovOver, _oosSamples, _excursions;
        private bool _xOos, _yOos;

        // Pairing age and gaps (Stopwatch ticks). Defaults: pairing unlimited, gaps off (as before the signal checks).
        private long _maxPairQpc = long.MaxValue, _gapQpc = long.MaxValue, _startQpc;
        private long _lastXQpc, _lastYQpc;

        /// <summary>Per-axis signal accounting (gaps, coverage, invalid and frozen samples).</summary>
        private struct Track
        {
            public bool Has;
            public long LastValid, PrevAny, Covered, GapN, GapTotal, GapMax, Invalid, Stuck, StuckTicks;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Valid(long t, long gapQpc, long startQpc)
            {
                long d = Has ? t - LastValid : (startQpc != 0 ? t - startQpc : 0);
                if (d > gapQpc) { GapN++; GapTotal += d; if (d > GapMax) GapMax = d; }
                else if (Has) Covered += d;
                LastValid = t; PrevAny = t; Has = true;
            }

            public QcSignal ToSignal(long nowQpc, long startQpc, long gapQpc)
            {
                long n = GapN, total = GapTotal, max = GapMax;
                // Still-open interval (axis silent up to now) counts as a gap once it is over the threshold.
                long from = Has ? LastValid : startQpc;
                if (nowQpc != 0 && from != 0)
                {
                    long open = nowQpc - from;
                    if (open > gapQpc) { n++; total += open; if (open > max) max = open; }
                }
                double f = 1.0 / Stopwatch.Frequency;
                double elapsed = nowQpc != 0 && startQpc != 0 ? (nowQpc - startQpc) * f : double.NaN;
                double cover = elapsed > 0 ? Math.Min(100.0, 100.0 * Covered * f / elapsed) : double.NaN;
                return new QcSignal(Invalid, Stuck, StuckTicks * f, n, total * f, max * f, cover);
            }
        }
        private Track _tx, _ty;

        /// <summary>Histogram bins of D over [outLower - 25 %, outUpper + 25 %] of the OOS span.</summary>
        public const int HistogramBinCount = 64;
        // Histogram in doubled raw (X+Y): bin = (sum2 - lo2) * 64 / span2 for lo2 <= sum2 < lo2 + span2. span2 0 = disabled.
        private readonly int[] _hist = new int[HistogramBinCount];
        private long _histLo2, _histSpan2, _histUnder, _histOver;
        private int[] _histCache;            // last snapshot's copy, reused while no pair was added
        private long _histCacheN = -1;

        /// <summary>
        /// Limits in mm, NaN = unset. upper/lower: tolerance band for D. outUpper/outLower: reject limits (USL/LSL
        /// for Cp/Cpk and X/Y excursions; pass them already resolved, i.e. upper/lower when no OOS limit is set).
        /// ovalityLimit: O at/over it counts as over limit (NaN or &lt;= 0 = disabled). Counts already taken keep
        /// the limits they were taken with.
        /// </summary>
        public void SetThresholds(double upper, double lower, double outUpper, double outLower, double ovalityLimit)
        {
            if (!(ovalityLimit > 0)) ovalityLimit = double.NaN;
            _upper = upper; _lower = lower; _outUpper = outUpper; _outLower = outLower; _ovLimit = ovalityLimit;
            _up2 = double.IsNaN(upper) ? long.MaxValue : 2L * ToRaw(upper);
            _lo2 = double.IsNaN(lower) ? long.MinValue : 2L * ToRaw(lower);
            _outUp2 = double.IsNaN(outUpper) ? long.MaxValue : 2L * ToRaw(outUpper);
            _outLo2 = double.IsNaN(outLower) ? long.MinValue : 2L * ToRaw(outLower);
            _outUpRaw = double.IsNaN(outUpper) ? int.MaxValue : ToRaw(outUpper);
            _outLoRaw = double.IsNaN(outLower) ? int.MinValue : ToRaw(outLower);
            _ovLimRaw = double.IsNaN(ovalityLimit) ? int.MaxValue : ToRaw(ovalityLimit);

            // Histogram range: the OOS limits (upper/lower when unset) plus 25 % of their span on each side.
            // Rebinned (cleared) only when the range really changes.
            double hl = double.IsNaN(outLower) ? lower : outLower, hu = double.IsNaN(outUpper) ? upper : outUpper;
            long lo2 = 0, span2 = 0;
            if (!double.IsNaN(hl) && !double.IsNaN(hu) && hu > hl)
            {
                double m = 0.25 * (hu - hl);
                lo2 = (long)Math.Round((hl - m) * 20000.0);
                span2 = (long)Math.Round((hu + m) * 20000.0) - lo2;
                if (span2 < HistogramBinCount) span2 = HistogramBinCount;
            }
            if (lo2 != _histLo2 || span2 != _histSpan2)
            {
                _histLo2 = lo2; _histSpan2 = span2;
                ClearHistogram();
            }
        }

        private void ClearHistogram()
        {
            Array.Clear(_hist, 0, _hist.Length);
            _histUnder = _histOver = 0;
            _histCache = null; _histCacheN = -1;
        }

        private static int ToRaw(double mm) => (int)Math.Round(mm * 10000.0);

        /// <summary>
        /// Pairing age and gap threshold in Stopwatch ticks (&lt;= 0 = unlimited / gaps off). Kept across Reset.
        /// </summary>
        public void SetSignalThresholds(long maxPairAgeQpc, long gapThresholdQpc)
        {
            _maxPairQpc = maxPairAgeQpc > 0 ? maxPairAgeQpc : long.MaxValue;
            _gapQpc = gapThresholdQpc > 0 ? gapThresholdQpc : long.MaxValue;
        }

        /// <summary>Start of a spool: clears every statistic (thresholds are kept). No start time: no leading gap, no coverage.</summary>
        public void Reset() => Reset(0);

        /// <summary>Start of a spool at <paramref name="startQpc"/> (Stopwatch.GetTimestamp(); 0 = unknown).</summary>
        public void Reset(long startQpc)
        {
            _x = default; _y = default; _d = default; _o = default;
            _hasX = false; _lastX = 0;
            _inTol = _dOut = _ovOver = _oosSamples = _excursions = 0;
            _xOos = _yOos = false;
            _lastXQpc = _lastYQpc = 0;
            _tx = default; _ty = default;
            _startQpc = startQpc;
            ClearHistogram();
        }

        /// <summary>Valid X sample without a time (tests, legacy): always pairable, no gap accounting.</summary>
        public void AddX(int raw) => AddX(raw, 0);

        /// <summary>Valid Y sample without a time (tests, legacy): pairs with the last X regardless of age.</summary>
        public void AddY(int raw) => AddY(raw, 0);

        /// <summary>An implausible sample (zero, negative, outside the plausible band): counted only.</summary>
        public void AddInvalid(int axis)
        {
            if (axis == 0) _tx.Invalid++; else _ty.Invalid++;
        }

        /// <summary>
        /// A frozen sample (same raw value repeated beyond the stuck threshold): not in any statistic; its interval since the
        /// axis' previous sample counts as stuck time. The axis is not valid meanwhile, so it stops pairing and the frozen
        /// stretch shows up as a gap.
        /// </summary>
        public void AddStuck(int axis, long arrivalQpc)
        {
            if (axis == 0) { _tx.Stuck++; if (_tx.PrevAny != 0) _tx.StuckTicks += arrivalQpc - _tx.PrevAny; _tx.PrevAny = arrivalQpc; }
            else { _ty.Stuck++; if (_ty.PrevAny != 0) _ty.StuckTicks += arrivalQpc - _ty.PrevAny; _ty.PrevAny = arrivalQpc; }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddX(int raw, long arrivalQpc)
        {
            _x.Add(raw * 0.0001);
            _lastX = raw; _hasX = true;
            _tx.Valid(arrivalQpc, _gapQpc, _startQpc);
            _lastXQpc = arrivalQpc;
            // Y silent for longer than the pairing age: its out-of-spec state is history, not a running excursion.
            if (_yOos && arrivalQpc - _lastYQpc > _maxPairQpc) _yOos = false;
            bool oos = raw >= _outUpRaw || raw <= _outLoRaw;
            if (oos) { _oosSamples++; if (!_xOos && !_yOos) _excursions++; }
            _xOos = oos;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddY(int raw, long arrivalQpc)
        {
            _y.Add(raw * 0.0001);
            _ty.Valid(arrivalQpc, _gapQpc, _startQpc);
            _lastYQpc = arrivalQpc;
            if (_xOos && arrivalQpc - _lastXQpc > _maxPairQpc) _xOos = false;
            bool oos = raw >= _outUpRaw || raw <= _outLoRaw;
            if (oos) { _oosSamples++; if (!_xOos && !_yOos) _excursions++; }
            _yOos = oos;

            // Pair only with a recent X (a dead or frozen X must not pair with live Ys).
            if (!_hasX || arrivalQpc - _lastXQpc > _maxPairQpc) return;
            int x = _lastX;
            long sum2 = (long)x + raw;                    // 2 * D in raw
            int ov = x >= raw ? x - raw : raw - x;
            _d.Add(sum2 * 0.00005);
            _o.Add(ov * 0.0001);
            if (sum2 <= _up2 && sum2 >= _lo2) _inTol++;
            if (sum2 >= _outUp2 || sum2 <= _outLo2) _dOut++;
            if (ov >= _ovLimRaw) _ovOver++;

            long span2 = _histSpan2;
            if (span2 != 0)
            {
                long off = sum2 - _histLo2;
                if (off < 0) _histUnder++;
                else if (off >= span2) _histOver++;
                else _hist[(int)(off * HistogramBinCount / span2)]++;
            }
        }

        public SpoolQcSnapshot Snapshot() => Snapshot(0);

        /// <summary>Snapshot at <paramref name="nowQpc"/> (0 = no open-gap/coverage evaluation).</summary>
        public SpoolQcSnapshot Snapshot(long nowQpc)
        {
            QcStat d = _d.ToStat();
            long pairs = d.Count;
            bool tolSet = !double.IsNaN(_upper) || !double.IsNaN(_lower);
            bool oosSet = !double.IsNaN(_outUpper) || !double.IsNaN(_outLower);
            double inTolPct = pairs > 0 && tolSet ? 100.0 * _inTol / pairs : double.NaN;
            double dOutPct = pairs > 0 && oosSet ? 100.0 * _dOut / pairs : double.NaN;
            double ovOverPct = pairs > 0 && !double.IsNaN(_ovLimit) ? 100.0 * _ovOver / pairs : double.NaN;

            double cp = double.NaN, cpk = double.NaN;
            if (pairs > 1 && d.StdDev > 0 && !double.IsNaN(_outUpper) && !double.IsNaN(_outLower))
            {
                double s3 = 3.0 * d.StdDev;
                cp = (_outUpper - _outLower) / (2.0 * s3);
                cpk = Math.Min(_outUpper - d.Mean, d.Mean - _outLower) / s3;
            }

            // Bins: one copy per snapshot with new pairs (the snapshot is immutable and read by other threads).
            if (_histCache == null || _histCacheN != pairs)
            {
                _histCache = (int[])_hist.Clone();
                _histCacheN = pairs;
            }
            double hLo = _histSpan2 == 0 ? double.NaN : _histLo2 / 20000.0;
            double hHi = _histSpan2 == 0 ? double.NaN : (_histLo2 + _histSpan2) / 20000.0;

            return new SpoolQcSnapshot(_x.ToStat(), _y.ToStat(), d, _o.ToStat(),
                inTolPct, dOutPct, cp, cpk, _excursions, _oosSamples, ovOverPct,
                _upper, _lower, _outUpper, _outLower, _ovLimit,
                _histCache, hLo, hHi, _histUnder, _histOver,
                _tx.ToSignal(nowQpc, _startQpc, _gapQpc), _ty.ToSignal(nowQpc, _startQpc, _gapQpc),
                nowQpc != 0 && _startQpc != 0 ? (nowQpc - _startQpc) / (double)Stopwatch.Frequency : double.NaN);
        }
    }

    /// <summary>
    /// Signal quality of one axis over a spool: invalid (implausible) and frozen sample counts, frozen time, gaps between
    /// valid samples above the gap threshold (count, total, longest; seconds) and coverage (% of the elapsed spool time
    /// covered by valid samples; NaN when unknown).
    /// </summary>
    public readonly struct QcSignal
    {
        public readonly long Invalid, Stuck, GapCount;
        public readonly double StuckSeconds, GapTotalSeconds, GapLongestSeconds, CoveragePct;

        public QcSignal(long invalid, long stuck, double stuckSeconds, long gapCount, double gapTotalSeconds, double gapLongestSeconds, double coveragePct)
        {
            Invalid = invalid; Stuck = stuck; StuckSeconds = stuckSeconds; GapCount = gapCount;
            GapTotalSeconds = gapTotalSeconds; GapLongestSeconds = gapLongestSeconds; CoveragePct = coveragePct;
        }
    }

    /// <summary>Count, mean, sample standard deviation, min, max (mm). NaN when Count == 0; StdDev 0 when Count == 1.</summary>
    public readonly struct QcStat
    {
        public readonly long Count;
        public readonly double Mean, StdDev, Min, Max;

        public QcStat(long count, double mean, double stdDev, double min, double max)
        {
            Count = count; Mean = mean; StdDev = stdDev; Min = min; Max = max;
        }
    }

    /// <summary>Immutable per-spool QC values (see <see cref="SpoolQc"/>). Percentages 0..100; NaN = not available.</summary>
    public sealed class SpoolQcSnapshot
    {
        public static readonly SpoolQcSnapshot Empty = new SpoolQc().Snapshot();

        public QcStat X { get; }
        public QcStat Y { get; }
        /// <summary>Mean diameter (X+Y)/2 per pair.</summary>
        public QcStat D { get; }
        /// <summary>Ovality |X-Y| per pair.</summary>
        public QcStat O { get; }
        public long Pairs => D.Count;
        /// <summary>% of pairs with lower &lt;= D &lt;= upper.</summary>
        public double InTolerancePct { get; }
        /// <summary>% of pairs with D at/beyond the out-of-spec limits.</summary>
        public double OutOfSpecPct { get; }
        public double Cp { get; }
        public double Cpk { get; }
        /// <summary>Transitions into out of spec (X or Y at/beyond an OOS limit).</summary>
        public long Excursions { get; }
        /// <summary>X and Y samples at/beyond an OOS limit.</summary>
        public long OutOfSpecSamples { get; }
        /// <summary>% of pairs with ovality at/over the limit.</summary>
        public double OvalityOverPct { get; }
        public double OvalityMax => O.Max;
        public double Upper { get; }
        public double Lower { get; }
        public double OutUpper { get; }
        public double OutLower { get; }
        public double OvalityLimit { get; }
        public bool HasData => X.Count > 0 || Y.Count > 0;

        /// <summary>
        /// D histogram: <see cref="SpoolQc.HistogramBinCount"/> pair counts over [HistogramLow, HistogramHigh) (equal widths).
        /// Shared, read only: never modify. Empty range (NaN limits) = all zero.
        /// </summary>
        public int[] HistogramBins { get; }
        public double HistogramLow { get; }
        public double HistogramHigh { get; }
        /// <summary>Pairs with D below HistogramLow / at or above HistogramHigh.</summary>
        public long HistogramUnder { get; }
        public long HistogramOver { get; }

        /// <summary>Per-axis signal quality (gaps, coverage, invalid and frozen samples).</summary>
        public QcSignal XSignal { get; }
        public QcSignal YSignal { get; }
        /// <summary>Spool time the signal metrics cover (s); NaN when the snapshot was taken without times.</summary>
        public double ElapsedSeconds { get; }

        /// <summary>
        /// Spool verdict from every sample: -1 no data, 0 in spec, 1 caution (X or Y at/beyond upper/lower),
        /// 2 reject (X or Y at/beyond an OOS limit, or ovality max at/over its limit). Unset limits never trigger.
        /// </summary>
        public int Status
        {
            get
            {
                if (!HasData) return -1;
                double hi = Math.Max(X.Count > 0 ? X.Max : double.MinValue, Y.Count > 0 ? Y.Max : double.MinValue);
                double lo = Math.Min(X.Count > 0 ? X.Min : double.MaxValue, Y.Count > 0 ? Y.Min : double.MaxValue);
                // Compared on the 0.0001 mm raw grid (16500 * 0.0001 is not exactly 1.65). NaN compares false.
                double h = R(hi), l = R(lo);
                if (h >= R(OutUpper) || l <= R(OutLower) || (Pairs > 0 && R(O.Max) >= R(OvalityLimit))) return 2;
                if (h >= R(Upper) || l <= R(Lower)) return 1;
                return 0;
            }
        }

        private static double R(double mm) => Math.Round(mm * 10000.0);

        public string StatusText => Status switch { 2 => "REJECT", 1 => "CAUTION", 0 => "IN SPEC", _ => "NO DATA" };

        public SpoolQcSnapshot(QcStat x, QcStat y, QcStat d, QcStat o, double inTolerancePct, double outOfSpecPct,
                               double cp, double cpk, long excursions, long outOfSpecSamples, double ovalityOverPct,
                               double upper, double lower, double outUpper, double outLower, double ovalityLimit,
                               int[] histogramBins = null, double histogramLow = double.NaN, double histogramHigh = double.NaN,
                               long histogramUnder = 0, long histogramOver = 0,
                               QcSignal xSignal = default, QcSignal ySignal = default, double elapsedSeconds = double.NaN)
        {
            XSignal = xSignal; YSignal = ySignal; ElapsedSeconds = elapsedSeconds;
            X = x; Y = y; D = d; O = o;
            InTolerancePct = inTolerancePct; OutOfSpecPct = outOfSpecPct; Cp = cp; Cpk = cpk;
            Excursions = excursions; OutOfSpecSamples = outOfSpecSamples; OvalityOverPct = ovalityOverPct;
            Upper = upper; Lower = lower; OutUpper = outUpper; OutLower = outLower; OvalityLimit = ovalityLimit;
            HistogramBins = histogramBins ?? new int[SpoolQc.HistogramBinCount];
            HistogramLow = histogramLow; HistogramHigh = histogramHigh;
            HistogramUnder = histogramUnder; HistogramOver = histogramOver;
        }

        /// <summary>One line for the app log.</summary>
        public string ToLogString()
        {
            var c = CultureInfo.InvariantCulture;
            string F(double v, string f) => double.IsNaN(v) ? "-" : v.ToString(f, c);
            return "X n=" + X.Count + " mean=" + F(X.Mean, "0.0000") + " sd=" + F(X.StdDev, "0.0000") + " min=" + F(X.Min, "0.0000") + " max=" + F(X.Max, "0.0000")
                + " | Y n=" + Y.Count + " mean=" + F(Y.Mean, "0.0000") + " sd=" + F(Y.StdDev, "0.0000") + " min=" + F(Y.Min, "0.0000") + " max=" + F(Y.Max, "0.0000")
                + " | D pairs=" + Pairs + " mean=" + F(D.Mean, "0.0000") + " sd=" + F(D.StdDev, "0.0000") + " min=" + F(D.Min, "0.0000") + " max=" + F(D.Max, "0.0000")
                + " inTol=" + F(InTolerancePct, "0.00") + "% oos=" + F(OutOfSpecPct, "0.00") + "% Cp=" + F(Cp, "0.00") + " Cpk=" + F(Cpk, "0.00")
                + " | ovality mean=" + F(O.Mean, "0.0000") + " sd=" + F(O.StdDev, "0.0000") + " max=" + F(O.Max, "0.0000") + " over=" + F(OvalityOverPct, "0.00") + "%"
                + " | excursions=" + Excursions + " oosSamples=" + OutOfSpecSamples
                + " | limits up=" + F(Upper, "0.000") + " lo=" + F(Lower, "0.000") + " usl=" + F(OutUpper, "0.000") + " lsl=" + F(OutLower, "0.000") + " ovLim=" + F(OvalityLimit, "0.000")
                + " | signal " + Sig("X", XSignal) + " " + Sig("Y", YSignal);

            string Sig(string axis, QcSignal s) => axis + " invalid=" + s.Invalid + " stuck=" + F(s.StuckSeconds, "0.0") + "s gaps=" + s.GapCount
                + " gapTotal=" + F(s.GapTotalSeconds, "0.0") + "s longest=" + F(s.GapLongestSeconds, "0.00") + "s cover=" + F(s.CoveragePct, "0.0") + "%";
        }
    }
}
